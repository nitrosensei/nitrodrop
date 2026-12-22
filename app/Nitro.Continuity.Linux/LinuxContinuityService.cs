// Nitro.Continuity.Linux: IContinuityService over BlueZ (system bus), Bluetooth sockets and PipeWire telephony (session bus).
// Copyright (c) 2026 Nitrobyte.

using System.Text.Json;
using System.Text.Json.Serialization;
using Nitro.Continuity.Ancs;
using Nitro.Continuity.Linux.BlueZ;
using Nitro.Continuity.Linux.Calls;
using Nitro.Continuity.Linux.Gatt;
using Nitro.Continuity.Linux.Obex;
using Nitro.Continuity.Map;
using Nitro.Continuity.Obex;
using Nitro.Continuity.Runtime;
using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux;

/// <summary>
/// The Linux <see cref="IContinuityService"/> for the angora-drop session daemon: picks the paired iPhone from BlueZ,
/// keeps ANCS + AMS (GATT), MAP (MAS client + MNS server) and calls (ANCS / PipeWire HFP) running while it is connected,
/// and reconnects with backoff when it drops.
/// <para><b>Threading.</b> Public methods are thread-safe and may be called from any thread. Events are raised on
/// background threads, never on a captured context: notification, now-playing and link events come from the BlueZ
/// dispatcher (one task, in D-Bus order); PipeWire call events from the telephony dispatcher; message events from the MAP
/// worker. Within one source events are ordered. Handlers may await this service's methods (nothing is raised under a lock
/// held by a caller), but should not block for long: a blocked notification handler delays the next ANCS notification.</para>
/// <para>Needs at runtime: bluez (bluetoothd, system bus) with BlueZ's default D-Bus policy (any user may send to
/// org.bluez); optional PipeWire >= 1.4 + WirePlumber for call audio. bluez-obexd is not used.</para>
/// </summary>
public sealed class LinuxContinuityService : IContinuityService
{
    private readonly string? _stateFile;
    private readonly Func<string, int>? _importVCards;
    private readonly SemaphoreSlim _attach = new(1, 1);
    private readonly PhoneLinkConflictDetector _conflict = new();
    private readonly ReconnectBackoff _backoff = new();
    private BlueZClient? _bluez;
    private BlueZAgent? _agent;
    private LinuxAncsClient? _ancs;
    private LinuxAmsClient? _ams;
    private LinuxMnsServer? _mns;
    private PipeWireTelephonyClient? _pw;
    private readonly LinuxMapClient _map = new();
    private readonly LinuxCallService _calls;
    private CancellationTokenSource? _reconnect;
    private GattStartResult _ancsResult = GattStartResult.Unreachable;
    private bool _amsOk, _mapOk, _attached, _noBluetooth;
    private PhoneLinkIssue _mapIssue;
    private string? _modelId;

    /// <param name="stateFile">JSON file remembering the chosen iPhone, e.g. ~/.local/state/angora-drop/phone.json (null = memory only).</param>
    /// <param name="importVCards">Imports PBAP vCard text into the contact book; returns how many were imported.</param>
    public LinuxContinuityService(string? stateFile, Func<string, int>? importVCards = null)
    {
        _stateFile = stateFile;
        _importVCards = importVCards;
        _calls = new LinuxCallService((uid, positive) => _ancs?.PerformActionAsync(uid, positive) ?? Task.FromResult(false));
        _calls.CapabilityChanged += c => { CallCapabilityChanged?.Invoke(c); PublishStatus(); };
        _calls.CallUpdated += c => CallUpdated?.Invoke(c);
        _calls.CallLogged += c => CallLogged?.Invoke(c);
        Messages.Added += m => { if (!m.Outgoing) MessageReceived?.Invoke(m); };
    }

    public PhoneLinkStatus Status { get; private set; } = PhoneLinkStatus.NotPaired;
    public CallCapabilityInfo CallCapability => _calls.Capability;
    public NowPlaying? NowPlaying { get; private set; }
    public MessageStore Messages { get; } = new();
    public PhoneDevice? Device { get; private set; }
    /// <summary>Current ANCS notifications (snapshot).</summary>
    public IReadOnlyList<PhoneNotification> Notifications => _ancs?.Center.Items.ToList() ?? [];
    /// <summary>Last transport error (English diagnostic) for logs.</summary>
    public string? LastError
    {
        get;
        private set
        {
            if (value != null && value != field) Log?.Invoke(value);
            field = value;
        }
    }
    /// <summary>English diagnostics (every new <see cref="LastError"/>, pairing steps with the BlueZ error name).</summary>
    public Action<string>? Log { get; set; }

    public event Action<PhoneLinkStatus>? StatusChanged;
    public event Action<CallCapabilityInfo>? CallCapabilityChanged;
    public event Action<PhoneNotification>? NotificationAdded;
    public event Action<PhoneNotification>? NotificationModified;
    public event Action<PhoneNotification>? NotificationRemoved;
    public event Action<PhoneCallInfo>? CallUpdated;
    public event Action<RecentCall>? CallLogged;
    public event Action<NowPlaying?>? NowPlayingChanged;
    /// <summary>An incoming SMS/iMessage reported over MAP (MNS NewMessage → GetMessage), or listed on connect.</summary>
    public event Action<PhoneMessage>? MessageReceived;

    // ------------------------------------------------------------------------------------------------ lifecycle

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_bluez is null)
        {
            try { _bluez = await BlueZClient.ConnectAsync(ct: ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LastError = $"BlueZ: {e.Message}";
                _noBluetooth = true;
                PublishStatus();
                return;
            }
            _ancs = new LinuxAncsClient(_bluez);
            _ams = new LinuxAmsClient(_bluez);
            _mns = new LinuxMnsServer(_bluez);
            _agent = new BlueZAgent(_bluez);
            _bluez.Connection.AddMethodHandler(_agent);
            await RegisterAgentAsync().ConfigureAwait(false);

            _ancs.Center.Added += n => { NotificationAdded?.Invoke(n); _calls.OnAncsNotification(n); };
            _ancs.Center.Modified += n => { NotificationModified?.Invoke(n); _calls.OnAncsNotification(n); };
            _ancs.Center.Removed += n => { NotificationRemoved?.Invoke(n); _calls.OnAncsRemoved(n); };
            _ancs.StreamError += _ => { if (_conflict.ReportAncsStreamError(DateTimeOffset.Now)) PublishStatus(); };
            _ams.Changed += np => { NowPlaying = np; NowPlayingChanged?.Invoke(np); };
            _mns.EventReport += (masId, events) => _ = OnMapEventsAsync(events);
            _bluez.PropertiesChanged += OnBlueZPropertiesChanged;
            _bluez.InterfacesAdded += (path, ifaces) => { if (ifaces.Contains(BlueZNames.GattService) && IsOurs(path)) _ = AttachAsync(); };
            _bluez.ServiceAvailabilityChanged += present => { if (present) _ = OnBlueZBackAsync(); else { Log?.Invoke("bluetoothd is gone"); _noBluetooth = true; Detach(); PublishStatus(); } };

            try { _pw = await PipeWireTelephonyClient.ConnectAsync().ConfigureAwait(false); _calls.AttachPipeWire(_pw, null); }
            catch (Exception e) { _calls.AttachPipeWire(null, e.Message); }
        }
        _noBluetooth = _bluez.Objects.DefaultAdapter is not { Powered: true };
        if (LoadState() is { Address: not 0 } s)
        {
            var dev = _bluez.Objects.FindDevice(s.Address);
            _modelId = s.ModelId;
            await UseDeviceAsync(dev?.ToPhoneDevice() ?? new PhoneDevice(s.Path ?? "", s.Name ?? "iPhone", s.Address, true), ct).ConfigureAwait(false);
        }
        else
        {
            // Nothing remembered: if exactly one paired iPhone exists, use it (the common single-phone desktop).
            var phones = _bluez.Objects.Devices.Where(d => (d.Paired || d.Bonded) && d.LooksLikeIphone).ToList();
            if (phones.Count == 1) await UseDeviceAsync(phones[0].ToPhoneDevice(), ct).ConfigureAwait(false);
            else PublishStatus();
        }
    }

    private async Task RegisterAgentAsync()
    {
        if (_bluez is null || _agent is null) return;
        try { await _bluez.RegisterAgentAsync(_agent.Path, BlueZAgent.Capability).ConfigureAwait(false); }
        catch (DBusErrorReplyException e) when (e.ErrorName == BlueZNames.ErrorAlreadyExists) { }
        catch (Exception e) { LastError = $"RegisterAgent: {e.Message}"; }
    }

    /// <summary>bluetoothd restarted: it forgot our agent (without one every pairing is refused) and the link.</summary>
    private async Task OnBlueZBackAsync()
    {
        Log?.Invoke("bluetoothd is back");
        await RegisterAgentAsync().ConfigureAwait(false);
        _noBluetooth = _bluez?.Objects.DefaultAdapter is not { Powered: true };
        PublishStatus();
        if (Device is not null) StartReconnectLoop();
    }

    private BlueZClient Bz => _bluez ?? throw new InvalidOperationException("StartAsync has not connected to BlueZ.");

    private bool IsOurs(string path) => Device is { } d && BluetoothAddressText.DevicePathOf(path) is { } dp
                                        && Bz.Objects.GetDevice(dp)?.Address == d.Address;

    private string? DevicePath => Device is { } d ? Bz.Objects.FindDevice(d.Address)?.Path : null;

    public Task<IReadOnlyList<PhoneDevice>> GetPairedPhonesAsync(CancellationToken ct = default)
    {
        IReadOnlyList<PhoneDevice> list = _bluez is null ? []
            : _bluez.Objects.Devices.Where(d => (d.Paired || d.Bonded) && d.LooksLikeIphone).Select(d => d.ToPhoneDevice()).ToList();
        return Task.FromResult(list);
    }

    /// <summary>BR/EDR inquiry (Adapter1.StartDiscovery with Transport=bredr) for phones with iOS Settings → Bluetooth open.</summary>
    public async Task<IReadOnlyList<PhoneDevice>> DiscoverPhonesAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_bluez?.Objects.DefaultAdapter is not { Powered: true } adapter) return [];
        try { await _bluez.SetDiscoveryTransportAsync(adapter.Path, "bredr").ConfigureAwait(false); } catch (Exception) { }
        await _bluez.StartDiscoveryAsync(adapter.Path).ConfigureAwait(false);
        // Only phones that answer this search (BlueZ gives them an RSSI until it ends) or are paired: BlueZ also remembers
        // phones from long ago, under the same name, and pairing with one of those cannot work.
        List<BlueZDevice> seen = [];
        try
        {
            await Task.Delay(timeout, ct).ConfigureAwait(false);
            seen = _bluez.Objects.Devices.Where(d => d.AdapterPath == adapter.Path && d.LooksLikeIphone && (d.Rssi is not null || d.Paired || d.Bonded)).ToList();
        }
        catch (OperationCanceledException) { }
        finally { try { await _bluez.StopDiscoveryAsync(adapter.Path).ConfigureAwait(false); } catch (Exception) { } }
        Log?.Invoke($"search: {seen.Count} phone(s) answered or paired");
        return seen.OrderByDescending(d => d.Rssi ?? short.MinValue).Select(d => d.ToPhoneDevice()).ToList();
    }

    /// <summary>Device1.Pair with our agent answering the confirmation through <paramref name="prompt"/>; then Trusted=true.</summary>
    public async Task<PairingResult> PairAsync(PhoneDevice device, IPairingPrompt prompt, CancellationToken ct = default)
    {
        if (_bluez is null || _agent is null) return new(PairingOutcome.Failed, "BlueZ is not available.", PairingDetail.LookupFailed, LastError);
        var dev = _bluez.Objects.FindDevice(device.Address);
        if (dev is null) return new(PairingOutcome.NotFound, "Device not found; discover it first.");
        if (dev.Paired || dev.Bonded) { await UseDeviceAsync(dev.ToPhoneDevice(), ct).ConfigureAwait(false); return new(PairingOutcome.AlreadyPaired, "Already paired.", Arg: dev.DisplayName); }

        Status = new PhoneLinkStatus(PhoneLinkState.Pairing, "Pairing…", "Accept the request on the iPhone with \"Pair\".", device.Name);
        StatusChanged?.Invoke(Status);
        _agent.Prompt = prompt;
        _agent.TrustedDevices.Add(dev.Path);
        Log?.Invoke($"pairing with {dev.Path}");
        try
        {
            using var reg = ct.Register(() => _ = Quiet(_bluez.CancelPairingAsync(dev.Path)));
            // Nothing of ours may be dialling the phone meanwhile: one pending Connect makes Pair fail at once.
            _reconnect?.Cancel();
            // With Pairable off the controller is not bondable: Pair succeeds, but BlueZ keeps no key and forgets the phone
            // at the first disconnect.
            if (BluetoothAdapterOf(dev.Path) is { } bondAdapter) await EnsureBondableAsync(bondAdapter).ConfigureAwait(false);
            await CancelPendingConnectAsync(dev.Path).ConfigureAwait(false);
            if (!dev.Connected && !await WaitUntilSeenAsync(dev.Path, PairSearchTime, ct).ConfigureAwait(false))
            {
                Log?.Invoke($"pairing failed: the phone did not answer the {PairSearchTime.TotalSeconds:0} s Bluetooth search (its Bluetooth settings page must be open)");
                AfterFailedPairing();
                return new(PairingOutcome.NotFound, "The phone is not discoverable now.");
            }
            for (int attempt = 1; ; attempt++)
            {
                try { await _bluez.PairDeviceAsync(dev.Path).ConfigureAwait(false); break; }
                catch (DBusErrorReplyException e) when (e.ErrorName == BlueZNames.ErrorInProgress && attempt < 4)
                {
                    Log?.Invoke($"pairing attempt {attempt}: {e.ErrorName}; dropping the pending connection and trying again");
                    await CancelPendingConnectAsync(dev.Path).ConfigureAwait(false);
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                catch (DBusErrorReplyException e) when (e.ErrorName == BlueZNames.ErrorAlreadyExists) { break; }   // bonded already
            }
            Log?.Invoke("pairing done");
            try { await _bluez.SetTrustedAsync(dev.Path, true).ConfigureAwait(false); } catch (Exception) { }
            // The Paired property follows the reply; the status below reads it.
            await _bluez.WaitForAsync(s => s.GetDevice(dev.Path) is { } d && (d.Paired || d.Bonded), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            await UseDeviceAsync(dev.ToPhoneDevice() with { IsPaired = true }, ct).ConfigureAwait(false);
            return new(PairingOutcome.Paired, "Paired.", Arg: dev.DisplayName);
        }
        catch (DBusErrorReplyException e)
        {
            LastError = $"pairing failed: {e.ErrorName}: {e.ErrorMessage}";
            AfterFailedPairing();
            return PairingErrors.Describe(e.ErrorName, e.ErrorMessage);
        }
        catch (OperationCanceledException)
        {
            Log?.Invoke("pairing canceled");
            AfterFailedPairing();
            return new(PairingOutcome.Canceled, "Pairing canceled.");
        }
        catch (Exception e)
        {
            LastError = $"pairing failed: {e.GetType().Name}: {e.Message}";
            AfterFailedPairing();
            return new(PairingOutcome.Failed, e.Message, PairingDetail.LookupFailed, e.GetType().Name);
        }
    }

    /// <summary>How long pairing looks for the phone. An inquiry sweep takes about 10 s.</summary>
    private static readonly TimeSpan PairSearchTime = TimeSpan.FromSeconds(15);

    private async Task EnsureBondableAsync(string adapter)
    {
        await Quiet(_bluez!.SetAdapterPropertyAsync(adapter, "PairableTimeout", 0u)).ConfigureAwait(false);
        try { await _bluez!.SetAdapterPropertyAsync(adapter, "Pairable", true).ConfigureAwait(false); }
        catch (Exception e) { Log?.Invoke($"Pairable could not be turned on: {e.Message}"); }
    }

    private void AfterFailedPairing()
    {
        PublishStatus();
        if (Device is not null) StartReconnectLoop();   // the phone used before, if any
    }

    /// <summary>
    /// Device1.Disconnect also ends a Connect that is still pending. bluetoothd keeps one alive even after its caller is
    /// gone, and answers Connect and Pair with org.bluez.Error.InProgress meanwhile.
    /// </summary>
    private async Task CancelPendingConnectAsync(string path)
    {
        if (_bluez?.Objects.GetDevice(path) is { Connected: true }) return;
        await Quiet(_bluez!.DisconnectDeviceAsync(path)).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a BR/EDR search until the phone answers it. Pairing needs that: BlueZ picks the radio (classic or LE) a device
    /// was last seen on, and for a phone it only remembers it would wait on LE, where an iPhone never answers.
    /// </summary>
    private async Task<bool> WaitUntilSeenAsync(string path, TimeSpan timeout, CancellationToken ct)
    {
        if (_bluez is null || BluetoothAdapterOf(path) is not { } adapter) return false;
        try { await _bluez.SetDiscoveryTransportAsync(adapter, "bredr").ConfigureAwait(false); } catch (Exception) { }
        try { await _bluez.StartDiscoveryAsync(adapter).ConfigureAwait(false); }
        catch (DBusErrorReplyException e) when (e.ErrorName == BlueZNames.ErrorInProgress) { }   // our own search still runs
        try { return await _bluez.WaitForAsync(s => s.GetDevice(path) is { Rssi: not null }, timeout, ct).ConfigureAwait(false); }
        finally { await Quiet(_bluez.StopDiscoveryAsync(adapter)).ConfigureAwait(false); }
    }

    private string? BluetoothAdapterOf(string path) => _bluez?.Objects.GetDevice(path)?.AdapterPath ?? _bluez?.Objects.DefaultAdapter?.Path;

    private static async Task Quiet(Task t)
    {
        try { await t.ConfigureAwait(false); } catch (Exception) { }
    }

    public async Task UseDeviceAsync(PhoneDevice device, CancellationToken ct = default)
    {
        Detach();
        Device = device;
        if (LoadState() is { Address: var a, ModelId: var m } && a == device.Address) _modelId = m; else _modelId = null;
        SaveState(new State(device.Address, device.Name, device.Id, _modelId));
        _conflict.Reset();
        _backoff.Reset();
        if (_bluez is not null && _bluez.Objects.FindDevice(device.Address) is { } dev)
        {
            _agent?.TrustedDevices.Add(dev.Path);
            if (!dev.Trusted) { try { await _bluez.SetTrustedAsync(dev.Path, true).ConfigureAwait(false); } catch (Exception) { } }
        }
        if (_pw is not null) { try { await _pw.TrackAsync(device.Address).ConfigureAwait(false); } catch (Exception) { } }
        PublishStatus();
        if (_bluez?.Objects.FindDevice(device.Address) is { Connected: true }) await AttachAsync().ConfigureAwait(false);
        else StartReconnectLoop();
    }

    /// <summary>
    /// When the bonded iPhone never brings up the LE (ANCS) link: advertise a connectable LE peripheral that solicits ANCS/AMS
    /// so iOS lists this PC in Settings → Bluetooth; the user taps it, the iPhone connects as central and bonds (our agent
    /// confirms through <paramref name="prompt"/>), BlueZ discovers its GATT database and ANCS attaches. 90 s window.
    /// </summary>
    public async Task<PairingResult> EstablishNotificationLinkAsync(IPairingPrompt prompt, CancellationToken ct = default)
    {
        if (_bluez?.Objects.DefaultAdapter is not { Powered: true } adapter || _agent is null)
            return new(PairingOutcome.Failed, "Bluetooth is off.", PairingDetail.NoResponse);
        string name = adapter.Alias ?? adapter.Name ?? Environment.MachineName;
        var adv = new SolicitAdvertisement(name);
        _bluez.Connection.AddMethodHandler(adv);
        _agent.Prompt = prompt;
        bool defaultAgent = false;
        try
        {
            await EnsureBondableAsync(adapter.Path).ConfigureAwait(false);
            // iPhone-initiated pairing goes to the *default* agent; take it for the window (BlueZ restores the previous one after).
            try { await _bluez.RequestDefaultAgentAsync(_agent.Path).ConfigureAwait(false); defaultAgent = true; } catch (Exception) { }
            await _bluez.RegisterAdvertisementAsync(adapter.Path, adv.Path).ConfigureAwait(false);
            var known = _bluez.Objects.Devices.Where(d => d.Connected).Select(d => d.Path).ToHashSet();
            bool ok = await _bluez.WaitForAsync(s => s.GattServices.Any(g => g.Uuid == AncsUuids.Service
                && s.GetDevice(g.DevicePath) is { Connected: true, Paired: true } d && (Device is null || d.Address == Device.Address || !known.Contains(d.Path))),
                TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
            if (!ok) return new(PairingOutcome.Failed, "The iPhone did not connect: tap this PC in Settings → Bluetooth → Other Devices.", PairingDetail.HidBaitTimeout);
            var svc = _bluez.Objects.GattServices.First(g => g.Uuid == AncsUuids.Service && _bluez.Objects.GetDevice(g.DevicePath)?.Connected == true);
            var dev = _bluez.Objects.GetDevice(svc.DevicePath)!;
            if (Device is null || Device.Address != dev.Address) await UseDeviceAsync(dev.ToPhoneDevice(), ct).ConfigureAwait(false);
            else await AttachAsync().ConfigureAwait(false);
            return new(PairingOutcome.Paired, "Notification link established.", PairingDetail.NotificationLinkEstablished, dev.DisplayName);
        }
        catch (DBusErrorReplyException e)
        {
            return new(PairingOutcome.Failed, $"LE advertising failed: {e.ErrorMessage}", PairingDetail.LookupFailed, e.ErrorName);
        }
        finally
        {
            try { await _bluez.UnregisterAdvertisementAsync(adapter.Path, adv.Path).ConfigureAwait(false); } catch (Exception) { }
            _bluez.Connection.RemoveMethodHandler(adv.Path);
            if (defaultAgent)
            {
                // Re-register as a plain (non-default) agent so the desktop's agent becomes default again.
                try { await _bluez.UnregisterAgentAsync(_agent.Path).ConfigureAwait(false); await _bluez.RegisterAgentAsync(_agent.Path, BlueZAgent.Capability).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }
    }

    public async Task DisconnectAsync()
    {
        _reconnect?.Cancel();
        if (DevicePath is { } path) await CancelPendingConnectAsync(path).ConfigureAwait(false);
        Detach();
        await _map.DisconnectAsync().ConfigureAwait(false);
        Device = null;
        _modelId = null;
        SaveState(new State(0, null, null, null));
        Messages.Clear();
        PublishStatus();
    }

    // ------------------------------------------------------------------------------------------------ link

    private void OnBlueZPropertiesChanged(string path, string iface, IReadOnlyDictionary<string, VariantValue> changed, IReadOnlyList<string> invalidated)
    {
        if (iface == BlueZNames.Adapter && changed.ContainsKey("Powered"))
        {
            _noBluetooth = !BlueZObjectStore.Bool(changed, "Powered");
            if (_noBluetooth) Detach(); else StartReconnectLoop();
            PublishStatus();
            return;
        }
        if (iface == BlueZNames.Device && Device is null && (BlueZObjectStore.Bool(changed, "Paired") || BlueZObjectStore.Bool(changed, "Bonded"))
            && Status.State != PhoneLinkState.Pairing && Bz.Objects.GetDevice(path) is { LooksLikeIphone: true } fresh)
        {
            // Paired elsewhere (Settings → Bluetooth, or from the phone itself) while no phone is chosen: it is the one.
            Log?.Invoke("a phone was paired outside NitroDrop; using it");
            _ = UseDeviceAsync(fresh.ToPhoneDevice() with { IsPaired = true });
            return;
        }
        if (iface != BlueZNames.Device || Device is null || Bz.Objects.GetDevice(path) is not { } dev || dev.Address != Device.Address) return;
        if (changed.ContainsKey("Paired") || changed.ContainsKey("Bonded"))
        {
            PublishStatus();
            if (dev.Paired && !dev.Connected) StartReconnectLoop();
        }
        if (changed.ContainsKey("Connected") && !dev.Connected)
        {
            Detach();
            PublishStatus();
            StartReconnectLoop();
        }
        else if ((changed.ContainsKey("ServicesResolved") && dev.ServicesResolved) || (changed.ContainsKey("Connected") && dev.Connected))
            _ = AttachAsync();
    }

    /// <summary>Device1.Connect with backoff until the phone is back (iOS usually reconnects itself; this is the safety net).</summary>
    private void StartReconnectLoop()
    {
        _reconnect?.Cancel();
        var cts = _reconnect = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && Device is { } d)
            {
                // Only a paired phone is dialled: Connect to an unpaired one never succeeds and blocks pairing with it.
                if (_bluez?.Objects.FindDevice(d.Address) is { } dev && !_noBluetooth && (dev.Paired || dev.Bonded || dev.Connected))
                {
                    if (dev.Connected) { await AttachAsync().ConfigureAwait(false); return; }
                    // Connect uses the radio the phone was last seen on; for LE it waits 20-40 s for an iPhone that never
                    // advertises there. A classic profile (call audio, else music) always goes over the right radio.
                    try
                    {
                        if (dev.HasUuid(Bluetooth.BluetoothUuids.HandsFreeAudioGateway))
                            await _bluez.ConnectProfileAsync(dev.Path, Bluetooth.BluetoothUuids.FromShort(Bluetooth.BluetoothUuids.HandsFreeAudioGateway)).ConfigureAwait(false);
                        else await _bluez.ConnectDeviceAsync(dev.Path).ConfigureAwait(false);
                    }
                    catch (Exception e) { LastError = $"Connect: {e.Message}"; }
                }
                try { await Task.Delay(_backoff.Next(), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        });
    }

    /// <summary>Phone connected: ANCS, AMS, model number, then MAP + MNS, PipeWire tracking, call capability.</summary>
    private async Task AttachAsync()
    {
        if (_bluez is null || _ancs is null || _ams is null || DevicePath is not { } path) return;
        await _attach.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_bluez.Objects.GetDevice(path) is not { Connected: true } dev) return;
            _reconnect?.Cancel();
            _backoff.Reset();
            if (!_ancs.IsRunning || _ancsResult != GattStartResult.Ok)
            {
                if (!dev.ServicesResolved)
                    await _bluez.WaitForAsync(s => s.GetDevice(path) is { ServicesResolved: true } or { Connected: false }, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                // The phone is linked but its notification database is not open (it came back for music or calls only).
                if (_bluez.Objects.GetDevice(path) is { Connected: true, ServicesResolved: false })
                {
                    try { await _bluez.ConnectDeviceAsync(path).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false); }
                    catch (Exception e) { LastError = $"Connect (notifications): {e.Message}"; }
                    await _bluez.WaitForAsync(s => s.GetDevice(path) is { ServicesResolved: true } or { Connected: false }, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                }
                // A characteristic remembered from the last link may never answer: one silent call held the whole phone link.
                _ancsResult = await Safe(() => _ancs.StartAsync(path).WaitAsync(TimeSpan.FromSeconds(10)), GattStartResult.Unreachable).ConfigureAwait(false);
                if (_ancsResult != GattStartResult.Ok) LastError = _ancs.LastError ?? LastError;
            }
            if (!_ams.IsRunning) _amsOk = await Safe(() => _ams.StartAsync(path).WaitAsync(TimeSpan.FromSeconds(10)), GattStartResult.Failed).ConfigureAwait(false) == GattStartResult.Ok;
            _calls.SetLink(true, _ancsResult == GattStartResult.Ok);
            if (_modelId is null && await Safe(() => LinuxDeviceInfoReader.ReadModelNumberAsync(_bluez, path).WaitAsync(TimeSpan.FromSeconds(5)), null).ConfigureAwait(false) is { } model && Device is { } d)
            {
                _modelId = model;
                SaveState(new State(d.Address, d.Name, path, model));
            }
            _attached = true;
            PublishStatus();
            if (!_map.IsConnected) await ConnectMapAsync(dev.Address).ConfigureAwait(false);
            if (_pw is not null) await Safe(async () => { await _pw.TrackAsync(dev.Address).ConfigureAwait(false); return true; }, false).ConfigureAwait(false);
            PublishStatus();
        }
        finally { _attach.Release(); }
    }

    private void Detach()
    {
        _attached = false;
        _ancsResult = GattStartResult.Unreachable;
        _amsOk = _mapOk = false;
        if (_ancs is not null) _ = _ancs.StopAsync();
        if (_ams is not null) _ = _ams.StopAsync();
        _ = _map.DisconnectAsync();
        _calls.SetLink(false, false);
    }

    private async Task ConnectMapAsync(ulong address)
    {
        _mapOk = false; _mapIssue = PhoneLinkIssue.None;
        try
        {
            if (_mns is not null && !await _mns.StartAsync().ConfigureAwait(false)) LastError = $"MNS: {_mns.LastError}";
            await _map.ConnectAsync(address).ConfigureAwait(false);
            _mapOk = true;
            if (_mns?.IsRunning == true) await _map.SetNotificationRegistrationAsync(true).ConfigureAwait(false);
            // iOS lists only messages that arrived while connected (often nothing); load what it gives.
            foreach (var item in await _map.GetMessagesListingAsync("inbox", 30).ConfigureAwait(false))
                Messages.Upsert(MessageStore.FromListing(item));
        }
        catch (ObexException e) when (e.Code is ObexResponseCode.ServiceUnavailable or ObexResponseCode.Forbidden)
        {
            _conflict.ReportObexConnectRefused((byte)e.Code);
            _mapIssue = PhoneLinkIssue.PhoneLinkHoldsDevice;
            LastError = $"MAP: {e.Message}";
        }
        catch (Exception e)
        {
            _mapIssue = PhoneLinkIssue.MessagesNotShared;
            LastError = $"MAP: {e.Message}";
        }
    }

    private async Task OnMapEventsAsync(IReadOnlyList<MapEvent> events)
    {
        foreach (var ev in events)
        {
            try { await Messages.ApplyEventAsync(ev, async h => _map.IsConnected ? await _map.GetMessageAsync(h).ConfigureAwait(false) : null).ConfigureAwait(false); }
            catch (Exception e) { LastError = $"MAP event: {e.Message}"; }
        }
    }

    // ------------------------------------------------------------------------------------------------ actions

    public Task<bool> PerformNotificationActionAsync(uint uid, bool positive) => _ancs?.PerformActionAsync(uid, positive) ?? Task.FromResult(false);
    public Task<bool> AnswerCallAsync(string callId) => _calls.AnswerAsync(callId);
    public Task<bool> DeclineCallAsync(string callId) => _calls.DeclineAsync(callId);
    public Task<bool> EndCallAsync(string callId) => _calls.EndAsync(callId);
    /// <summary>Always false on Linux: PipeWire 1.4.2's telephony API has no mute.</summary>
    public Task<bool> SetMuteAsync(string callId, bool muted) => _calls.SetMuteAsync(callId, muted);
    /// <summary>true → SCO to the PC (PipeWire calls only); false (back to the phone) is not supported.</summary>
    public Task<bool> SetAudioOnPcAsync(string callId, bool onPc) => _calls.SetAudioOnPcAsync(callId, onPc);
    /// <summary>Places a call through the iPhone (PipeWire HFP only).</summary>
    public Task<bool> DialAsync(string number) => _calls.DialAsync(number);
    public Task<bool> MediaCommandAsync(AmsRemoteCommandId command) => _ams?.CommandAsync(command) ?? Task.FromResult(false);

    public async Task<bool> SendMessageAsync(string address, string text, CancellationToken ct = default)
    {
        var local = Messages.AddOutgoing(address, null, text);
        try
        {
            if (!_map.IsConnected) throw new InvalidOperationException("MAP not connected");
            var handle = await _map.PushMessageAsync(address, text, null, ct).ConfigureAwait(false);
            Messages.SetStatus(local.Handle, MessageStatus.Sent, handle);
            return true;
        }
        catch (Exception e)
        {
            LastError = $"PushMessage: {e.Message}";
            Messages.SetStatus(local.Handle, MessageStatus.Failed);
            return false;
        }
    }

    public async Task<int> SyncContactsAsync(CancellationToken ct = default)
    {
        if (Device is not { } d || _importVCards is null) return 0;
        var vcf = await LinuxPbapClient.PullPhoneBookAsync(d.Address, ct: ct).ConfigureAwait(false);
        return _importVCards(vcf);
    }

    // ------------------------------------------------------------------------------------------------ status

    private void PublishStatus()
    {
        var name = Device?.Name;
        var features = PhoneFeatures.None;
        if (_ancsResult == GattStartResult.Ok && _ancs?.IsRunning == true) features |= PhoneFeatures.Notifications;
        if (_amsOk) features |= PhoneFeatures.Media;
        if (_mapOk) features |= PhoneFeatures.Messages;
        if (_calls.Capability.Capability != Runtime.CallCapability.None) features |= PhoneFeatures.Calls;
        var dev = Device is { } pd ? _bluez?.Objects.FindDevice(pd.Address) : null;
        var s = LinuxStatusPolicy.Decide(new LinuxLinkFacts(_bluez is not null && !_noBluetooth, Device is not null, name,
            dev?.Connected == true, _attached, _ancsResult, _mapIssue, _conflict.ConflictDetected, features,
            Paired: dev is null ? _bluez is null || _noBluetooth : dev.Paired || dev.Bonded || dev.Connected));
        s = s with { ModelId = Device is null ? null : _modelId };
        if (s == Status) return;
        Status = s;
        StatusChanged?.Invoke(s);
    }

    private static async Task<T> Safe<T>(Func<Task<T>> f, T fallback)
    {
        try { return await f().ConfigureAwait(false); }
        catch (Exception) { return fallback; }
    }

    // ------------------------------------------------------------------------------------------------ state

    internal sealed record State(ulong Address, string? Name, string? Path, string? ModelId);

    private State? LoadState()
    {
        try
        {
            return _stateFile is not null && File.Exists(_stateFile)
                ? JsonSerializer.Deserialize(File.ReadAllText(_stateFile), LinuxStateJson.Default.State) : null;
        }
        catch (Exception) { return null; }
    }

    private void SaveState(State s)
    {
        if (_stateFile is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_stateFile))!);
            File.WriteAllText(_stateFile, JsonSerializer.Serialize(s, LinuxStateJson.Default.State));
        }
        catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        _reconnect?.Cancel();
        if (_ancs is not null) await _ancs.DisposeAsync().ConfigureAwait(false);
        if (_ams is not null) await _ams.DisposeAsync().ConfigureAwait(false);
        await _map.DisposeAsync().ConfigureAwait(false);
        if (_mns is not null) await _mns.DisposeAsync().ConfigureAwait(false);
        if (_pw is not null) await _pw.DisposeAsync().ConfigureAwait(false);
        if (_bluez is not null)
        {
            if (_agent is not null)
            {
                try { await _bluez.UnregisterAgentAsync(_agent.Path).ConfigureAwait(false); } catch (Exception) { }
                _bluez.Connection.RemoveMethodHandler(_agent.Path);
            }
            await _bluez.DisposeAsync().ConfigureAwait(false);
        }
        _attach.Dispose();
    }
}

[JsonSerializable(typeof(LinuxContinuityService.State))]
internal sealed partial class LinuxStateJson : JsonSerializerContext;

/// <summary>org.bluez.Error.* of Device1.Pair → what happened (Arg = the error name, for the log and the UI text).</summary>
public static class PairingErrors
{
    public static PairingResult Describe(string? errorName, string? message) => errorName switch
    {
        BlueZNames.ErrorAuthenticationCanceled or BlueZNames.ErrorCanceled => new(PairingOutcome.Canceled, "Pairing canceled.", Arg: errorName),
        BlueZNames.ErrorAuthenticationRejected or BlueZNames.ErrorRejected or BlueZNames.ErrorAuthenticationFailed =>
            new(PairingOutcome.Rejected, "Pairing was rejected.", PairingDetail.LeRejected, errorName),
        BlueZNames.ErrorAuthenticationTimeout or BlueZNames.ErrorConnectionAttemptFailed =>
            new(PairingOutcome.Failed, "The phone did not answer.", PairingDetail.NoResponse, errorName),
        _ => new(PairingOutcome.Failed, string.IsNullOrEmpty(message) ? errorName ?? "unknown error" : message, PairingDetail.LookupFailed, errorName),
    };
}

/// <summary>Inputs for <see cref="LinuxStatusPolicy"/> (pure, unit-tested).</summary>
public sealed record LinuxLinkFacts(bool BluetoothOn, bool HasDevice, string? DeviceName, bool Connected, bool Attached,
    GattStartResult AncsResult, PhoneLinkIssue MapIssue, bool Conflict, PhoneFeatures Features, bool Paired = true);

/// <summary>Turns link facts into the shared <see cref="PhoneLinkStatus"/> (English diagnostics; the app localizes from State/Issue).</summary>
public static class LinuxStatusPolicy
{
    public static PhoneLinkStatus Decide(LinuxLinkFacts f)
    {
        var name = f.DeviceName;
        if (!f.BluetoothOn)
            return new(PhoneLinkState.NoBluetooth, "Bluetooth is off", "Turn on Bluetooth in the system settings.", name, PhoneLinkIssue.BluetoothOff);
        if (!f.HasDevice) return PhoneLinkStatus.NotPaired;
        // Remembered, but the bond is gone (forgotten on either side): "Connecting…" would never end.
        if (!f.Paired) return PhoneLinkStatus.NotPaired with { DeviceName = name };
        if (f.Conflict)
            return new(PhoneLinkState.Blocked, "Another app is using this iPhone",
                "Another Bluetooth client on this PC is reading the iPhone's notifications or messages. Close it and try again.",
                name, PhoneLinkIssue.PhoneLinkHoldsDevice, f.Features);
        if (!f.Connected)
            return f.Features == PhoneFeatures.None && !f.Attached
                ? new(PhoneLinkState.Connecting, $"Connecting to {name}…", "Unlock the iPhone and keep it nearby.", name)
                : new(PhoneLinkState.Reconnecting, "Connection lost, reconnecting…", "The iPhone may be out of range or have Bluetooth off.", name, Features: f.Features);
        if (!f.Attached)
            return new(PhoneLinkState.Connecting, $"Connecting to {name}…", "Unlock the iPhone and keep it nearby.", name);
        return f.AncsResult switch
        {
            GattStartResult.ServiceMissing => new(PhoneLinkState.Connected, $"{name} connected",
                "Notifications are off: on the iPhone, Settings → Bluetooth → (i) next to this PC → turn on \"Share System Notifications\".",
                name, PhoneLinkIssue.NotificationsNotShared, f.Features),
            GattStartResult.Unreachable or GattStartResult.NeedsPairing => new(PhoneLinkState.Disconnected, "Notification link could not be set up",
                "The iPhone is paired but the notification (LE) link did not open. Press \"Set up notification link\" and keep the iPhone close.",
                name, PhoneLinkIssue.NoLeLink, f.Features),
            _ when f.MapIssue == PhoneLinkIssue.MessagesNotShared => new(PhoneLinkState.Connected, $"{name} connected",
                "Messages are off: on the iPhone, open this PC's (i) screen and turn on \"Show Notifications\".", name, PhoneLinkIssue.MessagesNotShared, f.Features),
            _ => new(PhoneLinkState.Connected, $"{name} connected", null, name, PhoneLinkIssue.None, f.Features),
        };
    }
}

// NitroDrop.Linux: the session daemon's core — AirDrop/NitroDrop nodes (LAN + optional Apple Wi-Fi link), Nitro.Sync
// pairing, transfers, prompts, notifications, clipboard. UI-agnostic: the D-Bus API (DropBusApi) and the
// notification server are its only faces. Copyright (c) 2026 Nitrobyte.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using AirDrop.Core;
using AirDrop.Core.Devices;
using AirDrop.Core.Net;
using AirDrop.Core.Security;
using AirDrop.Core.Transfer;
using NitroDrop.Linux.Bus;
using NitroDrop.Linux.Radio;
using Nitro.Awdl.Linux;
using Nitro.Sync;
using Nitro.Sync.Security;

namespace NitroDrop.Linux.Daemon;

public sealed class DropOptions
{
    public string StateDir { get; init; } = LinuxHost.StateFolder();
    public string SettingsPath { get; init; } = Path.Combine(LinuxHost.AngoraConfigFolder(), "ayarlar.json");
    public string PairingExportPath { get; init; } = Path.Combine(LinuxHost.AngoraConfigFolder(), "drop", "esler.json");
    public string? ReceiveFolder { get; init; }
    public string? DeviceName { get; init; }
    public int AirDropPort { get; init; } = AirDropConstants.DefaultPort;
    public int SyncPort { get; init; } = Nitro.Sync.Net.SyncProtocol.DefaultPort;
    public int MdnsPort { get; init; } = AirDrop.Core.Mdns.MdnsService.DefaultPort;
    public string RadioSocket { get; init; } = "/run/angora-drop/radyo.sock";
    /// <summary>Run the phone link (Continuity over BlueZ). Off for tests and --telefonsuz.</summary>
    public bool Phone { get; init; } = true;
    public Action<string>? Log { get; init; }
}

/// <summary>A nearby device we can send to.</summary>
public sealed record DropDevice(string Id, string Name, string Kind, string Chassis, string Model, string Link, bool Paired, string? SyncId);

public enum TransferState { Asking, Running, Done, Declined, Failed, Cancelled }

public sealed class DropTransfer
{
    public required string Id { get; init; }
    public required bool Outgoing { get; init; }
    public required string DeviceName { get; init; }
    /// <summary>Runs over the direct Apple Wi-Fi link (awdl0), not the local network.</summary>
    public bool Apple { get; init; }
    public string DeviceId { get; init; } = "";
    public IReadOnlyList<string> Items { get; init; } = [];
    public long Done;
    public long Total;
    public double Speed;
    public TransferState State;
    public string Message = "";
    public IReadOnlyList<string> Paths = [];
    public CancellationTokenSource? Cts;
    public DateTime Started = DateTime.UtcNow;
    /// <summary>Last sign of life; a transfer silent for longer no longer keeps the Apple link up.</summary>
    public DateTime Touched = DateTime.UtcNow;
}

public sealed record IncomingRequest(string Id, string Sender, string Kind, string Model, IReadOnlyList<string> Files,
    IReadOnlyList<string> Links, string Address);

public sealed class DropService : IAsyncDisposable
{
    private static readonly TimeSpan AskTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan EveryoneWindow = TimeSpan.FromMinutes(10);
    private const string AwdlInterface = LinuxRadio.InterfaceName;

    private readonly DropOptions _o;
    private readonly AngoraSettings _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, (NodePeer Peer, AirDropNode Node, string Link)> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DropTransfer> _transfers = new();
    private readonly ConcurrentDictionary<string, (TaskCompletionSource<bool> Answer, uint Note)> _asks = new();
    private readonly ConcurrentDictionary<string, (TaskCompletionSource<bool> Answer, uint Note)> _pairPrompts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<AirDropNode, DropTransfer> _incoming = new();
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private X509Certificate2 _cert = null!;
    private HostDevice _host = null!;
    private AirDropIdentity _identity = null!;
    private AirDropNode? _lan;
    private readonly LinkSlot<AirDropNode> _apple;
    private AirDropNode? _awdl => _apple.Current;
    private NitroSyncService? _sync;
    private Notifications? _notes;
    private WaylandClipboard? _clipboard;
    private LinuxRadio? _radio;
    private Timer? _everyoneTimer;
    private DateTime? _everyoneUntil;
    private Visibility _applied = (Visibility)(-1);
    private bool _appleApplied;
    private PhoneHub? _phone;
    // Apple link on demand: when the Wi-Fi card also carries the internet, the link (which takes the card) runs only in
    // windows — "Herkes (10 dakika)" or while the share menu looks for Apple devices — and gives the card back after.
    private DateTime _appleWindowUntil;
    private bool? _wifiCarriesInternet;
    private Timer? _appleTick;
    // "Herkes (10 dakika)" does not take the card by itself: it listens for an iPhone's open AirDrop sheet over Bluetooth
    // and opens the link for that long. Without Bluetooth the link stays up for the ten minutes, as before.
    private AirDropListener? _listener;
    private readonly SenderWindow _sender = new();

    public event Action? StatusChanged;
    public event Action? DevicesChanged;
    public event Action<IncomingRequest>? Incoming;
    public event Action<DropTransfer>? TransferChanged;
    public event Action<string, string, string, bool>? PairingCode;   // syncId, name, code, initiator
    public event Action<string, bool, string>? PairingFinished;        // syncId, ok, message

    public DropService(DropOptions o)
    {
        _o = o;
        _settings = new AngoraSettings(o.SettingsPath, o.Log);
        _apple = new LinkSlot<AirDropNode>(AppleLinkKey, StartAppleNodeAsync, StopAppleNodeAsync);
    }

    public DropSettings Settings => _settings.Current;
    public string DeviceName => _o.DeviceName ?? _settings.Current.DeviceName ?? LinuxHost.DeviceName();
    public string ReceiveFolder => _o.ReceiveFolder ?? _settings.Current.ReceiveFolder ?? LinuxHost.DownloadFolder();
    public DateTime? EveryoneUntil => _everyoneUntil;
    public int AirDropPort => _lan?.Port ?? 0;
    public int SyncPort => _sync?.Port ?? 0;
    public string SyncDeviceId => _sync?.DeviceId ?? "";
    public LinuxRadio? Radio => _radio;
    public PhoneHub? Phone => _phone;
    /// <summary>True when the Apple link runs only in windows because Wi-Fi is this computer's internet connection.</summary>
    public bool AppleOnDemand => _wifiCarriesInternet == true;
    /// <summary>End of the current on-demand window (null = none).</summary>
    public DateTime? AppleWindowEnd
    {
        get
        {
            var until = _appleWindowUntil;
            if (_sender.Until > until) until = _sender.Until;
            if (_listener is not { Listening: true } && _everyoneUntil is { } e && e > until) until = e;
            return until > DateTime.UtcNow ? until : null;
        }
    }
    public bool ClipboardAvailable => _clipboard != null;
    public IReadOnlyCollection<DropTransfer> Transfers => _transfers.Values.OrderByDescending(t => t.Started).ToList();

    private void Log(string m) => _o.Log?.Invoke(m);

    public async Task StartAsync(Tmds.DBus.Protocol.DBusConnection? bus)
    {
        Directory.CreateDirectory(_o.StateDir);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(_o.StateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _cert = CertificateStore.LoadOrCreate(_o.StateDir, DeviceName);
        _host = LinuxHost.Detect();
        _identity = NewIdentity();
        if (bus != null)
        {
            _notes = new Notifications(bus, _o.Log);
            try { await _notes.StartAsync(); }
            catch (Exception e) { Log($"notifications unavailable: {e.Message}"); _notes = null; }
        }
        if (WaylandClipboard.Available) _clipboard = new WaylandClipboard(Path.Combine(_o.StateDir, "pano"), _o.Log);
        if (_o.Phone)
        {
            _phone = new PhoneHub(_o.StateDir, () => _notes, _o.Log);
            _phone.Start(_cts.Token);
        }

        _lan = NewNode(NetworkBinding.AnyExcept(AwdlInterface), _o.AirDropPort, "lan");
        await _lan.StartAsync(_cts.Token);
        Log($"LAN node: '{_identity.ComputerName}' id {_identity.ServiceId} port {_lan.Port}");

        _sync = new NitroSyncService(new NitroSyncOptions
        {
            DeviceName = DeviceName,
            Hardware = _host,
            Port = _o.SyncPort,
            MdnsPort = _o.MdnsPort,
            Interface = "any",
            Certificate = _cert,
            StorePath = Path.Combine(_o.StateDir, "sync-peers.json"),
            ProtectKeys = false,
            ShareApps = false,
            PipeName = "",
            IosPort = -1,
            UrlOpener = new LinuxUrlOpener(),
            AppLauncher = new NoAppLauncher(),
            ExtraTxt = ["cap=dosya,baglanti,pano", $"platform={LinuxHost.Platform}", $"model={_host.DisplayName ?? "AngoraOS"}"],
            Log = _o.Log,
        })
        {
            ConfirmPairing = ConfirmPairingAsync,
            ConfirmOpen = ConfirmOpenLinkAsync,
            ConfirmLaunch = (_, _) => Task.FromResult(false),
        };
        _sync.PeerStateChanged += (_, p) =>
        {
            if (p.IsPaired) ExportPairings();
            DevicesChanged?.Invoke();
        };
        await _sync.StartAsync(_cts.Token);
        ExportPairings();
        Log($"sync: device {_sync.DeviceId}, port {_sync.Port}");

        _radio = new LinuxRadio(_o.RadioSocket, _o.Log);
        _radio.Changed += () => _ = OnRadioChangedAsync();

        _settings.Changed += s => { _ = ApplySettingsAsync(); };
        await ApplySettingsAsync();
        _appleTick = new Timer(_ => { if (WantApple(_settings.Current) != _appleApplied) _ = ApplySettingsAsync(); },
            null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private bool WantApple(DropSettings s)
    {
        // Sample "is Wi-Fi the internet?" only while the link is off (while it runs, the card is ours and Wi-Fi is down).
        if (!_appleApplied) _wifiCarriesInternet = WifiIsInternet();
        // The end of the window never cuts a transfer: taking the card back mid-upload is "AirDrop failed" on the phone.
        return s.Enabled && s.AppleRadio && (_wifiCarriesInternet != true || AppleWindowEnd != null || (_appleApplied && AppleTransferActive));
    }

    /// <summary>A question on screen or a transfer that showed life in the last <see cref="TransferQuiet"/> over the Apple link.</summary>
    private bool AppleTransferActive => _transfers.Values.Any(t => t.Apple && IsBusy(t, DateTime.UtcNow));

    private static readonly TimeSpan TransferQuiet = TimeSpan.FromSeconds(75);

    internal static bool IsBusy(DropTransfer t, DateTime now) =>
        t.State == TransferState.Asking || (t.State == TransferState.Running && now - t.Touched < TransferQuiet);

    /// <summary>Listens for AirDrop senders while "Herkes (10 dakika)" is on and the card carries the internet.</summary>
    private async Task SyncListenerAsync(DropSettings s)
    {
        if (!_appleApplied) _wifiCarriesInternet = WifiIsInternet();
        bool want = s.Enabled && s.AppleRadio && _applied == Visibility.Everyone10Min && _wifiCarriesInternet == true && _radio!.Capability().Capable;
        if (_listener != null && (!want || !_listener.Listening))
        {
            await _listener.DisposeAsync();
            _listener = null;
        }
        if (!want || _listener != null) return;
        var l = new AirDropListener(OnSenderHeard, Log);
        if (await l.StartAsync(_cts.Token)) _listener = l;
    }

    private void OnSenderHeard()
    {
        if (!_sender.Heard(DateTime.UtcNow)) return;   // adverts repeat many times a second; the tick closes the window
        Log("an AirDrop sender is near → Apple link");
        _ = ApplySettingsAsync();
    }

    /// <summary>The share menu asks for Apple devices: keep the on-demand link up for <paramref name="d"/>.</summary>
    public void RequestAppleWindow(TimeSpan d)
    {
        var until = DateTime.UtcNow + d;
        if (until > _appleWindowUntil) _appleWindowUntil = until;
        _ = ApplySettingsAsync();
    }

    /// <summary>
    /// Must the Wi-Fi card stay free for the internet? Only a default route over something else (cable, USB tethering)
    /// says no. Without any route the card may be about to join a network (login, wake from sleep, a new place): holding
    /// it then kept the computer offline. (/proc/net/route + /sys/class/net/X/phy80211)
    /// </summary>
    internal static bool WifiIsInternet(string routeTable = "/proc/net/route", Func<string, bool>? isWifi = null)
    {
        isWifi ??= dev => Directory.Exists($"/sys/class/net/{dev}/phy80211");
        bool other = false;
        try
        {
            foreach (var line in File.ReadLines(routeTable).Skip(1))
            {
                var f = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length <= 2 || f[1] != "00000000") continue;
                if (isWifi(f[0].Trim())) return true;
                other = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return !other;
    }

    private AirDropIdentity NewIdentity() => new()
    {
        ComputerName = DeviceName,
        // Apple devices pick their share-sheet glyph from this; NitroDrop peers use Host (our real hardware) instead.
        ModelName = AirDropIdentity.ModelNameForChassis(_host.Chassis),
        Host = _host,
    };

    private AirDropNode NewNode(NetworkBinding binding, int port, string link)
    {
        var node = new AirDropNode(new AirDropNodeOptions
        {
            Identity = _identity,
            ReceiveDirectory = ReceiveFolder,
            Binding = binding,
            Port = port,
            MdnsPort = _o.MdnsPort,
            Receiving = false,
            Certificate = _cert,
            Log = _o.Log,
        });
        node.PeerFound += p =>
        {
            _peers[p.Id] = (p, node, link);
            DevicesChanged?.Invoke();
        };
        node.PeerLost += id =>
        {
            if (_peers.TryGetValue(id, out var e) && ReferenceEquals(e.Node, node)) _peers.TryRemove(id, out _);
            DevicesChanged?.Invoke();
        };
        node.AskHandler = (inc, ct) => OnAskAsync(node, link == "apple", inc, ct);
        node.ReceiveProgress += s => OnReceiveProgress(node, s);
        node.Received += r =>
        {
            if (link == "apple") _sender.Done(DateTime.UtcNow);
            _ = OnReceivedAsync(node, r);
        };
        node.ReceiveFailed += reason => OnReceiveFailed(node, reason);
        return node;
    }

    // ---------------- settings → nodes ----------------

    private async Task ApplySettingsAsync()
    {
        await _applyGate.WaitAsync();
        try
        {
            var s = _settings.Current;
            var vis = s.Effective;
            if (vis != _applied)
            {
                if (vis == Visibility.Everyone10Min)
                {
                    _everyoneUntil = DateTime.UtcNow + EveryoneWindow;
                    _everyoneTimer?.Dispose();
                    _everyoneTimer = new Timer(_ =>
                    {
                        Log("everyone-for-10-minutes ended → paired devices only");
                        try { _settings.Write(Visibility.PairedOnly); } catch (IOException e) { Log($"settings write: {e.Message}"); }
                    }, null, EveryoneWindow, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _everyoneTimer?.Dispose();
                    _everyoneTimer = null;
                    _everyoneUntil = null;
                }
                foreach (var n in Nodes()) await ApplyVisibility(n, vis);
                _applied = vis;
                Log($"visibility: {DropSettings.Word(vis)}");
            }
            if (_identity.ComputerName != DeviceName)
            {
                _identity = NewIdentity();
                foreach (var n in Nodes()) n.Update(computerName: DeviceName);
            }
            foreach (var n in Nodes()) n.Update(receiveDirectory: ReceiveFolder);
            await SyncListenerAsync(s);
            bool apple = WantApple(s);
            if (apple != _appleApplied)
            {
                _appleApplied = apple;
                if (apple) _radio!.Start(DeviceName);
                else { await _radio!.StopAsync(); await _apple.SyncAsync(); }
            }
        }
        finally { _applyGate.Release(); }
        StatusChanged?.Invoke();
    }

    private IEnumerable<AirDropNode> Nodes()
    {
        if (_lan != null) yield return _lan;
        if (_awdl != null) yield return _awdl;
    }

    private async Task ApplyVisibility(AirDropNode node, Visibility v)
    {
        node.DiscoverFilter = v == Visibility.PairedOnly ? IsPairedSender : null;
        await node.SetReceivingAsync(v != Visibility.Off);
    }

    /// <summary>Changes visibility (D-Bus); written to ayarlar.json so the settings pane shows the same.</summary>
    public void SetVisibility(Visibility v) => _settings.Write(v);

    /// <summary>iPhone/Mac link on or off (D-Bus); written to ayarlar.json as nitrodrop_apple.</summary>
    public void SetAppleLink(bool on) => _settings.WriteApple(on);

    // ---------------- Apple link (privileged radio helper) ----------------

    /// <summary>The link the Apple node belongs on now: interface + index (a re-created awdl0 is a new link). Null = none.</summary>
    private string? AppleLinkKey()
    {
        if (_cts.IsCancellationRequested || !_appleApplied || _radio?.ReadyInterface is not { } iface) return null;
        uint index = OperatingSystem.IsLinux() ? LinuxNative.if_nametoindex(iface) : 0;
        return index == 0 ? null : $"{iface}#{index}";   // 0: gone again
    }

    private async Task<AirDropNode> StartAppleNodeAsync(string key)
    {
        var iface = key[..key.LastIndexOf('#')];
        var node = NewNode(NetworkBinding.Resolve(iface), 0, "apple");
        try
        {
            await node.StartAsync(_cts.Token);
            Visibility v;
            do { v = _applied; await ApplyVisibility(node, v); } while (v != _applied);   // changed while we were announcing
        }
        catch
        {
            await node.DisposeAsync();
            throw;
        }
        Log($"Apple link node on {iface}, port {node.Port}");
        return node;
    }

    private async ValueTask StopAppleNodeAsync(AirDropNode n)
    {
        foreach (var (id, e) in _peers) if (ReferenceEquals(e.Node, n)) _peers.TryRemove(id, out _);
        _incoming.TryRemove(n, out _);
        await n.DisposeAsync();
        Log("Apple link node stopped");
        DevicesChanged?.Invoke();
    }

    private async Task OnRadioChangedAsync()
    {
        try { await _apple.SyncAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is SocketException or InvalidOperationException or ArgumentException or IOException)
        {
            Log($"Apple link node failed: {e.Message}");
            _radio!.ReportBindFailure(e.Message);
        }
        StatusChanged?.Invoke();
    }

    // ---------------- devices ----------------

    public IReadOnlyList<DropDevice> Devices()
    {
        var sync = _sync?.GetPeers() ?? [];
        return _peers.Values.Select(e => Describe(e.Peer, e.Link, sync))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public IReadOnlyList<SyncPeerInfo> SyncPeers() => _sync?.GetPeers() ?? [];

    /// <summary>Signed request to a paired NitroDrop device for an app's own endpoints (Müzik). Returns HTTP status + body.</summary>
    public async Task<(int Status, byte[] Body)> CallPeerAsync(string syncId, string method, string path, byte[] body, string contentType)
    {
        var sync = _sync ?? throw new DBusMethodException("org.angoraos.NitroDrop.Error.NotReady", "NitroDrop henüz hazır değil");
        try { return await sync.CallAsync(syncId, method, path, body, contentType, TimeSpan.FromMinutes(5), _cts.Token); }
        catch (InvalidOperationException e) { throw new DBusMethodException("org.angoraos.NitroDrop.Error.NotPaired", e.Message); }
        catch (Exception e) when (e is Nitro.Sync.Net.SyncException or HttpRequestException or IOException)
        {
            throw new DBusMethodException("org.angoraos.NitroDrop.Error.Unreachable", e.Message);
        }
    }

    private static DropDevice Describe(NodePeer p, string link, IReadOnlyList<SyncPeerInfo> sync)
    {
        var addrs = p.Endpoint.Addresses.Select(Norm).ToHashSet();
        var match = sync.FirstOrDefault(s => s.Addresses.Any(a => addrs.Contains(Norm(a))));
        var (kind, chassis, model) = Kind(p.Host, p.ModelName, p.IsAirDropWin);
        return new DropDevice(p.Id, p.Name, kind, chassis, model, link, match?.IsPaired == true, match?.DeviceId);
    }

    /// <summary>Device type for the icon: angoraos | windows | android | linux | iphone | ipad | mac | bilinmiyor.</summary>
    public static (string Kind, string Chassis, string Model) Kind(HostDevice? host, string? modelId, bool nitroDrop)
    {
        if (host?.Platform is { } plat)
        {
            var k = plat switch { "angoraos" => "angoraos", "windows" => "windows", "android" => "android", "linux" => "linux", _ => nitroDrop ? "windows" : "bilinmiyor" };
            return (k, HostChassis.Normalize(host.Chassis), host.DisplayName ?? "");
        }
        var fam = AppleModels.FamilyOf(modelId);
        string kind = fam switch
        {
            AppleFamily.iPhone or AppleFamily.iPodTouch => "iphone",
            AppleFamily.iPad => "ipad",
            AppleFamily.Mac => "mac",
            AppleFamily.VisionPro or AppleFamily.Watch => "apple",
            _ => nitroDrop ? "windows" : "bilinmiyor",
        };
        string chassis = fam switch
        {
            AppleFamily.iPhone or AppleFamily.iPodTouch => HostChassis.Phone,
            AppleFamily.iPad => HostChassis.Tablet,
            AppleFamily.Mac => (modelId ?? "").StartsWith("MacBook", StringComparison.OrdinalIgnoreCase) ? HostChassis.Laptop : HostChassis.Desktop,
            _ => HostChassis.Unknown,
        };
        // Windows NitroDrop without hardware info claims a Mac model id (AirDropIdentity default) — not a real Mac.
        if (nitroDrop && fam == AppleFamily.Mac) { kind = "windows"; chassis = HostChassis.Laptop; return (kind, chassis, ""); }
        return (kind, chassis, fam == AppleFamily.Unknown ? "" : AppleModels.Describe(modelId));
    }

    private static IPAddress Norm(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily == AddressFamily.InterNetworkV6 && a.ScopeId != 0) a = new IPAddress(a.GetAddressBytes());
        return a;
    }

    private bool IsPairedSender(IPEndPoint ep)
    {
        var a = Norm(ep.Address);
        return (_sync?.GetPeers() ?? []).Any(p => p.IsPaired && p.Addresses.Any(x => Norm(x).Equals(a)));
    }

    // ---------------- incoming ----------------

    private async Task<bool> OnAskAsync(AirDropNode node, bool apple, NodeIncoming inc, CancellationToken ct)
    {
        var ask = inc.Ask;
        var vis = _applied;
        if (vis == Visibility.Off) return false;
        if (vis == Visibility.PairedOnly && !IsPairedSender(ask.RemoteEndPoint))
        {
            Log($"Ask from {ask.RemoteEndPoint} declined: not a paired device");
            return false;
        }
        var id = Guid.NewGuid().ToString("N")[..12];
        var sender = string.IsNullOrWhiteSpace(ask.SenderComputerName) ? "Bilinmeyen aygıt" : ask.SenderComputerName!;
        var (kind, _, model) = Kind(ask.Host, ask.SenderModelName, ask.IsAirDropWin);
        var files = ask.Files.Select(f => f.FileName).ToList();
        var links = ask.Items.ToList();
        var t = new DropTransfer { Id = id, Outgoing = false, DeviceName = sender, Items = files.Count > 0 ? files : links, State = TransferState.Asking, Apple = apple };
        _transfers[id] = t;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint note = 0;
        _asks[id] = (answer, 0);
        if (_notes != null)
        {
            string summary = ask.IsLinkOnly ? $"{sender} bir bağlantı paylaşıyor" : $"{sender} {Count(files.Count, "öge")} göndermek istiyor";
            note = await _notes.ShowAsync(summary, ask.IsLinkOnly ? string.Join("\n", links) : List(files),
                [new("kabul", "Kabul Et"), new("reddet", "Reddet")],
                key => Answer(id, key is "kabul" or "default"), () => Answer(id, false), timeoutMs: 0);
            _asks[id] = (answer, note);
        }
        Incoming?.Invoke(new IncomingRequest(id, sender, kind, model, files, links, ask.RemoteEndPoint.Address.ToString()));
        TransferChanged?.Invoke(t);

        bool ok;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token))
        {
            wait.CancelAfter(AskTimeout);
            try { ok = await answer.Task.WaitAsync(wait.Token); }
            catch (OperationCanceledException) { ok = false; t.Message = "Yanıt verilmedi"; }
        }
        _asks.TryRemove(id, out _);
        if (_notes != null && note != 0) _ = _notes.CloseAsync(note);
        if (!ok)
        {
            t.State = TransferState.Declined;
            if (t.Message.Length == 0) t.Message = "Reddedildi";
            TransferChanged?.Invoke(t);
            return false;
        }
        t.State = TransferState.Running;
        t.Touched = DateTime.UtcNow;
        if (!ask.IsLinkOnly) _incoming[node] = t;
        TransferChanged?.Invoke(t);
        return true;
    }

    /// <summary>The user's answer to an incoming request (notification button or D-Bus Yanitla). False when unknown.</summary>
    public bool Answer(string requestId, bool accept)
    {
        if (!_asks.TryGetValue(requestId, out var a)) return false;
        return a.Answer.TrySetResult(accept);
    }

    private void OnReceiveProgress(AirDropNode node, TransferStatus s)
    {
        if (!_incoming.TryGetValue(node, out var t)) return;
        t.Done = s.BytesDone;
        t.Total = s.BytesTotal;
        t.Speed = s.BytesPerSecond;
        t.Touched = DateTime.UtcNow;
        if (t.State == TransferState.Failed) { t.State = TransferState.Running; t.Message = ""; }   // the sender tried again
        TransferChanged?.Invoke(t);
    }

    private void OnReceiveFailed(AirDropNode node, string reason)
    {
        if (!_incoming.TryGetValue(node, out var t)) return;
        Log($"receive from {t.DeviceName} failed: {reason}");
        t.State = TransferState.Failed;
        t.Message = "Aktarım yarıda kaldı. Gönderen aygıttan yeniden deneyin.";
        TransferChanged?.Invoke(t);
        if (_notes != null) _ = _notes.ShowAsync($"{t.DeviceName} aygıtından dosya alınamadı", t.Message);
    }

    private async Task OnReceivedAsync(AirDropNode node, NodeReceived r)
    {
        DropTransfer? t = null;
        if (r.Paths.Count > 0 || r.TotalBytes > 0) _incoming.TryRemove(node, out t);
        t ??= _transfers.Values.Where(x => !x.Outgoing && x.State == TransferState.Running && x.Items.SequenceEqual(r.Links)).MaxBy(x => x.Started);
        var sender = r.Ask.SenderComputerName ?? "Bilinmeyen aygıt";
        if (t != null)
        {
            t.State = TransferState.Done;
            t.Paths = r.Paths;
            t.Done = t.Total = r.TotalBytes;
            TransferChanged?.Invoke(t);
        }
        string? clip = null;
        if (_settings.Current.SharedClipboard && _clipboard != null)
            clip = await _clipboard.WriteAsync(r.Paths, r.Links, _cts.Token);

        if (r.Paths.Count == 0 && r.Links.Count > 0)
        {
            // Accepting a link opens it, as on iOS/macOS.
            foreach (var l in r.Links) if (UrlPolicy.TryNormalize(l, out var safe)) LinuxUrlOpener.Open(safe);
            if (_notes != null) await _notes.ShowAsync($"{sender} bağlantı paylaştı", string.Join("\n", r.Links) + (clip != null ? "\n" + clip : ""));
            return;
        }
        if (_notes == null) return;
        var names = r.Paths.Select(Path.GetFileName).OfType<string>().ToList();
        var folder = r.Paths.Count > 0 ? Path.GetDirectoryName(r.Paths[0]) ?? ReceiveFolder : ReceiveFolder;
        var acts = new List<NotificationAction> { new("default", "Göster"), new("klasor", "Klasörü Aç") };
        if (r.Paths.Count == 1 && File.Exists(r.Paths[0])) acts.Insert(1, new("ac", "Aç"));
        await _notes.ShowAsync($"{sender}: {Count(r.Paths.Count, "öge")} alındı",
            $"{List(names)}\n{Path.GetFileName(folder)} klasörüne kaydedildi · {Size(r.TotalBytes)}" + (clip != null ? "\n" + clip : ""),
            acts, key =>
            {
                if (key == "ac" && r.Paths.Count == 1) LinuxUrlOpener.Open(r.Paths[0]);
                else if (key == "klasor") LinuxUrlOpener.Open(folder);
                else LinuxUrlOpener.ShowInFolder(r.Paths.FirstOrDefault() ?? folder);
            });
    }

    // ---------------- outgoing ----------------

    public string Send(string deviceId, IReadOnlyList<string> paths)
    {
        if (!_peers.TryGetValue(deviceId, out var e)) throw new DBusMethodException("org.angoraos.NitroDrop.Error.UnknownDevice", "Aygıt artık yakında görünmüyor");
        var clean = paths.Select(p => p.StartsWith("file://", StringComparison.Ordinal) ? Uri.UnescapeDataString(new Uri(p).AbsolutePath) : p).ToList();
        foreach (var p in clean)
            if (!File.Exists(p) && !Directory.Exists(p)) throw new DBusMethodException("org.angoraos.NitroDrop.Error.NotFound", $"Bulunamadı: {p}");
        if (clean.Count == 0) throw new DBusMethodException("org.freedesktop.DBus.Error.InvalidArgs", "Gönderilecek dosya yok");
        var t = NewOutgoing(e.Peer, clean.Select(Path.GetFileName).OfType<string>().ToList());
        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new InlineProgress(s =>
                {
                    t.State = TransferState.Running;
                    t.Touched = DateTime.UtcNow;
                    t.Done = s.BytesDone; t.Total = s.BytesTotal; t.Speed = s.BytesPerSecond;
                    TransferChanged?.Invoke(t);
                });
                var r = await e.Node.SendFilesAsync(deviceId, clean, progress, t.Cts!.Token);
                Finish(t, r == NodeSendResult.Delivered ? TransferState.Done : TransferState.Declined, r == NodeSendResult.Delivered ? "Gönderildi" : $"{t.DeviceName} reddetti");
            }
            catch (OperationCanceledException) { Finish(t, TransferState.Cancelled, "Durduruldu"); }
            catch (Exception ex) { Log($"send to {deviceId}: {ex}"); Finish(t, TransferState.Failed, SendError(ex)); }
        });
        return t.Id;
    }

    public string SendLink(string deviceId, string url)
    {
        if (!_peers.TryGetValue(deviceId, out var e)) throw new DBusMethodException("org.angoraos.NitroDrop.Error.UnknownDevice", "Aygıt artık yakında görünmüyor");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) throw new DBusMethodException("org.freedesktop.DBus.Error.InvalidArgs", "Geçersiz bağlantı");
        var t = NewOutgoing(e.Peer, [uri.ToString()]);
        _ = Task.Run(async () =>
        {
            try
            {
                t.State = TransferState.Running;
                TransferChanged?.Invoke(t);
                var r = await e.Node.SendLinkAsync(deviceId, uri, t.Cts!.Token);
                Finish(t, r == NodeSendResult.Delivered ? TransferState.Done : TransferState.Declined, r == NodeSendResult.Delivered ? "Gönderildi" : $"{t.DeviceName} reddetti");
            }
            catch (OperationCanceledException) { Finish(t, TransferState.Cancelled, "Durduruldu"); }
            catch (Exception ex) { Log($"link to {deviceId}: {ex}"); Finish(t, TransferState.Failed, SendError(ex)); }
        });
        return t.Id;
    }

    /// <summary>Sends what the clipboard holds (files, image, text as .txt, or a link).</summary>
    public async Task<string> SendClipboardAsync(string deviceId)
    {
        if (_clipboard == null) throw new DBusMethodException("org.angoraos.NitroDrop.Error.NoClipboard", "Pano aracı (wl-clipboard) kurulu değil");
        var c = await _clipboard.ReadAsync(_cts.Token) ?? throw new DBusMethodException("org.angoraos.NitroDrop.Error.EmptyClipboard", "Pano boş");
        return c.Link != null ? SendLink(deviceId, c.Link.ToString()) : Send(deviceId, c.Files);
    }

    public bool Cancel(string transferId)
    {
        if (!_transfers.TryGetValue(transferId, out var t)) return false;
        if (t.State == TransferState.Asking && !t.Outgoing) return Answer(transferId, false);
        t.Cts?.Cancel();
        return true;
    }

    private DropTransfer NewOutgoing(NodePeer peer, IReadOnlyList<string> items)
    {
        var t = new DropTransfer
        {
            Id = Guid.NewGuid().ToString("N")[..12], Outgoing = true, DeviceName = peer.Name, DeviceId = peer.Id, Items = items,
            State = TransferState.Asking, Message = "Karşı tarafın onayı bekleniyor",
            Apple = _peers.TryGetValue(peer.Id, out var via) && via.Link == "apple", Cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token),
        };
        _transfers[t.Id] = t;
        TransferChanged?.Invoke(t);
        Prune();
        return t;
    }

    private void Finish(DropTransfer t, TransferState s, string message)
    {
        t.State = s;
        t.Message = message;
        TransferChanged?.Invoke(t);
        if (s == TransferState.Failed && _notes != null) _ = _notes.ShowAsync($"{t.DeviceName} aygıtına gönderilemedi", message);
    }

    private static string SendError(Exception e) => e switch
    {
        AirDropRequestException { Status: 200 } => "Aygıt şu an dosya almıyor",
        AirDropRequestException a => $"Aygıt isteği kabul etmedi ({a.Status})",
        FileNotFoundException f => $"Bulunamadı: {f.FileName}",
        HttpRequestException or SocketException or IOException => "Aygıta ulaşılamadı",
        TimeoutException => "Aygıt yanıt vermedi",
        NotSupportedException => "Bu aygıt bağlantı almıyor",
        _ => e.Message,
    };

    private void Prune()
    {
        foreach (var old in _transfers.Values.Where(x => x.State is not (TransferState.Asking or TransferState.Running))
                     .OrderByDescending(x => x.Started).Skip(50))
            _transfers.TryRemove(old.Id, out _);
    }

    // ---------------- pairing (Nitro.Sync: 6-digit code, pinned TLS) ----------------

    public void Pair(string syncId)
    {
        var sync = _sync ?? throw new InvalidOperationException("not started");
        _ = Task.Run(async () =>
        {
            PairResult r;
            try { r = await sync.PairAsync(syncId, _cts.Token); }
            catch (Exception e) { r = new PairResult(false, null, e.Message); }
            if (r.Success) ExportPairings();
            PairingFinished?.Invoke(syncId, r.Success, r.Success ? "Eşleştirildi" : r.Error ?? "Eşleştirilemedi");
            DevicesChanged?.Invoke();
        });
    }

    public bool AnswerPairing(string syncId, bool accept) =>
        _pairPrompts.TryGetValue(syncId, out var p) && p.Answer.TrySetResult(accept);

    public async Task UnpairAsync(string syncId)
    {
        if (_sync == null) return;
        await _sync.UnpairAsync(syncId, _cts.Token);
        ExportPairings();
        DevicesChanged?.Invoke();
    }

    private async Task<bool> ConfirmPairingAsync(PairingPrompt prompt, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pairPrompts[prompt.PeerDeviceId] = (answer, 0);
        PairingCode?.Invoke(prompt.PeerDeviceId, prompt.PeerName, prompt.Code, prompt.IsInitiator);
        uint note = 0;
        if (_notes != null)
        {
            var code = prompt.Code.Length == 6 ? prompt.Code[..3] + " " + prompt.Code[3..] : prompt.Code;
            note = await _notes.ShowAsync($"{prompt.PeerName} ile eşleştirme", $"Kod: {code}\nÖteki aygıtta da aynı kod görünüyorsa onaylayın.",
                [new("onayla", "Onayla"), new("reddet", "Reddet")], k => answer.TrySetResult(k == "onayla"), () => answer.TrySetResult(false), timeoutMs: 0);
        }
        try { return await answer.Task.WaitAsync(ct); }
        catch (OperationCanceledException) { return false; }
        finally
        {
            _pairPrompts.TryRemove(prompt.PeerDeviceId, out _);
            if (_notes != null && note != 0) _ = _notes.CloseAsync(note);
        }
    }

    private async Task<bool> ConfirmOpenLinkAsync(IncomingLink link, CancellationToken ct)
    {
        if (_notes == null) return false;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint note = await _notes.ShowAsync($"{link.FromName} bir bağlantı gönderdi", (link.Title is { Length: > 0 } t ? t + "\n" : "") + link.Url,
            [new("ac", "Aç"), new("yoksay", "Yok Say")], k => answer.TrySetResult(k is "ac" or "default"), () => answer.TrySetResult(false), timeoutMs: 0);
        try { return await answer.Task.WaitAsync(TimeSpan.FromMinutes(2), ct); }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException) { return false; }
        finally { _ = _notes.CloseAsync(note); }
    }

    private void ExportPairings()
    {
        if (_sync != null) PairingExport.Write(_o.PairingExportPath, _sync.Store, _o.Log);
    }

    // ---------------- helpers ----------------

    private static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}";

    private static string List(IReadOnlyList<string> names) =>
        names.Count <= 4 ? string.Join(", ", names) : string.Join(", ", names.Take(3)) + $" ve {names.Count - 3} öge daha";

    public static string Size(long b) => b switch
    {
        < 1024 => $"{b} bayt",
        < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{b / 1048576.0:0.#} MB",
        _ => $"{b / 1073741824.0:0.##} GB",
    };

    private sealed class InlineProgress(Action<TransferStatus> report) : IProgress<TransferStatus>
    {
        public void Report(TransferStatus value) => report(value);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _everyoneTimer?.Dispose();
        _appleTick?.Dispose();
        if (_listener != null) await _listener.DisposeAsync();
        if (_phone != null) await _phone.DisposeAsync();
        if (_radio != null) await _radio.DisposeAsync();
        await _apple.SyncAsync();
        if (_sync != null) await _sync.DisposeAsync();
        if (_lan != null) await _lan.DisposeAsync();
        if (_notes != null) await _notes.DisposeAsync();
        _settings.Dispose();
    }
}

/// <summary>Opens files, folders and http(s) links with the desktop's default handler (gio open / xdg-open).</summary>
public sealed class LinuxUrlOpener : IUrlOpener
{
    public bool OpenWeb(string url) => UrlPolicy.TryNormalize(url, out var safe) && Open(safe);

    /// <summary>App protocol URIs (whatsapp: …) are not opened on Linux: none of the iOS continuation targets exist here.</summary>
    public bool TryOpenAppUri(string uri) => false;

    public static bool Open(string target)
    {
        foreach (var (exe, args) in new[] { ("gio", new[] { "open", target }), ("xdg-open", new[] { target }) })
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p != null) return true;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return false;
    }

    /// <summary>Opens the folder in the file manager with the item selected when it supports org.freedesktop.FileManager1.</summary>
    public static void ShowInFolder(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("dbus-send") { UseShellExecute = false };
            foreach (var a in new[] { "--session", "--print-reply", "--dest=org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                         "org.freedesktop.FileManager1.ShowItems", $"array:string:{new Uri(path).AbsoluteUri}", "string:" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            if (p.WaitForExit(3000) && p.ExitCode == 0) return;
        }
        catch (System.ComponentModel.Win32Exception) { }
        Open(Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
    }
}

/// <summary>Remote app launch is not offered on Linux (we never advertise apps), so every request is refused.</summary>
internal sealed class NoAppLauncher : IAppLauncher
{
    public bool Launch(string exeFullPath) => false;
}

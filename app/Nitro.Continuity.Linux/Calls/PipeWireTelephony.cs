// Nitro.Continuity.Linux: client for PipeWire's HFP telephony D-Bus service (org.pipewire.Telephony, PipeWire >= 1.4).
// Copyright (c) 2026 Nitrobyte.

using Nitro.Continuity.Linux.BlueZ;
using Nitro.Continuity.Linux.DBus;
using Nitro.Continuity.Runtime;
using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux.Calls;

// On Linux the HFP Hands-Free role belongs to PipeWire's bluez5 native backend (WirePlumber's default bluez5.roles include
// hfp_hf), so the iPhone's call audio already goes to PipeWire SCO nodes. We do not open HFP ourselves; we drive calls
// through the telephony API PipeWire 1.4 exposes (spa/plugins/bluez5/README-Telephony.md, telephony.c @ 1.4.2):
//   session bus, name org.pipewire.Telephony, manager /org/pipewire/Telephony (ObjectManager + org.ofono.Manager),
//   AG    /org/pipewire/Telephony/ag<N>        org.pipewire.Telephony.AudioGateway1 { Dial(s) HangupAll() …; Address s }
//                                              org.pipewire.Telephony.AudioGatewayTransport1 { State s, Codec y, RejectSCO b; Activate() }
//   call  /org/pipewire/Telephony/ag<N>/call<M> org.pipewire.Telephony.Call1 { Answer() Hangup(); LineIdentification s,
//                                              IncomingLine s, Name s, Multiparty b, State s }
// 1.4.2 has no mute / volume and no "send audio back to the phone" call (RejectSCO only refuses future SCO). Enabled by
// default (bluez5.telephony-dbus-service = true) whenever the native HFP backend is in use.

public static class PipeWireTelephonyNames
{
    public const string Service = "org.pipewire.Telephony";
    public const string ManagerPath = "/org/pipewire/Telephony";
    public const string AudioGateway = "org.pipewire.Telephony.AudioGateway1";
    public const string Transport = "org.pipewire.Telephony.AudioGatewayTransport1";
    public const string Call = "org.pipewire.Telephony.Call1";
}

/// <summary>Pure mapping from Call1 / AudioGatewayTransport1 properties to the shared call model (unit-tested).</summary>
public static class PipeWireCallMapper
{
    /// <summary>Call1.State: "active", "held", "dialing", "alerting", "incoming", "waiting", "disconnected".</summary>
    public static CallState MapState(string? state) => state switch
    {
        "incoming" or "waiting" => CallState.Ringing,
        "dialing" or "alerting" => CallState.Dialing,
        "active" => CallState.Active,
        "held" => CallState.Held,
        _ => CallState.Ended,
    };

    /// <summary>AudioGatewayTransport1.State "active" = SCO is open = the conversation is on the PC's audio devices.</summary>
    public static bool AudioOnPc(string? transportState) => transportState == "active";

    public static PhoneCallInfo ToCallInfo(string path, IReadOnlyDictionary<string, VariantValue> props, PhoneCallInfo? before, bool audioOnPc, DateTimeOffset now)
    {
        var state = MapState(BlueZObjectStore.Str(props, "State") ?? (before is null ? null : StateText(before.State)));
        var number = Empty(BlueZObjectStore.Str(props, "LineIdentification")) ?? before?.Number;
        var name = Empty(BlueZObjectStore.Str(props, "Name")) ?? before?.Name;
        var direction = before?.Direction ?? (state == CallState.Dialing ? CallDirection.Outgoing : CallDirection.Incoming);
        return (before ?? new PhoneCallInfo { Id = path, Source = CallSource.PhoneLine, Direction = direction, StartedAt = now }) with
        {
            Number = number,
            Name = name,
            State = state,
            ConnectedAt = before?.ConnectedAt ?? (state == CallState.Active ? now : null),
            AudioOnPc = audioOnPc,
        };
    }

    private static string StateText(CallState s) => s switch
    {
        CallState.Ringing => "incoming", CallState.Dialing => "dialing", CallState.Active => "active", CallState.Held => "held", _ => "disconnected",
    };

    private static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

/// <summary>
/// Watches org.pipewire.Telephony on the session bus for the audio gateway whose Address is our iPhone and reports its
/// calls. Events are raised on this client's own <see cref="SerialDispatcher"/>.
/// </summary>
public sealed class PipeWireTelephonyClient : IAsyncDisposable
{
    private readonly DBusConnection _conn;
    private readonly bool _ownsConnection;
    private readonly List<IDisposable> _watches = [];
    private readonly SerialDispatcher _dispatcher = new();
    private readonly BlueZObjectStore _objects = new();   // generic path → iface → props mirror, reused
    private readonly Dictionary<string, PhoneCallInfo> _calls = new(StringComparer.Ordinal);
    private ulong _address;

    private PipeWireTelephonyClient(DBusConnection c, bool owns) { _conn = c; _ownsConnection = owns; }

    /// <summary>Ringing / dialing / active / held / ended (last one for an id).</summary>
    public event Action<PhoneCallInfo>? CallUpdated;
    /// <summary>The audio gateway for our phone appeared (true) or went away (false).</summary>
    public event Action<bool>? AvailabilityChanged;

    public string? GatewayPath { get; private set; }
    public bool IsAvailable => GatewayPath is not null;
    public string? LastError { get; private set; }

    public static async Task<PipeWireTelephonyClient> ConnectAsync(string? sessionBusAddress = null)
    {
        var conn = new DBusConnection(sessionBusAddress ?? DBusAddress.Session!);
        await conn.ConnectAsync().ConfigureAwait(false);
        var c = new PipeWireTelephonyClient(conn, owns: true);
        await c.SubscribeAsync().ConfigureAwait(false);
        return c;
    }

    /// <summary>Which phone to follow (48-bit address). Re-scans the service.</summary>
    public async Task TrackAsync(ulong address)
    {
        _address = address;
        await RefreshAsync().ConfigureAwait(false);
    }

    private async Task SubscribeAsync()
    {
        _watches.Add(await _conn.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = PipeWireTelephonyNames.Service, Interface = BlueZNames.Properties, Member = "PropertiesChanged", PathNamespace = PipeWireTelephonyNames.ManagerPath },
            DBusMarshal.ReadPropertiesChanged,
            n => { if (n.HasValue) { var s = n.Value; _dispatcher.Post(() => { _objects.PropertiesChanged(s.Path, s.Interface, s.Changed, s.Invalidated); Reevaluate(); }); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
        _watches.Add(await _conn.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = PipeWireTelephonyNames.Service, Interface = BlueZNames.ObjectManager, Member = "InterfacesAdded" },
            DBusMarshal.ReadInterfacesAdded,
            n => { if (n.HasValue) { var s = n.Value; _dispatcher.Post(() => { _objects.InterfacesAdded(s.Path, s.Interfaces); Reevaluate(); }); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
        _watches.Add(await _conn.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = PipeWireTelephonyNames.Service, Interface = BlueZNames.ObjectManager, Member = "InterfacesRemoved" },
            DBusMarshal.ReadInterfacesRemoved,
            n => { if (n.HasValue) { var s = n.Value; _dispatcher.Post(() => { _objects.InterfacesRemoved(s.Path, s.Interfaces); Reevaluate(); }); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
        _watches.Add(await _conn.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = PipeWireTelephonyNames.Service },
            static (m, _) => { var r = m.GetBodyReader(); r.ReadString(); r.ReadString(); return r.ReadString(); },
            n => { if (n.HasValue) _ = RefreshAsync(); },
            false, ObserverFlags.None, null).ConfigureAwait(false));
    }

    public async Task RefreshAsync()
    {
        Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> all;
        try { all = await DBusMarshal.GetManagedObjectsAsync(_conn, PipeWireTelephonyNames.Service, PipeWireTelephonyNames.ManagerPath).ConfigureAwait(false); }
        catch (Exception e)
        {
            // ServiceUnknown: PipeWire < 1.4, telephony disabled, or no native HFP backend.
            LastError = e.Message;
            all = new();
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() => { _objects.Reset(all); Reevaluate(); tcs.TrySetResult(); });
        await tcs.Task.ConfigureAwait(false);
    }


    private Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> Snapshot() => _objects.Export();

    /// <summary>Runs on the dispatcher: find our AG, diff its calls, raise updates.</summary>
    private void Reevaluate()
    {
        var tree = Snapshot();
        string? ag = tree.Where(o => o.Value.TryGetValue(PipeWireTelephonyNames.AudioGateway, out var p)
                                     && BluetoothAddressText.TryParse(BlueZObjectStore.Str(p, "Address"), out var a) && a == _address)
                         .Select(o => o.Key).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
        if (ag != GatewayPath)
        {
            GatewayPath = ag;
            AvailabilityChanged?.Invoke(ag is not null);
        }
        bool audioOnPc = ag is not null && tree[ag].TryGetValue(PipeWireTelephonyNames.Transport, out var tp)
                         && PipeWireCallMapper.AudioOnPc(BlueZObjectStore.Str(tp, "State"));
        var live = ag is null ? new Dictionary<string, Dictionary<string, VariantValue>>()
            : tree.Where(o => o.Key.StartsWith(ag + "/", StringComparison.Ordinal) && o.Value.ContainsKey(PipeWireTelephonyNames.Call))
                  .ToDictionary(o => o.Key, o => o.Value[PipeWireTelephonyNames.Call]);
        var now = DateTimeOffset.Now;
        foreach (var (path, props) in live)
        {
            _calls.TryGetValue(path, out var before);
            var info = PipeWireCallMapper.ToCallInfo(path, props, before, audioOnPc, now);
            if (info.State == CallState.Ended) _calls.Remove(path); else _calls[path] = info;
            if (info != before) CallUpdated?.Invoke(info);
        }
        foreach (var gone in _calls.Keys.Where(k => !live.ContainsKey(k)).ToList())
        {
            var ended = _calls[gone] with { State = CallState.Ended };
            _calls.Remove(gone);
            CallUpdated?.Invoke(ended);
        }
    }

    public bool HasCall(string id) => _calls.ContainsKey(id);

    public Task AnswerAsync(string callPath) => DBusMarshal.CallAsync(_conn, PipeWireTelephonyNames.Service, callPath, PipeWireTelephonyNames.Call, "Answer");
    public Task HangupAsync(string callPath) => DBusMarshal.CallAsync(_conn, PipeWireTelephonyNames.Service, callPath, PipeWireTelephonyNames.Call, "Hangup");

    public Task DialAsync(string number) => GatewayPath is { } ag
        ? DBusMarshal.CallAsync(_conn, PipeWireTelephonyNames.Service, ag, PipeWireTelephonyNames.AudioGateway, "Dial", number)
        : throw new InvalidOperationException("No PipeWire audio gateway for this phone.");

    /// <summary>AudioGatewayTransport1.Activate(): AT+BCC, asks the iPhone to open SCO (audio to this PC). Needs an ongoing call.</summary>
    public Task ActivateAudioAsync() => GatewayPath is { } ag
        ? DBusMarshal.CallAsync(_conn, PipeWireTelephonyNames.Service, ag, PipeWireTelephonyNames.Transport, "Activate")
        : throw new InvalidOperationException("No PipeWire audio gateway for this phone.");

    /// <summary>RejectSCO = true: PipeWire refuses future SCO, so new calls stay on the iPhone. Does not move a live call back.</summary>
    public Task SetRejectScoAsync(bool reject) => GatewayPath is { } ag
        ? DBusMarshal.SetPropertyAsync(_conn, PipeWireTelephonyNames.Service, ag, PipeWireTelephonyNames.Transport, "RejectSCO", reject)
        : throw new InvalidOperationException("No PipeWire audio gateway for this phone.");

    public async ValueTask DisposeAsync()
    {
        foreach (var w in _watches) w.Dispose();
        _watches.Clear();
        await _dispatcher.DisposeAsync().ConfigureAwait(false);
        if (_ownsConnection) _conn.Dispose();
    }
}

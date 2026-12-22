// Nitro.Continuity.Linux: calls from ANCS (answer/decline, audio on the phone) and PipeWire HFP (audio on the PC).
// Copyright (c) 2026 Nitrobyte.

using Nitro.Continuity.Ancs;
using Nitro.Continuity.Runtime;

namespace Nitro.Continuity.Linux.Calls;

/// <summary>Linux counterpart of <see cref="CallCapabilityPolicy"/>: PipeWire telephony for the phone → FullAudio, else ANCS → ControlOnly.</summary>
public static class LinuxCallPolicy
{
    public const string FixPipeWire =
        "Connect the iPhone's call audio (HFP): keep PipeWire >= 1.4 with WirePlumber's default Bluetooth roles (hfp_hf), " +
        "then reconnect the iPhone so it opens the Hands-Free link.";

    public static CallCapabilityInfo Decide(bool connected, bool pipeWireGateway, bool ancs, string? pipeWireError = null)
    {
        if (!connected) return CallCapabilityInfo.Unknown;
        if (pipeWireGateway)
            return new(CallCapability.FullAudio, "PipeWire Hands-Free link ready: calls use this PC's speakers and microphone.",
                Blocker: CallBlocker.Ready);
        string reason = pipeWireError is { Length: > 0 }
            ? $"PipeWire telephony is not reachable ({pipeWireError})."
            : "The iPhone has no Hands-Free (HFP) link to PipeWire.";
        return ancs
            ? new(CallCapability.ControlOnly, reason + " Calls can be answered or declined here; audio stays on the iPhone.",
                FixPipeWire, CallBlocker.NoHandsFreeTransport, pipeWireError)
            : new(CallCapability.None, reason + " The notification link (ANCS) is not available either.",
                FixPipeWire, CallBlocker.NoHandsFreeTransport, pipeWireError);
    }

    public static bool LooksLikeNumber(string? s) =>
        !string.IsNullOrWhiteSpace(s) && s.Count(char.IsAsciiDigit) >= 5 && s.All(ch => char.IsAsciiDigit(ch) || " +()-".Contains(ch));
}

/// <summary>
/// Merges the two call paths. When PipeWire has an audio gateway for the iPhone it owns calls (answer/hang up/dial,
/// audio on the PC) and ANCS IncomingCall notifications are not turned into calls (no duplicates); otherwise ANCS
/// IncomingCall drives a ringing call that can be answered/declined. PipeWire calls use <see cref="CallSource.PhoneLine"/>
/// ("the OS hands-free line"; Nitro.Continuity has no Linux-specific value). Mute is not available: PipeWire 1.4.2's
/// telephony API has no mute — mute the PipeWire source node from the desktop instead.
/// </summary>
public sealed class LinuxCallService
{
    private readonly object _lock = new();
    private readonly Dictionary<string, PhoneCallInfo> _calls = new(StringComparer.Ordinal);
    private readonly Func<uint, bool, Task<bool>> _ancsAction;
    private PipeWireTelephonyClient? _pw;
    private bool _connected, _ancs;
    private string? _pwError;

    public LinuxCallService(Func<uint, bool, Task<bool>> ancsAction) => _ancsAction = ancsAction;

    public CallCapabilityInfo Capability { get; private set; } = CallCapabilityInfo.Unknown;
    public event Action<CallCapabilityInfo>? CapabilityChanged;
    public event Action<PhoneCallInfo>? CallUpdated;
    public event Action<RecentCall>? CallLogged;

    public void AttachPipeWire(PipeWireTelephonyClient? pw, string? error)
    {
        if (_pw is not null) { _pw.CallUpdated -= OnPipeWireCall; _pw.AvailabilityChanged -= OnPipeWireAvailability; }
        _pw = pw;
        _pwError = error;
        if (pw is not null) { pw.CallUpdated += OnPipeWireCall; pw.AvailabilityChanged += OnPipeWireAvailability; }
        Publish();
    }

    public void SetLink(bool connected, bool ancsAvailable)
    {
        _connected = connected;
        _ancs = ancsAvailable;
        Publish();
    }

    private void OnPipeWireAvailability(bool _) => Publish();

    private void Publish()
    {
        var cap = LinuxCallPolicy.Decide(_connected, _pw?.IsAvailable == true, _ancs, _pw is null ? _pwError : null);
        if (cap == Capability) return;
        Capability = cap;
        CapabilityChanged?.Invoke(cap);
    }

    private void OnPipeWireCall(PhoneCallInfo info)
    {
        PhoneCallInfo? before;
        List<PhoneCallInfo> replaced = [];
        lock (_lock)
        {
            // Hands-Free came late: its call (with audio) takes the place of the one shown from the notification.
            if (info.State != CallState.Ended)
                foreach (var a in _calls.Values.Where(c => c.Source == CallSource.Ancs && c.State == CallState.Ringing).ToList())
                {
                    _calls.Remove(a.Id);
                    replaced.Add(a with { State = CallState.Ended });
                }
            _calls.TryGetValue(info.Id, out before);
            if (info.State == CallState.Ended) _calls.Remove(info.Id); else _calls[info.Id] = info;
        }
        foreach (var a in replaced) CallUpdated?.Invoke(a);
        CallUpdated?.Invoke(info);
        if (info.State == CallState.Ended)
        {
            var outcome = info.Direction == CallDirection.Outgoing ? CallOutcome.Outgoing
                : (before?.ConnectedAt ?? info.ConnectedAt) is null ? CallOutcome.Missed : CallOutcome.Answered;
            CallLogged?.Invoke(new RecentCall(info.Number, info.Name, info.Direction, outcome, info.StartedAt,
                info.ConnectedAt is { } t ? DateTimeOffset.Now - t : TimeSpan.Zero));
        }
    }

    // ---- ANCS ----

    public static string AncsCallId(uint uid) => $"ancs-{uid}";

    public void OnAncsNotification(PhoneNotification n)
    {
        if (n.Category == AncsCategoryId.MissedCall && !n.IsPreExisting)
        {
            bool num = LinuxCallPolicy.LooksLikeNumber(n.Title);
            // With PipeWire the missed call is already logged from the HFP call ending.
            if (Capability.Capability != CallCapability.FullAudio)
                CallLogged?.Invoke(new RecentCall(num ? n.Title : null, num ? null : n.Title, CallDirection.Incoming, CallOutcome.Missed,
                    n.Date is { } d ? new DateTimeOffset(d) : DateTimeOffset.Now, TimeSpan.Zero));
            return;
        }
        if (!n.IsIncomingCall) return;
        if (Capability.Capability == CallCapability.FullAudio)
        {
            // Normally the same call also arrives over Hands-Free, with audio. A call relayed from another iPhone ("Calls on
            // Other Devices") may only show up as a notification: ring for it when Hands-Free stays silent.
            lock (_lock) _awaitingHandsFree.Add(n.Uid);
            _ = Task.Delay(HandsFreeGrace).ContinueWith(_ =>
            {
                lock (_lock)
                    if (!_awaitingHandsFree.Remove(n.Uid) || _calls.Values.Any(c => c.Source != CallSource.Ancs)) return;
                RingFromAncs(n);
            }, TaskScheduler.Default);
            return;
        }
        RingFromAncs(n);
    }

    internal TimeSpan HandsFreeGrace { get; init; } = TimeSpan.FromSeconds(2);
    private readonly HashSet<uint> _awaitingHandsFree = [];

    private void RingFromAncs(PhoneNotification n)
    {
        string id = AncsCallId(n.Uid);
        PhoneCallInfo info;
        lock (_lock)
        {
            if (_calls.TryGetValue(id, out var existing) && existing.State != CallState.Ringing) return;
            info = new PhoneCallInfo
            {
                Id = id, Source = CallSource.Ancs, AncsUid = n.Uid, State = CallState.Ringing,
                Name = LinuxCallPolicy.LooksLikeNumber(n.Title) ? null : n.Title,
                Number = LinuxCallPolicy.LooksLikeNumber(n.Title) ? n.Title : LinuxCallPolicy.LooksLikeNumber(n.Subtitle) ? n.Subtitle : null,
                StartedAt = DateTimeOffset.Now,
            };
            _calls[id] = info;
        }
        CallUpdated?.Invoke(info);
    }

    public void OnAncsRemoved(PhoneNotification n)
    {
        if (!n.IsIncomingCall) return;
        PhoneCallInfo? ended = null;
        lock (_lock)
        {
            _awaitingHandsFree.Remove(n.Uid);
            var id = AncsCallId(n.Uid);
            if (_calls.TryGetValue(id, out var c) && c.State == CallState.Ringing)
            {
                ended = c with { State = CallState.Ended };
                _calls.Remove(id);
            }
        }
        if (ended is not null) CallUpdated?.Invoke(ended);
    }

    // ---- actions ----

    private bool TryGet(string id, out PhoneCallInfo info) { lock (_lock) return _calls.TryGetValue(id, out info!); }

    public async Task<bool> AnswerAsync(string id)
    {
        if (!TryGet(id, out var c)) return false;
        if (c.Source == CallSource.Ancs)
        {
            if (c.AncsUid is not { } uid || !await _ancsAction(uid, true).ConfigureAwait(false)) return false;
            var active = c with { State = CallState.Active, ConnectedAt = DateTimeOffset.Now };
            lock (_lock) _calls[id] = active;
            CallUpdated?.Invoke(active);
            return true;
        }
        return await Pw(p => p.AnswerAsync(id)).ConfigureAwait(false);
    }

    public async Task<bool> DeclineAsync(string id)
    {
        if (!TryGet(id, out var c)) return false;
        if (c.Source == CallSource.Ancs)
        {
            if (c.AncsUid is not { } uid || !await _ancsAction(uid, false).ConfigureAwait(false)) return false;
            Finish(id, c, CallOutcome.Declined);
            return true;
        }
        return await Pw(p => p.HangupAsync(id)).ConfigureAwait(false);   // HFP: AT+CHUP rejects a ringing call
    }

    /// <summary>PipeWire: hang up. ANCS: cannot hang up — closes our view of it (the call continues on the phone).</summary>
    public async Task<bool> EndAsync(string id)
    {
        if (!TryGet(id, out var c)) return false;
        if (c.Source == CallSource.Ancs) { Finish(id, c, CallOutcome.Answered); return true; }
        return await Pw(p => p.HangupAsync(id)).ConfigureAwait(false);
    }

    /// <summary>Not supported by PipeWire 1.4.2's telephony API (no mute / microphone volume); always false.</summary>
    public Task<bool> SetMuteAsync(string id, bool muted) => Task.FromResult(false);

    /// <summary>true: AudioGatewayTransport1.Activate (AT+BCC, SCO to the PC). false: not possible mid-call with 1.4.2 → false.</summary>
    public async Task<bool> SetAudioOnPcAsync(string id, bool onPc)
    {
        if (!TryGet(id, out var c) || c.Source == CallSource.Ancs || !onPc) return false;
        return await Pw(p => p.ActivateAudioAsync()).ConfigureAwait(false);
    }

    public async Task<bool> DialAsync(string number) => await Pw(p => p.DialAsync(number)).ConfigureAwait(false);

    private async Task<bool> Pw(Func<PipeWireTelephonyClient, Task> f)
    {
        if (_pw is not { IsAvailable: true } pw) return false;
        try { await f(pw).ConfigureAwait(false); return true; }
        catch (Exception e) { _pwError = e.Message; return false; }
    }

    private void Finish(string id, PhoneCallInfo c, CallOutcome outcome)
    {
        lock (_lock) _calls.Remove(id);
        CallUpdated?.Invoke(c with { State = CallState.Ended });
        CallLogged?.Invoke(new RecentCall(c.Number, c.Name, c.Direction, outcome, c.StartedAt,
            c.ConnectedAt is { } t ? DateTimeOffset.Now - t : TimeSpan.Zero));
    }
}

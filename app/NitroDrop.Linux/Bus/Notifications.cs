// NitroDrop.Linux: org.freedesktop.Notifications client with actions (AngoraOS: angora-bildirim → shell cards with
// buttons; any other desktop's notification server works the same). Copyright (c) 2026 Nitrobyte.

using System.Collections.Concurrent;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Bus;

public sealed record NotificationAction(string Key, string Label);

public sealed class Notifications : IAsyncDisposable
{
    private const string Service = "org.freedesktop.Notifications";
    private const string ObjPath = "/org/freedesktop/Notifications";
    private const string Iface = "org.freedesktop.Notifications";
    public const string AppName = "NitroDrop";
    public const string Icon = "angora-nitrodrop";

    private readonly DBusConnection _bus;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<uint, (Action<string>? OnAction, Action? OnClosed)> _pending = new();
    private IDisposable? _actionWatch, _closedWatch;

    public Notifications(DBusConnection bus, Action<string>? log)
    {
        _bus = bus;
        _log = log;
    }

    public async Task StartAsync()
    {
        _actionWatch = await _bus.WatchSignalAsync(null!, ObjPath, Iface, "ActionInvoked",
            (Message m, object? _) => { var r = m.GetBodyReader(); return (r.ReadUInt32(), r.ReadString()); },
            (Exception? e, (uint Id, string Key) a) =>
            {
                if (e != null) return;
                if (_pending.TryGetValue(a.Id, out var p)) p.OnAction?.Invoke(a.Key);
            }, null, false, ObserverFlags.None).ConfigureAwait(false);
        _closedWatch = await _bus.WatchSignalAsync(null!, ObjPath, Iface, "NotificationClosed",
            (Message m, object? _) => { var r = m.GetBodyReader(); return (r.ReadUInt32(), r.ReadUInt32()); },
            (Exception? e, (uint Id, uint Reason) c) =>
            {
                if (e != null) return;
                if (_pending.TryRemove(c.Id, out var p)) p.OnClosed?.Invoke();
            }, null, false, ObserverFlags.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Shows a notification. <paramref name="timeoutMs"/>: -1 server default, 0 stays until answered.
    /// <paramref name="onAction"/> gets the action key ("default" for a click on the card). Returns the id (0 = failed).
    /// </summary>
    public async Task<uint> ShowAsync(string summary, string body, IReadOnlyList<NotificationAction>? actions = null,
        Action<string>? onAction = null, Action? onClosed = null, uint replaces = 0, int timeoutMs = -1, string? icon = null,
        bool critical = false, string? appName = null, string? desktopEntry = null)
    {
        var hints = new Dictionary<string, VariantValue>
        {
            ["urgency"] = VariantValue.Byte(critical ? (byte)2 : (byte)1),
        };
        // desktopEntry "" = none (mirrored phone notifications belong to the phone's app, not to NitroDrop)
        if ((desktopEntry ?? "angora-nitrodrop") is { Length: > 0 } de) hints["desktop-entry"] = de;
        if (timeoutMs == 0) hints["resident"] = true;
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(Service, ObjPath, Iface, "Notify", "susssasa{sv}i", MessageFlags.None);
            w.WriteString(appName ?? AppName);
            w.WriteUInt32(replaces);
            w.WriteString(icon ?? Icon);
            w.WriteString(summary);
            w.WriteString(body);
            var a = new List<string>();
            foreach (var x in actions ?? []) { a.Add(x.Key); a.Add(x.Label); }
            w.WriteArray(a.ToArray());
            w.WriteDictionary(hints);
            w.WriteInt32(timeoutMs);
            msg = w.CreateMessage();
        }
        try
        {
            uint id = await _bus.CallMethodAsync(msg, (Message m, object? _) => m.GetBodyReader().ReadUInt32(), null).ConfigureAwait(false);
            if (onAction != null || onClosed != null) _pending[id] = (onAction, onClosed);
            return id;
        }
        catch (Exception e) when (e is DBusErrorReplyException or DBusConnectionException)
        {
            _log?.Invoke($"notification failed: {e.Message}");
            return 0;
        }
    }

    public async Task CloseAsync(uint id)
    {
        if (id == 0) return;
        _pending.TryRemove(id, out _);
        MessageBuffer msg;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(Service, ObjPath, Iface, "CloseNotification", "u", MessageFlags.None);
            w.WriteUInt32(id);
            msg = w.CreateMessage();
        }
        try { await _bus.CallMethodAsync(msg).ConfigureAwait(false); }
        catch (Exception e) when (e is DBusErrorReplyException or DBusConnectionException) { }
    }

    public ValueTask DisposeAsync()
    {
        _actionWatch?.Dispose();
        _closedWatch?.Dispose();
        return ValueTask.CompletedTask;
    }
}

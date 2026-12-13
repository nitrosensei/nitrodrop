// Nitro.Continuity.Linux: ANCS / AMS / Device Information GATT clients over org.bluez GattCharacteristic1.
// Copyright (c) 2026 Nitrobyte.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Nitro.Continuity.Ancs;
using Nitro.Continuity.Linux.BlueZ;
using Nitro.Continuity.Linux.DBus;
using Nitro.Continuity.Runtime;
using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux.Gatt;

public enum GattStartResult
{
    Ok,
    /// <summary>Service not in the iPhone's GATT database: "Sistem Bildirimlerini Paylaş" off, or no LE bond yet.</summary>
    ServiceMissing,
    /// <summary>Insufficient authentication/encryption (StartNotify / WriteValue refused): needs LE pairing.</summary>
    NeedsPairing,
    /// <summary>Not connected over LE, or GATT discovery has not finished (Device1.ServicesResolved = false).</summary>
    Unreachable,
    Failed,
}

/// <summary>Maps BlueZ D-Bus errors on GATT calls to <see cref="GattStartResult"/>.</summary>
public static partial class GattErrors
{
    // src/gatt-client.c: "Operation failed with ATT error: 0x%02x" (org.bluez.Error.Failed) for ATT error responses.
    [GeneratedRegex(@"ATT error: 0x([0-9a-fA-F]{2})")]
    private static partial Regex AttErrorRegex();

    /// <summary>The ATT error code inside a BlueZ error message, e.g. 0x05 Insufficient Authentication, 0xA3 ANCS Action Failed.</summary>
    public static byte? AttError(string? message) =>
        message is not null && AttErrorRegex().Match(message) is { Success: true } m
            ? byte.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;

    public static GattStartResult Classify(Exception e)
    {
        if (e is not DBusErrorReplyException d) return GattStartResult.Failed;
        if (AttError(d.ErrorMessage) is 0x05 or 0x08 or 0x0C or 0x0F) return GattStartResult.NeedsPairing; // auth / authz / key size / encryption
        return d.ErrorName switch
        {
            BlueZNames.ErrorNotPermitted or BlueZNames.ErrorNotAuthorized => GattStartResult.NeedsPairing,
            BlueZNames.ErrorNotConnected or BlueZNames.ErrorNotReady or "org.freedesktop.DBus.Error.UnknownObject"
                or "org.freedesktop.DBus.Error.UnknownMethod" => GattStartResult.Unreachable,
            _ => GattStartResult.Failed,
        };
    }
}

/// <summary>Finds the GATT objects of one service under a device path and routes their "Value" notifications.</summary>
internal static class GattLookup
{
    public static (BlueZGattService? Service, GattStartResult Result) FindService(BlueZClient bluez, string devicePath, Guid uuid)
    {
        var dev = bluez.Objects.GetDevice(devicePath);
        if (dev is null || !dev.Connected) return (null, GattStartResult.Unreachable);
        var svc = bluez.Objects.FindGattService(devicePath, uuid);
        if (svc is null) return (null, dev.ServicesResolved ? GattStartResult.ServiceMissing : GattStartResult.Unreachable);
        return (svc, GattStartResult.Ok);
    }
}

/// <summary>
/// ANCS consumer over BlueZ: StartNotify on Data Source, then Notification Source (spec order: otherwise the first
/// answers of the PreExisting burst can be lost), Control Point writes queued and sent as ATT Write Request
/// (WriteValue type=request), every notification fed to <see cref="AncsNotificationCenter"/> in bus order on the
/// <see cref="BlueZClient.Dispatcher"/>. Center events therefore fire on the dispatcher task.
/// </summary>
public sealed class LinuxAncsClient : IAsyncDisposable
{
    private readonly BlueZClient _bluez;
    private Channel<(byte[] Data, TaskCompletionSource<bool>? Done)> _writes = NewQueue();
    private string? _ns, _cp, _ds;
    private CancellationTokenSource? _cts;

    public LinuxAncsClient(BlueZClient bluez)
    {
        _bluez = bluez;
        Center.WriteControlPoint += bytes => _writes.Writer.TryWrite((bytes, null));
        _bluez.PropertiesChanged += OnPropertiesChanged;
    }

    public AncsNotificationCenter Center { get; } = new();
    public bool IsRunning => _cts is { IsCancellationRequested: false };
    public string? LastError { get; private set; }

    /// <summary>The Data Source stream did not match our requests (another ANCS consumer on this PC) — state was reset.</summary>
    public event Action<Exception>? StreamError;

    private static Channel<(byte[], TaskCompletionSource<bool>?)> NewQueue() =>
        Channel.CreateUnbounded<(byte[], TaskCompletionSource<bool>?)>(new UnboundedChannelOptions { SingleReader = true });

    public async Task<GattStartResult> StartAsync(string devicePath, CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);
        var (svc, res) = GattLookup.FindService(_bluez, devicePath, AncsUuids.Service);
        if (svc is null) return res;
        var ns = _bluez.Objects.FindCharacteristic(svc.Path, AncsUuids.NotificationSource);
        var cp = _bluez.Objects.FindCharacteristic(svc.Path, AncsUuids.ControlPoint);
        var ds = _bluez.Objects.FindCharacteristic(svc.Path, AncsUuids.DataSource);
        // iOS hides the ANCS characteristics' contents until the link is encrypted; missing ones mean "not bonded yet".
        if (ns is null || cp is null || ds is null) return GattStartResult.NeedsPairing;

        Center.Reset();
        _writes = NewQueue();
        _ns = ns.Path; _cp = cp.Path; _ds = ds.Path;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        try
        {
            await _bluez.StartNotifyAsync(_ds).ConfigureAwait(false);   // Data Source first
            await _bluez.StartNotifyAsync(_ns).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            LastError = e.Message;
            await StopAsync().ConfigureAwait(false);
            return GattErrors.Classify(e);
        }
        _ = Task.Run(() => WriterLoopAsync(token), CancellationToken.None);
        return GattStartResult.Ok;
    }

    private void OnPropertiesChanged(string path, string iface, IReadOnlyDictionary<string, VariantValue> changed, IReadOnlyList<string> invalidated)
    {
        if (iface != BlueZNames.GattCharacteristic || !IsRunning) return;
        if (path != _ns && path != _ds) return;
        if (BlueZObjectStore.Value(changed) is not { } data) return;
        if (path == _ns)
        {
            try { Center.OnNotificationSource(data); }
            catch (FormatException e) { StreamError?.Invoke(e); }
        }
        else
        {
            try { Center.OnDataSource(data); }
            catch (FormatException e)
            {
                Center.Reset();
                StreamError?.Invoke(e);
                _ = ResubscribeAsync();
            }
        }
    }

    /// <summary>Toggling Notification Source makes iOS re-send every live notification (PreExisting).</summary>
    private async Task ResubscribeAsync()
    {
        if (_ns is not { } ns) return;
        try
        {
            await _bluez.StopNotifyAsync(ns).ConfigureAwait(false);
            await _bluez.StartNotifyAsync(ns).ConfigureAwait(false);
        }
        catch (Exception e) { LastError = e.Message; }
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (data, done) in _writes.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                bool ok = false;
                try
                {
                    if (_cp is { } cp) { await _bluez.WriteValueAsync(cp, data, withResponse: true).ConfigureAwait(false); ok = true; }
                }
                catch (Exception e)
                {
                    LastError = e.Message;
                    // A failed GetNotificationAttributes leaves the assembler waiting for an answer that never comes.
                    if (data.Length > 0 && data[0] != (byte)AncsCommandId.PerformNotificationAction)
                    {
                        _bluez.Dispatcher.Post(Center.Reset);
                        _ = ResubscribeAsync();
                    }
                }
                done?.TrySetResult(ok);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Positive (answer / notification's own action) or Negative (decline / clear). True when iOS accepted the write.</summary>
    public Task<bool> PerformActionAsync(uint uid, bool positive)
    {
        if (!IsRunning) return Task.FromResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _writes.Writer.TryWrite((AncsCommands.PerformNotificationAction(uid, positive ? AncsActionId.Positive : AncsActionId.Negative), tcs));
        return tcs.Task;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        _cts = null;
        _writes.Writer.TryComplete();
        foreach (var p in new[] { _ns, _ds })
            if (p is not null) { try { await _bluez.StopNotifyAsync(p).ConfigureAwait(false); } catch (Exception) { } }
        _ns = _cp = _ds = null;
        _bluez.Dispatcher.Post(Center.Reset);
    }

    public async ValueTask DisposeAsync()
    {
        _bluez.PropertiesChanged -= OnPropertiesChanged;
        await StopAsync().ConfigureAwait(false);
    }
}

/// <summary>Apple Media Service client: now playing (Entity Update) and play/pause/next (Remote Command).</summary>
public sealed class LinuxAmsClient : IAsyncDisposable
{
    private readonly BlueZClient _bluez;
    private readonly AmsNowPlayingTracker _tracker = new();
    private string? _remote, _entity;

    public LinuxAmsClient(BlueZClient bluez)
    {
        _bluez = bluez;
        _bluez.PropertiesChanged += OnPropertiesChanged;
    }

    public NowPlaying Current => _tracker.Current;
    /// <summary>Raised on the BlueZ dispatcher.</summary>
    public event Action<NowPlaying>? Changed;
    public bool IsRunning => _remote is not null;

    public async Task<GattStartResult> StartAsync(string devicePath, CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);
        var (svc, res) = GattLookup.FindService(_bluez, devicePath, AmsUuids.Service);
        if (svc is null) return res;
        var remote = _bluez.Objects.FindCharacteristic(svc.Path, AmsUuids.RemoteCommand);
        var entity = _bluez.Objects.FindCharacteristic(svc.Path, AmsUuids.EntityUpdate);
        if (remote is null || entity is null) return GattStartResult.NeedsPairing;
        try
        {
            await _bluez.StartNotifyAsync(remote.Path).ConfigureAwait(false);
            await _bluez.StartNotifyAsync(entity.Path).ConfigureAwait(false);
            _entity = entity.Path;
            foreach (var sub in AmsNowPlayingTracker.Subscriptions)
                await _bluez.WriteValueAsync(entity.Path, sub, withResponse: true).ConfigureAwait(false);
            _remote = remote.Path;
            return GattStartResult.Ok;
        }
        catch (Exception e)
        {
            await StopAsync().ConfigureAwait(false);
            return GattErrors.Classify(e);
        }
    }

    private void OnPropertiesChanged(string path, string iface, IReadOnlyDictionary<string, VariantValue> changed, IReadOnlyList<string> invalidated)
    {
        if (iface != BlueZNames.GattCharacteristic || path != _entity || BlueZObjectStore.Value(changed) is not { } data) return;
        try { Changed?.Invoke(_tracker.Apply(AmsEntityUpdate.Parse(data))); }
        catch (FormatException) { }
    }

    public async Task<bool> CommandAsync(AmsRemoteCommandId cmd)
    {
        if (_remote is not { } remote) return false;
        try { await _bluez.WriteValueAsync(remote, [(byte)cmd], withResponse: true).ConfigureAwait(false); return true; }
        catch (Exception) { return false; }
    }

    public async Task StopAsync()
    {
        foreach (var p in new[] { _remote, _entity })
            if (p is not null) { try { await _bluez.StopNotifyAsync(p).ConfigureAwait(false); } catch (Exception) { } }
        _remote = _entity = null;
    }

    public async ValueTask DisposeAsync()
    {
        _bluez.PropertiesChanged -= OnPropertiesChanged;
        await StopAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Device Information Service (0x180A) Model Number String (0x2A24): iPhones answer "iPhone15,2". Read-only.
/// UNVERIFIED: that iOS serves DIS to a BlueZ central (seen in nRF Connect captures of iPhones).
/// </summary>
public static class LinuxDeviceInfoReader
{
    public static readonly Guid DeviceInformation = Bluetooth.BluetoothUuids.FromShort(0x180A);
    public static readonly Guid ModelNumberString = Bluetooth.BluetoothUuids.FromShort(0x2A24);

    public static async Task<string?> ReadModelNumberAsync(BlueZClient bluez, string devicePath)
    {
        var svc = bluez.Objects.FindGattService(devicePath, DeviceInformation);
        var ch = svc is null ? null : bluez.Objects.FindCharacteristic(svc.Path, ModelNumberString);
        if (ch is null) return null;
        try { return Clean(Encoding.UTF8.GetString(await bluez.ReadValueAsync(ch.Path).ConfigureAwait(false))); }
        catch (Exception) { return null; }
    }

    /// <summary>Printable, trimmed, at most 40 chars; null when empty.</summary>
    public static string? Clean(string? raw)
    {
        if (raw is null) return null;
        var s = new string(raw.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length == 0 ? null : s.Length > 40 ? s[..40] : s;
    }
}

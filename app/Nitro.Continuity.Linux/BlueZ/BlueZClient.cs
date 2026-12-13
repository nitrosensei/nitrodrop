// Nitro.Continuity.Linux: system-bus connection to bluetoothd, live object tree and the method calls we need.
// Copyright (c) 2026 Nitrobyte.

using System.Threading.Channels;
using Nitro.Continuity.Linux.DBus;
using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux.BlueZ;

/// <summary>
/// Runs actions one at a time, in order, on one background task. D-Bus signal handlers only enqueue (Tmds forbids
/// throwing/blocking there), so the ANCS byte stream keeps its order and user handlers may await D-Bus calls safely.
/// </summary>
public sealed class SerialDispatcher : IAsyncDisposable
{
    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _loop;

    public SerialDispatcher() => _loop = Task.Run(RunAsync);

    /// <summary>Raised (on the dispatcher) when a queued action threw; the loop keeps going.</summary>
    public event Action<Exception>? Faulted;

    public void Post(Action a) => _queue.Writer.TryWrite(a);

    private async Task RunAsync()
    {
        await foreach (var a in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { a(); }
            catch (Exception e)
            {
                try { Faulted?.Invoke(e); } catch (Exception) { }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
    }
}

/// <summary>
/// The org.bluez client: one system-bus connection, a <see cref="BlueZObjectStore"/> kept live from ObjectManager and
/// PropertiesChanged signals, and typed wrappers for Adapter1 / Device1 / GattCharacteristic1 / *Manager1 calls.
/// Every event is raised on <see cref="Dispatcher"/> (one background task, in bus order).
/// </summary>
public sealed class BlueZClient : IAsyncDisposable
{
    private readonly bool _ownsConnection;
    private readonly List<IDisposable> _watches = [];

    private BlueZClient(DBusConnection connection, bool owns)
    {
        Connection = connection;
        _ownsConnection = owns;
    }

    public DBusConnection Connection { get; }
    public BlueZObjectStore Objects { get; } = new();
    public SerialDispatcher Dispatcher { get; } = new();

    /// <summary>(path, interface, changed, invalidated) after the store was updated.</summary>
    public event Action<string, string, IReadOnlyDictionary<string, VariantValue>, IReadOnlyList<string>>? PropertiesChanged;
    public event Action<string, IReadOnlyCollection<string>>? InterfacesAdded;
    public event Action<string, IReadOnlyCollection<string>>? InterfacesRemoved;
    /// <summary>bluetoothd left or (re)joined the bus. true = present.</summary>
    public event Action<bool>? ServiceAvailabilityChanged;

    /// <summary>Connects to the system bus (or <paramref name="address"/>), subscribes to signals, loads the object tree.</summary>
    public static async Task<BlueZClient> ConnectAsync(string? address = null, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux() && address is null) throw new PlatformNotSupportedException("BlueZ needs Linux.");
        var conn = new DBusConnection(address ?? DBusAddress.System!);
        try
        {
            await conn.ConnectAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var c = new BlueZClient(conn, owns: true);
            await c.SubscribeAsync().ConfigureAwait(false);
            await c.RefreshAsync().ConfigureAwait(false);
            return c;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private async Task SubscribeAsync()
    {
        // Subscribe before GetManagedObjects so nothing falls between the snapshot and the first signal.
        _watches.Add(await Connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = BlueZNames.Service, Interface = BlueZNames.Properties, Member = "PropertiesChanged", PathNamespace = BlueZNames.BluezPath },
            DBusMarshal.ReadPropertiesChanged,
            n => { if (n.HasValue) { var s = n.Value; Dispatcher.Post(() => OnPropertiesChanged(s)); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
        _watches.Add(await Connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = BlueZNames.Service, Interface = BlueZNames.ObjectManager, Member = "InterfacesAdded" },
            DBusMarshal.ReadInterfacesAdded,
            n => { if (n.HasValue) { var s = n.Value; Dispatcher.Post(() => { Objects.InterfacesAdded(s.Path, s.Interfaces); InterfacesAdded?.Invoke(s.Path, s.Interfaces.Keys); }); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
        _watches.Add(await Connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = BlueZNames.Service, Interface = BlueZNames.ObjectManager, Member = "InterfacesRemoved" },
            DBusMarshal.ReadInterfacesRemoved,
            n => { if (n.HasValue) { var s = n.Value; Dispatcher.Post(() => { Objects.InterfacesRemoved(s.Path, s.Interfaces); InterfacesRemoved?.Invoke(s.Path, s.Interfaces); }); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
        _watches.Add(await Connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = BlueZNames.Service },
            static (m, _) => { var r = m.GetBodyReader(); r.ReadString(); r.ReadString(); return r.ReadString(); },
            n => { if (n.HasValue) { var o = n.Value; Dispatcher.Post(() => OnOwnerChanged(o)); } },
            false, ObserverFlags.None, null).ConfigureAwait(false));
    }

    private void OnPropertiesChanged(DBusMarshal.PropertiesChange s)
    {
        Objects.PropertiesChanged(s.Path, s.Interface, s.Changed, s.Invalidated);
        PropertiesChanged?.Invoke(s.Path, s.Interface, s.Changed, s.Invalidated);
    }

    private async void OnOwnerChanged(string newOwner)
    {
        bool present = newOwner.Length > 0;
        if (present)
        {
            try { await RefreshAsync().ConfigureAwait(false); } catch (Exception) { }
        }
        else Objects.Reset(new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>());
        ServiceAvailabilityChanged?.Invoke(present);
    }

    /// <summary>Reloads the full tree (GetManagedObjects on "/").</summary>
    public async Task RefreshAsync()
    {
        var all = await DBusMarshal.GetManagedObjectsAsync(Connection, BlueZNames.Service).ConfigureAwait(false);
        Objects.Reset(all);
    }

    // ---- Adapter1 ----

    public Task StartDiscoveryAsync(string adapterPath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, adapterPath, BlueZNames.Adapter, "StartDiscovery");
    public Task StopDiscoveryAsync(string adapterPath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, adapterPath, BlueZNames.Adapter, "StopDiscovery");

    /// <summary>SetDiscoveryFilter({"Transport": "bredr"|"le"|"auto"}).</summary>
    public Task SetDiscoveryTransportAsync(string adapterPath, string transport)
    {
        using var w = Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, adapterPath, BlueZNames.Adapter, "SetDiscoveryFilter", "a{sv}", MessageFlags.None);
        w.WriteDictionary(new Dictionary<string, VariantValue> { ["Transport"] = transport });
        return Connection.CallMethodAsync(w.CreateMessage());
    }

    public Task SetAdapterPropertyAsync(string adapterPath, string name, VariantValue value) =>
        DBusMarshal.SetPropertyAsync(Connection, BlueZNames.Service, adapterPath, BlueZNames.Adapter, name, value);

    // ---- Device1 ----

    public Task ConnectDeviceAsync(string devicePath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, devicePath, BlueZNames.Device, "Connect");
    public Task DisconnectDeviceAsync(string devicePath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, devicePath, BlueZNames.Device, "Disconnect");
    public Task PairDeviceAsync(string devicePath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, devicePath, BlueZNames.Device, "Pair");
    public Task CancelPairingAsync(string devicePath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, devicePath, BlueZNames.Device, "CancelPairing");
    public Task ConnectProfileAsync(string devicePath, Guid uuid) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, devicePath, BlueZNames.Device, "ConnectProfile", uuid.ToString());

    public Task SetTrustedAsync(string devicePath, bool trusted) =>
        DBusMarshal.SetPropertyAsync(Connection, BlueZNames.Service, devicePath, BlueZNames.Device, "Trusted", trusted);

    // ---- GattCharacteristic1 ----

    public Task StartNotifyAsync(string charPath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, charPath, BlueZNames.GattCharacteristic, "StartNotify");
    public Task StopNotifyAsync(string charPath) => DBusMarshal.CallAsync(Connection, BlueZNames.Service, charPath, BlueZNames.GattCharacteristic, "StopNotify");

    /// <summary>WriteValue(ay, {"type": "request"|"command"}) — "request" = ATT Write Request (with response).</summary>
    public Task WriteValueAsync(string charPath, ReadOnlySpan<byte> value, bool withResponse = true)
    {
        using var w = Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, charPath, BlueZNames.GattCharacteristic, "WriteValue", "aya{sv}", MessageFlags.None);
        w.WriteArray(value);
        w.WriteDictionary(GattWriteOptions(withResponse));
        return Connection.CallMethodAsync(w.CreateMessage());
    }

    public static Dictionary<string, VariantValue> GattWriteOptions(bool withResponse) => new() { ["type"] = withResponse ? "request" : "command" };

    public Task<byte[]> ReadValueAsync(string charPath)
    {
        using var w = Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, charPath, BlueZNames.GattCharacteristic, "ReadValue", "a{sv}", MessageFlags.None);
        w.WriteDictionary(new Dictionary<string, VariantValue>());
        return Connection.CallMethodAsync(w.CreateMessage(), DBusMarshal.ReadByteArray, null);
    }

    // ---- *Manager1 (registration of objects we export on this connection) ----

    /// <summary>ProfileManager1.RegisterProfile(o profile, s uuid, a{sv} options) on "/org/bluez".</summary>
    public Task RegisterProfileAsync(string profilePath, Guid uuid, IReadOnlyDictionary<string, VariantValue> options)
    {
        using var w = Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, BlueZNames.BluezPath, BlueZNames.ProfileManager, "RegisterProfile", "osa{sv}", MessageFlags.None);
        w.WriteObjectPath(profilePath);
        w.WriteString(uuid.ToString());
        w.WriteDictionary(options);
        return Connection.CallMethodAsync(w.CreateMessage());
    }

    public Task UnregisterProfileAsync(string profilePath) =>
        DBusMarshal.CallWithPathAsync(Connection, BlueZNames.Service, BlueZNames.BluezPath, BlueZNames.ProfileManager, "UnregisterProfile", profilePath);

    /// <summary>AgentManager1.RegisterAgent(o, s capability).</summary>
    public Task RegisterAgentAsync(string agentPath, string capability)
    {
        using var w = Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, BlueZNames.BluezPath, BlueZNames.AgentManager, "RegisterAgent", "os", MessageFlags.None);
        w.WriteObjectPath(agentPath);
        w.WriteString(capability);
        return Connection.CallMethodAsync(w.CreateMessage());
    }

    public Task RequestDefaultAgentAsync(string agentPath) =>
        DBusMarshal.CallWithPathAsync(Connection, BlueZNames.Service, BlueZNames.BluezPath, BlueZNames.AgentManager, "RequestDefaultAgent", agentPath);

    public Task UnregisterAgentAsync(string agentPath) =>
        DBusMarshal.CallWithPathAsync(Connection, BlueZNames.Service, BlueZNames.BluezPath, BlueZNames.AgentManager, "UnregisterAgent", agentPath);

    /// <summary>LEAdvertisingManager1.RegisterAdvertisement(o, a{sv}) on the adapter.</summary>
    public Task RegisterAdvertisementAsync(string adapterPath, string advertisementPath)
    {
        using var w = Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, adapterPath, BlueZNames.LEAdvertisingManager, "RegisterAdvertisement", "oa{sv}", MessageFlags.None);
        w.WriteObjectPath(advertisementPath);
        w.WriteDictionary(new Dictionary<string, VariantValue>());
        return Connection.CallMethodAsync(w.CreateMessage());
    }

    public Task UnregisterAdvertisementAsync(string adapterPath, string advertisementPath) =>
        DBusMarshal.CallWithPathAsync(Connection, BlueZNames.Service, adapterPath, BlueZNames.LEAdvertisingManager, "UnregisterAdvertisement", advertisementPath);

    /// <summary>Waits until <paramref name="condition"/> holds for the store (checked now and after every tree/property change).</summary>
    public async Task<bool> WaitForAsync(Func<BlueZObjectStore, bool> condition, TimeSpan timeout, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() { try { if (condition(Objects)) tcs.TrySetResult(true); } catch (Exception) { } }
        Action<string, string, IReadOnlyDictionary<string, VariantValue>, IReadOnlyList<string>> pc = (_, _, _, _) => Check();
        Action<string, IReadOnlyCollection<string>> ia = (_, _) => Check();
        PropertiesChanged += pc;
        InterfacesAdded += ia;
        try
        {
            Check();
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, CancellationToken.None)).ConfigureAwait(false);
            return done == tcs.Task && await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            PropertiesChanged -= pc;
            InterfacesAdded -= ia;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var w in _watches) w.Dispose();
        _watches.Clear();
        await Dispatcher.DisposeAsync().ConfigureAwait(false);
        if (_ownsConnection) Connection.Dispose();
    }
}

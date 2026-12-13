// NitroDrop.Linux: the AirDrop BLE wake-up advert through BlueZ (org.bluez.LEAdvertisingManager1). iPhones and Macs
// only start looking for AWDL peers when they hear it. Runs in the root helper (system bus, BlueZ policy allows root).
// Copyright (c) 2026 Nitrobyte.

using Nitro.Awdl.Ble;
using NitroDrop.Linux.Bus;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Radio;

public sealed class BlueZAdvertiser(Action<string> log) : IAsyncDisposable
{
    private const string Path = "/org/angoraos/nitrodrop/advert0";
    private const string AdvIface = "org.bluez.LEAdvertisement1";
    private DBusConnection? _bus;
    private string? _adapter;
    private byte[] _data = [];

    public bool Active { get; private set; }

    public async Task StartAsync(CancellationToken ct)
    {
        _adapter = FindAdapter() ?? throw new InvalidOperationException("no Bluetooth adapter");
        var bus = _bus = new DBusConnection(DBusAddress.System!);
        await bus.ConnectAsync().ConfigureAwait(false);
        _data = AirDropBleAdvert.Anonymous().ManufacturerData();

        var export = new DBusExport(Path, log)
            .Interface($$"""<interface name="{{AdvIface}}"><method name="Release"/><property name="Type" type="s" access="read"/><property name="ManufacturerData" type="a{qv}" access="read"/><property name="MinInterval" type="u" access="read"/><property name="MaxInterval" type="u" access="read"/></interface>""")
            .On(AdvIface, "Release", _ => { Active = false; log("BlueZ released the advert"); return null; })
            .Properties(AdvIface, () =>
            {
                var md = new Dict<ushort, VariantValue> { { AirDropBleAdvert.AppleCompanyId, VariantValue.Array(_data) } };
                return new Dictionary<string, VariantValue>
                {
                    ["Type"] = "broadcast",
                    ["ManufacturerData"] = md,
                    ["MinInterval"] = (uint)AirDropBleAdvert.IntervalMs,
                    ["MaxInterval"] = (uint)AirDropBleAdvert.IntervalMs,
                };
            });
        bus.AddMethodHandler(export);

        if (!await PoweredAsync(bus, _adapter))
            throw new InvalidOperationException($"Bluetooth adapter {_adapter} is off");

        MessageBuffer msg;
        using (var w = bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader("org.bluez", _adapter, "org.bluez.LEAdvertisingManager1", "RegisterAdvertisement", "oa{sv}", MessageFlags.None);
            w.WriteObjectPath(Path);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            msg = w.CreateMessage();
        }
        await bus.CallMethodAsync(msg).WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        Active = true;
        log($"BLE AirDrop advert on {_adapter}: 4c00 {Convert.ToHexString(_data)}");
    }

    private static async Task<bool> PoweredAsync(DBusConnection bus, string adapter)
    {
        MessageBuffer msg;
        using (var w = bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader("org.bluez", adapter, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
            w.WriteString("org.bluez.Adapter1");
            w.WriteString("Powered");
            msg = w.CreateMessage();
        }
        return await bus.CallMethodAsync(msg, (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetBool(), null).ConfigureAwait(false);
    }

    /// <summary>/org/bluez/hciN for the first adapter in sysfs.</summary>
    private static string? FindAdapter()
    {
        if (!Directory.Exists("/sys/class/bluetooth")) return null;
        var hci = Directory.EnumerateFileSystemEntries("/sys/class/bluetooth", "hci*").Select(System.IO.Path.GetFileName)
            .Where(n => n != null && !n.Contains(':')).OrderBy(n => n).FirstOrDefault();
        return hci == null ? null : "/org/bluez/" + hci;
    }

    public async ValueTask DisposeAsync()
    {
        var bus = _bus;
        _bus = null;
        if (bus == null) return;
        if (Active && _adapter != null)
        {
            try
            {
                MessageBuffer msg;
                using (var w = bus.GetMessageWriter())
                {
                    w.WriteMethodCallHeader("org.bluez", _adapter, "org.bluez.LEAdvertisingManager1", "UnregisterAdvertisement", "o", MessageFlags.None);
                    w.WriteObjectPath(Path);
                    msg = w.CreateMessage();
                }
                await bus.CallMethodAsync(msg).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is DBusErrorReplyException or DBusConnectionException or TimeoutException) { log($"unregister advert: {e.Message}"); }
            Active = false;
        }
        bus.Dispose();
    }
}

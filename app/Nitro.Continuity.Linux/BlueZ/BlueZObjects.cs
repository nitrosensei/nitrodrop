// Nitro.Continuity.Linux: typed view of the org.bluez object tree (Adapter1, Device1, GattService1, GattCharacteristic1).
// Copyright (c) 2026 Nitrobyte.

using System.Globalization;
using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux.BlueZ;

/// <summary>Bus names, interfaces and well-known paths from BlueZ's doc/org.bluez.*.rst (5.82).</summary>
public static class BlueZNames
{
    public const string Service = "org.bluez";
    public const string Root = "/";
    public const string BluezPath = "/org/bluez";

    public const string Adapter = "org.bluez.Adapter1";
    public const string Device = "org.bluez.Device1";
    public const string GattService = "org.bluez.GattService1";
    public const string GattCharacteristic = "org.bluez.GattCharacteristic1";
    public const string GattDescriptor = "org.bluez.GattDescriptor1";
    public const string AgentManager = "org.bluez.AgentManager1";
    public const string Agent = "org.bluez.Agent1";
    public const string ProfileManager = "org.bluez.ProfileManager1";
    public const string Profile = "org.bluez.Profile1";
    public const string LEAdvertisingManager = "org.bluez.LEAdvertisingManager1";
    public const string LEAdvertisement = "org.bluez.LEAdvertisement1";

    public const string ObjectManager = "org.freedesktop.DBus.ObjectManager";
    public const string Properties = "org.freedesktop.DBus.Properties";
    public const string Introspectable = "org.freedesktop.DBus.Introspectable";

    // org.bluez.Error.* names returned as D-Bus errors.
    public const string ErrorFailed = "org.bluez.Error.Failed";
    public const string ErrorNotPermitted = "org.bluez.Error.NotPermitted";
    public const string ErrorNotAuthorized = "org.bluez.Error.NotAuthorized";
    public const string ErrorInProgress = "org.bluez.Error.InProgress";
    public const string ErrorAlreadyExists = "org.bluez.Error.AlreadyExists";
    public const string ErrorAlreadyConnected = "org.bluez.Error.AlreadyConnected";
    public const string ErrorNotConnected = "org.bluez.Error.NotConnected";
    public const string ErrorNotReady = "org.bluez.Error.NotReady";
    public const string ErrorNotSupported = "org.bluez.Error.NotSupported";
    public const string ErrorDoesNotExist = "org.bluez.Error.DoesNotExist";
    public const string ErrorRejected = "org.bluez.Error.Rejected";
    public const string ErrorCanceled = "org.bluez.Error.Canceled";
    public const string ErrorAuthenticationFailed = "org.bluez.Error.AuthenticationFailed";
    public const string ErrorAuthenticationCanceled = "org.bluez.Error.AuthenticationCanceled";
    public const string ErrorAuthenticationRejected = "org.bluez.Error.AuthenticationRejected";
    public const string ErrorAuthenticationTimeout = "org.bluez.Error.AuthenticationTimeout";
    public const string ErrorConnectionAttemptFailed = "org.bluez.Error.ConnectionAttemptFailed";
}

/// <summary>"AA:BB:CC:DD:EE:FF" ⇄ 48-bit value ⇄ BlueZ device object path ("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF").</summary>
public static class BluetoothAddressText
{
    public static bool TryParse(string? text, out ulong address)
    {
        address = 0;
        if (text is null || text.Length != 17) return false;
        for (int i = 0; i < 6; i++)
        {
            if (i > 0 && text[i * 3 - 1] is not (':' or '_' or '-')) return false;
            if (!byte.TryParse(text.AsSpan(i * 3, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) return false;
            address = (address << 8) | b;
        }
        return true;
    }

    public static ulong Parse(string text) =>
        TryParse(text, out var a) ? a : throw new FormatException($"Not a Bluetooth address: '{text}'.");

    public static string Format(ulong address, char sep = ':') =>
        string.Join(sep, Enumerable.Range(0, 6).Select(i => ((address >> (8 * (5 - i))) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>BlueZ names device objects "{adapter}/dev_XX_XX_XX_XX_XX_XX" (src/device.c, upper-case hex).</summary>
    public static string DevicePath(string adapterPath, ulong address) => $"{adapterPath.TrimEnd('/')}/dev_{Format(address, '_')}";

    /// <summary>Extracts the address from a device path or any child path (service/char/descriptor objects).</summary>
    public static bool TryParseDevicePath(string path, out string adapterPath, out ulong address)
    {
        adapterPath = ""; address = 0;
        int i = path.IndexOf("/dev_", StringComparison.Ordinal);
        if (i < 0 || path.Length < i + 5 + 17) return false;
        if (!TryParse(path.Substring(i + 5, 17), out address)) return false;
        int end = i + 5 + 17;
        if (end != path.Length && path[end] != '/') return false;
        adapterPath = path[..i];
        return true;
    }

    /// <summary>The device object a GATT path belongs to: "/org/bluez/hci0/dev_X/service0010/char0011" → "/org/bluez/hci0/dev_X".</summary>
    public static string? DevicePathOf(string path) =>
        TryParseDevicePath(path, out var adapter, out var a) ? DevicePath(adapter, a) : null;
}

public sealed record BlueZAdapter(string Path, ulong Address, string? Name, string? Alias, bool Powered, bool Discovering, bool Discoverable);

/// <summary>org.bluez.Device1 properties we use (doc/org.bluez.Device.rst).</summary>
public sealed record BlueZDevice(
    string Path,
    string AdapterPath,
    ulong Address,
    string AddressType,
    string? Name,
    string? Alias,
    uint? Class,
    ushort? Appearance,
    string? Icon,
    string? Modalias,
    bool Paired,
    bool Bonded,
    bool Trusted,
    bool Blocked,
    bool Connected,
    bool ServicesResolved,
    short? Rssi,
    IReadOnlyList<Guid> Uuids,
    IReadOnlyDictionary<ushort, byte[]> ManufacturerData)
{
    public const ushort AppleCompanyId = 0x004C;

    public string DisplayName => Alias ?? Name ?? BluetoothAddressText.Format(Address);

    public bool HasUuid(Guid uuid) => Uuids.Contains(uuid);
    public bool HasUuid(ushort shortUuid) => Uuids.Any(u => Bluetooth.BluetoothUuids.ToShort(u) == shortUuid);

    /// <summary>Class of Device major class 0x02 = Phone (Assigned Numbers "Baseband" §2.8.2).</summary>
    public bool IsPhoneClass => Class is { } c && ((c >> 8) & 0x1F) == 0x02;

    /// <summary>Appearance category 0x001 (values 0x0040-0x007F) = Phone (Assigned Numbers §2.6).</summary>
    public bool IsPhoneAppearance => Appearance is { } a && (a >> 6) == 0x001;

    /// <summary>Apple: Modalias "bluetooth:v004C…" (DID record), "usb:v05AC…", or Apple manufacturer data in LE adverts.</summary>
    public bool IsApple =>
        Modalias?.StartsWith("bluetooth:v004C", StringComparison.OrdinalIgnoreCase) == true
        || Modalias?.StartsWith("usb:v05AC", StringComparison.OrdinalIgnoreCase) == true
        || ManufacturerData.ContainsKey(AppleCompanyId);

    /// <summary>
    /// An iPhone (or other Apple phone): Apple + phone class/appearance/icon, or an Apple device that serves the phone-side
    /// profiles (HFP AG 0x111F, PBAP PSE 0x112F, MAP MAS 0x1132, or ANCS). Name is only the last resort ("iPhone" is user-editable).
    /// </summary>
    public bool LooksLikeIphone
    {
        get
        {
            bool phone = IsPhoneClass || IsPhoneAppearance || Icon == "phone";
            bool phoneProfiles = HasUuid(Bluetooth.BluetoothUuids.HandsFreeAudioGateway) || HasUuid(Bluetooth.BluetoothUuids.PbapPse)
                                 || HasUuid(Bluetooth.BluetoothUuids.MapMas) || HasUuid(Ancs.AncsUuids.Service);
            if (IsApple) return phone || phoneProfiles;
            return phone && (DisplayName.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || HasUuid(Ancs.AncsUuids.Service));
        }
    }

    public Runtime.PhoneDevice ToPhoneDevice() => new(Path, DisplayName, Address, Paired || Bonded, Connected);
}

public sealed record BlueZGattService(string Path, string DevicePath, Guid Uuid, bool Primary);

public sealed record BlueZGattCharacteristic(string Path, string ServicePath, Guid Uuid, IReadOnlyList<string> Flags, bool Notifying)
{
    public bool CanNotify => Flags.Contains("notify") || Flags.Contains("indicate");
    public bool CanWriteWithResponse => Flags.Contains("write");
    public bool CanRead => Flags.Contains("read");
}

/// <summary>
/// Mirror of the bluetoothd object tree: filled from ObjectManager.GetManagedObjects and kept current with
/// InterfacesAdded / InterfacesRemoved / PropertiesChanged. Pure data (no D-Bus I/O) so it is unit-tested. Thread-safe.
/// </summary>
public sealed class BlueZObjectStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> _objects = new(StringComparer.Ordinal);

    public int Count { get { lock (_lock) return _objects.Count; } }

    public void Reset(IReadOnlyDictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> managedObjects)
    {
        lock (_lock)
        {
            _objects.Clear();
            foreach (var (path, ifaces) in managedObjects)
                _objects[path] = ifaces.ToDictionary(i => i.Key, i => new Dictionary<string, VariantValue>(i.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        }
    }

    public void InterfacesAdded(string path, IReadOnlyDictionary<string, Dictionary<string, VariantValue>> interfaces)
    {
        lock (_lock)
        {
            if (!_objects.TryGetValue(path, out var obj)) _objects[path] = obj = new(StringComparer.Ordinal);
            foreach (var (iface, props) in interfaces) obj[iface] = new Dictionary<string, VariantValue>(props, StringComparer.Ordinal);
        }
    }

    public void InterfacesRemoved(string path, IEnumerable<string> interfaces)
    {
        lock (_lock)
        {
            if (!_objects.TryGetValue(path, out var obj)) return;
            foreach (var i in interfaces) obj.Remove(i);
            if (obj.Count == 0) _objects.Remove(path);
        }
    }

    /// <summary>Applies org.freedesktop.DBus.Properties.PropertiesChanged. Returns false when the object/interface is unknown.</summary>
    public bool PropertiesChanged(string path, string iface, IReadOnlyDictionary<string, VariantValue> changed, IEnumerable<string> invalidated)
    {
        lock (_lock)
        {
            if (!_objects.TryGetValue(path, out var obj) || !obj.TryGetValue(iface, out var props)) return false;
            foreach (var (k, v) in changed) props[k] = v;
            foreach (var k in invalidated) props.Remove(k);
            return true;
        }
    }

    /// <summary>Deep copy of the whole tree (path → interface → properties).</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> Export()
    {
        lock (_lock)
            return _objects.ToDictionary(o => o.Key,
                o => o.Value.ToDictionary(i => i.Key, i => new Dictionary<string, VariantValue>(i.Value, StringComparer.Ordinal), StringComparer.Ordinal),
                StringComparer.Ordinal);
    }

    public bool Has(string path, string iface) { lock (_lock) return _objects.TryGetValue(path, out var o) && o.ContainsKey(iface); }

    public IReadOnlyList<BlueZAdapter> Adapters => Select(BlueZNames.Adapter, ToAdapter);
    public IReadOnlyList<BlueZDevice> Devices => Select(BlueZNames.Device, ToDevice);
    public IReadOnlyList<BlueZGattService> GattServices => Select(BlueZNames.GattService, ToService);
    public IReadOnlyList<BlueZGattCharacteristic> GattCharacteristics => Select(BlueZNames.GattCharacteristic, ToCharacteristic);

    public BlueZDevice? GetDevice(string path) => Get(path, BlueZNames.Device, ToDevice);
    public BlueZAdapter? GetAdapter(string path) => Get(path, BlueZNames.Adapter, ToAdapter);

    public BlueZDevice? FindDevice(ulong address) => Devices.FirstOrDefault(d => d.Address == address);

    /// <summary>The (first) primary service with <paramref name="uuid"/> that belongs to <paramref name="devicePath"/>.</summary>
    public BlueZGattService? FindGattService(string devicePath, Guid uuid) =>
        GattServices.Where(s => s.DevicePath == devicePath && s.Uuid == uuid).OrderBy(s => s.Path, StringComparer.Ordinal).FirstOrDefault();

    public BlueZGattCharacteristic? FindCharacteristic(string servicePath, Guid uuid) =>
        GattCharacteristics.FirstOrDefault(c => c.ServicePath == servicePath && c.Uuid == uuid);

    /// <summary>Default adapter: the powered one with the lowest hciN (BlueZ's own default selection rule), else the first.</summary>
    public BlueZAdapter? DefaultAdapter =>
        Adapters.OrderByDescending(a => a.Powered).ThenBy(a => a.Path.Length).ThenBy(a => a.Path, StringComparer.Ordinal).FirstOrDefault();

    private List<T> Select<T>(string iface, Func<string, IReadOnlyDictionary<string, VariantValue>, T?> map) where T : class
    {
        lock (_lock)
            return _objects.Where(o => o.Value.ContainsKey(iface)).Select(o => map(o.Key, o.Value[iface])).OfType<T>().ToList();
    }

    private T? Get<T>(string path, string iface, Func<string, IReadOnlyDictionary<string, VariantValue>, T?> map) where T : class
    {
        lock (_lock)
            return _objects.TryGetValue(path, out var o) && o.TryGetValue(iface, out var p) ? map(path, p) : null;
    }

    // ---- property mapping (pure; public for tests) ----

    public static BlueZAdapter? ToAdapter(string path, IReadOnlyDictionary<string, VariantValue> p) =>
        new(path, BluetoothAddressText.TryParse(Str(p, "Address"), out var a) ? a : 0, Str(p, "Name"), Str(p, "Alias"),
            Bool(p, "Powered"), Bool(p, "Discovering"), Bool(p, "Discoverable"));

    public static BlueZDevice? ToDevice(string path, IReadOnlyDictionary<string, VariantValue> p)
    {
        if (!BluetoothAddressText.TryParse(Str(p, "Address"), out var addr)) return null;
        var adapter = p.TryGetValue("Adapter", out var ad) && ad.Type == VariantValueType.ObjectPath
            ? ad.GetObjectPathAsString()
            : BluetoothAddressText.TryParseDevicePath(path, out var ap, out _) ? ap : "";
        return new BlueZDevice(path, adapter, addr, Str(p, "AddressType") ?? "public", Str(p, "Name"), Str(p, "Alias"),
            p.TryGetValue("Class", out var c) && c.Type == VariantValueType.UInt32 ? c.GetUInt32() : null,
            p.TryGetValue("Appearance", out var ap2) && ap2.Type == VariantValueType.UInt16 ? ap2.GetUInt16() : null,
            Str(p, "Icon"), Str(p, "Modalias"),
            Bool(p, "Paired"), Bool(p, "Bonded"), Bool(p, "Trusted"), Bool(p, "Blocked"), Bool(p, "Connected"), Bool(p, "ServicesResolved"),
            p.TryGetValue("RSSI", out var r) && r.Type == VariantValueType.Int16 ? r.GetInt16() : null,
            Uuids(p, "UUIDs"), ManufacturerData(p));
    }

    public static BlueZGattService? ToService(string path, IReadOnlyDictionary<string, VariantValue> p)
    {
        if (!Guid.TryParse(Str(p, "UUID"), out var uuid)) return null;
        string device = p.TryGetValue("Device", out var d) && d.Type == VariantValueType.ObjectPath ? d.GetObjectPathAsString()
            : BluetoothAddressText.DevicePathOf(path) ?? "";
        return new(path, device, uuid, Bool(p, "Primary"));
    }

    public static BlueZGattCharacteristic? ToCharacteristic(string path, IReadOnlyDictionary<string, VariantValue> p)
    {
        if (!Guid.TryParse(Str(p, "UUID"), out var uuid)) return null;
        string service = p.TryGetValue("Service", out var s) && s.Type == VariantValueType.ObjectPath ? s.GetObjectPathAsString()
            : path[..Math.Max(0, path.LastIndexOf('/'))];
        var flags = p.TryGetValue("Flags", out var f) && f.Type == VariantValueType.Array && f.ItemType == VariantValueType.String
            ? f.GetArray<string>() : [];
        return new(path, service, uuid, flags, Bool(p, "Notifying"));
    }

    /// <summary>GattCharacteristic1.Value ("ay") from a PropertiesChanged dictionary, or null when absent.</summary>
    public static byte[]? Value(IReadOnlyDictionary<string, VariantValue> p) =>
        p.TryGetValue("Value", out var v) && v.Type == VariantValueType.Array && v.ItemType == VariantValueType.Byte ? v.GetArray<byte>() : null;

    public static string? Str(IReadOnlyDictionary<string, VariantValue> p, string key) =>
        p.TryGetValue(key, out var v) && v.Type == VariantValueType.String ? v.GetString() : null;

    public static bool Bool(IReadOnlyDictionary<string, VariantValue> p, string key) =>
        p.TryGetValue(key, out var v) && v.Type == VariantValueType.Bool && v.GetBool();

    private static Guid[] Uuids(IReadOnlyDictionary<string, VariantValue> p, string key)
    {
        if (!p.TryGetValue(key, out var v) || v.Type != VariantValueType.Array || v.ItemType != VariantValueType.String) return [];
        return v.GetArray<string>().Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray();
    }

    /// <summary>ManufacturerData is a{qv} with each value an "ay".</summary>
    private static Dictionary<ushort, byte[]> ManufacturerData(IReadOnlyDictionary<string, VariantValue> p)
    {
        var result = new Dictionary<ushort, byte[]>();
        if (!p.TryGetValue("ManufacturerData", out var v) || v.Type != VariantValueType.Dictionary) return result;
        for (int i = 0; i < v.Count; i++)
        {
            var (k, val) = v.GetDictionaryEntry(i);
            if (k.Type != VariantValueType.UInt16) continue;
            if (val.Type == VariantValueType.Variant) val = val.GetVariantValue();
            if (val.Type == VariantValueType.Array && val.ItemType == VariantValueType.Byte) result[k.GetUInt16()] = val.GetArray<byte>();
        }
        return result;
    }
}

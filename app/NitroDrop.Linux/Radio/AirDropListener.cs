// NitroDrop.Linux: hears the BLE advert an iPhone/Mac sends while its AirDrop sheet is open, so "Herkes (10 dakika)" can
// leave the Wi-Fi card on the internet until someone nearby really wants to send. Session side: StartDiscovery is allowed
// for the logged-in user, and closing the bus connection ends the scan.
// Copyright (c) 2026 Nitrobyte.

using Nitro.Awdl.Ble;
using Nitro.Continuity.Linux.BlueZ;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Radio;

public sealed class AirDropListener(Action heard, Action<string> log) : IAsyncDisposable
{
    /// <summary>AirDrop is used at arm's length; a neighbour's phone behind a wall must not take our Wi-Fi down.</summary>
    public const int MinRssi = -72;

    private BlueZClient? _bluez;
    private volatile bool _present;

    /// <summary>False when bluetoothd went away: the caller falls back to keeping the link up.</summary>
    public bool Listening => _bluez != null && _present;

    public async Task<bool> StartAsync(CancellationToken ct)
    {
        try
        {
            var c = _bluez = await BlueZClient.ConnectAsync(ct: ct).WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            var adapter = c.Objects.Adapters.FirstOrDefault(a => a.Powered)?.Path ?? throw new InvalidOperationException("Bluetooth is off");
            c.PropertiesChanged += (path, iface, changed, _) =>
            {
                if (iface == BlueZNames.Adapter && path == adapter && changed.TryGetValue("Powered", out var p) && !p.GetBool()) _present = false;
                // Only fresh data counts: the stored advert outlives the sheet that sent it.
                if (iface == BlueZNames.Device && changed.ContainsKey("ManufacturerData")) Look(c, path);
            };
            c.InterfacesAdded += (path, ifaces) => { if (ifaces.Contains(BlueZNames.Device)) Look(c, path); };
            c.ServiceAvailabilityChanged += up => { if (!up) _present = false; };
            await SetFilterAsync(c, adapter).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            await c.StartDiscoveryAsync(adapter).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            _present = true;
            log("listening for nearby AirDrop senders (Wi-Fi stays on the internet)");
            return true;
        }
        catch (Exception e) when (e is DBusErrorReplyException or DBusConnectionException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            log($"cannot listen for AirDrop senders: {e.Message}");
            await DisposeAsync().ConfigureAwait(false);
            return false;
        }
    }

    private static Task SetFilterAsync(BlueZClient c, string adapter)
    {
        using var w = c.Connection.GetMessageWriter();
        w.WriteMethodCallHeader(BlueZNames.Service, adapter, BlueZNames.Adapter, "SetDiscoveryFilter", "a{sv}", MessageFlags.None);
        w.WriteDictionary(new Dictionary<string, VariantValue> { ["Transport"] = "le", ["DuplicateData"] = true });
        return c.Connection.CallMethodAsync(w.CreateMessage());
    }

    private void Look(BlueZClient c, string path)
    {
        if (c.Objects.GetDevice(path) is { } d && d.ManufacturerData.TryGetValue(AirDropBleAdvert.AppleCompanyId, out var data) &&
            IsSender(data, d.Rssi ?? 0)) heard();
    }

    /// <summary>Apple's data is a chain of type-length-value items; AirDrop (0x05, 18 bytes) may follow others.</summary>
    public static bool IsSender(ReadOnlySpan<byte> data, int rssi)
    {
        if (rssi != 0 && rssi < MinRssi) return false;
        while (data.Length >= 2)
        {
            int len = data[1];
            if (data[0] == AirDropBleAdvert.AirDropType && len == 0x12 && data.Length >= 2 + len) return true;
            if (data.Length < 2 + len) return false;
            data = data[(2 + len)..];
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        _present = false;
        var c = _bluez;
        _bluez = null;
        if (c != null) await c.DisposeAsync().ConfigureAwait(false);
    }
}

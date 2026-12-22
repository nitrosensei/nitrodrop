// NitroDrop.Linux: the privileged radio stack — Wi-Fi card in monitor mode (owly's Linux setup), the "awdl0" TUN
// interface, the AWDL node between them, and the BLE wake-up advert. Runs only inside the root helper
// (angora-drop radyo), one client at a time; StopAsync puts the card back exactly as it was. Copyright (c) 2026 Nitrobyte.
//
// Card setup per AwdlRadioMode (docs/linux.md):
//   ActiveMonitor   (mt7925e and other mac80211 drivers with "active monitor"): an extra monitor vif "ndmon0" with
//                   flags active, our AWDL MAC on it → hardware ACKs unicast to us; RX + TX (radiotap) on ndmon0.
//   IbssPlusMonitor (iwlwifi): the card's own netdev becomes IBSS on channel 6 with our MAC, joined to the fixed AWDL
//                   BSSID 00:25:00:ff:94:73 → the firmware ACKs frames to our MAC; a plain monitor vif "ndmon0"
//                   carries RX/TX. Same trick owly uses.
// Either way the card is taken from NetworkManager for the session (Wi-Fi internet drops while it is on, as with
// owly / OpenDrop on these cards) and handed back on stop.

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Nitro.Awdl;
using Nitro.Awdl.Host;
using Nitro.Awdl.Ipc;
using Nitro.Awdl.Linux;

namespace NitroDrop.Linux.Radio;

public sealed class LinuxAwdlRadioStack : IRadioStack
{
    public const string MonitorName = "ndmon0";
    public const string TunName = LinuxRadio.InterfaceName;
    private static readonly MacAddr AwdlBssid = Awdl.Bssid;
    private static readonly TimeSpan InterfaceUpTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<IReadOnlyList<AwdlCapability>> _detect;
    private Action<string> _log = _ => { };
    private AwdlCapability? _cap;
    private CardState? _saved;
    private PacketSocketRadio? _radio;
    private TunPacketSink? _sink;
    private AwdlHost? _host;
    private CancellationTokenSource? _bleStop;
    private Task _bleTask = Task.CompletedTask;
    private Timer? _statsTimer;
    private ulong _statsSeen;

    /// <summary>What the card looked like before we took it (restored on stop).</summary>
    private sealed record CardState(string Dev, string Mac, string Type, bool WasUp, bool NmManaged, string? Ipv6Disabled);

    public LinuxAwdlRadioStack(Func<IReadOnlyList<AwdlCapability>>? detect = null) =>
        _detect = detect ?? (() => WifiCapabilities.Detect());

    public async Task StartAsync(RadioMessage start, Action<RadioStatus> report, Action<string> log, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _log = log;
            if (_host != null) { report(Ready()); return; }
            var cap = _cap = Pick(_detect(), log);
            if (RfKilled()) throw new RadioStackException(RadioFailureKind.RfKill, "Wi-Fi is blocked (rfkill)");

            var mac = StableMac();
            log($"card {cap.Phy.Name} ({cap.NetDevice}, {cap.Driver}), mode {cap.Mode}, channel {cap.Channel}, AWDL MAC {mac}");
            try { await SetUpCardAsync(cap, mac, ct); }
            catch (Exception e) when (e is not OperationCanceledException and not RadioStackException)
            {
                throw new RadioStackException(RadioFailureKind.Radio, e.Message, e);
            }

            var channel = new Channel((byte)cap.Channel);
            try
            {
                _radio = PacketSocketRadio.Open(new PacketSocketRadioOptions
                {
                    Interface = MonitorName,
                    Address = mac,
                    Channel = channel,
                    Retune = cap.Mode == AwdlRadioMode.ActiveMonitor
                        ? (c, t) => RunAsync("iw", ["dev", MonitorName, "set", "channel", c.Number.ToString()], t)
                        : null,
                    Log = log,
                });
            }
            catch (UnauthorizedAccessException e) { throw new RadioStackException(RadioFailureKind.AccessDenied, e.Message, e); }
            catch (IOException e) { throw new RadioStackException(RadioFailureKind.Radio, e.Message, e); }

            try
            {
                _sink = TunPacketSink.Create(TunName, log);
                await ConfigureTunAsync(mac, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw new RadioStackException(RadioFailureKind.Network, e.Message, e);
            }

            var host = _host = new AwdlHost(new AwdlConfig
            {
                Addr = mac,
                Name = string.IsNullOrWhiteSpace(start.Name) ? Environment.MachineName : start.Name!,
                Radio = new RadioConstraints(channel, Presence.Fixed),
            }, _radio, _sink, new AwdlHostOptions
            {
                Log = log,
                Mmcss = false,
                HighResolutionTimer = false,
                SpinUs = 200,   // Linux timer slack: spin the last 200 µs before a slot edge (PreciseWaiter falls back to ms waits)
                UseRxTimestamps = true,
            });
            host.PeerUp += _ => report(Ready());
            host.PeerDown += _ => report(Ready());
            host.Failed += e => report(RadioStatus.Failed(RadioFailureKind.Radio, e.Message));
            try { await host.StartAsync().WaitAsync(ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new RadioStackException(RadioFailureKind.Radio, e.Message, e);
            }
            await WaitTunUpAsync(mac.LinkLocal(), ct);

            // Wake-up advert for iPhones/Macs (they only look for AWDL peers after a BLE AirDrop advert).
            // In the background: a slow bluetoothd once held the whole link back for 10 s.
            _bleStop = new CancellationTokenSource();
            _bleTask = AdvertiseAsync(_bleStop.Token);
            log($"ready: {TunName} {mac.LinkLocal()}");
            _statsSeen = 0;
            _statsTimer = new Timer(_ => LogStats(final: false), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            report(Ready());
        }
        catch
        {
            await TearDownAsync();
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Keeps the wake-up advert registered until canceled; tries again on a fresh connection when BlueZ does not answer.</summary>
    private async Task AdvertiseAsync(CancellationToken ct)
    {
        for (int attempt = 1; !ct.IsCancellationRequested; attempt++)
        {
            await using var ble = new BlueZAdvertiser(_log);
            try
            {
                await ble.StartAsync(ct).ConfigureAwait(false);
                while (ble.Active) await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                _log($"BLE advert attempt {attempt}: {e.Message} (Apple devices still find us while their share sheet is open)");
            }
            try { await Task.Delay(attempt < 4 ? 1500 : 10_000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Best card: a known-good owly driver first, then any capable one. Throws Unsupported with the Turkish reason.</summary>
    internal static AwdlCapability Pick(IReadOnlyList<AwdlCapability> cards, Action<string> log)
    {
        foreach (var c in cards) log($"{c.Phy.Name}: {c.Driver ?? "?"} → {c.Mode}{(c.Reason != null ? " (" + c.Reason + ")" : "")}");
        var ok = cards.Where(c => c.Mode != AwdlRadioMode.None && c.NetDevice != null)
            .OrderByDescending(c => c.KnownGood).ThenBy(c => c.Mode == AwdlRadioMode.ActiveMonitor ? 0 : 1).FirstOrDefault();
        if (ok != null) return ok;
        if (cards.Count == 0) throw new RadioStackException(RadioFailureKind.Unsupported, "Bu bilgisayarda Wi-Fi kartı bulunamadı.");
        throw new RadioStackException(RadioFailureKind.Unsupported, cards.First().Reason ?? "Bu Wi-Fi kartı AirDrop için gereken izleme kipini desteklemiyor.");
    }

    /// <summary>
    /// A locally administered, unicast MAC derived from /etc/machine-id: stable across sessions (iPhones remember AWDL
    /// peers by address), unique per machine, and not the card's burned-in address.
    /// </summary>
    internal static MacAddr StableMac(string? machineId = null)
    {
        machineId ??= File.Exists("/etc/machine-id") ? File.ReadAllText("/etc/machine-id").Trim() : Environment.MachineName;
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("nitrodrop-awdl:" + machineId));
        h[0] = (byte)((h[0] & 0xFC) | 0x02);
        return new MacAddr(h.AsSpan(0, 6));
    }

    private static bool RfKilled()
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories("/sys/class/rfkill"))
            {
                if (File.ReadAllText(Path.Combine(d, "type")).Trim() != "wlan") continue;
                if (File.ReadAllText(Path.Combine(d, "soft")).Trim() == "1" || File.ReadAllText(Path.Combine(d, "hard")).Trim() == "1") return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private async Task SetUpCardAsync(AwdlCapability cap, MacAddr mac, CancellationToken ct)
    {
        var dev = cap.NetDevice!;
        var oldMac = (await File.ReadAllTextAsync($"/sys/class/net/{dev}/address", ct)).Trim();
        var wasUp = (await File.ReadAllTextAsync($"/sys/class/net/{dev}/operstate", ct)).Trim() != "down"
                    || ((Convert.ToInt32((await File.ReadAllTextAsync($"/sys/class/net/{dev}/flags", ct)).Trim(), 16) & 1) != 0);
        var type = await IwTypeAsync(dev, ct) ?? "managed";
        bool nm = await NmManagedAsync(dev, ct);
        var v6 = $"/proc/sys/net/ipv6/conf/{dev}/disable_ipv6";
        string? oldV6 = File.Exists(v6) ? (await File.ReadAllTextAsync(v6, ct)).Trim() : null;
        _saved = new CardState(dev, oldMac, type, wasUp, nm, oldV6);

        if (nm) await RunAsync("nmcli", ["device", "set", dev, "managed", "no"], ct, check: false);
        await RunAsync("ip", ["link", "set", dev, "down"], ct);
        await DeleteIfExistsAsync(MonitorName, ct);

        if (cap.Mode == AwdlRadioMode.ActiveMonitor)
        {
            await RunAsync("iw", ["phy", cap.Phy.Name, "interface", "add", MonitorName, "type", "monitor", "flags", "active"], ct);
            await RunAsync("ip", ["link", "set", MonitorName, "address", mac.ToString()], ct);
            await TryWriteAsync($"/proc/sys/net/ipv6/conf/{MonitorName}/disable_ipv6", "1", ct);
            await RunAsync("ip", ["link", "set", MonitorName, "up"], ct);
            await RunAsync("iw", ["dev", MonitorName, "set", "channel", cap.Channel.ToString()], ct);
        }
        else
        {
            // owly's iwlwifi profile (crates/owly-radio/src/injection/setup.rs): the station becomes an HT20 IBSS cell on
            // the AWDL BSSID with our MAC — the firmware then ACKs unicast to us (a monitor alone never ACKs on Intel) and
            // passes AWDL frames up (it does not while associated, hence "exclusive"); IPv6 off on the cell so the kernel
            // sends nothing of its own; a plain monitor vif with the same MAC carries raw RX/TX.
            int freq = cap.Phy.Channels.First(c => c.Number == cap.Channel).FreqMhz;
            await RunAsync("iw", ["dev", dev, "set", "type", "ibss"], ct);
            await RunAsync("ip", ["link", "set", dev, "address", mac.ToString()], ct);
            if (oldV6 != null) await TryWriteAsync(v6, "1", ct);
            await RunAsync("ip", ["link", "set", dev, "up"], ct);
            await RunAsync("iw", ["dev", dev, "set", "power_save", "off"], ct, check: false);
            // HT20 is required: iPhones send AWDL unicast at HT rates, which a legacy (NOHT) cell neither receives nor ACKs.
            // Beacon interval 10000 TU (the maximum): the cell exists for the ACK path, its beacons are just noise.
            string[] join = ["dev", dev, "ibss", "join", "awdl", freq.ToString(), "HT20", "fixed-freq", AwdlBssid.ToString(), "beacon-interval", "10000"];
            if (await RunAsync("iw", join, ct, check: false) == null)
                await RunAsync("iw", join[..^2], ct);   // older iw without beacon-interval
            await RunAsync("iw", ["phy", cap.Phy.Name, "interface", "add", MonitorName, "type", "monitor"], ct);
            await RunAsync("ip", ["link", "set", MonitorName, "address", mac.ToString()], ct, check: false);
            await TryWriteAsync($"/proc/sys/net/ipv6/conf/{MonitorName}/disable_ipv6", "1", ct);
            await RunAsync("ip", ["link", "set", MonitorName, "up"], ct);
            // mac80211 scans the channel once before it creates the cell (owly waits up to 10 s).
            await WaitJoinedAsync(dev, ct);
        }
    }

    private async Task WaitJoinedAsync(string dev, CancellationToken ct)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(12);
        while (DateTime.UtcNow < until)
        {
            var o = await RunAsync("iw", ["dev", dev, "link"], ct, check: false);
            if (o != null && o.Contains("Joined IBSS", StringComparison.OrdinalIgnoreCase)) { _log($"{dev}: IBSS cell up"); return; }
            await Task.Delay(500, ct);
        }
        _log($"{dev}: IBSS cell not reported joined after 12 s; continuing (frames may still flow)");
    }

    private static async Task TryWriteAsync(string path, string value, CancellationToken ct)
    {
        try { if (File.Exists(path)) await File.WriteAllTextAsync(path, value, ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private async Task ConfigureTunAsync(MacAddr mac, CancellationToken ct)
    {
        // Link-local only, from our AWDL MAC (EUI-64) — exactly what peers derive for us; no SLAAC, no DAD.
        await WriteSysctlAsync($"/proc/sys/net/ipv6/conf/{TunName}/addr_gen_mode", "1", ct);
        await WriteSysctlAsync($"/proc/sys/net/ipv6/conf/{TunName}/accept_dad", "0", ct);
        await WriteSysctlAsync($"/proc/sys/net/ipv6/conf/{TunName}/accept_ra", "0", ct);
        await RunAsync("ip", ["link", "set", TunName, "mtu", "1450"], ct);
        await RunAsync("ip", ["-6", "addr", "add", $"{mac.LinkLocal()}/64", "dev", TunName, "nodad"], ct);
        await RunAsync("ip", ["link", "set", TunName, "up", "multicast", "on"], ct);
        // Keep NetworkManager away from it.
        await RunAsync("nmcli", ["device", "set", TunName, "managed", "no"], ct, check: false);
    }

    private static async Task WaitTunUpAsync(IPAddress linkLocal, CancellationToken ct)
    {
        var until = DateTime.UtcNow + InterfaceUpTimeout;
        while (true)
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == TunName);
            if (nic != null && nic.GetIPProperties().UnicastAddresses.Any(u => new IPAddress(u.Address.GetAddressBytes()).Equals(linkLocal)))
                return;
            if (DateTime.UtcNow > until)
                throw new RadioStackException(RadioFailureKind.Network, $"{TunName} did not come up with {linkLocal}");
            await Task.Delay(200, ct);
        }
    }

    /// <summary>
    /// Link counters for the journal, only while data flows: they tell a radio that hears nothing (rx_data stands still)
    /// from a phone that waits for our answers (tx refused / expired) when a transfer hangs.
    /// </summary>
    private void LogStats(bool final)
    {
        if (_host?.Stats is not { } s || _radio is not { } radio || _sink is not { } sink) return;
        ulong data = s.Node.RxData + s.Node.TxUnicast;
        if (!final && data == _statsSeen) return;
        _statsSeen = data;
        _log($"stats: {s.Node} | radio {radio.Stats} full {s.RadioFull} gave_up {s.GaveUp} late_max {s.TimerLateMaxUs} us | tun in {sink.Delivered} out {sink.ReadPackets}");
    }

    private RadioStatus Ready()
    {
        var radio = _radio;
        var host = _host;
        if (radio == null || host == null) return RadioStatus.Stopped();
        if (host.Failure is { } f) return RadioStatus.Failed(RadioFailureKind.Radio, f.Message);
        return new RadioStatus
        {
            State = RadioState.Ready,
            Channel = radio.Channel.Number,
            Peers = host.Peers.Select(p => new RadioPeer(p.Mac.ToString(), p.Name, p.Rssi)).ToList(),
            Interface = TunName,
            InterfaceIndex = (int)LinuxNative.if_nametoindex(TunName),
            Mac = radio.Address.ToString(),
            Address = radio.Address.LinkLocal().ToString(),
        };
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await TearDownAsync(); }
        finally { _gate.Release(); }
    }

    /// <summary>BLE off, AWDL off, TUN closed (it disappears), monitor vif deleted, card restored and given back to NM.</summary>
    private async Task TearDownAsync()
    {
        if (_statsTimer is { } timer) { _statsTimer = null; await timer.DisposeAsync(); LogStats(final: true); }
        if (_bleStop is { } bs) { _bleStop = null; bs.Cancel(); await _bleTask; bs.Dispose(); }
        if (_host is { } host) { _host = null; await host.DisposeAsync(); }
        if (_sink is { } sink) { _sink = null; sink.Dispose(); }
        if (_radio is { } radio) { _radio = null; await radio.DisposeAsync(); }
        if (_saved is { } s)
        {
            _saved = null;
            using var t = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await DeleteIfExistsAsync(MonitorName, t.Token);
            await RunAsync("iw", ["dev", s.Dev, "ibss", "leave"], t.Token, check: false);
            await RunAsync("ip", ["link", "set", s.Dev, "down"], t.Token, check: false);
            await RunAsync("iw", ["dev", s.Dev, "set", "type", s.Type], t.Token, check: false);
            await RunAsync("ip", ["link", "set", s.Dev, "address", s.Mac], t.Token, check: false);
            if (s.Ipv6Disabled != null) await TryWriteAsync($"/proc/sys/net/ipv6/conf/{s.Dev}/disable_ipv6", s.Ipv6Disabled, t.Token);
            if (s.WasUp) await RunAsync("ip", ["link", "set", s.Dev, "up"], t.Token, check: false);
            if (s.NmManaged) await RunAsync("nmcli", ["device", "set", s.Dev, "managed", "yes"], t.Token, check: false);
            // Kart IBSS/izleme kipinden dönünce NetworkManager'ın ağ listesi boş kalır ("ağ bulamıyor"): hemen yeniden tara
            if (s.NmManaged) await RunAsync("nmcli", ["device", "wifi", "rescan", "ifname", s.Dev], t.Token, check: false);
            _log($"card {s.Dev} restored ({s.Type}, {s.Mac})");
        }
    }

    private async Task DeleteIfExistsAsync(string iface, CancellationToken ct)
    {
        if (Directory.Exists($"/sys/class/net/{iface}")) await RunAsync("iw", ["dev", iface, "del"], ct, check: false);
    }

    private static async Task WriteSysctlAsync(string path, string value, CancellationToken ct)
    {
        try { await File.WriteAllTextAsync(path, value, ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException($"{path}: {e.Message}", e); }
    }

    private async Task<string?> IwTypeAsync(string dev, CancellationToken ct)
    {
        var o = await RunAsync("iw", ["dev", dev, "info"], ct, check: false);
        return o?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("type ", StringComparison.Ordinal))?[5..].Trim() switch
        {
            "managed" => "managed", "IBSS" => "ibss", "monitor" => "monitor", "mesh point" => "mesh", "AP" => "__ap", _ => null,
        } is { } t && t != "__ap" ? t : "managed";
    }

    private async Task<bool> NmManagedAsync(string dev, CancellationToken ct)
    {
        var o = await RunAsync("nmcli", ["-t", "-f", "GENERAL.STATE", "device", "show", dev], ct, check: false);
        return o != null && !o.Contains("unmanaged", StringComparison.OrdinalIgnoreCase) && o.Contains(':');
    }

    /// <summary>Runs a tool; <paramref name="check"/> throws on non-zero exit with its stderr. Returns stdout (null if it could not run).</summary>
    private async Task<string?> RunAsync(string exe, string[] args, CancellationToken ct, bool check = true)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception e)
        {
            if (check) throw new InvalidOperationException($"{exe}: {e.Message}", e);
            return null;
        }
        using (p)
        {
            var o = p.StandardOutput.ReadToEndAsync(ct);
            var err = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var line = $"{exe} {string.Join(' ', args)}";
            if (p.ExitCode != 0)
            {
                var msg = (await err).Trim();
                _log($"{line} → {p.ExitCode} {msg}");
                if (check) throw new InvalidOperationException($"{line}: {msg}");
                return null;
            }
            return await o;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _gate.Dispose();
    }
}

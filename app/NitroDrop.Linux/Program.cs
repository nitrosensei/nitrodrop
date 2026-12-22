// NitroDrop.Linux: angora-drop — NitroDrop for AngoraOS (and any systemd Linux desktop). Copyright (c) 2026 Nitrobyte.
//
//   angora-drop [oturum]        session daemon (systemd user unit angora-drop.service, D-Bus org.angoraos.NitroDrop)
//   angora-drop radyo           privileged Wi-Fi helper for the iPhone/Mac link (system unit, socket activated)
//   angora-drop yetenek         prints what this computer's Wi-Fi card can do for the iPhone/Mac link, then exits
//   angora-drop doktor [--liste] plain-Turkish check of this computer (Wi-Fi card, Bluetooth, services, network) /
//                               the list of Wi-Fi cards that can talk to iPhones directly
//
// Options (session): --veri DIR (state), --ayarlar FILE (ayarlar.json), --klasor DIR (received files), --ad NAME,
//   --port N (AirDrop, default 8770), --senkron-port N (default 8771), --mdns-port N (default 5353),
//   --esler FILE (pairing export), --radyo-soket PATH, --oturumsuz (no D-Bus: logs only, for tests),
//   --telefonsuz (no phone link / Continuity)
// Options (radyo): --soket PATH (when not socket activated), --polkitsiz (tests only, as root)

using NitroDrop.Linux.Bus;
using NitroDrop.Linux.Daemon;
using NitroDrop.Linux.Radio;
using Nitro.Awdl.Linux;
using Tmds.DBus.Protocol;

// Without this an unknown option such as --help quietly started a second session daemon.
if (args.Any(a => a is "--help" or "-h" or "--yardim"))
{
    Console.WriteLine("angora-drop [oturum | radyo | yetenek | doktor [--liste]]\n" +
        "  oturum   oturum hizmeti (varsayılan; systemctl --user ... angora-drop)\n" +
        "  radyo    iPhone/Mac bağlantısının Wi-Fi yardımcısı (sistem hizmeti)\n" +
        "  yetenek  bu bilgisayarın Wi-Fi kartının neyi desteklediği\n" +
        "  doktor   kart, Bluetooth, hizmet ve ağ denetimi");
    return 0;
}

// iw lives in /usr/sbin, which a normal user's PATH does not have on Debian: "doktor" then said there was no Wi-Fi card.
Environment.SetEnvironmentVariable("PATH", (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin") + ":/usr/sbin:/sbin");

var role = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "oturum";
string? Opt(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
bool Flag(string name) => args.Contains(name);
int? IntOpt(string name) => int.TryParse(Opt(name), out var v) ? v : null;
void Log(string m) => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m}");

var stop = new CancellationTokenSource();   // never disposed: ProcessExit may fire after Main returns
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();
// Kept in a variable: an unreferenced registration is garbage collected, and SIGTERM then kills us without a goodbye.
using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });

switch (role)
{
    case "yetenek":
    {
        var caps = WifiCapabilities.Detect(Log);
        if (caps.Count == 0) { Console.WriteLine("Bu bilgisayarda Wi-Fi kartı bulunamadı."); return 1; }
        foreach (var c in caps)
            Console.WriteLine($"{c.Phy.Name}\t{c.NetDevice ?? "-"}\t{c.Driver ?? "-"}\t{c.Mode}\tkanal {c.Channel}\t{(c.KnownGood ? "denenmiş" : "denenmemiş")}\t{c.Reason ?? "uygun"}");
        return caps.Any(c => c.Mode != AwdlRadioMode.None) ? 0 : 2;
    }
    case "doktor":
        return NitroDrop.Linux.Doctor.Run(Flag("--liste"));
    case "radyo":
        return await RadioHelper.RunAsync(Opt("--soket") ?? "/run/angora-drop/radyo.sock", Flag("--polkitsiz"), Log, stop.Token);
    case "oturum":
        break;
    default:
        Console.Error.WriteLine($"bilinmeyen kip: {role} (oturum | radyo | yetenek | doktor)");
        return 64;
}

var o = new DropOptions
{
    StateDir = Opt("--veri") ?? LinuxHost.StateFolder(),
    SettingsPath = Opt("--ayarlar") ?? Path.Combine(LinuxHost.AngoraConfigFolder(), "ayarlar.json"),
    PairingExportPath = Opt("--esler") ?? Path.Combine(LinuxHost.AngoraConfigFolder(), "drop", "esler.json"),
    ReceiveFolder = Opt("--klasor"),
    DeviceName = Opt("--ad"),
    AirDropPort = IntOpt("--port") ?? AirDrop.Core.AirDropConstants.DefaultPort,
    SyncPort = IntOpt("--senkron-port") ?? Nitro.Sync.Net.SyncProtocol.DefaultPort,
    MdnsPort = IntOpt("--mdns-port") ?? AirDrop.Core.Mdns.MdnsService.DefaultPort,
    RadioSocket = Opt("--radyo-soket") ?? "/run/angora-drop/radyo.sock",
    Phone = !Flag("--telefonsuz") && !Flag("--oturumsuz"),
    Log = Log,
};

DBusConnection? bus = null;
if (!Flag("--oturumsuz"))
{
    bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException("no session bus (DBUS_SESSION_BUS_ADDRESS)"));
    await bus.ConnectAsync();
}
await using var service = new DropService(o);
await service.StartAsync(bus);
if (bus != null)
{
    var api = new DropBusApi(bus, service, Log);
    await api.StartAsync();
    Log($"D-Bus: {DropBusApi.BusName} {DropBusApi.ObjPath}");
}
Log($"ready: '{service.DeviceName}', receiving into {service.ReceiveFolder}");
SdNotify("READY=1");
try { await Task.Delay(Timeout.Infinite, stop.Token); }
catch (OperationCanceledException) { }
SdNotify("STOPPING=1");
Log("stopping");
bus?.Dispose();
return 0;

// systemd Type=notify without libsystemd: one datagram to $NOTIFY_SOCKET.
static void SdNotify(string state)
{
    var path = Environment.GetEnvironmentVariable("NOTIFY_SOCKET");
    if (string.IsNullOrEmpty(path)) return;
    try
    {
        using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Unspecified);
        var ep = path[0] == '@' ? new System.Net.Sockets.UnixDomainSocketEndPoint("\0" + path[1..]) : new System.Net.Sockets.UnixDomainSocketEndPoint(path);
        s.SendTo(System.Text.Encoding.UTF8.GetBytes(state), ep);
    }
    catch (System.Net.Sockets.SocketException) { }
}

// NitroDrop.Linux: "angora-drop radyo", the small privileged helper that owns the Wi-Fi card for the Apple link.
// Started by systemd socket activation (angora-drop-radyo.socket → /run/angora-drop/radyo.sock, Accept=no), it takes
// one client at a time, checks who it is (SO_PEERCRED) and asks polkit (org.angoraos.nitrodrop.radyo: active local
// session → yes, no password), then serves the RadioPipe protocol (start / stop / getStatus / quit) over the socket.
// When the client goes away the stack is stopped and the card restored; after a minute idle the helper exits.
// The desktop session never runs as root: only this process does. Copyright (c) 2026 Nitrobyte.

using System.Net.Sockets;
using Nitro.Awdl.Ipc;
using Nitro.Awdl.Linux;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Radio;

public static class RadioHelper
{
    public const string PolkitAction = "org.angoraos.nitrodrop.radyo";
    private static readonly TimeSpan IdleExit = TimeSpan.FromSeconds(60);

    /// <summary>Runs the helper. <paramref name="socketPath"/> is used only when systemd did not hand us a socket.</summary>
    public static async Task<int> RunAsync(string socketPath, bool skipPolkit, Action<string> log, CancellationToken ct)
    {
        // Normally the unprivileged system user "angora-drop" with ambient CAP_NET_ADMIN + CAP_NET_RAW (systemd unit
        // angora-drop-radyo.service); root works too. Without the capabilities the card cannot be configured.
        if (!skipPolkit && !HasNetAdmin())
        {
            log("the radio helper needs CAP_NET_ADMIN and CAP_NET_RAW (systemd unit angora-drop-radyo.service)");
            return 77;
        }
        using var listener = ListeningSocket(socketPath, log);
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(IdleExit);
                try { client = await listener.AcceptAsync(idle.Token); }
                catch (OperationCanceledException) { log("idle, exiting"); return 0; }
            }
            using (client)
            {
                var cred = LinuxNative.PeerCredentials(client.SafeHandle);
                log($"client pid {cred.Pid} uid {cred.Uid}");
                await using var stream = new NetworkStream(client, ownsSocket: false);
                if (!skipPolkit && !await AuthorizedAsync(cred, log))
                {
                    await using var ch = new RadioPipeChannel(stream);
                    await ch.WriteAsync(RadioMessage.OfStatus(RadioStatus.Failed(RadioFailureKind.AccessDenied, "polkit: not authorized")), ct);
                    continue;
                }
                await using var stack = new LinuxAwdlRadioStack();
                var server = new RadioHostServer(stack, new RadioHostServerOptions { PipeName = "", UserSid = cred.Uid.ToString(), Log = log });
                var exit = await server.ServeConnectedAsync(stream, null, ct);
                log($"client left ({exit})");
            }
        }
        return 0;
    }

    private static Socket ListeningSocket(string path, Action<string> log)
    {
        // sd_listen_fds: LISTEN_PID == us, LISTEN_FDS >= 1 → fd 3.
        if (Environment.GetEnvironmentVariable("LISTEN_PID") == Environment.ProcessId.ToString()
            && int.TryParse(Environment.GetEnvironmentVariable("LISTEN_FDS"), out var n) && n >= 1)
        {
            log("using the socket from systemd");
            return new Socket(new SafeSocketHandle(3, ownsHandle: true));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Delete(path);
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        s.Bind(new UnixDomainSocketEndPoint(path));
        File.SetUnixFileMode(path, (UnixFileMode)0b110_110_110);
        s.Listen(4);
        log($"listening on {path}");
        return s;
    }

    /// <summary>polkit CheckAuthorization for the connecting process (unix-process subject with its start time).</summary>
    private static async Task<bool> AuthorizedAsync(LinuxNative.UCred cred, Action<string> log)
    {
        try
        {
            ulong start = ProcessStartTime(cred.Pid);
            using var bus = new DBusConnection(DBusAddress.System!);
            await bus.ConnectAsync();
            MessageBuffer msg;
            using (var w = bus.GetMessageWriter())
            {
                w.WriteMethodCallHeader("org.freedesktop.PolicyKit1", "/org/freedesktop/PolicyKit1/Authority",
                    "org.freedesktop.PolicyKit1.Authority", "CheckAuthorization", "(sa{sv})sa{ss}us", MessageFlags.None);
                w.WriteStructureStart();
                w.WriteString("unix-process");
                w.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["pid"] = (uint)cred.Pid,
                    ["start-time"] = start,
                    ["uid"] = (int)cred.Uid,
                });
                w.WriteString(PolkitAction);
                var details = w.WriteDictionaryStart();
                w.WriteDictionaryEnd(details);
                w.WriteUInt32(1);   // AllowUserInteraction
                w.WriteString("");
                msg = w.CreateMessage();
            }
            var (ok, challenge) = await bus.CallMethodAsync(msg, (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                r.AlignStruct();
                return (r.ReadBool(), r.ReadBool());
            }, null).WaitAsync(TimeSpan.FromMinutes(2));
            log($"polkit {PolkitAction}: authorized={ok} challenge={challenge}");
            return ok;
        }
        catch (Exception e) when (e is DBusErrorReplyException or DBusConnectionException or IOException or TimeoutException or FormatException)
        {
            log($"polkit check failed: {e.Message}");
            return false;
        }
    }

    /// <summary>CAP_NET_ADMIN (12) and CAP_NET_RAW (13) in our effective set (/proc/self/status CapEff).</summary>
    internal static bool HasNetAdmin(string status = "/proc/self/status")
    {
        try
        {
            var line = File.ReadLines(status).FirstOrDefault(l => l.StartsWith("CapEff:", StringComparison.Ordinal));
            if (line == null) return false;
            var eff = Convert.ToUInt64(line[7..].Trim(), 16);
            const ulong need = (1UL << 12) | (1UL << 13);
            return (eff & need) == need;
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Field 22 of /proc/pid/stat (start time in clock ticks), what polkit's unix-process subject wants.</summary>
    internal static ulong ProcessStartTime(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var rest = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return ulong.Parse(rest[19]);   // fields after "comm": state is #3 → index 0, starttime #22 → index 19
    }
}

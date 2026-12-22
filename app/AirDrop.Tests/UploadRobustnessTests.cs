using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using AirDrop.Core;
using AirDrop.Core.Archive;
using AirDrop.Core.Mdns;
using AirDrop.Core.Net;
using AirDrop.Core.Plist;
using AirDrop.Core.Security;
using Nitro.Continuity.Linux;
using Nitro.Continuity.Linux.BlueZ;
using Nitro.Continuity.Runtime;
using NitroDrop.Linux.Daemon;

namespace AirDrop.Tests;

/// <summary>/Upload the way iPhones send it (Expect, chunked, gzip or dvzip) and the ways it can go wrong.</summary>
public class UploadRobustnessTests
{
    private static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Cert = CertificateStore.CreateEphemeral();

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDir Dir = new();
        public readonly List<string> Log = [];
        public readonly List<string> Failures = [];
        public ReceivedFiles? Received;
        public required AirDropServer Server;
        public required HttpClient Http;

        public static async Task<Rig> StartAsync(bool accept = true, TimeSpan? stall = null)
        {
            var dir = new TempDir();
            var server = new AirDropServer(new AirDropServerOptions
            {
                ReceiveDirectory = dir.Path, Port = 0, EnableMdns = false, Certificate = Cert,
                AskHandler = (_, _) => Task.FromResult(accept), UploadStallTimeout = stall ?? TimeSpan.FromSeconds(60),
            });
            var http = new HttpClient(new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }, Expect100ContinueTimeout = TimeSpan.FromSeconds(10),
            });
            var rig = new Rig { Server = server, Http = http };
            rig.ReceiveDir = dir.Path;
            server.Log = m => { lock (rig.Log) rig.Log.Add(m); };
            server.FilesReceived += r => rig.Received = r;
            server.UploadFailed += (_, reason) => rig.Failures.Add(reason);
            await server.StartAsync();
            http.BaseAddress = new Uri($"https://127.0.0.1:{server.Port}");
            return rig;
        }

        public string ReceiveDir = "";

        public Task<HttpResponseMessage> AskAsync() => Http.PostAsync("/Ask", new ByteArrayContent(BinaryPlist.Write(new Dictionary<string, object>
        {
            ["SenderComputerName"] = "iPhone",
            ["Files"] = new List<object> { new Dictionary<string, object> { ["FileName"] = "a.bin", ["FileType"] = "public.data", ["FileBomPath"] = "./a.bin", ["FileIsDirectory"] = false } },
        })));

        public Task<HttpResponseMessage> UploadAsync(HttpContent body, string type)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/Upload") { Content = body };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
            req.Headers.ExpectContinue = true;
            req.Headers.TransferEncodingChunked = true;
            return Http.SendAsync(req);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Server.DisposeAsync();
        }
    }

    private static byte[] Data(int n) { var d = new byte[n]; new Random(7).NextBytes(d); return d; }

    /// <summary>odc cpio with one file.</summary>
    private static byte[] Archive(string name, byte[] data)
    {
        var ms = new MemoryStream();
        void Entry(string n, uint mode, byte[] d)
        {
            string O(long v, int w) => Convert.ToString(v, 8).PadLeft(w, '0');
            ms.Write(System.Text.Encoding.ASCII.GetBytes("070707" + O(1, 6) + O(1, 6) + O(mode, 6) + O(501, 6) + O(20, 6) + O(1, 6) + O(0, 6) + O(0, 11) + O(n.Length + 1, 6) + O(d.Length, 11) + n + "\0"));
            ms.Write(d);
        }
        Entry("./" + name, 0x81A4, data);
        Entry("TRAILER!!!", 0, []);
        return ms.ToArray();
    }

    private static byte[] Gzip(byte[] d)
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, true)) z.Write(d);
        return ms.ToArray();
    }

    private static byte[] DvZip(byte[] d, int piece, bool alternateStored = true)
    {
        var ms = new MemoryStream();
        var len = new byte[4];
        for (int i = 0, k = 0; i < d.Length; i += piece, k++)
        {
            var part = d.AsSpan(i, Math.Min(piece, d.Length - i)).ToArray();
            bool stored = alternateStored && k % 2 == 1;
            if (!stored)
            {
                var z = new MemoryStream();
                using (var c = new ZLibStream(z, CompressionLevel.Fastest, true)) c.Write(part);
                part = z.ToArray();
            }
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)part.Length | (stored ? 0x8000_0000u : 0));
            ms.Write(len);
            ms.Write(part);
        }
        return ms.ToArray();
    }

    [Theory]
    [InlineData("gzip", "application/x-cpio")]
    [InlineData("raw", "application/x-cpio")]
    [InlineData("dvzip", "application/x-dvzip")]
    [InlineData("gzip", "application/octet-stream")]   // the bytes decide, not the label
    public async Task Upload_ExpectAndChunked_IsSaved(string form, string type)
    {
        await using var rig = await Rig.StartAsync();
        var data = Data(3_000_000);
        var cpio = Archive("a.bin", data);
        var body = form switch { "gzip" => Gzip(cpio), "dvzip" => DvZip(cpio, 65536), _ => cpio };
        Assert.Equal(HttpStatusCode.OK, (await rig.AskAsync()).StatusCode);
        var r = await rig.UploadAsync(new ByteArrayContent(body), type);
        Assert.True(r.IsSuccessStatusCode, string.Join("\n", rig.Log));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(rig.ReceiveDir, "a.bin")));
        Assert.Single(rig.Received!.Paths);
        Assert.Contains(rig.Log, l => l.Contains($"Content-Type={type}") && l.Contains("Expect=100-continue"));
    }

    [Fact]
    public async Task Upload_UnknownFormat_IsLoggedReported_AndMayBeRetried()
    {
        await using var rig = await Rig.StartAsync();
        await rig.AskAsync();
        var r = await rig.UploadAsync(new ByteArrayContent("PK\u0003\u0004 something"u8.ToArray()), "application/zip");
        Assert.Equal(HttpStatusCode.NotAcceptable, r.StatusCode);
        Assert.Single(rig.Failures);
        Assert.Contains(rig.Log, l => l.Contains("406") && l.Contains("application/zip"));
        // The yes still counts for the sender's next try.
        r = await rig.UploadAsync(new ByteArrayContent(Gzip(Archive("a.bin", Data(100)))), "application/x-cpio");
        Assert.True(r.IsSuccessStatusCode);
        // ... but only until it worked once.
        r = await rig.UploadAsync(new ByteArrayContent(Gzip(Archive("b.bin", Data(100)))), "application/x-cpio");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task Upload_Truncated_LeavesNoPartialFile()
    {
        await using var rig = await Rig.StartAsync();
        await rig.AskAsync();
        var whole = DvZip(Archive("a.bin", Data(500_000)), 65536);
        var r = await rig.UploadAsync(new ByteArrayContent(whole[..(whole.Length / 2)]), "application/x-dvzip");
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Empty(Directory.GetFileSystemEntries(rig.ReceiveDir));
        Assert.Single(rig.Failures);
    }

    private sealed class StallingContent(byte[] first) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream s, TransportContext? c)
        {
            await s.WriteAsync(first);
            await s.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(8));
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task Upload_SilentSender_IsGivenUp()
    {
        await using var rig = await Rig.StartAsync(stall: TimeSpan.FromSeconds(1));
        await rig.AskAsync();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sending = rig.UploadAsync(new StallingContent(Archive("a.bin", Data(200_000))[..100_000]), "application/x-cpio");
        while (rig.Failures.Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(50);
        Assert.Contains("no data from the sender", Assert.Single(rig.Failures));
        Assert.Empty(Directory.GetFileSystemEntries(rig.ReceiveDir));
        try { await sending; } catch (HttpRequestException) { }
    }

    [Fact]
    public async Task Decline_IsWhatIosUnderstands()
    {
        await using var rig = await Rig.StartAsync(accept: false);
        Assert.Equal(HttpStatusCode.Unauthorized, (await rig.AskAsync()).StatusCode);
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0 })]                  // empty chunk
    [InlineData(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF, 1 })]   // absurd length
    [InlineData(new byte[] { 0x80, 0, 0, 5, 1, 2 })]         // cut chunk
    [InlineData(new byte[] { 0x80, 0 })]                     // cut header
    public async Task DvZip_Malformed_IsRejected(byte[] bytes)
    {
        await using var s = new DvZipStream(new MemoryStream(bytes));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await s.ReadAsync(new byte[16]));
    }

    // ---------------- mDNS without a network ----------------

    [Fact]
    public async Task Mdns_StartsWithoutAnyNetwork()
    {
        var all = NetworkInterface.GetAllNetworkInterfaces().Select(n => n.Name).ToArray();
        var log = new List<string>();
        await using var m = new MdnsService(NetworkBinding.AnyExcept(all), 53531) { Log = l => { lock (log) log.Add(l); } };
        m.Start();
        await m.RegisterAsync(new ServiceRegistration { InstanceName = "x", ServiceType = "_airdrop._tcp.local.", HostName = "x.local.", Port = 1 });
        Assert.Contains(log, l => l.Contains("no network yet"));
    }

    // ---------------- one node per link ----------------

    [Fact]
    public async Task LinkSlot_SimultaneousChanges_MakeOneNode()
    {
        string? key = "awdl0#7";
        int made = 0, alive = 0, most = 0;
        var slot = new LinkSlot<object>(() => key, async _ =>
        {
            Interlocked.Increment(ref made);
            most = Math.Max(most, Interlocked.Increment(ref alive));
            await Task.Delay(50);
            return new object();
        }, _ => { Interlocked.Decrement(ref alive); return ValueTask.CompletedTask; });

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(slot.SyncAsync)));
        Assert.Equal((1, 1), (made, most));

        key = "awdl0#9";                       // the interface was made anew
        await Task.WhenAll(slot.SyncAsync(), slot.SyncAsync());
        Assert.Equal((2, 1, 1), (made, alive, most));

        var going = slot.SyncAsync();
        key = null;
        await Task.WhenAll(going, slot.SyncAsync());
        Assert.Equal(0, alive);
        Assert.Null(slot.Current);
    }

    [Fact]
    public async Task LinkSlot_LinkLostWhileStarting_LeavesNothingBehind()
    {
        string? key = "awdl0#7";
        int alive = 0;
        var slot = new LinkSlot<object>(() => key, async _ => { alive++; await Task.Delay(50); return new object(); },
            _ => { alive--; return ValueTask.CompletedTask; });
        var t = slot.SyncAsync();
        key = null;
        await t;
        Assert.Equal(0, alive);
        Assert.Null(slot.Current);
    }

    [Fact]
    public void Transfer_KeepsTheAppleLinkOnlyWhileAlive()
    {
        var now = DateTime.UtcNow;
        DropTransfer T(TransferState s, int quietSeconds) => new()
        { Id = "1", Outgoing = false, DeviceName = "iPhone", Apple = true, State = s, Touched = now.AddSeconds(-quietSeconds) };
        Assert.True(DropService.IsBusy(T(TransferState.Asking, 0), now));
        Assert.True(DropService.IsBusy(T(TransferState.Running, 20), now));
        Assert.False(DropService.IsBusy(T(TransferState.Running, 300), now));
        Assert.False(DropService.IsBusy(T(TransferState.Done, 0), now));
    }

    // ---------------- phone pairing ----------------

    [Fact]
    public void Pairing_ErrorsKeepTheirReason()
    {
        var busy = PairingErrors.Describe(BlueZNames.ErrorInProgress, "In Progress");
        Assert.Equal((PairingOutcome.Failed, BlueZNames.ErrorInProgress), (busy.Outcome, busy.Arg));
        Assert.Contains("meşgul", PhoneHub.PairingText(busy, "iPhone"));
        Assert.Equal(PairingOutcome.Rejected, PairingErrors.Describe(BlueZNames.ErrorAuthenticationFailed, "").Outcome);
        Assert.Contains("yanıt vermedi", PhoneHub.PairingText(PairingErrors.Describe(BlueZNames.ErrorConnectionAttemptFailed, "Page Timeout"), "iPhone"));
        Assert.Contains("Weird", PhoneHub.PairingText(PairingErrors.Describe("org.bluez.Error.Other", "Weird"), "iPhone"));
    }

    [Fact]
    public void Status_RememberedButUnpairedPhone_IsNotConnecting()
    {
        var f = new LinuxLinkFacts(true, true, "iPhone", false, false, Nitro.Continuity.Linux.Gatt.GattStartResult.Unreachable, PhoneLinkIssue.None, false, PhoneFeatures.None, Paired: false);
        Assert.Equal(PhoneLinkState.NotPaired, LinuxStatusPolicy.Decide(f).State);
    }
}

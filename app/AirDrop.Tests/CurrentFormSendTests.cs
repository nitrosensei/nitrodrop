using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AirDrop.Core;
using AirDrop.Core.Archive;
using AirDrop.Core.Net;
using AirDrop.Core.Plist;
using AirDrop.Core.Security;

namespace AirDrop.Tests;

/// <summary>What iOS 27 insists on (read from an iPhone's own log, 2026-12-23): /Ask on a connection that did not carry
/// /Discover, a TransferID, and the total size with the upload.</summary>
public class CurrentFormSendTests
{
    private static readonly X509Certificate2 Cert = CertificateStore.CreateEphemeral();

    private sealed class Rig : IAsyncDisposable
    {
        public required AirDropServer Server; public required TempDir Dir; public List<string> Log = [];
        public static async Task<Rig> StartAsync()
        {
            var dir = new TempDir();
            var log = new List<string>();
            var server = new AirDropServer(new AirDropServerOptions
            {
                ReceiveDirectory = dir.Path, Identity = new AirDropIdentity { ComputerName = "Telefon" }, Binding = NetworkBinding.Loopback,
                Port = 0, MdnsPort = 53719, Certificate = Cert, AskHandler = (_, _) => Task.FromResult(true),
            });
            server.Log += m => { lock (log) log.Add(m); };
            await server.StartAsync();
            return new Rig { Server = server, Dir = dir, Log = log };
        }
        public async ValueTask DisposeAsync() { await Server.DisposeAsync(); Dir.Dispose(); }
    }

    [Theory]
    [InlineData(true, "application/x-dvzip")]
    [InlineData(false, "application/x-cpio")]
    public async Task FilesAndFolders_Arrive_WithSizeAndTransferId(bool dvzip, string type)
    {
        await using var rig = await Rig.StartAsync();
        using var src = new TempDir();
        var photo = Path.Combine(src.Path, "foto.jpg");
        var noise = new byte[1_300_000];
        new Random(7).NextBytes(noise);
        File.WriteAllBytes(photo, noise);
        var folder = Path.Combine(src.Path, "Klasör");
        Directory.CreateDirectory(Path.Combine(folder, "iç"));
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Merhaba dünya\n", 20_000)));
        File.WriteAllBytes(Path.Combine(folder, "iç", "yazı.txt"), text);

        using var client = new AirDropClient(new IPEndPoint(IPAddress.Loopback, rig.Server.Port)) { UseDvZip = dvzip };
        Assert.True(await client.SendAsync([photo, folder]), string.Join("\n", rig.Log));

        Assert.Equal(noise, File.ReadAllBytes(Path.Combine(rig.Dir.Path, "foto.jpg")));
        Assert.Equal(text, File.ReadAllBytes(Path.Combine(rig.Dir.Path, "Klasör", "iç", "yazı.txt")));
        Assert.Equal(2, Directory.GetFileSystemEntries(rig.Dir.Path).Length);
        Assert.Contains(rig.Log, l => l.Contains($"Content-Type={type} ") && l.Contains($"TotalBytes={noise.Length + text.Length} ") && l.Contains("TransferID=var"));
    }

    [Fact]
    public void Ask_CarriesTheCurrentForm()
    {
        using var src = new TempDir();
        var file = Path.Combine(src.Path, "a.png");
        File.WriteAllBytes(file, new byte[1234]);
        using var client = new AirDropClient(new IPEndPoint(IPAddress.Loopback, 1));
        var ask = BinaryPlist.ReadDictionary(BinaryPlist.Write(client.BuildAsk([file])));
        Assert.Equal(client.TransferId, ((Dictionary<string, object>)ask["TransferID"])["id"]);
        Assert.Equal(client.TransferId.ToUpperInvariant(), client.TransferId);
        Assert.True(((Dictionary<string, object>)ask["TransferType"]).ContainsKey("files"));
        var entry = (Dictionary<string, object>)((System.Collections.IList)ask["Files"])[0]!;
        Assert.Equal(1234L, Convert.ToInt64(entry["FileSize"]));
        Assert.Equal(false, entry["ShouldConvertMediaFormats"]);

        ask = BinaryPlist.ReadDictionary(BinaryPlist.Write(client.BuildLinkAsk([new Uri("https://angora.org.tr/")])));
        Assert.True(((Dictionary<string, object>)ask["TransferType"]).ContainsKey("links"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(200_001)]
    public async Task DvZipWriter_RoundTrips(int size)
    {
        var data = new byte[size];
        new Random(3).NextBytes(data.AsSpan(0, size / 2));   // half incompressible, half zeros
        var ms = new MemoryStream();
        await using (var w = new DvZipWriteStream(ms))
            for (int i = 0; i < size; i += 7000) await w.WriteAsync(data.AsMemory(i, Math.Min(7000, size - i)));
        ms.Position = 0;
        var back = new MemoryStream();
        await using (var r = new DvZipStream(ms)) await r.CopyToAsync(back);
        Assert.Equal(data, back.ToArray());
    }
}

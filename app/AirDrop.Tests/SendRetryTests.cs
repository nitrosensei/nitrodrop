using AirDrop.Core;
using AirDrop.Core.Net;
using AirDrop.Core.Security;

namespace AirDrop.Tests;

/// <summary>An iPhone that restarts its receiver while our /Ask is open comes back under a new id at the same address.</summary>
public class SendRetryTests
{
    private static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Cert = CertificateStore.CreateEphemeral();

    private static AirDropServer Phone(string dir, string name, int mdns, Func<AskRequest, CancellationToken, Task<bool>> ask) =>
        new(new AirDropServerOptions
        {
            ReceiveDirectory = dir, Identity = new AirDropIdentity { ComputerName = name }, Binding = NetworkBinding.Loopback,
            Port = 0, MdnsPort = mdns, Certificate = Cert, AskHandler = ask,
        });

    private static async Task<(NodeSendResult? result, Exception? error, bool delivered)> Run(int mdns, string secondName)
    {
        using var src = new TempDir(); using var dst = new TempDir();
        var file = Path.Combine(src.Path, "foto.jpg");
        File.WriteAllBytes(file, new byte[50_000]);
        await using var node = new AirDropNode(new AirDropNodeOptions
        {
            ReceiveDirectory = dst.Path, Identity = new AirDropIdentity { ComputerName = "PC" }, Binding = NetworkBinding.Loopback,
            Port = 0, MdnsPort = mdns, Certificate = Cert, Receiving = false,
        }) { ReturnWait = TimeSpan.FromSeconds(6) };
        var asked = new TaskCompletionSource();
        var first = Phone(dst.Path, "Telefon", mdns, async (_, ct) => { asked.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return false; });
        await node.StartAsync();
        await first.StartAsync();
        for (var until = DateTime.UtcNow.AddSeconds(15); node.Peers.Count == 0 && DateTime.UtcNow < until;) await Task.Delay(50);
        var send = node.SendFilesAsync(Assert.Single(node.Peers).Id, [file]);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await first.DisposeAsync();

        bool delivered = false;
        await using var second = Phone(dst.Path, secondName, mdns, (_, _) => Task.FromResult(true));
        second.FilesReceived += _ => delivered = true;
        await second.StartAsync();
        try { return (await send.WaitAsync(TimeSpan.FromSeconds(25)), null, delivered); }
        catch (Exception e) { return (null, e, delivered); }
    }

    [Fact]
    public async Task ReceiverThatRestartsWhileAsking_IsAskedAgain()
    {
        var (result, error, delivered) = await Run(53711, "Telefon");
        Assert.Null(error);
        Assert.Equal(NodeSendResult.Delivered, result);
        Assert.True(delivered);
    }

    [Fact]
    public async Task AnotherDevice_NeverGetsTheFiles()
    {
        var (result, error, delivered) = await Run(53712, "Başkası");
        Assert.Null(result);
        Assert.IsAssignableFrom<HttpRequestException>(error);
        Assert.False(delivered);
    }
}

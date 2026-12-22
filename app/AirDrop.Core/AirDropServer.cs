using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AirDrop.Core.Archive;
using AirDrop.Core.Http;
using AirDrop.Core.Mdns;
using AirDrop.Core.Net;
using AirDrop.Core.Plist;
using AirDrop.Core.Security;

namespace AirDrop.Core;

public sealed class AirDropServerOptions
{
    public required string ReceiveDirectory { get; init; }
    public AirDropIdentity Identity { get; init; } = new();
    public NetworkBinding Binding { get; init; } = NetworkBinding.Any;
    /// <summary>0 = pick a free port.</summary>
    public int Port { get; init; } = AirDropConstants.DefaultPort;
    public AirDropReceiverFlags Flags { get; init; } = AirDropConstants.DefaultFlags;
    /// <summary>Whether /Discover reveals our name ("Everyone" mode). False hides us like "Receiving Off".</summary>
    public bool Discoverable { get; init; } = true;
    /// <summary>Publish the DNS-SD record at start (needs <see cref="EnableMdns"/>). Can be toggled later.</summary>
    public bool Advertise { get; init; } = true;
    /// <summary>JSON for ReceiverMediaCapabilities, see <see cref="AirDrop.Core.MediaCapabilities"/>.</summary>
    public string MediaCapabilitiesJson { get; init; } = MediaCapabilities.CompatibleJson;
    /// <summary>Our Apple-signed validation record (ReceiverRecordData); null = none (we have no Apple ID record).</summary>
    public byte[]? RecordData { get; init; }
    /// <summary>Decides on an incoming /Ask. Null = decline everything.</summary>
    public Func<AskRequest, CancellationToken, Task<bool>>? AskHandler { get; init; }
    /// <summary>
    /// When set, /Discover reveals us only to senders it accepts (e.g. "paired devices only"); everyone else gets the
    /// empty answer of "Receiving Off". Null = everyone (subject to <see cref="Discoverable"/>).
    /// </summary>
    public Func<IPEndPoint, bool>? DiscoverFilter { get; init; }
    /// <summary>How long an accepted Ask authorizes an /Upload from the same IP.</summary>
    public TimeSpan UploadWindow { get; init; } = TimeSpan.FromMinutes(5);
    public long? MaxUploadBytes { get; init; }
    /// <summary>An /Upload whose sender sends nothing for this long is given up (and logged).</summary>
    public TimeSpan UploadStallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public X509Certificate2? Certificate { get; init; }
    /// <summary>Publish via mDNS. Disable for direct host:port tests.</summary>
    public bool EnableMdns { get; init; } = true;
    public int MdnsPort { get; init; } = MdnsService.DefaultPort;
}

public sealed record ReceivedFiles(AskRequest Ask, IReadOnlyList<string> Paths, long TotalBytes);

/// <summary>AirDrop receiver: HTTPS /Discover, /Ask, /Upload plus DNS-SD announcement.</summary>
public sealed class AirDropServer : IAsyncDisposable
{
    private readonly AirDropServerOptions _o;
    private readonly ConcurrentDictionary<IPAddress, (AskRequest ask, DateTime expires)> _approved = new();
    private MiniHttpServer? _http;
    private MdnsService? _mdns;
    private ServiceRegistration? _registration;

    public event Action<ReceivedFiles>? FilesReceived;
    /// <summary>An accepted transfer's upload failed (English reason, for logs).</summary>
    public event Action<AskRequest, string>? UploadFailed;
    public event Action<TransferProgress>? ReceiveProgress;
    public Action<string>? Log { get; set; }
    public int Port => _http?.Port ?? 0;
    public MdnsService? Mdns => _mdns;

    // Runtime-changeable settings (initialised from the options).
    public AirDropIdentity Identity { get; set; }
    public string ReceiveDirectory { get; set; }
    public bool Discoverable { get; set; }
    public string MediaCapabilitiesJson { get; set; }
    public byte[]? RecordData { get; set; }
    public Func<AskRequest, CancellationToken, Task<bool>>? AskHandler { get; set; }
    public Func<IPEndPoint, bool>? DiscoverFilter { get; set; }
    public bool IsAdvertising => _registration != null;

    public AirDropServer(AirDropServerOptions options)
    {
        _o = options;
        Identity = options.Identity;
        ReceiveDirectory = options.ReceiveDirectory;
        Discoverable = options.Discoverable;
        MediaCapabilitiesJson = options.MediaCapabilitiesJson;
        RecordData = options.RecordData;
        AskHandler = options.AskHandler;
        DiscoverFilter = options.DiscoverFilter;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        var cert = _o.Certificate ?? CertificateStore.LoadOrCreate(commonName: Identity.ComputerName);
        Directory.CreateDirectory(ReceiveDirectory);
        _http = new MiniHttpServer(cert, _o.Binding, HandleAsync) { Log = Log };
        _http.Start(_o.Port);
        Log?.Invoke($"HTTPS listening on port {_http.Port} ({_o.Binding})");

        if (_o.EnableMdns)
        {
            _mdns = new MdnsService(_o.Binding, _o.MdnsPort) { Log = Log };
            _mdns.Start();
            if (_o.Advertise) await SetAdvertisingAsync(true, ct);
        }
    }

    /// <summary>Publishes or withdraws (mDNS goodbye) our _airdrop._tcp record.</summary>
    public async Task SetAdvertisingAsync(bool advertise, CancellationToken ct = default)
    {
        if (_mdns == null || _http == null) return;
        if (advertise && _registration == null)
        {
            var reg = new ServiceRegistration
            {
                InstanceName = Identity.ServiceId,
                ServiceType = AirDropConstants.ServiceType,
                HostName = Identity.HostName,
                Port = (ushort)_http.Port,
                Txt = [$"flags={(int)_o.Flags}"],
            };
            _registration = reg;
            await _mdns.RegisterAsync(reg, ct);
            Log?.Invoke($"mDNS: published {reg.FullName} -> {reg.HostName}:{reg.Port}");
        }
        else if (!advertise && _registration is { } old)
        {
            _registration = null;
            await _mdns.UnregisterAsync(old);
            Log?.Invoke($"mDNS: withdrew {old.FullName}");
        }
    }

    private async Task<HttpResponse> HandleAsync(HttpRequest req, CancellationToken ct)
    {
        Log?.Invoke($"{req.RemoteEndPoint} {req.Method} {req.Path}");
        if (req.Method is "GET" or "HEAD") return HttpResponse.Empty(200);
        if (req.Method != "POST") return HttpResponse.Empty(400);
        return req.Path switch
        {
            "/Discover" => await HandleDiscover(req, ct),
            "/Ask" => await HandleAsk(req, ct),
            "/Upload" => await HandleUpload(req, ct),
            _ => HttpResponse.Empty(400),
        };
    }

    private static async Task<Dictionary<string, object>> ReadPlistBody(HttpRequest req, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        int n;
        while ((n = await req.Body.ReadAsync(buf, ct)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > 4 * 1024 * 1024) throw new InvalidDataException("Plist body too large");
        }
        if (ms.Length == 0) return [];
        return BinaryPlist.ReadDictionary(ms.ToArray());
    }

    private static HttpResponse PlistResponse(Dictionary<string, object> d) => new() { Body = BinaryPlist.Write(d) };

    private async Task<HttpResponse> HandleDiscover(HttpRequest req, CancellationToken ct)
    {
        await ReadPlistBody(req, ct); // may carry SenderRecordData (contacts-only mode, unsupported)
        if (!Discoverable || (DiscoverFilter is { } filter && !filter(req.RemoteEndPoint))) return PlistResponse([]);
        var d = new Dictionary<string, object>
        {
            [AirDropConstants.ReceiverMediaCapabilities] = Encoding.UTF8.GetBytes(MediaCapabilitiesJson),
            [AirDropConstants.ReceiverComputerName] = Identity.ComputerName,
            [AirDropConstants.ReceiverModelName] = Identity.ModelName,
        };
        Identity.AddMarkers(d);
        if (RecordData != null) d[AirDropConstants.ReceiverRecordData] = RecordData;
        return PlistResponse(d);
    }

    private async Task<HttpResponse> HandleAsk(HttpRequest req, CancellationToken ct)
    {
        var dict = await ReadPlistBody(req, ct);
        var ask = AskRequest.FromPlist(dict, req.RemoteEndPoint);
        Log?.Invoke($"Ask from {ask.SenderComputerName} ({ask.SenderModelName}): {ask.Files.Count} file(s) {string.Join(", ", ask.Files.Select(f => f.FileName))}" +
                    (ask.Items.Count > 0 ? $", {ask.Items.Count} item(s)" : ""));

        bool accepted = false;
        if (AskHandler is { } handler && (ask.Files.Count > 0 || ask.Items.Count > 0))
        {
            try { accepted = await handler(ask, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { Log?.Invoke($"Ask handler failed: {e.Message}"); }
        }
        if (!accepted)
        {
            // iOS shows "Declined" at once only for 401 (owly, docs/SPEC.md); NitroDrop and OpenDrop peers get 406 as before
            // (seemoo-lab PrivateDrop, ServerRoutes.handleAsk). Our own client treats every non-200 as "declined".
            return HttpResponse.Empty(ask.IsAirDropWin ? 406 : 401);
        }
        if (ask.IsLinkOnly)
        {
            // Links travel inside the Ask (Items); no /Upload follows.
            // UNVERIFIED against a real iPhone/Mac sender.
            FilesReceived?.Invoke(new ReceivedFiles(ask, [], 0));
        }
        else _approved[req.RemoteEndPoint.Address] = (ask, DateTime.UtcNow + _o.UploadWindow);
        var reply = new Dictionary<string, object>
        {
            [AirDropConstants.ReceiverModelName] = Identity.ModelName,
            [AirDropConstants.ReceiverComputerName] = Identity.ComputerName,
        };
        Identity.AddMarkers(reply);
        return PlistResponse(reply);
    }

    private async Task<HttpResponse> HandleUpload(HttpRequest req, CancellationToken ct)
    {
        var ctype = req.Header("Content-Type") ?? "";
        // Logged before any check: a refused upload is only "AirDrop failed" on the phone, so the reason must be here.
        Log?.Invoke($"Upload start: Content-Type={(ctype.Length == 0 ? "-" : ctype)} Content-Length={req.Header("Content-Length") ?? "-"} " +
                    $"Transfer-Encoding={req.Header("Transfer-Encoding") ?? "-"} Expect={req.Header("Expect") ?? "-"} " +
                    $"TotalBytes={req.Header(AirDropConstants.TotalBytes) ?? "-"} TransferID={(req.Header(AirDropConstants.TransferID) is null ? "-" : "var")}");
        var from = req.RemoteEndPoint.Address;
        if (!_approved.TryRemove(from, out var approval) || approval.expires < DateTime.UtcNow)
        {
            Log?.Invoke($"Upload from {req.RemoteEndPoint} refused (403): no accepted Ask");
            return HttpResponse.Empty(403, close: true);
        }

        var receiveDir = ReceiveDirectory;
        Directory.CreateDirectory(receiveDir);
        var extractor = new SafeExtractor(receiveDir) { MaxTotalBytes = _o.MaxUploadBytes };
        var wire = new StallGuardStream(req.Body, _o.UploadStallTimeout);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        HttpResponse Fail(int status, string reason)
        {
            Log?.Invoke($"Upload failed ({status}) after {wire.BytesRead} bytes on the wire, {clock.Elapsed.TotalSeconds:0.0} s: {reason}");
            Cleanup(extractor.ExtractedPaths);
            // The user already said yes to this sender: let it try again without asking twice.
            _approved.TryAdd(from, approval);
            UploadFailed?.Invoke(approval.ask, reason);
            return HttpResponse.Empty(status, close: true);
        }
        try
        {
            var body = await PeekStream.CreateAsync(wire, UploadBody.PrefixLength, ct);
            var format = UploadBody.Detect(ctype, body.Prefix);
            if (format == UploadFormat.Unknown)
            {
                // Mirrors OpenDrop (406 + Content-Type: application/x-cpio).
                var r = Fail(406, $"unknown archive format, Content-Type '{ctype}', first bytes {Convert.ToHexString(body.Prefix)}");
                r.Headers["Content-Type"] = AirDropConstants.CpioContentType;
                return r;
            }
            Log?.Invoke($"Upload body: {format}, first bytes after {clock.ElapsedMilliseconds} ms");
            await using var archive = UploadBody.Open(format, body);
            long total = 0, logged = 0;
            await extractor.ExtractAsync(archive, n =>
            {
                total += n;
                if (total - logged >= 4 * 1024 * 1024)
                {
                    logged = total;
                    Log?.Invoke($"Upload progress: {total} bytes, {wire.BytesRead} on the wire, {clock.Elapsed.TotalSeconds:0.0} s");
                }
                ReceiveProgress?.Invoke(new TransferProgress(total, -1, null));
            }, ct);
        }
        catch (OperationCanceledException)
        {
            Fail(500, "stopped (NitroDrop or the link is shutting down)");
            throw;
        }
        catch (UnsafeArchiveException e) { return Fail(400, e.Message); }
        catch (Exception e) { return Fail(500, $"{e.GetType().Name}: {e.Message}"); }

        double seconds = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
        Log?.Invoke($"Received {extractor.ExtractedPaths.Count}/{approval.ask.Files.Count} item(s), {extractor.TotalBytes} bytes into {receiveDir} " +
                    $"({wire.BytesRead} on the wire in {seconds:0.0} s, {wire.BytesRead / 1024.0 / seconds:0} KB/s)");
        FilesReceived?.Invoke(new ReceivedFiles(approval.ask, extractor.ExtractedPaths.ToList(), extractor.TotalBytes));
        return HttpResponse.Empty(200, close: true);
    }

    private static void Cleanup(IEnumerable<string> paths)
    {
        foreach (var p in paths.ToList())
        {
            try
            {
                if (File.Exists(p)) File.Delete(p);
                else if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_mdns != null) await _mdns.DisposeAsync();
        if (_http != null) await _http.DisposeAsync();
    }
}

/// <summary>Stream that exposes its first few bytes without consuming them.</summary>
internal sealed class PeekStream : Stream
{
    private readonly Stream _inner;
    private int _prefixPos;
    public byte[] Prefix { get; }

    private PeekStream(Stream inner, byte[] prefix) { _inner = inner; Prefix = prefix; }

    public static async Task<PeekStream> CreateAsync(Stream inner, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        int n = await inner.ReadAtLeastAsync(buf, count, throwOnEndOfStream: false, ct);
        return new PeekStream(inner, buf[..n]);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_prefixPos < Prefix.Length)
        {
            int n = Math.Min(buffer.Length, Prefix.Length - _prefixPos);
            Prefix.AsMemory(_prefixPos, n).CopyTo(buffer);
            _prefixPos += n;
            return n;
        }
        return await _inner.ReadAsync(buffer, ct);
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

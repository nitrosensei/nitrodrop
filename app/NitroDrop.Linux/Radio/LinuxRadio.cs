// NitroDrop.Linux: the session daemon's view of the Apple link — what this computer's Wi-Fi card can do (checked
// without privileges) and the connection to the root helper that runs it. Status texts are plain Turkish for the
// settings pane. Copyright (c) 2026 Nitrobyte.

using System.Net.Sockets;
using Nitro.Awdl.Ipc;
using Nitro.Awdl.Linux;

namespace NitroDrop.Linux.Radio;

public enum AppleLinkPhase { Off, Unsupported, Starting, Ready, Failed }

public sealed class LinuxRadio(string socketPath, Action<string>? log) : IAsyncDisposable
{
    public const string InterfaceName = "awdl0";

    private readonly object _gate = new();
    private RadioHostClient? _client;
    private CancellationTokenSource? _cts;
    private IReadOnlyList<AwdlCapability>? _caps;
    private string? _bindFailure;

    public AppleLinkPhase Phase { get; private set; } = AppleLinkPhase.Off;
    /// <summary>Plain-Turkish line for the UI (why it is off / failed, or how many Apple devices are near).</summary>
    public string Message { get; private set; } = "";
    public RadioStatus? Status { get; private set; }
    /// <summary>The interface to bind the Apple-link AirDrop node to, once the helper reports Ready.</summary>
    public string? ReadyInterface { get; private set; }

    public event Action? Changed;

    /// <summary>The card check (cached): null reason = this card can do it.</summary>
    public (bool Capable, string Reason, string? Card) Capability()
    {
        var caps = _caps ??= WifiCapabilities.Detect(log);
        if (caps.Count == 0) return (false, "Bu bilgisayarda Wi-Fi kartı bulunamadı.", null);
        var ok = caps.FirstOrDefault(c => c.Mode != AwdlRadioMode.None);
        if (ok != null) return (true, ok.KnownGood ? "Bu Wi-Fi kartı iPhone ve Mac ile doğrudan bağlantıyı destekliyor." :
            "Bu Wi-Fi kartı gerekenleri destekliyor; ancak bu kart modeliyle henüz denenmedi.", ok.Driver);
        return (false, caps[0].Reason ?? "Bu Wi-Fi kartı AirDrop için gereken izleme kipini desteklemiyor.", caps[0].Driver);
    }

    public void Start(string deviceName)
    {
        lock (_gate)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
        }
        var cap = Capability();
        if (!cap.Capable) { Set(AppleLinkPhase.Unsupported, cap.Reason); return; }
        Set(AppleLinkPhase.Starting, "Wi-Fi kartı hazırlanıyor…");
        _ = Task.Run(() => ConnectAsync(deviceName, _cts.Token));
    }

    private async Task ConnectAsync(string name, CancellationToken ct)
    {
        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            sock.Dispose();
            log?.Invoke($"radio helper {socketPath}: {e.Message}");
            Set(AppleLinkPhase.Failed, "Wi-Fi yardımcısı çalışmıyor (angora-drop-radyo kurulu değil).");
            lock (_gate) { _cts?.Dispose(); _cts = null; }
            return;
        }
        catch (OperationCanceledException) { sock.Dispose(); return; }

        var client = RadioHostClient.Over(new NetworkStream(sock, ownsSocket: true));
        client.Log += l => log?.Invoke("radio: " + l);
        client.StatusChanged += OnStatus;
        client.Disconnected += () =>
        {
            bool wanted;
            lock (_gate) { wanted = _cts != null && ReferenceEquals(_client, client); if (wanted) { _client = null; _cts?.Dispose(); _cts = null; } }
            ReadyInterface = null;
            if (wanted && Phase != AppleLinkPhase.Failed) Set(AppleLinkPhase.Failed, "Wi-Fi yardımcısı durdu.");
            else Changed?.Invoke();
        };
        lock (_gate) _client = client;
        await client.SendAsync(RadioMessage.Start(name), ct);
    }

    private void OnStatus(RadioStatus s)
    {
        Status = s;
        switch (s.State)
        {
            case RadioState.Ready:
                ReadyInterface = s.Interface;
                _bindFailure = null;
                int apple = s.Peers.Count;
                Set(AppleLinkPhase.Ready, apple == 0 ? "Açık · iPhone, iPad ve Mac'ler bu bilgisayarı görebilir." :
                    $"Açık · yakında {apple} Apple aygıtı var.");
                break;
            case RadioState.Starting:
                Set(AppleLinkPhase.Starting, "Wi-Fi kartı hazırlanıyor…");
                break;
            case RadioState.Failed:
                ReadyInterface = null;
                Set(AppleLinkPhase.Failed, Describe(s.FailureKind, s.Failure));
                break;
            default:
                ReadyInterface = null;
                Set(AppleLinkPhase.Off, "");
                break;
        }
    }

    public static string Describe(RadioFailureKind kind, string? detail) => kind switch
    {
        RadioFailureKind.Unsupported => detail ?? "Bu Wi-Fi kartı AirDrop için gereken izleme kipini desteklemiyor.",
        RadioFailureKind.AccessDenied => "Wi-Fi kartını kullanma izni verilmedi.",
        RadioFailureKind.RfKill => "Wi-Fi kapalı (uçak kipi ya da donanım anahtarı).",
        RadioFailureKind.Network => "iPhone ve Mac bağlantısı için ağ arayüzü kurulamadı.",
        RadioFailureKind.Radio => "Wi-Fi kartı bu kipe geçemedi.",
        _ => "iPhone ve Mac bağlantısı başlatılamadı.",
    };

    /// <summary>The daemon could not bind its AirDrop node to the interface the helper made.</summary>
    public void ReportBindFailure(string detail)
    {
        _bindFailure = detail;
        ReadyInterface = null;   // or the Changed below would try the same bind again, forever; the next status sets it anew
        Set(AppleLinkPhase.Failed, "iPhone ve Mac bağlantısı için ağ arayüzü kurulamadı.");
    }

    private void Set(AppleLinkPhase p, string message)
    {
        Phase = p;
        Message = message;
        Changed?.Invoke();
    }

    public async Task StopAsync()
    {
        RadioHostClient? c;
        lock (_gate)
        {
            c = _client;
            _client = null;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
        if (c != null)
        {
            try { await c.SendAsync(RadioMessage.Quit()).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException) { }
            await c.DisposeAsync();
        }
        ReadyInterface = null;
        Status = null;
        Set(AppleLinkPhase.Off, "");
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

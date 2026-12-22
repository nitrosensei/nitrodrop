// NitroDrop.Linux: the phone link (Continuity) inside the session daemon — the same Nitro.Continuity runtime the Windows
// app's "Telefon" tab uses, over BlueZ (Nitro.Continuity.Linux): iPhone notifications (ANCS), now playing (AMS), messages
// (MAP), contacts (PBAP) and calls (ANCS answer/decline; PipeWire HFP when the call audio can come to this computer).
// On AngoraOS this replaces KDE Connect: Mesajlar, Kişiler, the incoming-call service and the notification centre read it
// through the D-Bus interface org.angoraos.NitroDrop.Telefon1 (PhoneBusApi). Copyright (c) 2026 Nitrobyte.

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Nitro.Continuity.Ancs;
using Nitro.Continuity.Linux;
using Nitro.Continuity.Runtime;
using NitroDrop.Linux.Bus;

namespace NitroDrop.Linux.Daemon;

public sealed class PhoneHub : IAsyncDisposable
{
    private readonly string _stateDir;
    private readonly string _contactsRoot;
    private readonly Action<string>? _log;
    private readonly Func<Notifications?> _notes;
    private readonly ConcurrentDictionary<uint, uint> _mirrored = new();   // ANCS uid → desktop notification id
    private readonly ConcurrentDictionary<string, PhoneCallInfo> _calls = new();
    private readonly List<RecentCall> _recent = [];
    private LinuxContinuityService? _svc;
    private PromptBridge? _prompt;

    public PhoneHub(string stateDir, Func<Notifications?> notes, Action<string>? log, string? contactsRoot = null)
    {
        _stateDir = stateDir;
        _notes = notes;
        _log = log;
        _contactsRoot = contactsRoot ?? Path.Combine(
            Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
            "angora", "telefon");
    }

    public LinuxContinuityService? Service => _svc;
    public bool Started => _svc != null;

    public event Action? StatusChanged;
    public event Action<PhoneNotification>? NotificationAdded;
    public event Action<PhoneNotification>? NotificationModified;
    public event Action<PhoneNotification>? NotificationRemoved;
    public event Action<PhoneCallInfo>? CallUpdated;
    public event Action<RecentCall>? CallLogged;
    public event Action? NowPlayingChanged;
    public event Action<PhoneMessage>? MessageAdded;
    public event Action<string, string, string, bool>? PairingPrompt;   // address, name, pin, needs confirm

    private void Log(string m) => _log?.Invoke("telefon: " + m);

    public IReadOnlyCollection<PhoneCallInfo> Calls => _calls.Values.Where(c => c.State != CallState.Ended).ToList();
    public IReadOnlyList<RecentCall> RecentCalls { get { lock (_recent) return _recent.ToList(); } }

    /// <summary>Starts in the background: BlueZ may come up after the session; nothing here may delay file sharing.</summary>
    public void Start(CancellationToken ct)
    {
        var svc = _svc = new LinuxContinuityService(Path.Combine(_stateDir, "phone.json"), ImportVCards) { Log = m => Log(m) };
        svc.StatusChanged += s => { Log($"{s.State} {s.Title}"); StatusChanged?.Invoke(); };
        svc.CallCapabilityChanged += _ => StatusChanged?.Invoke();
        svc.NotificationAdded += n => { _ = MirrorAsync(n); NotificationAdded?.Invoke(n); };
        svc.NotificationModified += n => { _ = MirrorAsync(n); NotificationModified?.Invoke(n); };
        svc.NotificationRemoved += n => { _ = UnmirrorAsync(n.Uid); NotificationRemoved?.Invoke(n); };
        svc.CallUpdated += c =>
        {
            if (c.State == CallState.Ended) _calls.TryRemove(c.Id, out _); else _calls[c.Id] = c;
            CallUpdated?.Invoke(c);
        };
        svc.CallLogged += r =>
        {
            lock (_recent) { _recent.Insert(0, r); if (_recent.Count > 100) _recent.RemoveAt(_recent.Count - 1); }
            CallLogged?.Invoke(r);
        };
        svc.NowPlayingChanged += _ => NowPlayingChanged?.Invoke();
        svc.Messages.Added += m => MessageAdded?.Invoke(m);
        svc.Messages.Changed += (_, m) => MessageAdded?.Invoke(m);
        _prompt = new PromptBridge(this);
        _ = Task.Run(async () =>
        {
            try { await svc.StartAsync(ct); Log("hazır"); }
            catch (Exception e) when (e is not OperationCanceledException) { Log($"başlatılamadı: {e.Message}"); }
            StatusChanged?.Invoke();
        }, ct);
    }

    // ---------------- status (plain Turkish for Ayarlar) ----------------

    public static string StateWord(PhoneLinkState s) => s switch
    {
        PhoneLinkState.NoBluetooth => "bluetooth_kapali",
        PhoneLinkState.NotPaired => "eslesmemis",
        PhoneLinkState.Pairing => "eslesiyor",
        PhoneLinkState.Connecting => "baglaniyor",
        PhoneLinkState.Connected => "bagli",
        PhoneLinkState.Reconnecting => "yeniden_baglaniyor",
        PhoneLinkState.Disconnected => "bildirim_baglantisi_yok",
        PhoneLinkState.Blocked => "baska_uygulama",
        _ => "bilinmiyor",
    };

    /// <summary>The one line the settings pane shows under the phone's name.</summary>
    public static string Describe(PhoneLinkStatus s)
    {
        var ad = string.IsNullOrWhiteSpace(s.DeviceName) ? "Telefon" : s.DeviceName;
        return s.State switch
        {
            PhoneLinkState.NoBluetooth => "Bluetooth kapalı. Telefon özellikleri için Bluetooth'u açın.",
            PhoneLinkState.NotPaired => "Henüz bir telefon bağlı değil.",
            PhoneLinkState.Pairing => "Eşleştiriliyor… Telefonda “Eşleştir”e dokunun.",
            PhoneLinkState.Connecting => $"{ad} bağlanıyor… Telefonun kilidini açıp yakında tutun.",
            PhoneLinkState.Reconnecting => $"{ad} ile bağlantı koptu, yeniden bağlanılıyor…",
            PhoneLinkState.Blocked => "Bu bilgisayarda başka bir uygulama telefonu kullanıyor; onu kapatıp yeniden deneyin.",
            PhoneLinkState.Disconnected => $"{ad} eşleşmiş ama bildirimler gelmiyor. Aşağıdan “Bildirimleri bağla”ya basın.",
            PhoneLinkState.Connected => s.Issue switch
            {
                PhoneLinkIssue.NotificationsNotShared => $"{ad} bağlı. Bildirimler için telefonda Ayarlar → Bluetooth → bu bilgisayarın yanındaki (i) → “Sistem Bildirimlerini Paylaş”ı açın.",
                PhoneLinkIssue.MessagesNotShared => $"{ad} bağlı. Mesajlar için telefonda bu bilgisayarın (i) ekranında “Bildirimleri Göster”i açın.",
                _ => $"{ad} bağlı.",
            },
            _ => "",
        };
    }

    public static string CallAudioWord(CallCapability c) => c switch
    {
        CallCapability.FullAudio => "bilgisayarda",
        CallCapability.ControlOnly => "telefonda",
        _ => "yok",
    };

    public static IEnumerable<string> FeatureWords(PhoneFeatures f)
    {
        if (f.HasFlag(PhoneFeatures.Notifications)) yield return "bildirim";
        if (f.HasFlag(PhoneFeatures.Media)) yield return "muzik";
        if (f.HasFlag(PhoneFeatures.Messages)) yield return "mesaj";
        if (f.HasFlag(PhoneFeatures.Contacts)) yield return "kisi";
        if (f.HasFlag(PhoneFeatures.Calls)) yield return "arama";
    }

    // ---------------- actions ----------------

    private LinuxContinuityService Svc => _svc ?? throw new DBusMethodException("org.angoraos.NitroDrop.Error.NotReady", "Telefon bağlantısı henüz hazır değil");

    public Task<IReadOnlyList<PhoneDevice>> PairedPhonesAsync() => Svc.GetPairedPhonesAsync();

    public Task<IReadOnlyList<PhoneDevice>> DiscoverAsync(TimeSpan t) => Svc.DiscoverPhonesAsync(t);

    public async Task<(bool Ok, string Message)> PairAsync(ulong address)
    {
        var svc = Svc;
        var dev = (await svc.GetPairedPhonesAsync()).FirstOrDefault(p => p.Address == address);
        if (dev != null) { await svc.UseDeviceAsync(dev); return (true, $"{dev.Name} bağlanıyor."); }
        // PairAsync itself looks for the phone (it must answer a search right before pairing).
        var found = new PhoneDevice("", "Telefon", address, false);
        var r = await svc.PairAsync(found, _prompt!);
        Log($"eşleştirme sonucu: {r.Outcome} ({r.Message}{(r.Arg is { Length: > 0 } a ? ", " + a : "")})");
        return (r.Success, PairingText(r, found.Name));
    }

    /// <summary>What the settings pane shows after a pairing attempt: the reason and what to do about it.</summary>
    internal static string PairingText(PairingResult r, string name) => r.Outcome switch
    {
        PairingOutcome.Paired or PairingOutcome.AlreadyPaired => $"{r.Arg ?? name} eşleştirildi.",
        PairingOutcome.Rejected => "Eşleştirme reddedildi.",
        PairingOutcome.Canceled => "Eşleştirme iptal edildi.",
        PairingOutcome.NotFound => "Telefon bulunamadı. Telefonda Ayarlar → Bluetooth ekranını açık tutup yeniden arayın.",
        _ => r.Arg switch
        {
            "org.bluez.Error.InProgress" => "Bluetooth bu telefonla başka bir bağlantı kurmakla meşgul. Birkaç saniye bekleyip yeniden deneyin.",
            "org.bluez.Error.NotReady" => "Bluetooth kapalı. Açıp yeniden deneyin.",
            _ when r.Detail == PairingDetail.NoResponse => "Telefon yanıt vermedi. Kilidini açıp yaklaştırın ve yeniden deneyin.",
            _ => $"Eşleştirilemedi: {r.Message}",
        },
    };

    public async Task UseAsync(ulong address)
    {
        var dev = (await Svc.GetPairedPhonesAsync()).FirstOrDefault(p => p.Address == address)
                  ?? throw new DBusMethodException("org.angoraos.NitroDrop.Error.NotPaired", "Bu telefon eşleşmiş değil");
        await Svc.UseDeviceAsync(dev);
    }

    public Task ForgetAsync() => Svc.DisconnectAsync();

    public async Task<(bool Ok, string Message)> LinkNotificationsAsync()
    {
        var r = await Svc.EstablishNotificationLinkAsync(_prompt!);
        return (r.Success, r.Success ? "Bildirim bağlantısı kuruldu."
            : r.Detail == PairingDetail.HidBaitTimeout ? "Telefon bağlanmadı. Telefonda Ayarlar → Bluetooth → Diğer Aygıtlar'da bu bilgisayara dokunun."
            : "Bildirim bağlantısı kurulamadı. Bluetooth açık mı, telefon yakında mı?");
    }

    public Task<bool> NotificationActionAsync(uint uid, bool positive) => Svc.PerformNotificationActionAsync(uid, positive);
    public Task<bool> AnswerAsync(string id) => Svc.AnswerCallAsync(id);
    public Task<bool> DeclineAsync(string id) => Svc.DeclineCallAsync(id);
    public Task<bool> EndAsync(string id) => Svc.EndCallAsync(id);
    public Task<bool> MuteAsync(string id, bool m) => Svc.SetMuteAsync(id, m);
    public Task<bool> AudioOnPcAsync(string id, bool on) => Svc.SetAudioOnPcAsync(id, on);
    public Task<bool> DialAsync(string number) => Svc.DialAsync(number);
    public Task<bool> SendMessageAsync(string address, string text) => Svc.SendMessageAsync(address, text);

    public Task<bool> MediaAsync(string word) => Svc.MediaCommandAsync(word switch
    {
        "oynat" => AmsRemoteCommandId.Play,
        "duraklat" => AmsRemoteCommandId.Pause,
        "sonraki" => AmsRemoteCommandId.NextTrack,
        "onceki" => AmsRemoteCommandId.PreviousTrack,
        "ses_ac" => AmsRemoteCommandId.VolumeUp,
        "ses_kis" => AmsRemoteCommandId.VolumeDown,
        _ => AmsRemoteCommandId.TogglePlayPause,
    });

    public async Task<int> SyncContactsAsync()
    {
        try { return await Svc.SyncContactsAsync(); }
        catch (Exception e) when (e is not DBusMethodException)
        {
            Log($"kişiler: {e.Message}");
            throw new DBusMethodException("org.angoraos.NitroDrop.Error.Contacts", "Kişiler alınamadı. Telefonda bu bilgisayar için “Kişileri Eşzamanla” açık olmalı.");
        }
    }

    // ---------------- contacts → ~/.local/share/angora/telefon/<adres>/ (Kişiler reads it, read-only) ----------------

    private int ImportVCards(string vcf)
    {
        var dev = _svc?.Device;
        if (dev == null) return 0;
        var cards = SplitVCards(vcf);
        var dir = Path.Combine(_contactsRoot, dev.AddressText.Replace(":", ""));
        var tmp = dir + ".yeni";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);
        int i = 0;
        foreach (var c in cards) File.WriteAllText(Path.Combine(tmp, $"{++i:D5}.vcf"), c, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(tmp, ".telefon.json"), JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["ad"] = dev.Name, ["adres"] = dev.AddressText, ["zaman"] = DateTimeOffset.Now.ToString("O"),
        }, PhoneJson.Default.DictionaryStringString));
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.Move(tmp, dir);
        Log($"{cards.Count} kişi → {dir}");
        return cards.Count;
    }

    internal static List<string> SplitVCards(string vcf)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool inside = false;
        foreach (var raw in vcf.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)) { inside = true; sb.Clear(); }
            if (inside) sb.Append(line).Append("\r\n");
            if (inside && line.StartsWith("END:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                inside = false;
                list.Add(sb.ToString());
            }
        }
        return list;
    }

    // ---------------- iPhone notifications → desktop notifications (calls go to angora-arama via signals) ----------------

    private async Task MirrorAsync(PhoneNotification n)
    {
        if (_notes() is not { } notes || !n.AttributesLoaded || n.IsPreExisting) return;
        if (n.Category is AncsCategoryId.IncomingCall or AncsCategoryId.MissedCall) return;
        var app = string.IsNullOrWhiteSpace(n.AppDisplayName) ? "iPhone" : n.AppDisplayName!;
        var title = string.Join(" · ", new[] { n.Title, n.Subtitle }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (title.Length == 0) title = app;
        var actions = new List<NotificationAction>();
        if (n.HasPositiveAction) actions.Add(new("olumlu", string.IsNullOrWhiteSpace(n.PositiveActionLabel) ? "Tamam" : n.PositiveActionLabel!));
        if (n.HasNegativeAction) actions.Add(new("olumsuz", string.IsNullOrWhiteSpace(n.NegativeActionLabel) ? "Sil" : n.NegativeActionLabel!));
        _mirrored.TryGetValue(n.Uid, out var old);
        var id = await notes.ShowAsync(title, n.Message ?? "", actions, key =>
        {
            if (key is "olumlu" or "olumsuz") _ = _svc?.PerformNotificationActionAsync(n.Uid, key == "olumlu");
        }, null, replaces: old, icon: "phone", appName: app, desktopEntry: "");
        if (id != 0) _mirrored[n.Uid] = id;
    }

    private async Task UnmirrorAsync(uint uid)
    {
        if (_mirrored.TryRemove(uid, out var id) && _notes() is { } notes) await notes.CloseAsync(id);
    }

    // ---------------- Bluetooth pairing prompts → desktop notification with buttons ----------------

    private sealed class PromptBridge(PhoneHub hub) : IPairingPrompt
    {
        public async Task<bool> ConfirmAsync(PairingKind kind, string deviceName, string? pin, CancellationToken ct)
        {
            hub.PairingPrompt?.Invoke("", deviceName, pin ?? "", true);
            if (hub._notes() is not { } notes) return kind == PairingKind.ConfirmOnly;
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var body = string.IsNullOrEmpty(pin) ? $"{deviceName} bu bilgisayarla eşleşmek istiyor."
                : $"Kod: {pin}\n{deviceName} ekranında aynı kod görünüyorsa onaylayın.";
            var id = await notes.ShowAsync($"{deviceName} ile eşleştirme", body,
                [new("onayla", "Eşleştir"), new("reddet", "Reddet")], k => answer.TrySetResult(k == "onayla"),
                () => answer.TrySetResult(false), timeoutMs: 0, icon: "phone");
            try { return await answer.Task.WaitAsync(TimeSpan.FromSeconds(60), ct); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { return false; }
            finally { await notes.CloseAsync(id); }
        }

        public Task<string?> ProvidePinAsync(string deviceName, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_svc is { } s) { _svc = null; try { await s.DisposeAsync(); } catch (Exception e) { Log(e.Message); } }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class PhoneJson : System.Text.Json.Serialization.JsonSerializerContext;

// NitroDrop.Linux: "angora-drop doktor" — checks this computer for NitroDrop in plain Turkish (no jargon in the verdict
// lines; the technical block at the end is for support). Works without root. Copyright (c) 2026 Nitrobyte.

using System.Diagnostics;
using System.Text;
using Nitro.Awdl.Linux;

namespace NitroDrop.Linux;

public static class Doctor
{
    /// <summary>Card families and what they do for the iPhone link (shown by `angora-drop doktor --liste`).</summary>
    public static readonly (string Driver, string Cards, string Verdict)[] SupportList =
    [
        ("iwlwifi", "Intel Wi-Fi 6/6E/7: AX200, AX201, AX203, AX210, AX211, BE200, 9260, 9560 ve benzerleri",
            "Çalışır (denenmiş aile). iPhone bağlantısı açıkken Wi-Fi internet kesilir."),
        ("iwlwifi", "Intel 7265, 8260, 8265", "Çalışmaz: kartın yazılımı bu kipte kilitleniyor. Aynı ağ üzerinden paylaşım çalışır."),
        ("mt7925e / mt7921e / mt7921u / mt7922", "MediaTek Wi-Fi 6/6E/7 (çoğu AMD dizüstü, Framework, bazı USB çubuklar)",
            "Çalışır (mt7925e denenmiş; diğerleri aynı yolu kullanır)."),
        ("mt76x2u / mt7601u / ath9k / ath9k_htc / rt2800usb / carl9170", "Eski MediaTek, Atheros ve Ralink kartlar ile USB çubuklar",
            "Genelde çalışır (kart doğrudan bağlantıyı destekliyorsa); denenmedi."),
        ("rtw88 / rtw89 / rtl8xxxu", "Realtek kartlar", "Çoğunlukla çalışmaz: paket gönderme kipi eksik. Aynı ağ üzerinden paylaşım çalışır."),
        ("brcmfmac / wl / ath10k / ath11k / ath12k", "Broadcom, Qualcomm Atheros (yeni)", "Çalışmaz: kart bu kipi desteklemiyor. Aynı ağ üzerinden paylaşım çalışır."),
    ];

    public static int Run(bool list)
    {
        var o = Console.Out;
        if (list)
        {
            o.WriteLine("NitroDrop: iPhone ve Mac ile doğrudan paylaşım için Wi-Fi kartları");
            o.WriteLine();
            foreach (var (drv, cards, verdict) in SupportList) o.WriteLine($"• {cards}\n    {verdict}\n    (sürücü: {drv})");
            o.WriteLine();
            o.WriteLine("Kart desteklemese de NitroDrop aynı Wi-Fi/kablolu ağdaki NitroDrop'lu bilgisayarlarla ve AngoraOS aygıtlarıyla çalışır.");
            return 0;
        }

        var tech = new StringBuilder();
        o.WriteLine("NitroDrop denetimi");
        o.WriteLine("==================");

        // 1. Wi-Fi card
        var caps = WifiCapabilities.Detect(l => tech.AppendLine("iw: " + l));
        bool apple = false;
        if (caps.Count == 0)
        {
            Line(false, "Wi-Fi kartı bulunamadı.");
            o.WriteLine("    iPhone ve Mac ile doğrudan paylaşım için Wi-Fi gerekir. Aynı ağdaki aygıtlarla (kablolu) paylaşım çalışır.");
        }
        foreach (var c in caps)
        {
            var name = CardName(c.Phy.Name) ?? "Wi-Fi kartı";
            var pci = WifiCapabilities.PciDeviceOf(c.Phy.Name);
            tech.AppendLine($"{c.Phy.Name}: {c.NetDevice ?? "-"} sürücü={c.Driver ?? "?"} pci={pci ?? "-"} kip={c.Mode} kanal={c.Channel} denenmis={c.KnownGood} "
                + $"kipler=[{string.Join(", ", c.Phy.InterfaceModes)}] aktif_izleme={c.Phy.ActiveMonitor}");
            if (c.Mode != AwdlRadioMode.None)
            {
                apple = true;
                Line(true, $"{name}: iPhone ve Mac ile doğrudan paylaşımı destekliyor{(c.KnownGood ? "." : " (bu kart modeliyle henüz denenmedi).")}");
                o.WriteLine("    iPhone'dan dosya alırken ya da iPhone'a gönderirken Wi-Fi internet kısa süre kesilir,");
                o.WriteLine("    bitince kendiliğinden geri gelir. (Kablolu internet varsa hiç kesilmez.)");
            }
            else
            {
                Line(false, $"{name}: iPhone ve Mac ile doğrudan paylaşımı desteklemiyor.");
                o.WriteLine($"    Neden: {c.Reason}");
                o.WriteLine("    NitroDrop yine de aynı ağdaki aygıtlarla paylaşır. Desteklenen kartlar: angora-drop doktor --liste");
            }
        }
        if (RfKill("wlan")) { Line(false, "Wi-Fi kapalı (uçak kipi ya da Wi-Fi anahtarı). Açın ve yeniden deneyin."); apple = false; }

        // 2. Bluetooth (iPhone wake-up + phone link)
        bool bt = Directory.Exists("/sys/class/bluetooth") && Directory.EnumerateDirectories("/sys/class/bluetooth", "hci*").Any();
        bool btOff = RfKill("bluetooth");
        var btd = Run("systemctl", "is-active", "bluetooth")?.Trim();
        tech.AppendLine($"bluetooth: hci={bt} rfkill={btOff} bluetoothd={btd}");
        if (!bt) Line(false, "Bluetooth bulunamadı. iPhone bu bilgisayarı daha geç fark eder; telefon bildirimleri ve aramalar çalışmaz.");
        else if (btOff) Line(false, "Bluetooth kapalı. Açarsanız iPhone bu bilgisayarı hemen görür, telefon bildirimleri de gelir.");
        else if (btd != "active") Line(false, "Bluetooth hizmeti çalışmıyor.");
        else
        {
            Line(true, "Bluetooth hazır.");
            // The same wake-up advert the Wi-Fi helper sends: without it an iPhone finds this computer late or not at all.
            var err = AdvertTest(l => tech.AppendLine("yayin: " + l));
            if (err != null) tech.AppendLine("yayin: " + err);
            Line(err == null, err == null ? "iPhone'a \"buradayım\" yayını yapılabiliyor." : "iPhone'a \"buradayım\" yayını yapılamadı; iPhone bu bilgisayarı geç fark edebilir.");
        }

        // 3. Services
        var user = Run("systemctl", "--user", "is-active", "angora-drop.service")?.Trim();
        bool listening = Listening(8770);
        tech.AppendLine($"angora-drop.service={user} 8770={listening}");
        if (user == "active" || listening) Line(true, "NitroDrop hizmeti çalışıyor.");
        else Line(false, "NitroDrop hizmeti çalışmıyor. Ayarlar → NitroDrop'u açın ya da oturumu yeniden açın.");

        bool sock = File.Exists("/run/angora-drop/radyo.sock");
        bool helperUser = Run("getent", "passwd", "angora-drop") is { Length: > 0 };
        tech.AppendLine($"radyo.sock={sock} angora-drop-kullanici={helperUser}");
        if (apple)
        {
            if (sock) Line(true, "Wi-Fi yardımcısı kurulu.");
            else Line(false, "Wi-Fi yardımcısı kurulu değil; iPhone bağlantısı açılamaz. (NitroDrop paketini yeniden kurun.)");
        }

        // 4. Network
        var lan = LanAddresses();
        tech.AppendLine($"ag: {string.Join(", ", lan)}");
        if (lan.Count > 0) Line(true, "Ağa bağlı: aynı ağdaki NitroDrop'lu aygıtlar bu bilgisayarı görebilir.");
        else Line(false, "Bir ağa bağlı değil: aynı ağdaki aygıtlarla paylaşım için Wi-Fi'ye ya da kabloya bağlanın.");

        // 5. Call audio (PipeWire telephony)
        var busNames = Run("busctl", "--user", "--no-pager", "--acquired", "list") ?? "";
        bool tel = busNames.Contains("org.pipewire.Telephony", StringComparison.Ordinal);
        tech.AppendLine($"pipewire-telephony={tel}");
        if (bt) Line(tel, tel ? "Telefon aramalarının sesi bu bilgisayardan verilebilir." : "Telefon aramaları yanıtlanabilir; sesi telefonda kalır.");

        o.WriteLine();
        o.WriteLine(apple ? "Sonuç: iPhone/Mac ile doğrudan paylaşım ve aynı ağ üzerinden paylaşım kullanılabilir."
                          : "Sonuç: iPhone/Mac ile doğrudan paylaşım bu bilgisayarda yok; NitroDrop aynı ağ üzerinden çalışır.");
        o.WriteLine();
        o.WriteLine("Teknik ayrıntı (destek isterseniz bu bölümü de gönderin):");
        tech.AppendLine($"cekirdek: {Run("uname", "-r")?.Trim()}");
        tech.AppendLine($"surum: {typeof(Doctor).Assembly.GetName().Version?.ToString(3)}");
        foreach (var l in tech.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)) o.WriteLine("  " + l);
        return apple ? 0 : 2;
    }

    private static string? AdvertTest(Action<string> log)
    {
        try
        {
            return Task.Run(async () =>
            {
                await using var a = new Radio.BlueZAdvertiser(log);
                await a.StartAsync(CancellationToken.None).ConfigureAwait(false);
                return (string?)null;
            }).GetAwaiter().GetResult();
        }
        catch (Exception e) { return e.Message; }
    }

    private static void Line(bool ok, string text) => Console.Out.WriteLine($"{(ok ? "[ tamam ]" : "[ dikkat ]")} {text}");

    /// <summary>"Intel Corporation Wi-Fi 6 AX203" from lspci (PCI) or the USB product string.</summary>
    internal static string? CardName(string phy)
    {
        try
        {
            var dev = new DirectoryInfo($"/sys/class/ieee80211/{phy}/device");
            var real = dev.ResolveLinkTarget(true)?.FullName ?? dev.FullName;
            var slot = Path.GetFileName(real);
            if (slot.Count(c => c == ':') == 2 && slot.Contains('.'))
            {
                var mm = Run("lspci", "-mm", "-s", slot);
                if (mm != null)
                {
                    var parts = mm.Split('"').Where((_, i) => i % 2 == 1).ToArray();   // "class" "vendor" "device" …
                    if (parts.Length >= 3) return $"{Short(parts[1])} {parts[2]}".Trim();
                }
            }
            var usb = Directory.GetParent(real)?.FullName;
            if (usb != null && File.Exists(Path.Combine(usb, "product")))
                return (File.Exists(Path.Combine(usb, "manufacturer")) ? File.ReadAllText(Path.Combine(usb, "manufacturer")).Trim() + " " : "")
                       + File.ReadAllText(Path.Combine(usb, "product")).Trim() + " (USB)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string Short(string vendor) => vendor.Replace(" Corporation", "").Replace(" Inc.", "").Replace(", Inc.", "").Trim();

    private static bool RfKill(string type)
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories("/sys/class/rfkill"))
            {
                if (File.ReadAllText(Path.Combine(d, "type")).Trim() != type) continue;
                if (File.ReadAllText(Path.Combine(d, "soft")).Trim() == "1" || File.ReadAllText(Path.Combine(d, "hard")).Trim() == "1") return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static bool Listening(int port)
    {
        var hex = ":" + port.ToString("X4") + " ";
        foreach (var f in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            try
            {
                if (File.ReadLines(f).Skip(1).Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 3 } p
                    && (p[1] + " ").EndsWith(hex, StringComparison.Ordinal) && p[3] == "0A")) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private static List<string> LanAddresses()
    {
        var list = new List<string>();
        foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || n.Name is "lo" or "awdl0") continue;
            foreach (var a in n.GetIPProperties().UnicastAddresses)
                if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) list.Add($"{n.Name} {a.Address}");
        }
        return list;
    }

    private static string? Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var s = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return s;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }
}

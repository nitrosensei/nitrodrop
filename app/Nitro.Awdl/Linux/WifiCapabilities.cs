// Nitro.Awdl: what a Linux Wi-Fi card can do for AWDL, read from `iw list` and sysfs. Copyright (c) 2026 Nitrobyte.
//
// AWDL from user space (owly's approach, https://github.com/t4t5/owly, MIT) needs: monitor mode with frame injection,
// and the hardware ACKing unicast frames sent to our AWDL address — either an "active monitor" interface
// (NL80211_FEATURE_ACTIVE_MONITOR) or an IBSS interface on the AWDL BSSID next to a plain monitor interface
// (owly's iwlwifi profile). Plus a usable social channel (6, or 44/149) that allows transmitting (no "no IR").

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nitro.Awdl.Linux;

/// <summary>How the AWDL radio would be set up on a phy.</summary>
public enum AwdlRadioMode
{
    /// <summary>Unusable for AWDL.</summary>
    None,
    /// <summary>One monitor interface with the "active" flag: injects, captures and ACKs frames to its MAC.</summary>
    ActiveMonitor,
    /// <summary>The card's interface joins an IBSS on the AWDL BSSID (firmware ACKs), plus a monitor interface for raw RX/TX.</summary>
    IbssPlusMonitor,
}

public sealed record PhyChannel(int Number, int FreqMhz, bool Disabled, bool NoIr);

/// <summary>One wiphy as `iw list` describes it.</summary>
public sealed record PhyInfo
{
    public required string Name { get; init; }
    public IReadOnlyList<string> InterfaceModes { get; init; } = [];
    public bool ActiveMonitor { get; init; }
    public IReadOnlyList<PhyChannel> Channels { get; init; } = [];
    /// <summary>Raw "valid interface combinations" lines (informational).</summary>
    public IReadOnlyList<string> Combinations { get; init; } = [];

    public bool Supports(string mode) => InterfaceModes.Any(m => m.Equals(mode, StringComparison.OrdinalIgnoreCase));

    /// <summary>A channel we may transmit on (present, enabled, IR allowed).</summary>
    public bool CanTransmitOn(int channel) => Channels.Any(c => c.Number == channel && !c.Disabled && !c.NoIr);
}

/// <summary>The verdict for one card, with the netdev and driver it belongs to.</summary>
public sealed record AwdlCapability
{
    public required PhyInfo Phy { get; init; }
    public string? NetDevice { get; init; }
    public string? Driver { get; init; }
    public AwdlRadioMode Mode { get; init; }
    /// <summary>The social channel the radio would sit on (owly's Fixed presence): 6 if allowed, else 149, else 44.</summary>
    public int Channel { get; init; }
    /// <summary>Why not (Turkish, user-facing), when <see cref="Mode"/> is None.</summary>
    public string? Reason { get; init; }
    /// <summary>Drivers owly has run AWDL on (its captures / driver profiles); others are "should work, unverified".</summary>
    public bool KnownGood { get; init; }
}

public static class WifiCapabilities
{
    /// <summary>Drivers owly reports working: iwlwifi (exclusive, ch 6, IBSS profile) and mt7925e (captures on ch 44).</summary>
    public static readonly IReadOnlySet<string> OwlyDrivers = new HashSet<string>(StringComparer.Ordinal) { "iwlwifi", "mt7925e" };

    private static readonly Regex Wiphy = new(@"^Wiphy\s+(\S+)", RegexOptions.Compiled);
    private static readonly Regex Freq = new(@"^\*\s+(\d+(?:\.\d+)?)\s+MHz\s+\[(\d+)\](.*)$", RegexOptions.Compiled);

    /// <summary>Parses the output of `iw list` (one block per "Wiphy phyN").</summary>
    public static IReadOnlyList<PhyInfo> ParseIwList(string text)
    {
        var result = new List<PhyInfo>();
        string? name = null;
        List<string> modes = [], combos = [];
        List<PhyChannel> chans = [];
        bool active = false;
        string section = "";

        void Flush()
        {
            if (name != null)
                result.Add(new PhyInfo { Name = name, InterfaceModes = modes, ActiveMonitor = active, Channels = chans, Combinations = combos });
            modes = []; combos = []; chans = []; active = false; section = "";
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = Wiphy.Match(line);
            if (m.Success) { Flush(); name = m.Groups[1].Value; continue; }
            if (name == null) continue;
            int indent = line.Length - line.TrimStart('\t', ' ').Length;
            var t = line.Trim();
            if (t.Length == 0) continue;

            if (t.StartsWith("Device supports active monitor", StringComparison.Ordinal)) { active = true; continue; }
            if (t.StartsWith("Supported interface modes:", StringComparison.Ordinal)) { section = "modes"; continue; }
            if (t.StartsWith("valid interface combinations:", StringComparison.Ordinal)) { section = "combos"; continue; }
            if (t.StartsWith("Frequencies:", StringComparison.Ordinal)) { section = "freqs"; continue; }

            if (section == "modes")
            {
                if (t.StartsWith("* ", StringComparison.Ordinal)) { modes.Add(t[2..].Trim()); continue; }
                section = "";
            }
            else if (section == "freqs")
            {
                var f = Freq.Match(t);
                if (f.Success)
                {
                    var rest = f.Groups[3].Value;
                    chans.Add(new PhyChannel(int.Parse(f.Groups[2].Value, CultureInfo.InvariantCulture),
                        (int)double.Parse(f.Groups[1].Value, CultureInfo.InvariantCulture),
                        rest.Contains("(disabled)", StringComparison.Ordinal),
                        rest.Contains("no IR", StringComparison.Ordinal) || rest.Contains("passive scanning", StringComparison.Ordinal)
                            || rest.Contains("no IBSS", StringComparison.Ordinal)));
                    continue;
                }
                // "* 2412.0 MHz" continuation lines (newer iw prints per-channel details below) stay in the section
                if (!t.StartsWith("*", StringComparison.Ordinal) && indent <= 2) section = "";
                continue;
            }
            else if (section == "combos")
            {
                if (t.StartsWith("* ", StringComparison.Ordinal) || t.StartsWith("total", StringComparison.Ordinal)
                    || t.StartsWith("#", StringComparison.Ordinal)) { combos.Add(t.TrimStart('*', ' ')); continue; }
                section = "";
            }
        }
        Flush();
        return result;
    }

    /// <summary>
    /// Intel cards whose firmware asserts when an ad-hoc (IBSS) cell starts — owly's drivers.toml lists 7265, 8260 and
    /// 8265 as broken. PCI device ids (vendor 8086).
    /// </summary>
    public static readonly IReadOnlySet<string> BrokenIntelIbss = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "0x095a", "0x095b",            // Wireless 7265
        "0x24f3", "0x24f4",            // Wireless 8260
        "0x24fd",                      // Wireless 8265 / 8275
    };

    /// <summary>The AWDL verdict for one phy.</summary>
    public static AwdlCapability Assess(PhyInfo phy, string? netDevice, string? driver, string? pciDevice = null)
    {
        if (driver == "iwlwifi" && pciDevice != null && BrokenIntelIbss.Contains(pciDevice))
            return new AwdlCapability
            {
                Phy = phy, NetDevice = netDevice, Driver = driver, Mode = AwdlRadioMode.None, KnownGood = false,
                Reason = "Bu Intel Wi-Fi kartının (7265/8260/8265) yazılımı iPhone bağlantısı kipinde kilitleniyor; bu kartla iPhone'a doğrudan bağlanılamaz.",
            };
        int channel = phy.CanTransmitOn(6) ? 6 : phy.CanTransmitOn(149) ? 149 : phy.CanTransmitOn(44) ? 44 : 0;
        bool known = driver != null && OwlyDrivers.Contains(driver);
        AwdlCapability No(string reason) => new() { Phy = phy, NetDevice = netDevice, Driver = driver, Mode = AwdlRadioMode.None, Reason = reason, KnownGood = known };

        if (!phy.Supports("monitor"))
            return No("Bu Wi-Fi kartı AirDrop için gereken izleme kipini desteklemiyor.");
        if (channel == 0)
            return No("Bu Wi-Fi kartı, bulunduğunuz ülkenin ayarıyla iPhone ve Mac'in kullandığı kanallarda yayın yapamıyor.");
        var mode = phy.ActiveMonitor ? AwdlRadioMode.ActiveMonitor
            : phy.Supports("IBSS") ? AwdlRadioMode.IbssPlusMonitor
            : AwdlRadioMode.None;
        if (mode == AwdlRadioMode.None)
            return No("Bu Wi-Fi kartı iPhone ve Mac ile doğrudan bağlantıyı tam desteklemiyor; onlardan dosya alınamaz.");
        // The IBSS profile joins the cell on channel 6 (2.4 GHz IBSS is what iwlwifi allows; 5 GHz IBSS is usually no-IR).
        if (mode == AwdlRadioMode.IbssPlusMonitor && !phy.CanTransmitOn(6))
            return No("Bu Wi-Fi kartı iPhone ve Mac'in kullandığı kanalda doğrudan bağlantı kuramıyor.");
        return new AwdlCapability
        {
            Phy = phy, NetDevice = netDevice, Driver = driver, Mode = mode, KnownGood = known,
            Channel = mode == AwdlRadioMode.IbssPlusMonitor ? 6 : channel,
        };
    }

    /// <summary>Runs `iw list` and reads sysfs for every Wi-Fi card. Works unprivileged. Empty when there is none (or no iw).</summary>
    public static IReadOnlyList<AwdlCapability> Detect(Action<string>? log = null)
    {
        if (!OperatingSystem.IsLinux()) return [];
        string text;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("iw", "list") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log?.Invoke($"iw list: {e.Message}");
            return [];
        }
        return ParseIwList(text).Select(phy => Assess(phy, NetDeviceOf(phy.Name), DriverOf(phy.Name), PciDeviceOf(phy.Name))).ToList();
    }

    /// <summary>The network interface on a phy (/sys/class/ieee80211/phyN/device/net/*), if any.</summary>
    public static string? NetDeviceOf(string phy)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/sys/class/net"))
            {
                var link = Path.Combine(dir, "phy80211");
                if (!Directory.Exists(link)) continue;
                var target = new DirectoryInfo(link).ResolveLinkTarget(true)?.Name ?? Path.GetFileName(link);
                if (target == phy) return Path.GetFileName(dir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>PCI device id ("0x2723") of a phy's card, or null (USB / not PCI).</summary>
    public static string? PciDeviceOf(string phy)
    {
        try
        {
            var f = $"/sys/class/ieee80211/{phy}/device/device";
            return File.Exists(f) ? File.ReadAllText(f).Trim() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The kernel driver of a phy (basename of /sys/class/ieee80211/phyN/device/driver).</summary>
    public static string? DriverOf(string phy)
    {
        try
        {
            var link = new DirectoryInfo($"/sys/class/ieee80211/{phy}/device/driver");
            return link.Exists ? link.ResolveLinkTarget(true)?.Name : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

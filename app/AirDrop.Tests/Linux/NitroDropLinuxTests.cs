using AirDrop.Core.Devices;
using Nitro.Awdl;
using Nitro.Awdl.Ipc;
using Nitro.Awdl.Linux;
using NitroDrop.Linux.Daemon;
using NitroDrop.Linux.Radio;

namespace AirDrop.Tests.Linux;

/// <summary>angora-drop pieces that run anywhere: radiotap codec, `iw list` verdicts, device kinds, settings file, card MAC.</summary>
public class NitroDropLinuxTests
{
    // ---------------- AirDrop sender advert ----------------

    [Theory]
    [InlineData("0512402FA2AB000000000314C009D6DC2F814B00", -29, true)]            // iPhone with the AirDrop sheet open
    [InlineData("1002033B0512402FA2AB000000000314C009D6DC2F814B00", -50, true)]    // behind another Apple item
    [InlineData("0512402FA2AB000000000314C009D6DC2F814B00", -85, false)]           // a neighbour
    [InlineData("1006331E8B2C0A48", -30, false)]                                   // ordinary iPhone chatter
    [InlineData("0512402F", -30, false)]                                           // cut short
    [InlineData("", -30, false)]
    public void AirDropListener_KnowsASender(string hex, int rssi, bool sender) =>
        Assert.Equal(sender, AirDropListener.IsSender(Convert.FromHexString(hex), rssi));

    [Fact]
    public void SenderWindow_FollowsTheSheet_AndClosesSoonAfterAFile()
    {
        var t = new DateTime(2026, 12, 22, 20, 0, 0, DateTimeKind.Utc);
        var w = new SenderWindow();
        Assert.True(w.Heard(t));
        Assert.False(w.Heard(t.AddSeconds(5)));
        Assert.Equal(t.AddSeconds(35), w.Until);
        w.Done(t.AddSeconds(10));
        for (int s = 11; s < 60; s += 3) Assert.False(w.Heard(t.AddSeconds(s)));   // the sheet stays on the screen
        Assert.Equal(t.AddSeconds(25), w.Until);
        Assert.True(w.Heard(t.AddSeconds(80)));                                    // a new sheet
    }

    // ---------------- radiotap ----------------

    [Fact]
    public void Radiotap_TxHeaders_ParseBack()
    {
        var legacy = Radiotap.TxHeader(TxRate.Legacy(12), noAck: true);
        Assert.Equal(12, legacy.Length);
        Assert.True(Radiotap.TryParse(legacy, out var l));
        Assert.Equal(12, l.HeaderLength);
        Assert.Equal((byte)12, l.LegacyRate);

        var ht = Radiotap.TxHeader(TxRate.Ht(7, sgi: true), noAck: false);
        Assert.Equal(15, ht.Length);
        Assert.True(Radiotap.TryParse(ht, out var h));
        Assert.Equal((byte)7, h.McsIndex);
        Assert.Null(h.LegacyRate);
    }

    [Fact]
    public void Radiotap_RxFrame_FieldsAlignedAndFcsStripped()
    {
        // present = TSFT | Flags | Rate | Channel | dBm signal (bits 0,1,2,3,5); TSFT at offset 8 (8-aligned),
        // flags 16, rate 17, channel 18..21 (2-aligned), signal 22 → header 23 bytes.
        var hdr = new byte[23];
        hdr[2] = 23;
        BitConverter.GetBytes(0b10_1111u).CopyTo(hdr, 4);
        BitConverter.GetBytes(123456789UL).CopyTo(hdr, 8);
        hdr[16] = Radiotap.FlagFcs;
        hdr[17] = 12;
        BitConverter.GetBytes((ushort)2437).CopyTo(hdr, 18);
        hdr[22] = unchecked((byte)-48);
        var frame = Enumerable.Range(0, 30).Select(i => (byte)i).ToArray();
        var packet = hdr.Concat(frame).Concat(new byte[] { 0xde, 0xad, 0xbe, 0xef }).ToArray();

        Assert.True(Radiotap.TryParse(packet, out var info));
        Assert.Equal(23, info.HeaderLength);
        Assert.Equal(123456789UL, info.Tsft);
        Assert.Equal((ushort)2437, info.FrequencyMhz);
        Assert.Equal((sbyte)-48, info.AntennaSignalDbm);
        Assert.True(info.HasFcs);
        Assert.Equal(frame, Radiotap.FramePayload(packet, info));
    }

    [Fact]
    public void Radiotap_BadFcsAndTruncated_AreDropped()
    {
        var hdr = new byte[9];
        hdr[2] = 9;
        BitConverter.GetBytes(0b10u).CopyTo(hdr, 4);
        hdr[8] = Radiotap.FlagFcs | Radiotap.FlagBadFcs;
        var packet = hdr.Concat(new byte[40]).ToArray();
        Assert.True(Radiotap.TryParse(packet, out var info));
        Assert.Null(Radiotap.FramePayload(packet, info));
        Assert.False(Radiotap.TryParse(new byte[] { 0, 0, 200, 0, 0, 0, 0, 0 }, out _));
    }

    // ---------------- iw list ----------------

    private const string IwIntel = """
        Wiphy phy0
        	wiphy index: 0
        	Band 1:
        		Frequencies:
        			* 2412.0 MHz [1] (22.0 dBm)
        			* 2437.0 MHz [6] (22.0 dBm)
        			* 2484.0 MHz [14] (disabled)
        	Band 2:
        		Frequencies:
        			* 5220.0 MHz [44] (22.0 dBm) (no IR)
        			* 5745.0 MHz [149] (22.0 dBm) (no IR)
        	Supported interface modes:
        		 * IBSS
        		 * managed
        		 * AP
        		 * AP/VLAN
        		 * monitor
        		 * P2P-client
        	valid interface combinations:
        		 * #{ managed } <= 1, #{ AP, P2P-client, P2P-GO } <= 1,
        		   total <= 3, #channels <= 2
        """;

    private const string IwMediatek = """
        Wiphy phy1
        	Supported interface modes:
        		 * managed
        		 * monitor
        	Band 2:
        		Frequencies:
        			* 5220.0 MHz [44] (20.0 dBm)
        	Device supports active monitor (which will ACK incoming frames)
        """;

    private const string IwNoMonitor = """
        Wiphy phy2
        	Supported interface modes:
        		 * managed
        		 * AP
        	Band 1:
        		Frequencies:
        			* 2437.0 MHz [6] (20.0 dBm)
        """;

    [Fact]
    public void IwList_Intel_IsIbssPlusMonitorOnChannel6()
    {
        var phy = Assert.Single(WifiCapabilities.ParseIwList(IwIntel));
        Assert.Equal("phy0", phy.Name);
        Assert.True(phy.Supports("monitor"));
        Assert.False(phy.ActiveMonitor);
        Assert.True(phy.CanTransmitOn(6));
        Assert.False(phy.CanTransmitOn(149));
        Assert.False(phy.CanTransmitOn(14));
        var cap = WifiCapabilities.Assess(phy, "wlan0", "iwlwifi");
        Assert.Equal(AwdlRadioMode.IbssPlusMonitor, cap.Mode);
        Assert.Equal(6, cap.Channel);
        Assert.True(cap.KnownGood);
        Assert.Null(cap.Reason);
    }

    [Fact]
    public void IwList_ActiveMonitor_PrefersItsChannel()
    {
        var cap = WifiCapabilities.Assess(Assert.Single(WifiCapabilities.ParseIwList(IwMediatek)), "wlp2s0", "mt7925e");
        Assert.Equal(AwdlRadioMode.ActiveMonitor, cap.Mode);
        Assert.Equal(44, cap.Channel);
    }

    [Fact]
    public void IwList_NoMonitor_ExplainsInPlainTurkish()
    {
        var cap = WifiCapabilities.Assess(Assert.Single(WifiCapabilities.ParseIwList(IwNoMonitor)), "wlan0", "rtw88_8822ce");
        Assert.Equal(AwdlRadioMode.None, cap.Mode);
        Assert.Equal("Bu Wi-Fi kartı AirDrop için gereken izleme kipini desteklemiyor.", cap.Reason);
        var e = Assert.Throws<RadioStackException>(() => LinuxAwdlRadioStack.Pick([cap], _ => { }));
        Assert.Equal(RadioFailureKind.Unsupported, e.Kind);
        Assert.Equal(cap.Reason, e.Message);
    }

    [Fact]
    public void Reasons_ContainNoJargon()
    {
        var phys = WifiCapabilities.ParseIwList(IwIntel + "\n" + IwMediatek + "\n" + IwNoMonitor);
        foreach (var p in phys)
        foreach (var r in new[] { WifiCapabilities.Assess(p, null, null).Reason, LinuxRadio.Describe(RadioFailureKind.Radio, null),
                     LinuxRadio.Describe(RadioFailureKind.Network, null), LinuxRadio.Describe(RadioFailureKind.AccessDenied, null) })
        {
            if (r == null) continue;
            foreach (var word in new[] { "AWDL", "BLE", "mDNS", "IBSS", "TUN", "radiotap", "nl80211" })
                Assert.DoesNotContain(word, r, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Pick_PrefersKnownGoodCard()
    {
        var phys = WifiCapabilities.ParseIwList(IwMediatek + "\n" + IwIntel);
        var caps = new[] { WifiCapabilities.Assess(phys[0], "wlx0", "mt76x2u"), WifiCapabilities.Assess(phys[1], "wlan0", "iwlwifi") };
        Assert.Equal("iwlwifi", LinuxAwdlRadioStack.Pick(caps, _ => { }).Driver);
    }

    [Fact]
    public void StableMac_IsLocalUnicastAndDeterministic()
    {
        var a = LinuxAwdlRadioStack.StableMac("0123456789abcdef0123456789abcdef");
        Assert.Equal(a, LinuxAwdlRadioStack.StableMac("0123456789abcdef0123456789abcdef"));
        Assert.NotEqual(a, LinuxAwdlRadioStack.StableMac("fedcba9876543210fedcba9876543210"));
        Assert.Equal(0x02, a[0] & 0x03);
    }

    // ---------------- device kinds (icons) ----------------

    [Theory]
    [InlineData("iPhone15,2", "iphone", "phone")]
    [InlineData("iPad13,4", "ipad", "tablet")]
    [InlineData("MacBookPro18,3", "mac", "laptop")]
    [InlineData("Macmini9,1", "mac", "desktop")]
    [InlineData("OpenDrop", "bilinmiyor", "unknown")]
    public void Kind_AppleModels(string model, string kind, string chassis)
    {
        var (k, c, _) = DropService.Kind(null, model, nitroDrop: false);
        Assert.Equal(kind, k);
        Assert.Equal(chassis, c);
    }

    [Fact]
    public void Kind_NitroDropPeers_UseTheirPlatform()
    {
        Assert.Equal("angoraos", DropService.Kind(new HostDevice { Platform = "angoraos", Chassis = "laptop" }, "MacBookPro18,3", true).Kind);
        Assert.Equal("windows", DropService.Kind(new HostDevice { Platform = "windows", Chassis = "desktop" }, "Macmini9,1", true).Kind);
        // Windows NitroDrop without hardware info claims a Mac model id: it is still a Windows PC.
        Assert.Equal("windows", DropService.Kind(null, "MacBookPro18,3", nitroDrop: true).Kind);
    }

    // ---------------- settings file ----------------

    [Fact]
    public void Settings_ReadWriteKeepsOtherKeys()
    {
        var dir = Directory.CreateTempSubdirectory("nd-ayar").FullName;
        try
        {
            var path = Path.Combine(dir, "ayarlar.json");
            File.WriteAllText(path, """{"koyu": true, "duvar": "/x/İstanbul.jpg", "nitrodrop": true, "nitrodrop_kim": 1, "ortak_pano": true}""");
            using var s = new AngoraSettings(path, null);
            Assert.Equal(Visibility.Everyone10Min, s.Current.Effective);
            Assert.True(s.Current.SharedClipboard);
            s.Write(Visibility.PairedOnly);
            s.WriteApple(true);
            var text = File.ReadAllText(path);
            Assert.Contains("\"koyu\": true", text);
            Assert.Contains("İstanbul", text);
            Assert.Contains("\"nitrodrop_kim\": 0", text);
            Assert.Equal(Visibility.PairedOnly, s.Current.Effective);
            Assert.True(s.Current.AppleRadio);
            s.Write(Visibility.Off);
            Assert.Equal(Visibility.Off, s.Current.Effective);
            Assert.Equal(Visibility.PairedOnly, s.Current.Visibility);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("kapali", Visibility.Off)]
    [InlineData("kisiler", Visibility.PairedOnly)]
    [InlineData("herkes10", Visibility.Everyone10Min)]
    [InlineData("HERKES", Visibility.Everyone)]
    public void Visibility_Words(string word, Visibility v)
    {
        Assert.Equal(v, DropSettings.Parse(word));
        Assert.Equal(v, DropSettings.Parse(DropSettings.Word(v)));
    }
}

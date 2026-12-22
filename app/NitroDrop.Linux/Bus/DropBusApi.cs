// NitroDrop.Linux: the session D-Bus API — org.angoraos.NitroDrop at /org/angoraos/NitroDrop, interface
// org.angoraos.NitroDrop1. Used by Sistem Ayarları, Dosyalar (share menu), Müzik and `busctl --user`.
// Copyright (c) 2026 Nitrobyte.
//
// Methods
//   Durum() → a{sv}                    gorunurluk, acik, ad, alici_klasor, herkes_bitis (unix s, 0), pano, pano_var,
//                                      apple {durum, ileti, kart_uygun, kart_ileti}, surum, kimlik
//   Cihazlar() → aa{sv}                nearby send targets: kimlik, ad, tur (iphone|ipad|mac|windows|angoraos|android|
//                                      linux|apple|bilinmiyor), kasa, model, baglanti (lan|apple), eslesmis, senkron_kimlik
//   SenkronCihazlari() → aa{sv}        NitroDrop devices (pairing): kimlik, ad, tur, cevrimici, eslesmis, adres, yetenekler
//   Aktarimlar() → aa{sv}              recent transfers (see AktarimDegisti)
//   Gonder(s cihaz, as dosyalar) → s   transfer id
//   BaglantiGonder(s cihaz, s url) → s
//   PanoGonder(s cihaz) → s
//   Iptal(s aktarim) → b
//   Yanitla(s istek, b kabul) → b      answer an incoming request (same as the notification buttons)
//   Gorunurluk(s kapali|kisiler|herkes10|herkes)
//   AppleBaglantisi(b ac)              iPhone/Mac link on/off (writes nitrodrop_apple)
//   Eslestir(s senkron_kimlik)         start pairing; code arrives in EslesmeKodu, result in EslesmeBitti
//   EslesmeYanitla(s senkron_kimlik, b onay)
//   EslesmeyiKaldir(s senkron_kimlik)
//   AppleAra(u saniye)                 the share menu is looking for iPhones/Macs: run the Wi-Fi link for that long when
//                                      it is on demand (Wi-Fi is the internet connection); apple_bitis says until when
// Signals
//   DurumDegisti(), CihazlarDegisti(), GelenIstek(s istek, a{sv}), AktarimDegisti(s aktarim, a{sv}),
//   EslesmeKodu(s senkron_kimlik, s ad, s kod, b baslatan), EslesmeBitti(s senkron_kimlik, b basarili, s ileti)

using NitroDrop.Linux.Daemon;
using NitroDrop.Linux.Radio;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Bus;

public sealed class DropBusApi
{
    public const string BusName = "org.angoraos.NitroDrop";
    public const string ObjPath = "/org/angoraos/NitroDrop";
    public const string Iface = "org.angoraos.NitroDrop1";

    /// <summary>
    /// The interface AngoraOS Müzik uses (docs/muzik-senkron.md §1): Peers() → aa{sv} {id, name, model, paired, online,
    /// caps (as), storageTotal (t), storageFree (t)} and Call(peer, method, path, body, contentType) → (i status, ay body),
    /// a signed request under /nitrosync/v1 with the pinned certificate.
    /// </summary>
    public const string AppIface = "org.angoraos.NitroDrop";

    private const string AppXml = """
        <interface name="org.angoraos.NitroDrop">
          <method name="Peers"><arg type="aa{sv}" direction="out"/></method>
          <method name="Call"><arg name="peer" type="s" direction="in"/><arg name="method" type="s" direction="in"/><arg name="path" type="s" direction="in"/><arg name="body" type="ay" direction="in"/><arg name="contentType" type="s" direction="in"/><arg name="status" type="i" direction="out"/><arg name="response" type="ay" direction="out"/></method>
        </interface>
        """;

    private const string Xml = """
        <interface name="org.angoraos.NitroDrop1">
          <method name="Durum"><arg type="a{sv}" direction="out"/></method>
          <method name="Cihazlar"><arg type="aa{sv}" direction="out"/></method>
          <method name="SenkronCihazlari"><arg type="aa{sv}" direction="out"/></method>
          <method name="Aktarimlar"><arg type="aa{sv}" direction="out"/></method>
          <method name="Gonder"><arg name="cihaz" type="s" direction="in"/><arg name="dosyalar" type="as" direction="in"/><arg type="s" direction="out"/></method>
          <method name="BaglantiGonder"><arg name="cihaz" type="s" direction="in"/><arg name="url" type="s" direction="in"/><arg type="s" direction="out"/></method>
          <method name="PanoGonder"><arg name="cihaz" type="s" direction="in"/><arg type="s" direction="out"/></method>
          <method name="Iptal"><arg name="aktarim" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <method name="Yanitla"><arg name="istek" type="s" direction="in"/><arg name="kabul" type="b" direction="in"/><arg type="b" direction="out"/></method>
          <method name="Gorunurluk"><arg name="kim" type="s" direction="in"/></method>
          <method name="AppleBaglantisi"><arg name="ac" type="b" direction="in"/></method>
          <method name="Eslestir"><arg name="senkron_kimlik" type="s" direction="in"/></method>
          <method name="EslesmeYanitla"><arg name="senkron_kimlik" type="s" direction="in"/><arg name="onay" type="b" direction="in"/></method>
          <method name="EslesmeyiKaldir"><arg name="senkron_kimlik" type="s" direction="in"/></method>
          <method name="AppleAra"><arg name="saniye" type="u" direction="in"/></method>
          <signal name="DurumDegisti"/>
          <signal name="CihazlarDegisti"/>
          <signal name="GelenIstek"><arg type="s"/><arg type="a{sv}"/></signal>
          <signal name="AktarimDegisti"><arg type="s"/><arg type="a{sv}"/></signal>
          <signal name="EslesmeKodu"><arg type="s"/><arg type="s"/><arg type="s"/><arg type="b"/></signal>
          <signal name="EslesmeBitti"><arg type="s"/><arg type="b"/><arg type="s"/></signal>
        </interface>
        """;

    private readonly DBusConnection _bus;
    private readonly DropService _s;
    private readonly Action<string>? _log;
    private Timer? _devicesDebounce;
    private readonly Dictionary<string, DateTime> _progressSent = new();

    public DropBusApi(DBusConnection bus, DropService service, Action<string>? log)
    {
        _bus = bus;
        _s = service;
        _log = log;
    }

    public async Task StartAsync()
    {
        var e = new DBusExport(ObjPath, _log).Interface(Xml).Interface(AppXml)
            .On(AppIface, "Peers", _ => Maps(_s.SyncPeers().Select(AppPeer)))
            .OnAsync(AppIface, "Call", async m =>
            {
                var r = m.GetBodyReader();
                var peer = r.ReadString(); var method = r.ReadString(); var path = r.ReadString();
                var body = r.ReadArrayOfByte(); var type = r.ReadString();
                var (status, resp) = await _s.CallPeerAsync(peer, method, path, body, type);
                return ("iay", (ref MessageWriter w) => { w.WriteInt32(status); w.WriteArray(resp); });
            })
            .On(Iface, "Durum", _ => Map(Status()))
            .On(Iface, "Cihazlar", _ => Maps(_s.Devices().Select(Device)))
            .On(Iface, "SenkronCihazlari", _ => Maps(_s.SyncPeers().Select(SyncPeer)))
            .On(Iface, "Aktarimlar", _ => Maps(_s.Transfers.Select(Transfer)))
            .On(Iface, "Gonder", m => { var r = m.GetBodyReader(); var id = r.ReadString(); var files = r.ReadArrayOfString(); return Str(_s.Send(id, files)); })
            .On(Iface, "BaglantiGonder", m => { var r = m.GetBodyReader(); var id = r.ReadString(); var url = r.ReadString(); return Str(_s.SendLink(id, url)); })
            .OnAsync(Iface, "PanoGonder", async m => { var id = m.GetBodyReader().ReadString(); return Str(await _s.SendClipboardAsync(id)); })
            .On(Iface, "Iptal", m => Bool(_s.Cancel(m.GetBodyReader().ReadString())))
            .On(Iface, "Yanitla", m => { var r = m.GetBodyReader(); var id = r.ReadString(); var ok = r.ReadBool(); return Bool(_s.Answer(id, ok)); })
            .On(Iface, "Gorunurluk", m =>
            {
                var word = m.GetBodyReader().ReadString();
                var v = DropSettings.Parse(word) ?? throw new DBusMethodException("org.freedesktop.DBus.Error.InvalidArgs", $"Bilinmeyen görünürlük: {word} (kapali, kisiler, herkes10, herkes)");
                _s.SetVisibility(v);
                return null;
            })
            .On(Iface, "AppleBaglantisi", m => { _s.SetAppleLink(m.GetBodyReader().ReadBool()); return null; })
            .On(Iface, "Eslestir", m => { _s.Pair(m.GetBodyReader().ReadString()); return null; })
            .On(Iface, "EslesmeYanitla", m =>
            {
                var r = m.GetBodyReader(); var id = r.ReadString(); var ok = r.ReadBool();
                if (!_s.AnswerPairing(id, ok)) throw new DBusMethodException("org.angoraos.NitroDrop.Error.NoPairing", "Bekleyen eşleştirme yok");
                return null;
            })
            .OnAsync(Iface, "EslesmeyiKaldir", async m => { await _s.UnpairAsync(m.GetBodyReader().ReadString()); return null; })
            .On(Iface, "AppleAra", m => { _s.RequestAppleWindow(TimeSpan.FromSeconds(Math.Clamp(m.GetBodyReader().ReadUInt32(), 10u, 600u))); return null; });
        // Phone link (Continuity): org.angoraos.NitroDrop.Telefon1 on the same object.
        if (_s.Phone is { } phone) new PhoneBusApi(_bus, phone, _log).Register(e);
        _bus.AddMethodHandler(e);

        _s.StatusChanged += () => Signal("DurumDegisti", null, null);
        _s.DevicesChanged += () =>
        {
            // Discovery fires in bursts; one signal per 300 ms is plenty for a list view.
            lock (_progressSent)
            {
                _devicesDebounce?.Dispose();
                _devicesDebounce = new Timer(_ => Signal("CihazlarDegisti", null, null), null, 300, Timeout.Infinite);
            }
        };
        _s.Radio!.Changed += () => Signal("DurumDegisti", null, null);
        _s.Incoming += r => Signal("GelenIstek", "sa{sv}", (ref MessageWriter w) =>
        {
            w.WriteString(r.Id);
            w.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["gonderen"] = r.Sender, ["tur"] = r.Kind, ["model"] = r.Model,
                ["dosyalar"] = DBusWrite.Strings(r.Files), ["baglantilar"] = DBusWrite.Strings(r.Links), ["adres"] = r.Address,
            });
        });
        _s.TransferChanged += t =>
        {
            if (t.State == TransferState.Running)
            {
                lock (_progressSent)
                {
                    if (_progressSent.TryGetValue(t.Id, out var last) && DateTime.UtcNow - last < TimeSpan.FromMilliseconds(250)) return;
                    _progressSent[t.Id] = DateTime.UtcNow;
                }
            }
            Signal("AktarimDegisti", "sa{sv}", (ref MessageWriter w) => { w.WriteString(t.Id); w.WriteDictionary(Transfer(t)); });
        };
        _s.PairingCode += (id, name, code, initiator) => Signal("EslesmeKodu", "sssb", (ref MessageWriter w) =>
        {
            w.WriteString(id); w.WriteString(name); w.WriteString(code); w.WriteBool(initiator);
        });
        _s.PairingFinished += (id, ok, msg) => Signal("EslesmeBitti", "sbs", (ref MessageWriter w) =>
        {
            w.WriteString(id); w.WriteBool(ok); w.WriteString(msg);
        });

        await _bus.RequestNameAsync(BusName, RequestNameOptions.Default).ConfigureAwait(false);
    }

    private void Signal(string member, string? sig, ReplyWriter? body)
    {
        try
        {
            var w = _bus.GetMessageWriter();   // not copied: see DBusExport
            try
            {
                w.WriteSignalHeader(null, ObjPath, Iface, member, sig);
                body?.Invoke(ref w);
                _bus.TrySendMessage(w.CreateMessage());
            }
            finally { w.Dispose(); }
        }
        catch (Exception e) when (e is DBusConnectionException or ObjectDisposedException) { _log?.Invoke($"signal {member}: {e.Message}"); }
    }

    // ---------------- shapes ----------------

    private Dictionary<string, VariantValue> Status()
    {
        var st = _s.Settings;
        var radio = _s.Radio!;
        var cap = radio.Capability();
        return new()
        {
            ["acik"] = st.Enabled,
            ["gorunurluk"] = DropSettings.Word(st.Effective),
            ["ad"] = _s.DeviceName,
            ["alici_klasor"] = _s.ReceiveFolder,
            ["herkes_bitis"] = (long)(_s.EveryoneUntil is { } u ? new DateTimeOffset(u, TimeSpan.Zero).ToUnixTimeSeconds() : 0),
            ["pano"] = st.SharedClipboard,
            ["pano_var"] = _s.ClipboardAvailable,
            ["apple"] = st.AppleRadio,
            ["apple_durum"] = radio.Phase.ToString().ToLowerInvariant(),
            ["apple_ileti"] = radio.Phase == AppleLinkPhase.Off && st.AppleRadio && _s.AppleOnDemand
                ? "Wi-Fi internetiniz kesilmesin diye iPhone bağlantısı yalnız gerektiğinde açılır: “Herkes (10 dakika)” seçiliyken yakındaki bir iPhone paylaşma ekranını açınca ya da Paylaş menüsünde iPhone ararken. O sırada Wi-Fi internet kısa süre kesilir, bitince kendiliğinden geri gelir."
                : radio.Message,
            ["apple_istege_bagli"] = _s.AppleOnDemand,
            ["apple_bitis"] = (long)(_s.AppleWindowEnd is { } ae ? new DateTimeOffset(ae, TimeSpan.Zero).ToUnixTimeSeconds() : 0),
            ["kart_uygun"] = cap.Capable,
            ["kart_ileti"] = cap.Reason,
            ["kimlik"] = _s.SyncDeviceId,
            ["surum"] = typeof(DropBusApi).Assembly.GetName().Version?.ToString(3) ?? "",
        };
    }

    private static Dictionary<string, VariantValue> Device(DropDevice d) => new()
    {
        ["kimlik"] = d.Id, ["ad"] = d.Name, ["tur"] = d.Kind, ["kasa"] = d.Chassis, ["model"] = d.Model,
        ["baglanti"] = d.Link, ["eslesmis"] = d.Paired, ["senkron_kimlik"] = d.SyncId ?? "",
    };

    private static Dictionary<string, VariantValue> SyncPeer(Nitro.Sync.SyncPeerInfo p)
    {
        var (kind, chassis, model) = DropService.Kind(p.State?.Hardware, null, true);
        if (p.Txt.TryGetValue("platform", out var plat) && plat == LinuxHost.Platform) kind = "angoraos";
        return new()
        {
            ["kimlik"] = p.DeviceId, ["ad"] = p.Name, ["tur"] = kind, ["kasa"] = chassis, ["model"] = model,
            ["cevrimici"] = p.IsOnline, ["eslesmis"] = p.IsPaired,
            ["adres"] = p.EndPoint?.ToString() ?? "",
            ["yetenekler"] = p.Txt.TryGetValue("cap", out var cap) ? cap : "",
        };
    }

    private static Dictionary<string, VariantValue> AppPeer(Nitro.Sync.SyncPeerInfo p)
    {
        ulong U(string k) => p.Txt.TryGetValue(k, out var v) && ulong.TryParse(v, out var n) ? n : 0;
        var caps = p.Txt.TryGetValue("cap", out var c) ? c.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        var model = p.Txt.TryGetValue("model", out var md) && md.Length > 0 ? md : p.State?.Hardware?.DisplayName ?? "";
        return new()
        {
            ["id"] = p.DeviceId, ["name"] = p.Name, ["model"] = model, ["paired"] = p.IsPaired, ["online"] = p.IsOnline,
            ["caps"] = VariantValue.Array(caps), ["storageTotal"] = U("size"), ["storageFree"] = U("free"),
        };
    }

    private static Dictionary<string, VariantValue> Transfer(DropTransfer t) => new()
    {
        ["kimlik"] = t.Id,
        ["yon"] = t.Outgoing ? "giden" : "gelen",
        ["cihaz"] = t.DeviceName,
        ["ogeler"] = DBusWrite.Strings(t.Items),
        ["durum"] = t.State switch
        {
            TransferState.Asking => "onay", TransferState.Running => "suruyor", TransferState.Done => "bitti",
            TransferState.Declined => "reddedildi", TransferState.Cancelled => "durduruldu", _ => "hata",
        },
        ["biten"] = t.Done, ["toplam"] = t.Total, ["hiz"] = t.Speed,
        ["ileti"] = t.Message,
        ["yollar"] = DBusWrite.Strings(t.Paths),
    };

    private static (string, ReplyWriter)? Map(Dictionary<string, VariantValue> d) => ("a{sv}", (ref MessageWriter w) => w.WriteDictionary(d));
    private static (string, ReplyWriter)? Maps(IEnumerable<Dictionary<string, VariantValue>> d)
    {
        var list = d.ToList();
        return ("aa{sv}", (ref MessageWriter w) => DBusWrite.Maps(ref w, list));
    }
    private static (string, ReplyWriter)? Str(string s) => ("s", (ref MessageWriter w) => w.WriteString(s));
    private static (string, ReplyWriter)? Bool(bool b) => ("b", (ref MessageWriter w) => w.WriteBool(b));
}

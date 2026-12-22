// NitroDrop.Linux: the phone link on the session bus — interface org.angoraos.NitroDrop.Telefon1 on
// /org/angoraos/NitroDrop (same object as org.angoraos.NitroDrop1). Used by Ayarlar → NitroDrop (Telefon), Mesajlar
// (SMS/iMessage over MAP), Kişiler (PBAP vCards in ~/.local/share/angora/telefon/<adres>/) and angora-arama (calls).
// Copyright (c) 2026 Nitrobyte.
//
// Methods
//   Durum() → a{sv}               durum (bluetooth_kapali|eslesmemis|eslesiyor|baglaniyor|bagli|yeniden_baglaniyor|
//                                 bildirim_baglantisi_yok|baska_uygulama|hazirlaniyor), ileti (plain Turkish), ad, adres,
//                                 model, ozellikler (as: bildirim muzik mesaj kisi arama), arama_ses (bilgisayarda|telefonda|yok)
//   Telefonlar() → aa{sv}          paired phones: adres, ad, bagli, secili
//   TelefonAra(u saniye) → aa{sv}  Bluetooth search (phone must have Settings → Bluetooth open): adres, ad, eslesmis
//   TelefonEslestir(s adres) → (b, s)   pair (prompt arrives as a notification) and use it
//   TelefonSec(s adres)            use an already paired phone
//   TelefonuBirak()                stop using the phone (does not unpair)
//   BildirimleriBagla() → (b, s)   iPhone notification (LE) link: tap this PC in iPhone Settings → Bluetooth
//   Bildirimler() → aa{sv}         uid (u), uygulama, uygulama_kimlik, baslik, alt, metin, zaman (x), kategori, olumlu, olumsuz
//   BildirimEylemi(u uid, b olumlu) → b
//   Aramalar() → aa{sv}            kimlik, numara, ad, yon (gelen|giden), durum (caliyor|araniyor|surüyor|beklemede|bitti),
//                                  ses_bilgisayarda, sessiz, bitirilebilir, baslangic (x)
//   SonAramalar() → aa{sv}         numara, ad, yon, sonuc (yanitlandi|cevapsiz|reddedildi|giden), zaman (x), sure (u s)
//   AramaYanitla(s) AramaReddet(s) AramaBitir(s) → b ; Sustur(s, b) SesBilgisayarda(s, b) → b ; Cevir(s numara) → b
//   Mesajlar() → aa{sv}            kimlik, adres, ad, metin, zaman (x ms), ben (b), okundu (b), durum (gelen|gonderiliyor|gonderildi|hata)
//   MesajGonder(s adres, s metin) → b
//   KisileriEsitle() → i           count written for Kişiler
//   Calan() → a{sv}                baslik, sanatci, album, uygulama, caliyor (b), sure (d), gecen (d)
//   MedyaKomutu(s oynat|duraklat|oynat_duraklat|sonraki|onceki|ses_ac|ses_kis) → b
// Signals
//   TelefonDurumu(), BildirimEklendi(a{sv}), BildirimDegisti(a{sv}), BildirimSilindi(u), AramaDegisti(a{sv}),
//   AramaKaydedildi(a{sv}), CalanDegisti(), MesajGeldi(a{sv})

using Nitro.Continuity.Ancs;
using Nitro.Continuity.Runtime;
using NitroDrop.Linux.Daemon;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Bus;

public sealed class PhoneBusApi
{
    public const string Iface = "org.angoraos.NitroDrop.Telefon1";

    public const string Xml = """
        <interface name="org.angoraos.NitroDrop.Telefon1">
          <method name="Durum"><arg type="a{sv}" direction="out"/></method>
          <method name="Telefonlar"><arg type="aa{sv}" direction="out"/></method>
          <method name="TelefonAra"><arg name="saniye" type="u" direction="in"/><arg type="aa{sv}" direction="out"/></method>
          <method name="TelefonEslestir"><arg name="adres" type="s" direction="in"/><arg type="b" direction="out"/><arg type="s" direction="out"/></method>
          <method name="TelefonSec"><arg name="adres" type="s" direction="in"/></method>
          <method name="TelefonuBirak"/>
          <method name="BildirimleriBagla"><arg type="b" direction="out"/><arg type="s" direction="out"/></method>
          <method name="Bildirimler"><arg type="aa{sv}" direction="out"/></method>
          <method name="BildirimEylemi"><arg name="uid" type="u" direction="in"/><arg name="olumlu" type="b" direction="in"/><arg type="b" direction="out"/></method>
          <method name="Aramalar"><arg type="aa{sv}" direction="out"/></method>
          <method name="SonAramalar"><arg type="aa{sv}" direction="out"/></method>
          <method name="AramaYanitla"><arg name="kimlik" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <method name="AramaReddet"><arg name="kimlik" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <method name="AramaBitir"><arg name="kimlik" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <method name="Sustur"><arg name="kimlik" type="s" direction="in"/><arg name="sessiz" type="b" direction="in"/><arg type="b" direction="out"/></method>
          <method name="SesBilgisayarda"><arg name="kimlik" type="s" direction="in"/><arg name="acik" type="b" direction="in"/><arg type="b" direction="out"/></method>
          <method name="Cevir"><arg name="numara" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <method name="Mesajlar"><arg type="aa{sv}" direction="out"/></method>
          <method name="MesajGonder"><arg name="adres" type="s" direction="in"/><arg name="metin" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <method name="KisileriEsitle"><arg type="i" direction="out"/></method>
          <method name="Calan"><arg type="a{sv}" direction="out"/></method>
          <method name="MedyaKomutu"><arg name="komut" type="s" direction="in"/><arg type="b" direction="out"/></method>
          <signal name="TelefonDurumu"/>
          <signal name="BildirimEklendi"><arg type="a{sv}"/></signal>
          <signal name="BildirimDegisti"><arg type="a{sv}"/></signal>
          <signal name="BildirimSilindi"><arg type="u"/></signal>
          <signal name="AramaDegisti"><arg type="a{sv}"/></signal>
          <signal name="AramaKaydedildi"><arg type="a{sv}"/></signal>
          <signal name="CalanDegisti"/>
          <signal name="MesajGeldi"><arg type="a{sv}"/></signal>
        </interface>
        """;

    private readonly DBusConnection _bus;
    private readonly PhoneHub _p;
    private readonly Action<string>? _log;

    public PhoneBusApi(DBusConnection bus, PhoneHub hub, Action<string>? log)
    {
        _bus = bus;
        _p = hub;
        _log = log;
    }

    /// <summary>Adds the methods to the shared export (DropBusApi's object) and hooks the signals.</summary>
    public DBusExport Register(DBusExport e)
    {
        e.Interface(Xml)
            .On(Iface, "Durum", _ => Map(Status()))
            .OnAsync(Iface, "Telefonlar", async _ =>
            {
                var sel = _p.Service?.Device?.Address;
                var list = _p.Started ? await _p.PairedPhonesAsync() : [];
                return Maps(list.Select(d => new Dictionary<string, VariantValue>
                {
                    ["adres"] = d.AddressText, ["ad"] = d.Name, ["bagli"] = d.IsConnected, ["secili"] = d.Address == sel,
                }));
            })
            .OnAsync(Iface, "TelefonAra", async m =>
            {
                var sec = Math.Clamp(m.GetBodyReader().ReadUInt32(), 3u, 30u);
                var list = await _p.DiscoverAsync(TimeSpan.FromSeconds(sec));
                return Maps(list.Select(d => new Dictionary<string, VariantValue>
                {
                    ["adres"] = d.AddressText, ["ad"] = d.Name, ["eslesmis"] = d.IsPaired,
                }));
            })
            .OnAsync(Iface, "TelefonEslestir", async m =>
            {
                var (ok, msg) = await _p.PairAsync(Addr(m.GetBodyReader().ReadString()));
                return ("bs", (ref MessageWriter w) => { w.WriteBool(ok); w.WriteString(msg); });
            })
            .OnAsync(Iface, "TelefonSec", async m => { await _p.UseAsync(Addr(m.GetBodyReader().ReadString())); return null; })
            .OnAsync(Iface, "TelefonuBirak", async _ => { await _p.ForgetAsync(); return null; })
            .OnAsync(Iface, "BildirimleriBagla", async _ =>
            {
                var (ok, msg) = await _p.LinkNotificationsAsync();
                return ("bs", (ref MessageWriter w) => { w.WriteBool(ok); w.WriteString(msg); });
            })
            .On(Iface, "Bildirimler", _ => Maps((_p.Service?.Notifications ?? []).Where(n => n.AttributesLoaded).Select(Note)))
            .OnAsync(Iface, "BildirimEylemi", async m =>
            {
                var r = m.GetBodyReader(); var uid = r.ReadUInt32(); var pos = r.ReadBool();
                return Bool(await _p.NotificationActionAsync(uid, pos));
            })
            .On(Iface, "Aramalar", _ => Maps(_p.Calls.Select(Call)))
            .On(Iface, "SonAramalar", _ => Maps(_p.RecentCalls.Select(Recent)))
            .OnAsync(Iface, "AramaYanitla", async m => Bool(await _p.AnswerAsync(m.GetBodyReader().ReadString())))
            .OnAsync(Iface, "AramaReddet", async m => Bool(await _p.DeclineAsync(m.GetBodyReader().ReadString())))
            .OnAsync(Iface, "AramaBitir", async m => Bool(await _p.EndAsync(m.GetBodyReader().ReadString())))
            .OnAsync(Iface, "Sustur", async m => { var r = m.GetBodyReader(); var id = r.ReadString(); return Bool(await _p.MuteAsync(id, r.ReadBool())); })
            .OnAsync(Iface, "SesBilgisayarda", async m => { var r = m.GetBodyReader(); var id = r.ReadString(); return Bool(await _p.AudioOnPcAsync(id, r.ReadBool())); })
            .OnAsync(Iface, "Cevir", async m => Bool(await _p.DialAsync(m.GetBodyReader().ReadString())))
            .On(Iface, "Mesajlar", _ => Maps((_p.Service?.Messages.Messages ?? []).Select(Msg)))
            .OnAsync(Iface, "MesajGonder", async m =>
            {
                var r = m.GetBodyReader(); var to = r.ReadString(); var text = r.ReadString();
                return Bool(await _p.SendMessageAsync(to, text));
            })
            .OnAsync(Iface, "KisileriEsitle", async _ => { var n = await _p.SyncContactsAsync(); return ("i", (ref MessageWriter w) => w.WriteInt32(n)); })
            .On(Iface, "Calan", _ => Map(Playing()))
            .OnAsync(Iface, "MedyaKomutu", async m => Bool(await _p.MediaAsync(m.GetBodyReader().ReadString())));

        _p.StatusChanged += () => Signal("TelefonDurumu", null, null);
        _p.NotificationAdded += n => { if (n.AttributesLoaded) Signal("BildirimEklendi", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(Note(n))); };
        _p.NotificationModified += n => { if (n.AttributesLoaded) Signal("BildirimDegisti", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(Note(n))); };
        _p.NotificationRemoved += n => Signal("BildirimSilindi", "u", (ref MessageWriter w) => w.WriteUInt32(n.Uid));
        _p.CallUpdated += c => Signal("AramaDegisti", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(Call(c)));
        _p.CallLogged += r => Signal("AramaKaydedildi", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(Recent(r)));
        _p.NowPlayingChanged += () => Signal("CalanDegisti", null, null);
        _p.MessageAdded += m => Signal("MesajGeldi", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(Msg(m)));
        return e;
    }

    private static ulong Addr(string s)
    {
        var hex = s.Replace(":", "").Replace("-", "").Trim();
        if (hex.Length != 12 || !ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var a))
            throw new DBusMethodException("org.freedesktop.DBus.Error.InvalidArgs", $"Geçersiz Bluetooth adresi: {s}");
        return a;
    }

    private void Signal(string member, string? sig, ReplyWriter? body)
    {
        try
        {
            var w = _bus.GetMessageWriter();   // not copied: see DBusExport
            try
            {
                w.WriteSignalHeader(null, DropBusApi.ObjPath, Iface, member, sig);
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
        var svc = _p.Service;
        if (svc == null) return new() { ["durum"] = "hazirlaniyor", ["ileti"] = "Telefon bağlantısı hazırlanıyor…" };
        var s = svc.Status;
        return new()
        {
            ["durum"] = PhoneHub.StateWord(s.State),
            ["ileti"] = PhoneHub.Describe(s),
            ["ad"] = s.DeviceName ?? svc.Device?.Name ?? "",
            ["adres"] = svc.Device?.AddressText ?? "",
            ["model"] = s.ModelId ?? "",
            ["ozellikler"] = VariantValue.Array(PhoneHub.FeatureWords(s.Features).ToArray()),
            ["arama_ses"] = PhoneHub.CallAudioWord(svc.CallCapability.Capability),
        };
    }

    private static Dictionary<string, VariantValue> Note(PhoneNotification n) => new()
    {
        ["uid"] = VariantValue.UInt32(n.Uid),
        ["uygulama"] = n.AppDisplayName ?? "",
        ["uygulama_kimlik"] = n.AppIdentifier ?? "",
        ["baslik"] = n.Title ?? "",
        ["alt"] = n.Subtitle ?? "",
        ["metin"] = n.Message ?? "",
        ["zaman"] = n.Date is { } d ? new DateTimeOffset(d).ToUnixTimeSeconds() : 0L,
        ["kategori"] = n.Category.ToString().ToLowerInvariant(),
        ["olumlu"] = n.HasPositiveAction ? n.PositiveActionLabel ?? "" : "",
        ["olumsuz"] = n.HasNegativeAction ? n.NegativeActionLabel ?? "" : "",
    };

    private static Dictionary<string, VariantValue> Call(PhoneCallInfo c) => new()
    {
        ["kimlik"] = c.Id,
        ["numara"] = c.Number ?? "",
        ["ad"] = c.Name ?? "",
        ["yon"] = c.Direction == CallDirection.Incoming ? "gelen" : "giden",
        ["durum"] = c.State switch
        {
            CallState.Ringing => "caliyor", CallState.Dialing => "araniyor", CallState.Active => "suruyor",
            CallState.Held => "beklemede", _ => "bitti",
        },
        ["ses_bilgisayarda"] = c.AudioOnPc,
        ["sessiz"] = c.Muted,
        ["bitirilebilir"] = c.CanEnd,
        ["ses_tasinabilir"] = c.CanTransferAudio,
        ["baslangic"] = c.StartedAt.ToUnixTimeSeconds(),
    };

    private static Dictionary<string, VariantValue> Recent(RecentCall r) => new()
    {
        ["numara"] = r.Number ?? "",
        ["ad"] = r.Name ?? "",
        ["yon"] = r.Direction == CallDirection.Incoming ? "gelen" : "giden",
        ["sonuc"] = r.Outcome switch
        {
            CallOutcome.Answered => "yanitlandi", CallOutcome.Missed => "cevapsiz", CallOutcome.Declined => "reddedildi", _ => "giden",
        },
        ["zaman"] = r.At.ToUnixTimeSeconds(),
        ["sure"] = VariantValue.UInt32((uint)Math.Max(0, r.Duration.TotalSeconds)),
    };

    private static Dictionary<string, VariantValue> Msg(PhoneMessage m) => new()
    {
        ["kimlik"] = m.Handle,
        ["adres"] = m.Address,
        ["ad"] = m.Name ?? "",
        ["metin"] = m.Body,
        ["zaman"] = m.Time.ToUnixTimeMilliseconds(),
        ["ben"] = m.Outgoing,
        ["okundu"] = m.Read,
        ["durum"] = m.Status switch
        {
            MessageStatus.Sending => "gonderiliyor", MessageStatus.Sent => "gonderildi", MessageStatus.Failed => "hata", _ => "gelen",
        },
    };

    private Dictionary<string, VariantValue> Playing()
    {
        var np = _p.Service?.NowPlaying;
        if (np == null || !np.HasTrack) return new() { ["baslik"] = "" };
        return new()
        {
            ["baslik"] = np.Title ?? "", ["sanatci"] = np.Artist ?? "", ["album"] = np.Album ?? "",
            ["uygulama"] = np.PlayerName ?? "", ["caliyor"] = np.IsPlaying,
            ["sure"] = VariantValue.Double(np.DurationSeconds ?? 0), ["gecen"] = VariantValue.Double(np.ElapsedSeconds ?? 0),
        };
    }

    private static (string, ReplyWriter)? Map(Dictionary<string, VariantValue> d) => ("a{sv}", (ref MessageWriter w) => w.WriteDictionary(d));
    private static (string, ReplyWriter)? Maps(IEnumerable<Dictionary<string, VariantValue>> d)
    {
        var list = d.ToList();
        return ("aa{sv}", (ref MessageWriter w) => DBusWrite.Maps(ref w, list));
    }
    private static (string, ReplyWriter)? Bool(bool b) => ("b", (ref MessageWriter w) => w.WriteBool(b));
}

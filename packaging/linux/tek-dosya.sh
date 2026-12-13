#!/bin/bash
# NitroDrop for Linux — builds the one-file installer NitroDrop-kur.sh (bash header + embedded tar.gz) for testing on a
# laptop: AngoraOS (live USB or installed) or any systemd distro with x86-64. Copyright (c) 2026 Nitrobyte.
#   tek-dosya.sh <angora-drop binary> <output NitroDrop-kur.sh> [AngoraOS repo root]
# With the repo root, the AngoraOS desktop parts that talk to NitroDrop (Ayarlar → NitroDrop, Mesajlar, Kişiler,
# incoming-call notifier, Dosyalar share menu) go into the payload too and are installed only where AngoraOS is.
set -euo pipefail
BIN=${1:?angora-drop binary}
OUT=${2:?output file}
REPO=${3:-$(cd "$(dirname "$0")/../../../.." && pwd)}
HERE=$(cd "$(dirname "$0")" && pwd)
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT

# Same layout as the repo (kur-angora.sh finds the icon and docs relative to itself)
N="$T/p/ecosystem/nitrodrop"
mkdir -p "$N/packaging/linux" "$N/docs" "$T/p/desktop/simgeler/scalable/apps"
install -m755 "$BIN" "$T/p/angora-drop"
cp "$HERE"/*.service "$HERE"/*.socket "$HERE"/*.sysusers "$HERE"/*.rules "$HERE"/*.policy "$HERE/kur-angora.sh" "$N/packaging/linux/"
cp "$HERE/../../docs/linux.md" "$N/docs/" 2>/dev/null || true
ICON="$REPO/desktop/simgeler/scalable/apps/angora-nitrodrop.svg"
[ -f "$ICON" ] && cp "$ICON" "$T/p/desktop/simgeler/scalable/apps/"
if [ -d "$REPO/desktop/angora" ]; then
  mkdir -p "$T/p/angoraos/py" "$T/p/angoraos/bin" "$T/p/angoraos/uyg"
  # Only the NitroDrop-specific parts: the rest of the shell on the target stays as it is (older ISOs keep working)
  for f in drop_arka mesajlar_sms mesajlar_arka kisi_veri; do
    cp "$REPO/desktop/angora/$f.py" "$T/p/angoraos/py/"
  done
  cp "$REPO/desktop/bin/angora-arama" "$T/p/angoraos/bin/"
  for u in ayarlar/bolmeler/NitroDrop.qml; do
    mkdir -p "$T/p/angoraos/uyg/$(dirname "$u")"; cp "$REPO/desktop/uygulamalar/$u" "$T/p/angoraos/uyg/$u"
  done
fi

cat > "$OUT" <<'BASLIK'
#!/bin/bash
# NitroDrop kurulumu (Linux, x86-64). Kullanım:   sudo bash NitroDrop-kur.sh        kurar ya da günceller
#                                                 sudo bash NitroDrop-kur.sh kaldir  kaldırır
#                                                 bash NitroDrop-kur.sh doktor       yalnız denetim (kurulum yapmaz)
set -euo pipefail
KIP=${1:-kur}
if [ "$KIP" != doktor ] && [ "$(id -u)" != 0 ]; then
  echo "Kurulum yönetici izni ister; parolanız sorulacak."
  exec sudo bash "$0" "$@"
fi
[ "$(uname -m)" = x86_64 ] || { echo "Bu kurulum yalnız 64 bit Intel/AMD bilgisayarlar içindir."; exit 1; }
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
sed '1,/^__YUK__$/d' "$0" | tar -xz -C "$T"
P="$T/p"

kullanicilar() { loginctl list-users --no-legend 2>/dev/null | awk '{print $2}'; }
kullanici_ctl() {   # kullanıcı systemctl --user …
  local u=$1; shift
  runuser -u "$u" -- env XDG_RUNTIME_DIR="/run/user/$(id -u "$u")" DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$(id -u "$u")/bus" \
    systemctl --user "$@" 2>/dev/null || true
}

if [ "$KIP" = doktor ]; then
  "$P/angora-drop" doktor; exit $?
fi

if [ "$KIP" = kaldir ]; then
  for u in $(kullanicilar); do kullanici_ctl "$u" stop angora-drop.service; done
  systemctl disable --now angora-drop-radyo.socket angora-drop-radyo.service >/dev/null 2>&1 || true
  rm -rf /usr/lib/angora-drop /usr/bin/angora-drop /usr/lib/systemd/user/angora-drop.service \
    /usr/lib/systemd/system/angora-drop-radyo.socket /usr/lib/systemd/system/angora-drop-radyo.service \
    /etc/systemd/system/sockets.target.wants/angora-drop-radyo.socket /usr/lib/sysusers.d/angora-drop.conf \
    /usr/share/dbus-1/services/org.angoraos.NitroDrop.service /usr/share/polkit-1/actions/org.angoraos.nitrodrop.policy \
    /usr/share/polkit-1/rules.d/50-angora-drop.rules /usr/share/doc/angora-drop \
    /usr/lib/systemd/user/default.target.wants/angora-drop.service
  Y=/var/lib/angora-drop-yedek
  if [ -d "$Y" ]; then    # kurulumun değiştirdiği AngoraOS parçaları eski hâline
    for f in "$Y"/*.py; do [ -f "$f" ] && cp -a "$f" /usr/lib/python3/dist-packages/angora/; done
    [ -f "$Y/angora-arama" ] && cp -a "$Y/angora-arama" /usr/lib/angora/
    [ -f "$Y/NitroDrop.qml" ] && cp -a "$Y/NitroDrop.qml" /usr/share/angora/uygulamalar/ayarlar/bolmeler/
    rm -rf "$Y"
  fi
  systemctl daemon-reload || true
  echo "NitroDrop kaldırıldı. (Gelen dosyalarınız ve ayarlarınız yerinde duruyor.)"
  exit 0
fi

echo "NitroDrop kuruluyor…"
# Gerekenler (yalnız eksikse, dağıtımın kendi deposundan)
if command -v apt-get >/dev/null; then
  eksik=""
  for p in iw iproute2 bluez bluez-obexd wl-clipboard polkitd; do dpkg -s "$p" >/dev/null 2>&1 || eksik="$eksik $p"; done
  if [ -n "$eksik" ]; then
    echo "Eksik parçalar kuruluyor:$eksik"
    apt-get install -y -q $eksik >/dev/null 2>&1 || apt-get install -y -q $(echo $eksik | sed 's/polkitd/policykit-1/') >/dev/null 2>&1 \
      || echo "Uyarı: bazı parçalar kurulamadı ($eksik). İnternet bağlantısını denetleyip yeniden deneyin."
  fi
fi
bash "$P/ecosystem/nitrodrop/packaging/linux/kur-angora.sh" "$P/angora-drop" >/dev/null
# AngoraOS dışındaki masaüstlerinde oturum açılınca kendiliğinden başlasın (AngoraOS oturumu zaten başlatır)
if [ ! -d /usr/lib/python3/dist-packages/angora ]; then
  mkdir -p /usr/lib/systemd/user/default.target.wants
  ln -sf ../angora-drop.service /usr/lib/systemd/user/default.target.wants/angora-drop.service
fi
# AngoraOS: NitroDrop'la konuşan masaüstü parçaları (Ayarlar → NitroDrop → Telefon, Mesajlar, Kişiler, arama zili)
if [ -d "$P/angoraos" ] && [ -d /usr/lib/python3/dist-packages/angora ] && [ -d /usr/share/angora/uygulamalar ]; then
  Y=/var/lib/angora-drop-yedek; mkdir -p "$Y"
  for f in "$P"/angoraos/py/*.py; do b=$(basename "$f"); [ -f "$Y/$b" ] || cp -a "/usr/lib/python3/dist-packages/angora/$b" "$Y/" 2>/dev/null || true; done
  [ -f "$Y/angora-arama" ] || cp -a /usr/lib/angora/angora-arama "$Y/" 2>/dev/null || true
  [ -f "$Y/NitroDrop.qml" ] || cp -a /usr/share/angora/uygulamalar/ayarlar/bolmeler/NitroDrop.qml "$Y/" 2>/dev/null || true
  cp "$P"/angoraos/py/*.py /usr/lib/python3/dist-packages/angora/
  install -m755 -t /usr/lib/angora/ "$P"/angoraos/bin/*
  cp -r "$P"/angoraos/uyg/* /usr/share/angora/uygulamalar/
  # Bu bilgisayardaki AngoraOS sürümüyle uyuşmazsa eski hâline döner
  if ! python3 -c "import angora.drop_arka, angora.mesajlar_arka, angora.kisi_veri" >/dev/null 2>&1; then
    for f in "$P"/angoraos/py/*.py; do b=$(basename "$f"); [ -f "$Y/$b" ] && cp -a "$Y/$b" /usr/lib/python3/dist-packages/angora/; done
    [ -f "$Y/angora-arama" ] && cp -a "$Y/angora-arama" /usr/lib/angora/
    [ -f "$Y/NitroDrop.qml" ] && cp -a "$Y/NitroDrop.qml" /usr/share/angora/uygulamalar/ayarlar/bolmeler/
    echo "Uyarı: masaüstü parçaları bu AngoraOS sürümüne uymadı, eski hâlinde bırakıldı (NitroDrop yine çalışır)."
  fi
  sed -i 's/^Description=.*Telefon Bağlantısı.*/Description=AngoraOS gelen arama (NitroDrop telefon bağlantısı)/' \
    /usr/lib/systemd/user/angora-arama.service 2>/dev/null || true
  echo "AngoraOS masaüstü parçaları denendi (Ayarlar → NitroDrop → Telefon)."
fi
# Güvenlik duvarı açıksa NitroDrop'un kapıları
if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q "Status: active\|Durum: etkin"; then
  ufw allow 8770:8772/tcp >/dev/null; ufw allow 53530 >/dev/null; ufw allow 5353/udp >/dev/null
fi
systemctl daemon-reload
systemctl enable angora-drop-radyo.socket >/dev/null 2>&1 || true
systemctl restart angora-drop-radyo.socket
for u in $(kullanicilar); do
  [ "$(id -u "$u")" -ge 1000 ] || continue
  kullanici_ctl "$u" daemon-reload
  kullanici_ctl "$u" restart angora-drop.service
  kullanici_ctl "$u" try-restart angora-arama.service
done
sleep 3
echo
echo "NitroDrop kuruldu."
echo
# Denetim, oturumu açık kullanıcının gözünden (hizmet onun oturumunda çalışır)
ilk=$(for u in $(kullanicilar); do [ "$(id -u "$u")" -ge 1000 ] && echo "$u"; done | head -1)
if [ -n "$ilk" ]; then
  runuser -u "$ilk" -- env XDG_RUNTIME_DIR="/run/user/$(id -u "$ilk")" DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$(id -u "$ilk")/bus"     /usr/bin/angora-drop doktor || true
else
  /usr/bin/angora-drop doktor || true
fi
exit 0
__YUK__
BASLIK
tar -C "$T" -cz p >> "$OUT"
chmod 755 "$OUT"
echo "$OUT hazır ($(du -h "$OUT" | cut -f1))"

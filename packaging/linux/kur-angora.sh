#!/bin/bash
# NitroDrop for AngoraOS: install a published angora-drop into a root filesystem (default /) — called from the ISO build
# (distro/build/lxc/dene.sh), the angora-nitrodrop package (distro/paket/paketle.sh) and NitroDrop-kur.sh (laptop test).
# Copyright (c) 2026 Nitrobyte.
#   kur-angora.sh <angora-drop binary> [rootfs]
# Build the binary first:  dotnet publish app/NitroDrop.Linux -c Release -r linux-x64 -o out   (→ out/angora-drop)
set -euo pipefail
BIN=${1:?angora-drop binary}
R=${2:-}
HERE=$(cd "$(dirname "$0")" && pwd)
ICON="$HERE/../../../../desktop/simgeler/scalable/apps/angora-nitrodrop.svg"

install -Dm755 "$BIN"                              "$R/usr/lib/angora-drop/angora-drop"
mkdir -p "$R/usr/bin"
ln -sf /usr/lib/angora-drop/angora-drop            "$R/usr/bin/angora-drop"
install -Dm644 "$HERE/angora-drop.service"         "$R/usr/lib/systemd/user/angora-drop.service"
install -Dm644 "$HERE/angora-drop-radyo.socket"    "$R/usr/lib/systemd/system/angora-drop-radyo.socket"
install -Dm644 "$HERE/angora-drop-radyo.service"   "$R/usr/lib/systemd/system/angora-drop-radyo.service"
install -Dm644 "$HERE/angora-drop.sysusers"        "$R/usr/lib/sysusers.d/angora-drop.conf"
install -Dm644 "$HERE/org.angoraos.NitroDrop.service" "$R/usr/share/dbus-1/services/org.angoraos.NitroDrop.service"
install -Dm644 "$HERE/org.angoraos.nitrodrop.policy"  "$R/usr/share/polkit-1/actions/org.angoraos.nitrodrop.policy"
install -Dm644 "$HERE/50-angora-drop.rules"        "$R/usr/share/polkit-1/rules.d/50-angora-drop.rules"
[ -f "$ICON" ] && install -Dm644 "$ICON" "$R/usr/share/icons/hicolor/scalable/apps/angora-nitrodrop.svg"
install -Dm644 "$HERE/../../docs/linux.md"         "$R/usr/share/doc/angora-drop/linux.md" 2>/dev/null || true

# The helper's system user (no login, no home). In a chroot sysusers writes the rootfs' passwd/group.
if [ -z "${PAKET:-}" ]; then
  if command -v systemd-sysusers >/dev/null; then
    systemd-sysusers ${R:+--root="$R"} /usr/lib/sysusers.d/angora-drop.conf 2>/dev/null \
      || systemd-sysusers ${R:+--root="$R"} "$R/usr/lib/sysusers.d/angora-drop.conf" || true
  fi
fi

# Enable the helper socket system-wide (a static symlink works inside a chroot too). The user unit is started by the
# session (oturum-ici) and by D-Bus activation, so it needs no [Install] link.
mkdir -p "$R/etc/systemd/system/sockets.target.wants"
ln -sf /usr/lib/systemd/system/angora-drop-radyo.socket "$R/etc/systemd/system/sockets.target.wants/angora-drop-radyo.socket"
echo "angora-drop kuruldu → ${R:-/}"

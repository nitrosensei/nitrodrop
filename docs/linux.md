# NitroDrop on Linux (AngoraOS): angora-drop

## Processes
- **`angora-drop oturum`** is a systemd user unit (`angora-drop.service`) and owns the D-Bus session name `org.angoraos.NitroDrop`.
  - It contains the LAN AirDrop/NitroDrop node: our own mDNS responder (it coexists with avahi-daemon on 5353), HTTPS on 8770, and `/Discover` `/Ask` `/Upload`.
  - It runs Nitro.Sync on 8771: 6-digit pairing, pinned TLS, signed requests.
  - It sends notifications through `org.freedesktop.Notifications`, which on AngoraOS is angora-bildirim; actions are Kabul Et / Reddet / Onayla.
  - It handles the clipboard through wl-clipboard.
  - It hosts the phone link (`PhoneHub` over `Nitro.Continuity.Linux`): BlueZ ANCS/AMS for iPhone notifications and music, OBEX MAP/PBAP (bluez-obexd) for messages and contacts, and PipeWire `org.pipewire.Telephony` for calls (HFP). iPhone notifications are mirrored to desktop notifications; calls and messages go to `angora-arama` and Mesajlar. Contacts are written to `~/.local/share/angora/telefon/<address>/*.vcf` plus `.telefon.json`, which Kişiler reads read-only. State: `phone.json`. Use `--telefonsuz` to disable it. This replaces KDE Connect, which AngoraOS no longer ships.
  - It watches `~/.config/angora/ayarlar.json` for these keys:
    - `nitrodrop`
    - `nitrodrop_kim` (0 = paired devices only, 1 = everyone for 10 minutes, then back to 0; 2 = everyone)
    - `nitrodrop_apple`
    - `ortak_pano`
    - `nitrodrop_ad`
    - `nitrodrop_klasor`
  - Received files go to `XDG_DOWNLOAD_DIR` (`~/İndirilenler`).
  - State lives in `~/.local/share/angora-drop`. Paired devices are also exported to `~/.config/angora/drop/esler.json` (0600).
- **`angora-drop radyo`** is the Wi-Fi helper, socket-activated via `angora-drop-radyo.socket` on `/run/angora-drop/radyo.sock`.
  - It is not root. It runs as the system user `angora-drop` (sysusers.d) with only `CAP_NET_ADMIN` and `CAP_NET_RAW`, under NoNewPrivileges and ProtectSystem=strict. Two polkit pieces let it work: the policy's `org.freedesktop.policykit.owner` annotation lets it check clients, and `50-angora-drop.rules` lets it hand the card to and from NetworkManager.
  - For each client it checks SO_PEERCRED, then polkit `org.angoraos.nitrodrop.radyo` (active session: yes).
  - It speaks the same JSON-lines protocol as the Windows NitroDrop.Radio.exe (`Nitro.Awdl.Ipc`).
  - Its job is to put the Wi-Fi card into monitor mode, create the `awdl0` TUN, run the AWDL node, and register the BLE wake advert with BlueZ.
  - When the client leaves, it restores the card (type, MAC, up/down, NetworkManager management). It exits after 60 s idle.
- **`angora-drop yetenek`** prints the card verdict.
- **`angora-drop doktor [--liste]`** runs a plain-Turkish check for users and support.
  - It checks the Wi-Fi card verdict, rfkill, Bluetooth, the service and port 8770, the helper socket and user, LAN addresses, and PipeWire telephony.
  - Exit code 0 means the iPhone link is possible; 2 means LAN only.
  - `--liste` prints the supported-card list.

## D-Bus API (`/org/angoraos/NitroDrop`)
- `org.angoraos.NitroDrop1` is the UI API. It is documented at the top of `app/NitroDrop.Linux/Bus/DropBusApi.cs`.
  - `AppleAra(u seconds)` asks for an on-demand Apple link window; the Dosyalar share menu uses 120 s.
- `org.angoraos.NitroDrop.Telefon1` is the phone link (status, pairing, notifications, calls, messages, contacts, now playing). It is documented at the top of `Bus/PhoneBusApi.cs`.
- `org.angoraos.NitroDrop` is for apps: `Peers()` and `Call()` (Müzik, docs/muzik-senkron.md in the AngoraOS repo).

## Apple link (AWDL)
The mode depends on what `iw list` reports for the card:

| Card | Mode | Channel |
|---|---|---|
| "active monitor" (mt7925e …) | monitor vif `ndmon0` with flags active, our MAC | 6 / 149 / 44, whichever the regulatory domain allows TX on |
| iwlwifi | netdev → IBSS on 2437 MHz, BSSID 00:25:00:ff:94:73, our MAC (firmware ACKs); plus a plain monitor vif for RX/TX | 6 |
| no monitor / no ACK path | not offered; the UI shows the reason | — |

- The MAC is stable per machine (from `/etc/machine-id`), locally administered.
- `awdl0` gets fe80::EUI-64/64, MTU 1450, with addr_gen_mode none and no DAD.
- While the link is on, Wi-Fi internet is off: the card is exclusive, the same as owly/OpenDrop on these cards.
- **On demand.** When the default route goes over Wi-Fi, the link is not kept up.
  - It runs only while visibility is "everyone for 10 minutes" or during an `AppleAra` lease.
  - With internet over something else (cable, tethering), it stays on continuously. Without any network the card is left alone, so that it can join one.
  - The state is re-checked every 15 s.
- **Intel 7265/8260/8265** (PCI 095a/095b/24f3/24f4/24fd) are refused because their firmware asserts in IBSS mode.
- **No kernel patch is needed.** The stock kernel options are `CFG80211`, `MAC80211`, `IWLMVM`/`IWLMLD`, `MT7921E`/`MT7925E`, `TUN`, `PACKET` and `BT_LE`, all already in Mark1. This replaces the Windows build, which needed its own unsigned KMDF driver (Secure Boot off).

## Install
```
dotnet publish app/NitroDrop.Linux -c Release -r linux-x64 -o out
packaging/linux/kur-angora.sh out/angora-drop [rootfs]
```
There are two other ways to install:
- **Debian package:** `angora-nitrodrop`, built by distro/paket/paketle.sh in the AngoraOS repo.
- **One-file installer for a test machine:**
  ```
  packaging/linux/tek-dosya.sh out/angora-drop NitroDrop-kur.sh [AngoraOS repo]
  sudo bash NitroDrop-kur.sh          # also: kaldir | doktor
  ```
  On AngoraOS, the installer also updates the NitroDrop-facing shell parts and backs up the originals to `/var/lib/angora-drop-yedek`. They are rolled back if they fail to import.

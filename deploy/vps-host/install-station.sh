#!/usr/bin/env bash
set -euo pipefail
umask 077

if [[ $# == 2 && $EUID == 0 && "$1" == https://* ]]; then
  url="${1%/}/downloads/aihub-station-linux-amd64"
  checksum=$(curl -fsS --proto '=https' --retry 5 -- "$url.sha256")
  set -- "$1" "$url" "${checksum%% *}" "$2"
fi

if [[ $# != 4 || $EUID != 0 || "$1" != https://* || "$2" != https://* || ! "$3" =~ ^[[:xdigit:]]{64}$ ]]; then
  echo 'Usage as root: install-station.sh HUB_HTTPS_URL TOKEN_FILE or HUB_HTTPS_URL STATION_HTTPS_URL STATION_SHA256 TOKEN_FILE' >&2
  exit 2
fi

state=/var/lib/aihub-vps-host-station
if [[ -e "$state/config.json" ]]; then
  echo 'The AI Hub host station is already enrolled.' >&2
  exit 1
fi
test "$(hostname -s)" = aihub-vps-host
test -c /dev/kvm
nft list table inet aihub_vps_guard >/dev/null
nft list table bridge aihub_vps_guard >/dev/null
incus network show aihubbr0 >/dev/null

binary=$(mktemp)
trap 'rm -f "$binary"' EXIT
curl -fsS --proto '=https' --retry 5 -o "$binary" -- "$2"
printf '%s  %s\n' "$3" "$binary" | sha256sum -c -
install -m 0755 "$binary" /usr/local/bin/aihub-vps-host-station
install -d -m 0700 "$state"
printf '%s\n' '{"mode":"host","workspaces_dir":"."}' > "$state/station.json"
/usr/local/bin/aihub-vps-host-station --state-dir "$state" enroll --hub "$1" --token-file "$4"

cat >/etc/systemd/system/aihub-vps-host-station.service <<'UNIT'
[Unit]
Description=AI Hub Incus host station
Requires=incus.service nftables.service
After=incus.service nftables.service network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=/usr/local/bin/aihub-vps-host-station --state-dir /var/lib/aihub-vps-host-station run
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
UNIT
chmod 0644 /etc/systemd/system/aihub-vps-host-station.service
systemctl daemon-reload
systemctl enable --now aihub-vps-host-station

#!/usr/bin/env bash
set -Eeuo pipefail
cd "$(dirname "$0")/.."
log=$(mktemp)
trap 'rm -f "$log"' EXIT
source ./install.sh
SSH_CONNECTION="192.0.2.1 44221 192.0.2.2 2222"
inputs <<< $'VPN.example.org\n'
[[ $port == 2222 && $domain == vpn.example.org ]]
for pair in $'bad.host/\n2222' $'vpn.example.org\n65536' $'vpn.example.org\n22' $'vpn.example.org\n443' $'vpn.example.org\n0'; do
    if (inputs <<< "$pair") 2>/dev/null; then exit 1; fi
done
ufw() {
    echo "$*" >> "$log"
    case "$1 $2" in
        'status verbose') echo "Status: $mode" ;;
        '--force enable') mode=active ;;
        '--force disable') mode=inactive ;;
    esac
}
systemd-run() { echo "timer $*" >> "$log"; }
systemctl() { echo "systemctl $*" >> "$log"; }
mode=inactive
if (firewall <<< NO) >/dev/null 2>&1; then exit 1; fi
! grep -Eq 'allow|enable|default' "$log" || exit 1
: > "$log"
if (firewall <<< $'APPLY\nNO') >/dev/null 2>&1; then exit 1; fi
grep -qx -- '--force disable' "$log"
: > "$log"
firewall <<< $'APPLY\nSSH-OK' >/dev/null
[[ $(sed -n '3,7p' "$log") == $'allow 2222/tcp\ndefault deny incoming\ndefault allow outgoing\nallow 80/tcp\nallow 443/tcp' ]]
grep -qx -- '--force enable' "$log"
grep -q '^systemctl stop' "$log"
: > "$log"
firewall <<< APPLY >/dev/null
[[ $(grep '^allow' "$log") == $'allow 80/tcp\nallow 443/tcp' ]]
if grep -Eq 'enable|default|disable|timer' "$log"; then exit 1; fi
echo "Installer checks passed."

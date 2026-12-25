#!/usr/bin/env bash
set -euo pipefail
umask 077
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
export HOME=/root
unset DOTNET_BUNDLE_EXTRACT_BASE_DIR
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
sha256sum -c SHA256SUMS
chmod 700 sbm
version=$(cat VERSION)
[[ "$(./sbm --version | cut -d+ -f1)" == "$version" ]] || { echo "Version mismatch." >&2; exit 1; }
[[ $EUID == 0 ]] || { echo "Run as root." >&2; exit 1; }
[[ "$(uname -sm)" == "Linux x86_64" && -d /run/systemd/system ]] || { echo "Ubuntu Server x64 with systemd required." >&2; exit 1; }
. /etc/os-release
[[ "$ID" == ubuntu && ( "$VERSION_ID" == 22.04 || "$VERSION_ID" == 24.04 ) ]] || { echo "Ubuntu 22.04 or 24.04 required." >&2; exit 1; }
[[ $# == 0 || ( $# == 1 && "$1" == "--fresh" ) ]] || { echo "Usage: install.sh [--fresh]" >&2; exit 1; }
domain=${SBM_SETUP_HOST:-}
if [[ -z "$domain" ]]; then read -r -p "New domain: " domain; fi
[[ "$domain" =~ ^([a-zA-Z0-9]([a-zA-Z0-9-]*[a-zA-Z0-9])?\.)+[a-zA-Z]{2,63}$ ]] || { echo "Invalid domain." >&2; exit 1; }
if [[ -e /var/lib/sbm/sbm.db ]]; then
    [[ "${1:-}" == "--fresh" ]] || { echo "Existing SBM. Use sbm upgrade or install.sh --fresh for an explicit new installation." >&2; exit 1; }
    echo "This archives the old SBM state and starts a fresh installation. Old accounts stop working."
    read -r -p "Type RESET to continue: " confirmation
    [[ "$confirmation" == RESET ]] || exit 1
    [[ -f /opt/sbm/compose.yaml && -x /usr/local/bin/sbm ]] || { echo "Existing state is not a verified SBM installation." >&2; exit 1; }
    for folder in /opt/sbm /var/lib/sbm /etc/sbm; do
        [[ ! -L "$folder" && -d "$folder" ]] || { echo "Unsafe existing directory: $folder" >&2; exit 1; }
    done
    backup=$(mktemp -d /root/sbm-fresh-backup.XXXXXXXX)
    install -m700 /usr/local/bin/sbm "$backup/previous-sbm"
    systemctl stop sbm-reconcile.timer
    for ((i=0;i<610;i++)); do
        state=$(systemctl show -p ActiveState --value sbm-reconcile.service)
        [[ "$state" == inactive || "$state" == failed ]] && break
        sleep 1
    done
    [[ "$state" == inactive || "$state" == failed ]] || { systemctl start sbm-reconcile.timer; echo "Existing reconcile still running." >&2; exit 1; }
    # Keep Caddy certificate volumes and a recoverable, root-private copy of all old state.
    docker compose --project-name sbm --file /opt/sbm/compose.yaml down --remove-orphans --timeout 5
    for folder in /opt/sbm /var/lib/sbm /etc/sbm; do
        [[ ! -L "$folder" && -d "$folder" ]] || { echo "Unsafe existing directory: $folder" >&2; exit 1; }
        dest="$backup$folder"
        mkdir -p "$(dirname "$dest")"
        mv -- "$folder" "$dest"
    done
    echo "Old installation archived: $backup"
else
    for path in /opt/sbm /etc/sbm /var/lib/sbm; do
        [[ ! -e "$path" && ! -L "$path" ]] || { echo "Unexpected existing path: $path" >&2; exit 1; }
    done
fi
./sbm install --domain "$domain" --user alpha
/usr/local/bin/sbm status
systemctl is-active --quiet sbm-reconcile.timer
echo "SBM $version installed."

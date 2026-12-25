#!/usr/bin/env bash
set -Eeuo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin HOME=/root LC_ALL=C DEBIAN_FRONTEND=noninteractive
unset DOTNET_BUNDLE_EXTRACT_BASE_DIR DOCKER_HOST DOCKER_CONTEXT
repo='NimaZare/SBM'
version=''
digest=''
stage="Preflight"
fail() { printf '\n[ERROR] %s | %s\n' "$stage" "$*" >&2; exit 1; }
step() { stage=$1; printf '\n\033[1;36m  SBM  /  %s\033[0m\n' "$stage"; }
trap 'fail "Line $LINENO, exit $?. Review the diagnostic above."' ERR

inputs() {
    local detected= answer
    read -rp "Domain (hostname only): " domain || fail "Domain required."
    domain=${domain,,}
    [[ ${#domain} -le 253 && $domain =~ ^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$ ]] || fail "Use a DNS name such as vpn.example.org without https:// or a path."
    if [[ -n ${SSH_CONNECTION:-} ]]; then detected=${SSH_CONNECTION##* }; fi
    read -rp "Server SSH port [${detected:-22}]: " port || fail "SSH port required."
    port=${port:-${detected:-22}}
    [[ $port =~ ^[1-9][0-9]{0,4}$ && $port -le 65535 && $port != 80 && $port != 443 ]] || fail "SSH needs a port in 1..65535 other than 80/443."
    [[ -z $detected || $detected == "$port" ]] || fail "Current SSH session uses port $detected. Firewall unchanged."
}

firewall() {
    local status answer unit
    status=$(ufw status verbose)
    printf '%s\n' "$status"
    ufw show added
    if [[ $status == "Status: inactive"* ]]; then
        echo "Enable UFW, deny incoming by default, allow outgoing, allow TCP $port (SSH), 80 and 443 from anywhere. Existing rules remain."
    elif [[ $status == "Status: active"* ]]; then
        echo "Preserve active UFW defaults and SSH restrictions on $port. Add public TCP 80 and 443 only."
    else
        fail "Cannot determine UFW state."
    fi
    echo "Keep this session open. Other services may become unreachable. Check provider rules separately."
    read -rp "Type APPLY to continue: " answer || fail "No confirmation."
    [[ $answer == APPLY ]] || fail "Cancelled before changing firewall rules."
    if [[ $status == "Status: inactive"* ]]; then
        ufw allow "$port/tcp"
        ufw default deny incoming
        ufw default allow outgoing
    fi
    ufw allow 80/tcp
    ufw allow 443/tcp
    if [[ $status == "Status: inactive"* ]]; then
        unit="sbm-ufw-rollback-$$"
        systemd-run --unit="$unit" --on-active=180s /usr/sbin/ufw --force disable
        ufw --force enable
        echo "Open a SECOND SSH login now. UFW will disable automatically in 180s unless confirmed."
        if ! read -rt 150 -p "After successful login type SSH-OK: " answer || [[ $answer != SSH-OK ]]; then
            ufw --force disable
            systemctl stop "$unit.timer"
            fail "Second login unconfirmed. UFW disabled. Added rules retained."
        fi
        systemctl stop "$unit.timer"
    fi
    status=$(ufw status verbose)
    printf '%s\n' "$status"
    [[ $status == "Status: active"* ]] || fail "UFW is not active."
}

fetch() {
    curl -q --proto '=https' --proto-redir '=https' -fsSL --retry 3 --connect-timeout 15 --max-time 600 --max-filesize "$3" "$1" -o "$2" || fail "Could not download $1."
}

resolve_release() {
    local manifest
    if [[ -z $version ]]; then
        fetch "https://github.com/$repo/releases/latest/download/latest.sha256" latest.sha256 512
        manifest=$(cat latest.sha256)
        [[ $manifest =~ ^([a-f0-9]{64})[[:space:]]{2}SBM-v([0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9})-linux-x64\.zip$ ]] || fail "Invalid release manifest."
        digest=${BASH_REMATCH[1]}
        version=${BASH_REMATCH[2]}
    fi
    [[ $digest =~ ^[0-9a-f]{64}$ ]] || fail "Invalid digest."
    archive="SBM-v$version-linux-x64.zip"
}

download_release() {
    fetch "https://github.com/$repo/releases/download/v$version/$archive" "$archive" 268435456
    printf '%s  %s\n' "$digest" "$archive" > "$archive.sha256"
    sha256sum -c "$archive.sha256" || fail "Release checksum mismatch."
}

upgrade_existing() {
    local target=$1 current
    current=$("$target" --version) || fail "Cannot read installed version."
    current=${current%%+*}
    [[ $current =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "Unknown installed version."
    if [[ $current == "$version" ]]; then echo "SBM v$current is up to date."; return; fi
    [[ $(printf '%s\n' "$current" "$version" | sort -V | tail -1) == "$version" ]] || fail "Refusing downgrade from $current to $version."
    step "Upgrade v$current to v$version"
    download_release
    # Stage only the executable. Its new migration code also handles pre-0.3 clients.
    unzip -p "$archive" sbm > sbm
    unzip -p "$archive" SHA256SUMS > inner
    [[ $(cat inner) == "$(sha256sum sbm)" ]] || fail "Executable checksum mismatch."
    chmod 700 sbm
    [[ $(./sbm --version | cut -d+ -f1) == "$version" ]] || fail "Version mismatch."
    # Keep the transaction out of the terminal's foreground signal group.
    SBM_STAGED_UPGRADE=1 setsid --wait ./sbm upgrade "$PWD/$archive"
}

main() {
    [[ $EUID == 0 ]] || fail "Run as root (sudo -i)."
    [[ $# == 0 || ( $# == 1 && $1 == --upgrade-only ) ]] || fail "Invalid arguments."
    [[ $(uname -sm) == "Linux x86_64" && -d /run/systemd/system ]] || fail "Ubuntu x86_64 with systemd required."
    . /etc/os-release
    [[ $ID == ubuntu && ( $VERSION_ID == 22.04 || $VERSION_ID == 24.04 ) ]] || fail "Requires Ubuntu Server 22.04 or 24.04."
    umask 022
    exec 9>/run/sbm-install.lock
    flock -n 9 || fail "Another installer is running."
    work=$(mktemp -d /root/sbm-install.XXXXXXXX)
    trap 'rm -rf -- "$work"' EXIT
    cd "$work"
    unset SBM_UPGRADE_CHILD SBM_STAGED_UPGRADE
    local existing=0 path
    for path in /opt/sbm /var/lib/sbm /etc/sbm /etc/sbm/secrets /usr/local/bin/sbm /var/lib/sbm/sbm.db /etc/sbm/secrets/master.key /opt/sbm/compose.yaml; do
        [[ ! -L $path ]] || fail "Unexpected symlink at $path."
        if [[ -e $path ]]; then existing=1; fi
    done
    if ((existing)); then
        [[ -f /usr/local/bin/sbm && -x /usr/local/bin/sbm && -s /var/lib/sbm/sbm.db && -s /etc/sbm/secrets/master.key && -s /opt/sbm/compose.yaml ]] || fail "Incomplete installation. Existing state left untouched."
        resolve_release
        upgrade_existing /usr/local/bin/sbm
        return
    fi
    [[ $# == 0 && -t 0 ]] || fail "Fresh installation needs an interactive terminal."
    resolve_release
    step "1/6  ·  Setup  /  v$version"
    inputs
    step "2/6  ·  Ubuntu packages"
    apt-get -o Acquire::Retries=3 -o APT::Update::Error-Mode=any update || fail "APT update failed. Check DNS, mirrors and apt locks."
    local icu=libicu70 ssl=libssl3
    if [[ $VERSION_ID == 24.04 ]]; then icu=libicu74; ssl=libssl3t64; fi
    apt-get install -y --no-remove ca-certificates curl unzip ufw iproute2 libc-bin "$icu" "$ssl" zlib1g libstdc++6 || fail "Dependency install failed. Check available disk space and apt sources."
    step "3/6  ·  DNS and ports"
    timeout 15 getent ahosts "$domain" || fail "No DNS response for $domain. Check A/AAAA records."
    listeners=$(ss -H -ltnp "sport = :$port")
    [[ -n $listeners && ( -n ${SSH_CONNECTION:-} || $listeners == *sshd* || $listeners == *systemd* ) ]] || fail "No SSH listener confirmed on TCP $port. Check ssh.service or ssh.socket."
    busy=$(ss -H -ltnp '( sport = :80 or sport = :443 )')
    [[ -z $busy ]] || fail "Free TCP 80 and 443 first: $busy"
    step "4/6  ·  Verify GitHub release"
    download_release
    unzip -q "$archive"
    [[ $(cat VERSION) == "$version" ]] || fail "Wrong release version."
    chmod 700 sbm
    ./sbm --version
    if [[ ! -x /usr/bin/docker ]] || ! docker compose version; then
        if dpkg-query -W -f='${Status}' docker-ce-cli 2>/dev/null | grep -q 'install ok installed'; then
            apt-get install -y --no-remove docker-ce docker-compose-plugin
        elif apt-cache show docker-compose-v2 >/dev/null 2>&1; then
            apt-get install -y --no-remove docker.io docker-compose-v2
        elif [[ -x /usr/bin/docker ]]; then
            fail "Compose unavailable. Enable the matching APT source for docker-compose-plugin or docker-compose-v2."
        fi
    fi
    if [[ -x /usr/bin/docker ]]; then
        systemctl enable --now docker || fail "Docker startup failed. Inspect journalctl -u docker."
        docker info >/dev/null || fail "Local Docker daemon unavailable."
        docker compose version || fail "Docker Compose plugin unavailable."
    fi
    step "5/6  ·  Firewall"
    firewall
    step "6/6  ·  Docker, Caddy, TLS and alpha"
    SBM_SETUP_HOST="$domain" bash ./install.sh || fail "Installation failed. Check Docker registry access, DNS, provider ports and Caddy logs. UFW remains active. Inspect existing state before retrying."
    /usr/local/bin/sbm doctor
    /usr/local/bin/sbm public-check || fail "Installed locally. Check public DNS, TLS and CDN WebSocket rules, then retry sbm public-check."
    echo "Ready  ·  sbm status  /  sbm export alpha  /  sbm about"
}
if [[ ${BASH_SOURCE[0]:-$0} == "$0" ]]; then main "$@"; fi

#!/usr/bin/env bash
set -euo pipefail
umask 077
base="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
for cmd in docker dotnet openssl python3 curl tar; do
    command -v "$cmd" >/dev/null || { echo "Missing $cmd" >&2; exit 1; }
done
[[ "$(uname -sm)" == "Linux x86_64" ]] || { echo 'Linux x86_64 required.' >&2; exit 1; }
[[ -f "$base/tests/Recovery/Recovery.csproj" ]] || { echo 'Extract the complete ZIP.' >&2; exit 1; }
docker version --format 'Docker Engine {{.Server.Version}}'
docker compose version
export COMPOSE_DISABLE_ENV_FILE=1 DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
project="sbmtest$(openssl rand -hex 8)"
work="$(mktemp -d /tmp/sbm-recovery-XXXXXXXX)"
state="$work/state"
cleanup() {
    result=$?
    trap - EXIT
    cd / || exit 1
    if [[ -f "$state/config/compose.yaml" ]]; then
        if ! docker compose --project-name "$project" --file "$state/config/compose.yaml" down --timeout 5 --volumes; then
            echo "Cleanup failed. Test workspace kept at $work with Compose project $project." >&2
            exit 1
        fi
    fi
    rm -rf -- "$work"
    if [[ "$result" == 0 ]]; then echo 'SBM Docker Recovery: 5/5 passed'; fi
    exit "$result"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
mkdir "$work/SingBoxManager"
tar --exclude=bin --exclude=obj --exclude=.vs --exclude=TestResults --exclude=artifacts -C "$base" -cf - src deploy tests Directory.Build.props Directory.Packages.props NuGet.Config global.json SingBoxManager.slnx README.md README.install.fa.md UPGRADE.fa.md RELEASE.md | tar -C "$work/SingBoxManager" -xf -
cd "$work/SingBoxManager"
mkdir -p "$state/config/tls" "$state/config/test-data" "$state/config/test-config"
# Match the owner of the private bind mounts in this isolated recovery run.
export SBM_RECOVERY_USER="$(id -u):$(id -g)"
echo "Recovery bind-mount owner: $SBM_RECOVERY_USER"
port="$(python3 - <<'PY'
import socket
with socket.socket() as s:
    s.bind(('127.0.0.1',0))
    print(s.getsockname()[1])
PY
)"
python3 - "$port" <<'PY'
from pathlib import Path
import os, sys
port=int(sys.argv[1])
owner=os.environ['SBM_RECOVERY_USER']
assert owner == f'{os.geteuid()}:{os.getegid()}'
def change(file,old,new):
    path=Path(file)
    text=path.read_text()
    if text.count(old)!=1: raise SystemExit('Unexpected template: '+file)
    path.write_text(text.replace(old,new))
change('deploy/compose.yaml','      - "80:80/tcp"\n      - "443:443/tcp"',f'      - "127.0.0.1:{port}:443/tcp"')
change('deploy/compose.yaml','      - ./website:/srv/site:ro','      - ./website:/srv/site:ro\n      - ./tls:/test-tls:ro')
# Scope UID/GID and writable Caddy state to the throwaway Compose project.
for service in ('singbox-blue', 'singbox-green', 'caddy'):
    change('deploy/compose.yaml',f'  {service}:\n',f'  {service}:\n    user: "{owner}"\n')
change('deploy/compose.yaml','      - caddy_data:/data','      - ./test-data:/data')
change('deploy/compose.yaml','      - caddy_config:/config','      - ./test-config:/config')
compose=Path('deploy/compose.yaml')
compose.write_text(compose.read_text().replace('restart: unless-stopped','restart: "no"'))
change('deploy/Caddyfile','admin 127.0.0.1:2019','admin 127.0.0.1:2019\n    auto_https off')
change('deploy/Caddyfile','__DOMAIN__ {','https://__DOMAIN__ {\n    tls /test-tls/test.pem /test-tls/test.key')
change('src/SingBoxManager.Infrastructure/Deployment/DockerDriver.cs','IPAddress.Loopback, 443, cancellation',f'IPAddress.Loopback, {port}, cancellation')
PY
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=sbm.test" -addext "subjectAltName=DNS:sbm.test" -keyout "$state/config/tls/test.key" -out "$state/config/tls/test.pem" 2>"$work/openssl.log" || { echo 'Could not create test certificate.' >&2; exit 1; }
echo "Isolated test $project on 127.0.0.1:$port"
docker compose -p "$project" -f deploy/compose.yaml config --quiet
dotnet restore tests/Recovery --locked-mode -m:1
dotnet build tests/Recovery -c Release --no-restore -m:1
docker compose -p "$project" -f deploy/compose.yaml pull caddy singbox-blue singbox-green
SSL_CERT_FILE="$state/config/tls/test.pem" dotnet tests/Recovery/bin/Release/net10.0/Recovery.dll "$state" "$project" "$port"

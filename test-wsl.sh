#!/usr/bin/env bash
set -euo pipefail
umask 077
source_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
[[ "$(uname -sm)" == "Linux x86_64" ]] || { echo 'Requires Linux x86_64.' >&2; exit 1; }
if (( EUID == 0 )); then
    export PATH=/usr/sbin:/usr/bin:/sbin:/bin
fi
for tool in dotnet curl tar sha256sum python3; do
    command -v "$tool" >/dev/null || { echo "Missing $tool" >&2; exit 1; }
done
[[ -f "$source_dir/SingBoxManager.slnx" ]] || { echo 'Extract the complete ZIP first.' >&2; exit 1; }
workspace="$(mktemp -d /tmp/sbm-wsl.XXXXXXXX)"
trap 'rm -rf -- "$workspace"' EXIT
mkdir "$workspace/SingBoxManager"
tar --exclude=bin --exclude=obj --exclude=.vs --exclude=TestResults --exclude=artifacts -C "$source_dir" -cf - src deploy tests Directory.Build.props Directory.Packages.props NuGet.Config global.json SingBoxManager.slnx README.md README.install.fa.md UPGRADE.fa.md RELEASE.md | tar -C "$workspace/SingBoxManager" -xf -
for archive in sb.tgz caddy.tgz; do
    if [[ -f "$source_dir/$archive" ]]; then
        cp -- "$source_dir/$archive" "$workspace/"
    fi
done
cd "$workspace"
cat > local-test.sh <<'TEST'
set -euo pipefail
umask 077
if (( EUID == 0 )); then echo 'Tests must run unprivileged.' >&2; exit 1; fi
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
base="$PWD"
mkdir -p "$base/tmp" "$base/tools"
export TMPDIR="$base/tmp"
cd "$base/SingBoxManager"
echo '[1/4] Checking .NET SDK'
sdk="$(dotnet --version)"
[[ "$sdk" == 10.* ]] || { echo 'Install dotnet-sdk-10.0.' >&2; exit 1; }
echo "SDK $sdk"
cd "$base"
echo '[2/4] Verifying Caddy 2.11.9 and sing-box 1.14.10'
download_verified() {
    local name="$1" url="$2" digest="$3"
    if [[ ! -f "$name" ]]; then
        curl -fsSL --proto '=https' --proto-redir '=https' --retry 3 --connect-timeout 20 --max-time 300 "$url" -o "$name"
    fi
    printf '%s  %s\n' "$digest" "$name" | sha256sum -c -
}
download_verified sb.tgz https://github.com/SagerNet/sing-box/releases/download/v1.14.10/sing-box-1.14.10-linux-amd64.tar.gz 735c69efe07748af75f29ab5cb6c75b233980cc8591cb8439b037e2d1d1d00ef
download_verified caddy.tgz https://github.com/caddyserver/caddy/releases/download/v2.11.9/caddy_2.11.9_linux_amd64.tar.gz 5b8cb7faf8726a2028ad96a66e54e6e81e8f361bc6175e5d22bbd997cc5177fb
tar -xzf sb.tgz -C tools --strip-components=1 sing-box-1.14.10-linux-amd64/sing-box sing-box-1.14.10-linux-amd64/libcronet.so
tar -xzf caddy.tgz -C tools caddy
export SBM_CADDY="$base/tools/caddy" SBM_SINGBOX="$base/tools/sing-box"
chmod 700 "$SBM_CADDY" "$SBM_SINGBOX"
"$SBM_CADDY" version
"$SBM_SINGBOX" version
cd "$base/SingBoxManager"
echo '[3/4] Restoring locked NuGet packages and building the solution'
dotnet restore SingBoxManager.slnx --locked-mode -m:1
dotnet build SingBoxManager.slnx -m:1 -c Release --no-restore
echo '[4/4] Running unit, integration and loopback tests'
for suite in UnitTests IntegrationTests; do
    dotnet test "tests/SingBoxManager.$suite" -m:1 -c Release --no-build --logger "trx;LogFileName=$suite.trx" --results-directory "$base/results"
done
python3 - "$base/results" <<'PY'
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
for suite, expected in [('UnitTests', 32), ('IntegrationTests', 41)]:
    tests = ET.parse(Path(sys.argv[1]) / (suite+'.trx')).findall('.//{*}UnitTestResult')
    passed = sum(result.get('outcome') == 'Passed' for result in tests)
    print(f'{suite}: {passed}/{expected} passed')
    if len(tests) != expected or passed != expected:
        sys.exit(1)
PY

TEST
if (( EUID == 0 )); then
    chown -R nobody:nogroup -- "$workspace"
    runuser -u nobody -- env -i PATH=/usr/bin:/bin LANG=C.UTF-8 HOME="$workspace" /bin/bash ./local-test.sh
else
    /bin/bash ./local-test.sh
fi

#!/usr/bin/env bash
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
root=$PWD
version=$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' Directory.Build.props)
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
mkdir -p artifacts "$stage/srcroot" "$stage/release"
tar --exclude=bin --exclude=obj -cf - src deploy install.sh Directory.Build.props Directory.Packages.props NuGet.Config global.json | tar -C "$stage/srcroot" -xf -
cd "$stage/srcroot"
dotnet publish src/SingBoxManager.Cli -m:1 -r linux-x64 -c Release --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -o "$stage/bin"
runtime=$(dirname "$(readlink -f "$(command -v dotnet)")")
cd "$stage/release"
install -m700 "$stage/bin/sbm" sbm
install -m700 "$root/packaging/install.sh" install.sh
cp "$runtime/LICENSE.txt" "$runtime/ThirdPartyNotices.txt" .
printf '%s\n' "$version" > VERSION
sha256sum sbm > SHA256SUMS
[[ "$(./sbm --version | cut -d+ -f1)" == "$version" ]]
archive="SBM-v$version-linux-x64.zip"
python3 - "$root/artifacts/$archive" <<'PY'
import sys, zipfile
from pathlib import Path
with zipfile.ZipFile(sys.argv[1], 'w', compression=zipfile.ZIP_DEFLATED) as z:
    for p in sorted(Path('.').iterdir()):
        z.write(p,p.name)
PY
cd "$root/artifacts"
sha256sum "$archive" > "$archive.sha256"

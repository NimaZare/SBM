#!/usr/bin/env bash
set -Eeuo pipefail
cd "$(dirname "$0")/.."
source ./install.sh
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
cd "$tmp"
mkdir source
cat > source/sbm <<'EOF'
#!/usr/bin/env bash
set -eu
if [[ $1 == --version ]]; then echo 0.3.0; exit; fi
[[ $SBM_STAGED_UPGRADE == 1 && $1 == upgrade && $2 == "$PWD/SBM-v0.3.0-linux-x64.zip" ]]
sha256sum -c "$2.sha256"
touch migrated
EOF
(cd source && sha256sum sbm > SHA256SUMS && zip -q SBM-v0.3.0-linux-x64.zip sbm SHA256SUMS && sha256sum *.zip > latest.sha256)
printf '#!/bin/sh\necho "$installed"\n' > current
chmod +x current
fetch() {
    case $1 in
        https://github.com/NimaZare/SBM/releases/latest/download/latest.sha256) cp source/latest.sha256 "$2" ;;
        https://github.com/NimaZare/SBM/releases/download/v0.3.0/SBM-v0.3.0-linux-x64.zip) cp source/"$2" "$2" ;;
        *) exit 23 ;;
    esac
}
resolve_release
export installed=0.3.0
upgrade_existing ./current
[[ ! -e $archive && ! -e migrated ]]
installed=0.10.0
if (upgrade_existing ./current) 2>/dev/null; then exit 1; fi
[[ ! -e $archive && ! -e migrated ]]
installed=0.2.3+build
upgrade_existing ./current
[[ -e migrated ]]
rm migrated
echo corrupt >> "source/$archive"
if (upgrade_existing ./current) >/dev/null 2>&1; then exit 1; fi
[[ ! -e migrated ]]
version=
echo 'invalid' > source/latest.sha256
if (resolve_release) 2>/dev/null; then exit 1; fi
echo 'Latest release checks passed.'

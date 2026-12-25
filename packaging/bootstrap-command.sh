#!/usr/bin/env bash
set -euo pipefail
repo=${1:?}
version=${2:?}
downloader=${3:-curl}
digest=${4:?}
[[ $repo =~ ^[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+$ && $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ $digest =~ ^[0-9a-f]{64}$ || $digest == INSTALLER_SHA256 ]]
case "$downloader" in
    curl) fetch='curl --proto "=https" --proto-redir "=https" -fsSL --retry 2 --connect-timeout 15 --max-time 120 -o "$f" "$1"' ;;
    wget) fetch='wget --https-only --timeout=30 --tries=3 -O "$f" "$1"' ;;
    *) exit 2 ;;
esac
url="https://github.com/$repo/releases/download/v$version/install.sh"
body='set -e; umask 077; f=$(mktemp); cleanup() { rm -f -- "$f"; }; trap cleanup EXIT; '
body+="$fetch"
body+=' || { echo "SBM: installer download failed" >&2; exit 1; }; test -s "$f" || { echo "SBM: empty installer" >&2; exit 1; }; printf "%s  %s\n" "$2" "$f" | sha256sum -c --status - || { echo "SBM: installer checksum mismatch" >&2; exit 1; }; bash -n "$f" || { echo "SBM: invalid installer" >&2; exit 1; }; bash "$f"'
printf "bash -c '%s' _ '%s' '%s'\n" "$body" "$url" "$digest"

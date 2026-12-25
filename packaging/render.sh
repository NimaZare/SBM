#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
repo=${GITHUB_REPOSITORY:?}
version=${1:?}
[[ $repo =~ ^[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+$ && $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
digest=$(sha256sum "artifacts/SBM-v$version-linux-x64.zip" | cut -d' ' -f1)
printf '%s  SBM-v%s-linux-x64.zip\n' "$digest" "$version" > artifacts/latest.sha256
sed -e "s|^repo=.*|repo='$repo'|" -e "s/^version=.*/version='$version'/" -e "s/^digest=.*/digest='$digest'/" install.sh > artifacts/install.sh
bash -n artifacts/install.sh
installer_digest=$(sha256sum artifacts/install.sh | cut -d' ' -f1)
{
    printf '# SBM v%s\n\nRead the [English](https://github.com/%s/blob/v%s/README.md) or [Persian](https://github.com/%s/blob/v%s/README.fa.md) installation and upgrade guide.\n' "$version" "$repo" "$version" "$repo" "$version"
    printf '\n## Install & Upgrade to Latest Version\n\nRun in root Bash on Ubuntu x64. From v0.3.0 you can also run `sbm upgrade`.\n\n```bash\nbash <(curl -fsSL https://raw.githubusercontent.com/%s/main/install.sh)\n```\n\nFor a new server without curl, use wget.\n\n```bash\nbash <(wget -qO- https://raw.githubusercontent.com/%s/main/install.sh)\n```\n' "$repo" "$repo"
    printf '\n## Pinned installer · Ubuntu x64 · root Bash\n\nOnly run an installer from a release you trust. The command downloads and verifies the complete script before running it.\n\n```bash\n'
    bash packaging/bootstrap-command.sh "$repo" "$version" curl "$installer_digest"
    printf '```\n\nIf curl is unavailable and wget is installed:\n\n```bash\n'
    bash packaging/bootstrap-command.sh "$repo" "$version" wget "$installer_digest"
    printf '```\n'
} > artifacts/notes.md

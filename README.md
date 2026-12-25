# SBM · Sing-box Manager v0.2.3

[فارسی](README.fa.md) · [Download v0.2.3](https://github.com/NimaZare/SBM/releases/tag/v0.2.3)

## 1. Installation

**Requirements:** a fresh Ubuntu Server 22.04/24.04 x64 with systemd, root Bash, curl, a domain pointing to the server's IP, and free TCP ports 80/443. Keep SSH accessible in the provider firewall. If using a CDN, temporarily disable its proxy for initial TLS issuance.

Run the following single command as root. The installer verifies the download and sets up the required services.

```bash
bash -c 'set -e; umask 077; f=$(mktemp); cleanup() { rm -f -- "$f"; }; trap cleanup EXIT; curl --proto "=https" --proto-redir "=https" -fsSL --retry 2 --connect-timeout 15 --max-time 120 -o "$f" "$1" || { echo "SBM: installer download failed" >&2; exit 1; }; test -s "$f" || { echo "SBM: empty installer" >&2; exit 1; }; printf "%s  %s\n" "$2" "$f" | sha256sum -c --status - || { echo "SBM: installer checksum mismatch" >&2; exit 1; }; bash -n "$f" || { echo "SBM: invalid installer" >&2; exit 1; }; bash "$f"' _ 'https://github.com/NimaZare/SBM/releases/download/v0.2.3/install.sh' '12ca0afb62cae8c61d117e71403021d3f15ddda788288f9f9ee3566116d22dc6'
```

Enter your domain and actual SSH port. Review the firewall changes, type `APPLY` to confirm, and, if prompted, open a second SSH session before entering `SSH-OK` within 150 seconds. Keep the original session open until the second works.

Check the installation:

```bash
sbm status
```

```bash
sbm public-check
```

Get the first user's connection profiles (keep them private):

```bash
sbm export alpha
```

If using a CDN, enable its proxy only after direct TLS works; configure HTTPS to the origin and WebSocket support, and rerun `sbm public-check`.

## 2. Upgrade

For an existing SBM v0.2.2 installation, use the commands below as root; do not use the fresh installer. If already on v0.2.3, no upgrade is needed.

**Back up** your data first and keep the backup and passphrase safe:

```bash
sbm backup create
```

Download the binary package:

```bash
curl -fsSL https://github.com/NimaZare/SBM/releases/download/v0.2.3/SBM-v0.2.3-linux-x64.zip -o /root/SBM-v0.2.3-linux-x64.zip
```

Download its checksum alongside it:

```bash
curl -fsSL https://github.com/NimaZare/SBM/releases/download/v0.2.3/SBM-v0.2.3-linux-x64.zip.sha256 -o /root/SBM-v0.2.3-linux-x64.zip.sha256
```

Apply the upgrade (SBM verifies the package and attempts rollback if it fails):

```bash
sbm upgrade /root/SBM-v0.2.3-linux-x64.zip
```

Check the version and health:

```bash
sbm --version
```

```bash
sbm status
```

```bash
sbm public-check
```

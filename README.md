# SBM · Sing-box Manager v0.3.0

[فارسی](README.fa.md) · [Latest release](https://github.com/NimaZare/SBM/releases/latest)

## Install & Upgrade to Latest Version

Run this one line in an interactive **root Bash** session on Ubuntu Server 22.04 or 24.04 x64 with systemd. If you normally use sudo, enter `sudo -i` first.

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/NimaZare/SBM/main/install.sh)
```

If curl is missing on a new server, use wget instead.

```bash
bash <(wget -qO- https://raw.githubusercontent.com/NimaZare/SBM/main/install.sh)
```

Use either command once. Bash reads the installer from the repository’s main branch while keeping the terminal available for prompts. The installer reads `latest.sha256` from GitHub Releases and verifies the versioned Linux ZIP before using it. Both commands trust the current branch and release publisher. For a fixed version and an installer checksum, use the pinned command in that release’s notes.

| Server state | What happens |
| --- | --- |
| New server | Starts interactive setup. |
| Older, complete installation | Upgrades in place without asking for the domain or changing firewall rules. |
| Already current | Exits without reinstalling. |
| Newer version, incomplete installation or unexpected symlink | Stops without resetting the installation. |

### First installation

1. Point your domain to this server. Allow inbound TCP 80, 443 and your SSH port in the provider firewall. Free ports 80 and 443 on the host. For initial TLS issuance, temporarily disable any CDN proxy.
2. Enter the hostname alone, such as `vpn.example.org`, and the actual SSH port. The installer checks DNS and listeners, installs dependencies and prepares Docker Compose.
3. Review the UFW changes before typing `APPLY`. If UFW was inactive, the installer enables it with incoming traffic denied by default. Keep the original SSH session open. When prompted, verify a second SSH login and type `SSH-OK` within 150 seconds. Without confirmation, the installer disables the newly enabled firewall. Added rules remain.
4. SBM configures Caddy, TLS and sing-box and creates the first account, `alpha`. Run the checks below. Use `sbm export alpha` to retrieve connection profiles and keep them private.

If you enable a CDN afterward, use HTTPS to the origin, enable WebSockets and repeat `sbm public-check`.

## Upgrade an existing server

**From v0.2.3**, use the curl command above for the first upgrade. The old CLI asks for a ZIP path. **From v0.3.0 onward**, run the following command as root or open `sbm` and select **Upgrade to latest (sbm upgrade)**.

```bash
sbm upgrade
```

Automatic upgrades require curl, unzip and access to GitHub Releases. Before upgrading, keep an independent backup and check free space. SBM checks the installed version, package and current service health, pauses the reconciliation timer and saves a private snapshot under `/root/sbm-upgrade-*`. It preserves the domain, accounts and credentials, applies the new version and verifies service health and the timer.

For a local upgrade, place a trusted newer Linux ZIP and its matching `.zip.sha256` side by side. Pass the ZIP path to `sbm upgrade`, for example on v0.2.3.

```bash
sbm upgrade /root/SBM-v0.3.0-linux-x64.zip
```

### Verify installation or upgrade

```bash
sbm --version && sbm status && sbm public-check
```

Confirm the version and local health, then check public HTTPS and WebSocket connectivity. If only the public check fails, inspect DNS, TLS, firewall and CDN settings.

### If an upgrade fails

A download or checksum failure stops before migration. If migration, local health checks or timer startup fail, SBM attempts to restore the previous executable, database, key and systemd units, rebuild configuration and recheck health. If rollback is incomplete or the host loses power, keep the recovery directory and check `sbm doctor` and `systemctl status sbm-reconcile.timer` before taking further action. Avoid a fresh reset. Never publish the recovery directory, which contains secrets and backup credentials.

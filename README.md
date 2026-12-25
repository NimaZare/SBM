# SBM · Sing-box Manager v0.2.3

A C#/.NET 10 single-host CLI for Ubuntu Server 22.04/24.04 x64 with Docker Compose, Caddy and pinned stable sing-box 1.14.10. VLESS and Trojan over WebSocket + TLS, a static HTTPS fallback, independent credentials and a full mobile TUN JSON profile. CLI prints two standard links; only the JSON file is stored per active user.

## Quick installation (one command)

**Ubuntu Server 22.04/24.04 x64 · root Bash · fresh installation**

Copy and run the following command in an interactive root Bash session on a fresh server. It downloads the official [SBM v0.2.3 Release](https://github.com/NimaZare/SBM/releases/tag/v0.2.3) installer into a private temporary file, verifies its published SHA-256 checksum, and starts installation.

```bash
bash -c 'set -e; umask 077; f=$(mktemp); cleanup() { rm -f -- "$f"; }; trap cleanup EXIT; curl --proto "=https" --proto-redir "=https" -fsSL --retry 2 --connect-timeout 15 --max-time 120 -o "$f" "$1" || { echo "SBM: installer download failed" >&2; exit 1; }; test -s "$f" || { echo "SBM: empty installer" >&2; exit 1; }; printf "%s  %s\n" "$2" "$f" | sha256sum -c --status - || { echo "SBM: installer checksum mismatch" >&2; exit 1; }; bash -n "$f" || { echo "SBM: invalid installer" >&2; exit 1; }; bash "$f"' _ 'https://github.com/NimaZare/SBM/releases/download/v0.2.3/install.sh' '12ca0afb62cae8c61d117e71403021d3f15ddda788288f9f9ee3566116d22dc6'
```

[راهنمای نصب کامل از صفر (فارسی)](README.install.fa.md) · [راهنمای ارتقای سرور موجود](UPGRADE.fa.md)

For a clean Ubuntu x64 host, use the trusted GitHub Release command in an interactive root Bash session. The command downloads the full script to a private temporary file, rejects unsuccessful or empty downloads, verifies the installer SHA-256 against the trusted release notes, then executes it. The tag workflow fills the repository, version and ZIP digest into the release installer. The root install.sh is its source template. The offline installer inside the binary ZIP does not configure UFW. Existing servers should use the upgrade guide. Keep the SSH session open until a second login succeeds.

## Daily management

```bash
sbm status
```

```bash
sbm doctor
```

```bash
sbm public-check
```

```bash
sbm user list
```

```bash
sbm --help
```

See the installation guide for adding users, exporting client profiles and backups. Never share real client links, JSON credentials, server databases, encryption keys, or backups publicly. Keep server state outside the source tree. Fresh installation defaults to the generic user `alpha`; the domain and SSH port are provided interactively.

## Blue-green

New membership is staged in the inactive core, both upstream WebSocket routes are checked, and Caddy reloads without restarting the web container. Existing connections on the old slot have a bounded five-minute drain. Rapid successive edits may wait for that drain; revocation stops generations containing removed credentials immediately, which may interrupt other sessions. Changing the domain, deployment assets or container images can interrupt sessions, and a crash or network error can still cause interruption. The reconciliation timer removes the retired container and its slot config on the first tick after the deadline (normally within 60 seconds). The Caddy administration endpoint binds only to container loopback and is not published.

## CDN

Both direct DNS and a CDN proxy hostname are supported by the DNS preflight. Use encrypted HTTPS to the origin with certificate validation, preserve the hostname, enable WebSockets on /vless and /trojan, and bypass caching and edge challenges for those paths and /.well-known/acme-challenge/*. For initial issuance, use DNS-only temporarily if the CDN does not pass HTTP ACME challenges, then turn the cloud back on. Caddy must be able to renew its origin certificate. Run sbm public-check after enabling the CDN; sbm doctor checks origin TLS and WebSocket paths directly. Validate the configuration on your own domain and client; an origin health check alone does not establish CDN or end-to-end connectivity.

## Development

Open `SingBoxManager.slnx` using .NET 10 and Visual Studio. The CI runs unit and integration tests on Windows and Ubuntu, installer simulations, network tests and the isolated Docker blue-green recovery test on Ubuntu. Passing automated tests does not establish a successful production VPS installation or CDN deployment.

```bash
dotnet restore --locked-mode
```

```bash
dotnet build --no-restore -c Release
```

```bash
dotnet test -c Release --no-build --filter "Category!=External"
```

For optional local loopback validation on Linux x64/WSL with the .NET SDK, run the supplied test script. For Docker recovery use the separate isolated recovery script on a test host with Docker and Compose.

```bash
bash test-wsl.sh
```

```bash
bash test-recovery.sh
```

See [release notes](RELEASE.md) for version changes.

## Credits

Created and developed by [Nima Zare](https://nimazare.ir/).

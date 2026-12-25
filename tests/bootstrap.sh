#!/usr/bin/env bash
set -Eeuo pipefail
cd "$(dirname "$0")/.."
version=$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' Directory.Build.props)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/bin" "$work/tmp" "$work/render" "$work/render/packaging" "$work/render/artifacts" "$work/payloads"
cp install.sh "$work/render/"
cp packaging/{render,bootstrap-command}.sh "$work/render/packaging/"
printf 'test release\n' > "$work/render/artifacts/SBM-v$version-linux-x64.zip"
GITHUB_REPOSITORY=OWNER/SBM bash "$work/render/packaging/render.sh" "$version"
installer_sha=$(sha256sum "$work/render/artifacts/install.sh" | cut -d' ' -f1)
python3 - <<'PYDOC'
from pathlib import Path
import re, shlex, subprocess
commands = []
for name in ("README.md", "README.fa.md"):
    lines = Path(name).read_text().splitlines()
    commands.append(next(line for line in lines if line.startswith("bash -c ") and "curl --proto" in line))
assert commands[0] == commands[1], "Installer commands differ"
args = shlex.split(commands[0])
assert len(args) == 6 and args[:2] == ["bash", "-c"] and args[3] == "_"
match = re.fullmatch(r"https://github\.com/([A-Za-z0-9_-]+/[A-Za-z0-9_.-]+)/releases/download/v(\d+\.\d+\.\d+)/install\.sh", args[4])
assert match and re.fullmatch(r"[0-9a-f]{64}", args[5])
expected = subprocess.check_output(["bash", "packaging/bootstrap-command.sh", *match.groups(), "curl", args[5]], text=True).strip()
assert commands[0] == expected, "README installer differs from generated command"
print("Both README installer commands match the generator.")
PYDOC
export TMPDIR="$work/tmp" PATH="$work/bin:$PATH" SBM_MARKER="$work/marker" SBM_PAYLOADS="$work/payloads"
cat > "$SBM_PAYLOADS/valid" <<'PAYLOAD'
read -r value
[[ $value == ready ]] || exit 6
printf 'ok\n' > "$SBM_MARKER"
PAYLOAD
cat > "$SBM_PAYLOADS/tty" <<'PAYLOAD'
[[ -t 0 ]] || exit 5
read -r value
[[ $value == ready ]] || exit 6
printf 'tty-ok\n' > "$SBM_MARKER"
PAYLOAD
printf 'exit 47\n' > "$SBM_PAYLOADS/scriptfail"
printf 'if then\n' > "$SBM_PAYLOADS/invalid"
printf 'touch "$SBM_MARKER"\n' > "$SBM_PAYLOADS/tampered"
cat > "$work/bin/curl" <<'MOCK'
#!/usr/bin/env bash
set -eu
out=
while (($#)); do
    case "$1" in
        -o|-O) out=$2; shift 2 ;;
        *) shift ;;
    esac
done
[[ -n $out ]]
case "$SBM_MOCK" in
    missing) exit 22 ;;
    partial) cp "$SBM_PAYLOADS/tampered" "$out"; exit 18 ;;
    empty) : > "$out" ;;
    valid|tty|scriptfail|invalid|tampered) cp "$SBM_PAYLOADS/$SBM_MOCK" "$out" ;;
    *) exit 99 ;;
esac
MOCK
chmod +x "$work/bin/curl"
cp "$work/bin/curl" "$work/bin/wget"
for downloader in curl wget; do
    command_for() { bash packaging/bootstrap-command.sh OWNER/SBM "$version" "$downloader" "$1"; }
    digest_for() { sha256sum "$SBM_PAYLOADS/$1" | cut -d' ' -f1; }
    grep -Fxq "$(command_for "$installer_sha")" "$work/render/artifacts/notes.md"
    for mode in missing partial empty invalid tampered; do
        rm -f "$SBM_MARKER"
        expected=$(digest_for valid)
        if [[ $mode == invalid ]]; then expected=$(digest_for invalid); fi
        cmd=$(command_for "$expected")
        if SBM_MOCK="$mode" bash -c "$cmd" > "$work/log" 2>&1; then exit 1; fi
        [[ ! -e $SBM_MARKER && -z $(ls -A "$TMPDIR") ]]
        grep -q 'SBM:' "$work/log"
        if [[ $mode == tampered ]]; then grep -q 'checksum mismatch' "$work/log"; fi
        if [[ $mode == invalid ]]; then grep -q 'invalid installer' "$work/log"; fi
    done
    cmd=$(command_for "$(digest_for valid)")
    SBM_MOCK=valid bash -c "$cmd" <<< ready
    [[ $(cat "$SBM_MARKER") == ok && -z $(ls -A "$TMPDIR") ]]
    rm -f "$SBM_MARKER"
    cmd=$(command_for "$(digest_for scriptfail)")
    if SBM_MOCK=scriptfail bash -c "$cmd"; then exit 1; else [[ $? == 47 ]]; fi
    [[ ! -e $SBM_MARKER && -z $(ls -A "$TMPDIR") ]]
    if command -v script >/dev/null; then
        cmd=$(command_for "$(digest_for tty)")
        printf 'ready\n' | SBM_MOCK=tty script -qe -c "$cmd" /dev/null > "$work/log"
        [[ $(cat "$SBM_MARKER") == tty-ok && -z $(ls -A "$TMPDIR") ]]
    fi
    echo "Bootstrap checks passed ($downloader)."
done

#!/usr/bin/env bash
set -euo pipefail
umask 077
base="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
bash "$base/test-wsl.sh"
bash "$base/test-recovery.sh"
echo 'SBM verified: 73/73 tests and 5/5 Docker recovery checks passed.'

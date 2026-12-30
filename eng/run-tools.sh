#!/usr/bin/env bash
# Tests the language server and the debugger. Give parts of test names to run only those.
cd "$(dirname "$0")/.."
list() { sed -n '/^@test/{n;s/^def \([a-z0-9_]*\)(.*/\1/p;}' "tests/tools/$1.py"; }
wanted() { if [ $# -eq 0 ]; then cat; else grep -E "$(IFS='|'; echo "$*")"; fi; }
out=$(mktemp); trap 'rm -f "$out"' EXIT
{
  { python3 tests/tools/lsp.py "$@" || echo "FAIL lsp.py (exit $?)"; } &
  { list dap | { wanted "$@" || true; } | xargs -r -P "${JOBS:-4}" -n 1 python3 tests/tools/dap.py || echo "FAIL dap.py (exit $?)"; } &
  wait
} | tee "$out"
! grep -q '^FAIL' "$out"

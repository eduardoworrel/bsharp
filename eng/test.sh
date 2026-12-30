#!/usr/bin/env bash
# Runs every test suite, all at once, and prints what failed. Build first with eng/b.sh.
cd "$(dirname "$0")/.."
logs=$(mktemp -d); trap 'rm -rf "$logs"' EXIT
declare -A jobs
suite() { local name=$1; shift; "$@" >"$logs/$name" 2>&1 & jobs[$name]=$!; }
suite corlib ./bsharp corlib
suite programs eng/run-tests.sh
suite errors python3 eng/run-errors.py
suite library ./bsharp test tests/lib
suite cli python3 tests/cli/run.py
[ -e /dev/ptmx ] && [ -f eng/run-tty.py ] && suite tty python3 eng/run-tty.py
# WebAssembly needs the WASI libraries.
if [ -d /usr/include/wasm32-wasi ] || [ -n "${WASI_SDK_PATH:-}" ]; then suite wasm eng/run-tests.sh -w; fi
if dotnet --list-runtimes 2>/dev/null | grep -q '^Microsoft.AspNetCore.App 10'; then
  suite dotnet eng/run-tests.sh -d tests/dotnet
  suite dotnet-library ./bsharp test tests/dotnet/tests
fi
command -v npm >/dev/null && [ -e "$(npm root -g)/playwright" ] && suite web node eng/run-web.mjs
bad=0
for name in "${!jobs[@]}"; do
  if wait "${jobs[$name]}" && ! grep -q '^FAIL' "$logs/$name"; then echo "ok   $name"
  else echo "FAIL $name"; grep -v '^ok ' "$logs/$name" | head -${LINES_SHOWN:-60} | sed 's/^/     /'; bad=1; fi
done
exit $bad

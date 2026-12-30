#!/usr/bin/env bash
# Runs every test suite, all at once, and prints what failed.
# BSHARP names the compiler to test; without it, one is built ahead of time, because the suites start it hundreds of times.
cd "$(dirname "$0")/.."
export BSHARP_HOME=$PWD
if [ -z "$BSHARP" ]; then
  out=$PWD/src/compiler/bin/tested
  rid=$(dotnet --info | sed -n 's/^ *RID: *//p' | sed 's/^\(osx\|win\).*-/\1-/; s/^\(linux-musl\|osx\|win\)-/\1-/; t; s/^.*-/linux-/')
  dotnet publish src/compiler -c Release -r "$rid" --self-contained false -p:PublishReadyToRun=true -o "$out" -v q -nologo >/tmp/publish.$$ 2>&1 || { grep error /tmp/publish.$$ | sort -u | head; rm -f /tmp/publish.$$; exit 1; }
  rm -f /tmp/publish.$$
  export BSHARP=$out/BSharp.Compiler
fi
logs=$(mktemp -d); trap 'rm -rf "$logs"' EXIT
declare -A jobs
suite() { local name=$1; shift; "$@" >"$logs/$name" 2>&1 & jobs[$name]=$!; }
suite corlib ./bsharp corlib
suite programs eng/run-tests.sh
suite errors python3 eng/run-errors.py
suite library ./bsharp test tests/lib --all
suite testing python3 eng/run-testing.py
suite guide python3 eng/run-guide.py
{ command -v initdb || ls /usr/lib/postgresql/*/bin/initdb; } >/dev/null 2>&1 && suite postgres eng/postgres-tests.sh
suite cli python3 tests/cli/run.py
suite tools eng/run-tools.sh
[ -e /dev/ptmx ] && [ -f eng/run-tty.py ] && suite tty python3 eng/run-tty.py
if [ "$(uname)" = Linux ] && ! for t in Xvfb xdotool xclip setxkbmap xrdb import; do command -v $t || echo missing; done | grep -q missing; then suite window python3 eng/run-window.py; fi
# WebAssembly needs the WASI libraries.
if [ -d /usr/include/wasm32-wasi ] || [ -n "${WASI_SDK_PATH:-}" ]; then suite wasm eng/run-tests.sh -w; suite testing-wasm python3 eng/run-testing.py -w; fi
# Windows programs built here run in Wine, except on Windows itself, where the suites above are already for it.
if command -v wine >/dev/null && [ -d /usr/x86_64-w64-mingw32 ]; then suite windows eng/run-tests.sh -W; suite windows-library ./bsharp test --windows tests/lib --all; suite testing-windows python3 eng/run-testing.py -W; fi
if dotnet --list-runtimes 2>/dev/null | grep -q '^Microsoft.AspNetCore.App 10'; then
  suite dotnet eng/run-tests.sh -d tests/dotnet
  suite dotnet-library ./bsharp test tests/dotnet/tests --all
fi
command -v npm >/dev/null && [ -e "$(npm root -g)/playwright" ] && suite web node eng/run-web.mjs
bad=0
for name in "${!jobs[@]}"; do
  if wait "${jobs[$name]}" && ! grep -q '^FAIL' "$logs/$name"; then echo "ok   $name"
  else echo "FAIL $name"; grep -v '^ok ' "$logs/$name" | head -${LINES_SHOWN:-60} | sed 's/^/     /'; bad=1; fi
done
exit $bad

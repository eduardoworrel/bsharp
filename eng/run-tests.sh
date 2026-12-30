#!/usr/bin/env bash
# Runs tests/run/*.bs (or the given names) and compares their output. Pass -w first to run on WebAssembly.
cd "$(dirname "$0")/.."
export FLAGS=""; [ "$1" = -w ] && { FLAGS=--wasm; shift; }
one() {
  out=$(timeout 60 ./bsharp run "tests/run/$1.bs" $FLAGS 2>&1); code=$?
  if [ "$out" == "$(cat "tests/run/$1.out")" ] && [ $code == "$(cat "tests/run/$1.code" 2>/dev/null || echo 0)" ]; then echo "ok   $1"
  else echo "FAIL $1 (exit $code)"; diff <(echo "$out") "tests/run/$1.out" | head -${LINES_SHOWN:-25}; fi
}
export -f one
[ $# -gt 0 ] || set -- $(cd tests/run && ls *.bs | sed 's/\.bs$//')
printf '%s\n' "$@" | xargs -P4 -I{} bash -c 'one {}'

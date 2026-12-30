#!/usr/bin/env bash
# Runs tests/run/*.bs (or the given names) and compares their output. Pass -w first to run on WebAssembly, -W on Windows (through Wine), or -d DIR for another directory.
cd "$(dirname "$0")/.."
export DIR=tests/run; [ "$1" = -d ] && { DIR=$2; shift 2; }
export FLAGS=""; [ "$1" = -w ] && { FLAGS=--wasm; shift; }; [ "$1" = -W ] && { FLAGS=--windows; shift; }
one() {
  if [ "$FLAGS" = --wasm ] && head -1 "$DIR/$1.bs" | grep -q 'Not for WebAssembly'; then echo "ok   $1 (not for WebAssembly)"; return; fi
  out=$(timeout 240 ./bsharp run "$DIR/$1.bs" $FLAGS 2>&1); code=$?
  if [ "$out" == "$(cat "$DIR/$1.out")" ] && [ $code == "$(cat "$DIR/$1.code" 2>/dev/null || echo 0)" ]; then echo "ok   $1"
  else echo "FAIL $1 (exit $code)"; diff <(echo "$out") "$DIR/$1.out" | head -${LINES_SHOWN:-25}; fi
}
export -f one
[ $# -gt 0 ] || set -- $(cd $DIR && ls *.bs | sed 's/\.bs$//')
printf '%s\n' "$@" | xargs -P4 -I{} bash -c 'one {}'

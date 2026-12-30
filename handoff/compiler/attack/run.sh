#!/usr/bin/env bash
# Builds each program here with sanitizers, runs it, and prints the diagnostic or the output. usage: run.sh ['s*']
here="$(cd "$(dirname "$0")" && pwd)"; cd "$here/../../.." && export BSHARP_HOME=$PWD
for f in "$here"/${1:-*}.bs; do
  o=$(timeout 100 ./bsharp run --sanitize "$f" 2>&1); r=$?
  echo "$(basename "$f" .bs): rc=$r $(echo "$o" | grep -o 'BS[0-9]*\|CS[0-9]*[^^]*\|AddressSan[^:]*: [a-z-]*\|LeakSan.*' | head -2 | tr '\n' ' ' | cut -c1-150) $([ $r = 0 ] && echo "OUT: $(echo "$o" | head -3 | tr '\n' '~')") $(echo "$o" | grep -m1 'panic\|not impl\|has no\|Unhandled')"
done

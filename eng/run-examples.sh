#!/usr/bin/env bash
# Tests each example. Every file is a program of its own, so they are not compiled together.
cd "$(dirname "$0")/.."
bad=0
while IFS= read -r f; do
  if out=$(./bsharp test "$f" --all 2>&1); then echo "ok   $f"; else echo "FAIL $f"; echo "$out"; bad=1; fi
done < <(find examples -name '*.bs' | sort)
exit $bad

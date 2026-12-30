#!/usr/bin/env bash
# best of 7, ms
best() { b=999999; for i in 1 2 3 4 5 6 7; do s=$(date +%s%N); "$@" >/dev/null; e=$(( ($(date +%s%N)-s)/10000 )); [ $e -lt $b ] && b=$e; done; echo "$((b/100)).$((b%100)) $*"; }
for x in "$@"; do best $x; done

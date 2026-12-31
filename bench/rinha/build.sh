#!/usr/bin/env bash
# Builds the image of an entry: bench/rinha/build.sh bsharp
set -e
cd "$(dirname "$0")"
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
case $1 in
bsharp) ../../bsharp build bsharp/*.bs --release -o "$out/rinha" ;;
blood) cp blood/*.blood blood/package.lock "$out"; (cd "$out" && "${BLOOD:-blood}" build rinha.main -o "$out/rinha") ;;
*) echo "unknown entry: $1"; exit 1 ;;
esac
docker build -q -t "bsharp-bench/rinha-$1" -f image.dockerfile "$out"

#!/usr/bin/env bash
# Builds the compiler and prints only the errors.
cd "$(dirname "$0")/.." && dotnet build src/compiler -c Release -v q 2>&1 | grep -E ' error |error CS' | sort -u | sed 's/\[.*//;s#/home.*/src/##' | cut -c1-260 | head -${1:-30}

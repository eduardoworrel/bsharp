#!/usr/bin/env bash
# Compila o compilador e mostra só os erros.
cd "$(dirname "$0")/.." && dotnet build src/compiler -c Release -v q 2>&1 | grep -E ' error |error CS' | sort -u | sed 's/\[.*//;s#/home.*/src/##' | cut -c1-260 | head -${1:-30}

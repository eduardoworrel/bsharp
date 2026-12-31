#!/usr/bin/env bash
# Fetches the servers and the load generators that run.py uses, at fixed versions, into the given directory.
#
#     bench/setup.sh PEERS
#
# Needs git, curl, .NET 10 (SDK), a C and C++ compiler, autoconf, automake, pkg-config, libevent, zlib and OpenSSL headers.
set -euo pipefail
mkdir -p "$1"; cd "$1"
garnet=2.2.14 garnet_source=v2.2.15 redis=8.12.2 memtier=2.6.2

if [ ! -x garnet/net10.0/GarnetServer ]; then # the binaries Microsoft publishes
    mkdir -p garnet
    curl -fsSL "https://github.com/microsoft/garnet/releases/download/v$garnet/linux-x64-based.tar.xz" | tar --no-same-owner -xJ -C garnet
fi
if [ ! -x redis/src/redis-server ]; then
    git clone -q --depth 1 --branch $redis https://github.com/redis/redis redis
    make -C redis -j"$(nproc)" >/dev/null
fi
if [ ! -x memtier_benchmark/memtier_benchmark ]; then
    git clone -q --depth 1 --branch $memtier https://github.com/RedisLabs/memtier_benchmark memtier_benchmark
    (cd memtier_benchmark && autoreconf -if && ./configure && make -j"$(nproc)") >/dev/null
fi
if [ ! -x resp-benchmark/Resp.benchmark ]; then # Garnet's own load generator, which is only published as source
    git clone -q --depth 1 --branch $garnet_source https://github.com/microsoft/garnet garnet-source
    rm garnet-source/global.json # it asks for one exact SDK
    dotnet build garnet-source/benchmark/Resp.benchmark -c Release -f net10.0 -p:NuGetAudit=false -o resp-benchmark -v q -nologo
fi
echo "ready in $PWD"

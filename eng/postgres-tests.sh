#!/usr/bin/env bash
# Runs tests/postgres against a PostgreSQL server that exists only for them. Extra arguments go to `bsharp test`.
# Needs the server's programs: PG_BIN, the ones in PATH, or Debian's.
set -e
cd "$(dirname "$0")/.."
PG_BIN=${PG_BIN:-$(dirname "$(command -v initdb || ls -d /usr/lib/postgresql/*/bin/initdb 2>/dev/null | tail -1)")}
[ -x "$PG_BIN/initdb" ] || { echo "PostgreSQL is not installed"; exit 1; }
PG_BIN=$(cd "$PG_BIN" && pwd)
dir=$(mktemp -d); port=$((20000 + RANDOM % 20000))
# The server refuses to run as root.
as() { if [ "$(id -u)" = 0 ]; then (cd / && runuser -u postgres -- "$@"); else "$@"; fi; }
trap 'as "$PG_BIN/pg_ctl" -D "$dir/data" -m immediate stop >/dev/null 2>&1 || true; rm -rf "$dir"' EXIT
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=localhost -addext subjectAltName=DNS:localhost -keyout "$dir/key.pem" -out "$dir/cert.pem" 2>/dev/null
chmod 755 "$dir"; chmod 600 "$dir/key.pem"
[ "$(id -u)" != 0 ] || chown -R postgres "$dir"
as "$PG_BIN/initdb" -D "$dir/data" -U admin -A trust -E UTF8 --locale=C >/dev/null
cat >> "$dir/data/postgresql.conf" <<X
port = $port
listen_addresses = 'localhost'
unix_socket_directories = '$dir'
fsync = off
ssl = on
ssl_cert_file = '$dir/cert.pem'
ssl_key_file = '$dir/key.pem'
X
cat > "$dir/data/pg_hba.conf" <<X
local all all trust
hostnossl all locked all reject
hostssl all locked all scram-sha-256
host all old all md5
host all plain all password
host all all all scram-sha-256
X
as "$PG_BIN/pg_ctl" -D "$dir/data" -l "$dir/log" -w start >/dev/null
"$PG_BIN/psql" -q -h "$dir" -p "$port" -U admin postgres <<X
create role tester superuser login password 'p@ss, w=rd é';
create role locked login password 'secret';
create role plain login password 'secret';
set password_encryption = 'md5';
create role old login password 'secret';
create database bsharp;
X
BSHARP_PG_PORT=$port BSHARP_PG_CA=$dir/cert.pem "${BSHARP:-./bsharp}" test tests/postgres "$@"

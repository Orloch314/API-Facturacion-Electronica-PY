#!/bin/sh
set -eu
umask 077
dir=/var/backups/sifenapi
stamp=$(date -u +%Y%m%dT%H%M%S.%NZ)
name="sifenapi_test-$stamp.dump"
pending=$(mktemp "$dir/.pg_dump.XXXXXXXX")
trap 'rm -f -- "$pending"' EXIT HUP INT TERM
pg_dump --no-password -h /var/run/postgresql -p 5432 -Fc -f "$pending" sifenapi_test
pg_restore --list "$pending" >/dev/null
mv -- "$pending" "$dir/$name"
(cd "$dir" && sha256sum "$name" > "$name.sha256")
find "$dir" -maxdepth 1 -type f \( -name 'sifenapi_test-*.dump' -o -name 'sifenapi_test-*.dump.sha256' \) -mtime +14 -delete

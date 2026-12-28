#!/bin/bash
# Proves that the backups work: drill.sh [moment]. Restores into a database of its own, beside the running one, compares
# all stock with its history there, says how long it took, and removes the copy again.
set -euo pipefail
cd "$(dirname "$0")"
. ./moment.sh
[ $# -eq 0 ] || { past "$1"; archive; }
copy=adastok-drill
clean() { docker rm -f "$copy" > /dev/null 2>&1 || true; docker volume rm -f "$copy" > /dev/null 2>&1 || true; }
clean; trap clean EXIT
started=$(date +%s)
goal=(--type=default); [ $# -gt 0 ] && goal=(--type=time "--target=$1" --target-action=promote)
docker volume create "$copy" > /dev/null
docker run --rm --entrypoint bash -v "$copy:/restore" adastok-db -c 'chown postgres:postgres /restore && chmod 700 /restore'
docker run --rm --user postgres --env-file secrets/db.env -v "$copy:/restore" -v adastok_backups:/var/lib/pgbackrest --network adastok_inside --entrypoint pgbackrest adastok-db --stanza=adastok --pg1-path=/restore "${goal[@]}" restore
docker run -d --name "$copy" --network adastok_inside --env-file secrets/db.env -e PGDATA=/restore -v "$copy:/restore" -v adastok_backups:/var/lib/pgbackrest adastok-db postgres -c archive_mode=off > /dev/null
until [ "$(docker exec "$copy" psql -U postgres -d adastok -Atc 'SELECT NOT pg_is_in_recovery()' 2>/dev/null)" = t ]; do
  [ "$(docker inspect -f '{{.State.Running}}' "$copy")" = true ] || { docker logs --tail 10 "$copy"; echo "The backup could not be restored."; exit 1; }
  sleep 1
done
app=$(sed -n 's/^ConnectionStrings__App=//p' secrets/app.env | sed "s/Host=db;/Host=$copy;/")
docker compose run --rm --no-deps -T -e "ConnectionStrings__App=$app" app check
echo "The backup was restored and checked in $(($(date +%s) - started)) seconds."

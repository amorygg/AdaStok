#!/bin/bash
# Goes back to an earlier moment: restore.sh "2027-01-31 09:15+07". Everything saved after that moment is gone from
# AdaStok, for every business. For a mistake of one business, correct it in the app or look it up with drill.sh instead.
# The database as it is now is kept in the volume adastok_before_restore, and put back when the moment cannot be reached.
set -euo pipefail
cd "$(dirname "$0")"
. ./moment.sh
moment=${1:?Name the moment to go back to, for example: ./restore.sh \"2027-01-31 09:15+07\"}
past "$moment"
if [ "${2:-}" != --yes ]; then
  read -r -p "Everything saved after $moment will be gone for ALL businesses. Type the domain of this server to go on: " answer
  [ "ADASTOK_DOMAIN=$answer" = "$(cat .env)" ] || { echo "Nothing was changed."; exit 1; }
fi
started=$(date +%s)
kept=; reached=
undo() {
  [ -z "$reached" ] || return 0
  docker compose stop proxy app backup db
  # Only from a complete copy: without one, the database was not touched yet.
  [ -z "$kept" ] || docker run --rm --entrypoint bash -v adastok_before_restore:/from:ro -v adastok_data:/to adastok-db -c 'find /to -mindepth 1 -delete && cp -a /from/. /to/'
  docker compose up -d
  echo "AdaStok could not go back to $moment. It is running again as it was before."
}
trap undo EXIT
docker compose stop proxy app backup
archive
docker compose stop db
docker volume rm -f adastok_before_restore > /dev/null
docker volume create adastok_before_restore > /dev/null
docker run --rm --entrypoint bash -v adastok_data:/from:ro -v adastok_before_restore:/to adastok-db -c 'cp -a /from/. /to/'
kept=yes
docker run --rm --user postgres --env-file secrets/db.env -v adastok_data:/var/lib/postgresql/data -v adastok_backups:/var/lib/pgbackrest --network adastok_inside --entrypoint pgbackrest adastok-db --stanza=adastok --delta --type=time "--target=$moment" --target-action=promote restore
restarts=$(docker inspect -f '{{.RestartCount}}' "$(docker compose ps -aq db)" 2> /dev/null) || restarts=0
docker compose up -d --wait db
until [ "$(sql -c 'SELECT NOT pg_is_in_recovery()' 2>/dev/null < /dev/null)" = t ]; do
  [ "$(docker inspect -f '{{.RestartCount}}' "$(docker compose ps -aq db)")" -le "$restarts" ] || { docker compose logs --tail 10 db; exit 1; }
  sleep 1
done
reached=yes
# Messages that waited at that moment were sent long ago.
docker compose run --rm --no-deps -T app recovered
docker compose up -d
echo "AdaStok is back at $moment after $(($(date +%s) - started)) seconds. Enter what happened since then from the paper slips, once."

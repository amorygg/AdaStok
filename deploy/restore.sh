#!/bin/bash
# Goes back to an earlier moment: restore.sh "2027-01-31 09:15+07". Everything saved after that moment is gone from
# AdaStok, for every business. For a mistake of one business, correct it in the app or look it up with drill.sh instead.
# The database as it is now is kept in the volume adastok_before_restore.
set -euo pipefail
cd "$(dirname "$0")"
moment=${1:?Name the moment to go back to, for example: ./restore.sh \"2027-01-31 09:15+07\"}
if [ "${2:-}" != --yes ]; then
  read -r -p "Everything saved after $moment will be gone for ALL businesses. Type the domain of this server to go on: " answer
  [ "ADASTOK_DOMAIN=$answer" = "$(cat .env)" ] || { echo "Nothing was changed."; exit 1; }
fi
started=$(date +%s)
docker compose stop proxy app backup
# The last changes are archived before the database stops, so any moment up to now can be reached.
docker compose exec -T db psql -U postgres -Atc 'SELECT pg_switch_wal()' > /dev/null || echo "The database is not running. Going on with what was archived."
sleep 3
docker compose stop db
docker volume rm -f adastok_before_restore > /dev/null
docker volume create adastok_before_restore > /dev/null
docker run --rm --entrypoint bash -v adastok_data:/from:ro -v adastok_before_restore:/to adastok-db -c 'cp -a /from/. /to/'
docker run --rm --user postgres --env-file secrets/db.env -v adastok_data:/var/lib/postgresql/data -v adastok_backups:/var/lib/pgbackrest --network adastok_inside --entrypoint pgbackrest adastok-db --stanza=adastok --delta --type=time "--target=$moment" --target-action=promote restore
docker compose up -d --wait db
for _ in $(seq 600); do [ "$(docker compose exec -T db psql -U postgres -d adastok -Atc 'SELECT NOT pg_is_in_recovery()' 2>/dev/null)" = t ] && break; sleep 1; done
# Messages that waited at that moment were sent long ago.
docker compose run --rm --no-deps -T app recovered
docker compose up -d
echo "AdaStok is back at $moment after $(($(date +%s) - started)) seconds. Enter what happened since then from the paper slips, once."

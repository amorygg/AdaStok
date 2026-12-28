# Read by drill.sh and restore.sh.
sql() { docker compose exec -T db psql -U postgres -At "$@"; }

# The moment must be readable and in the past. A database that is not running cannot say so; the restore will.
past() {
  sql -c 'SELECT 1' > /dev/null 2>&1 < /dev/null || return 0
  [ "$(sql -v "moment=$1" <<< "SELECT :'moment'::timestamptz < now()" 2>/dev/null)" = t ] && return 0
  echo "\"$1\" is not a moment in the past. Write it like this: \"2027-01-31 09:15+07\""
  return 1
}

# Puts everything up to now in the backup, instead of waiting up to five minutes for it. The extra transaction is there
# because PostgreSQL only knows that it reached a moment when it finds a later one.
archive() {
  local last
  last=$(sql -c 'SELECT pg_current_xact_id()' -c 'SELECT pg_walfile_name(pg_current_wal_insert_lsn())' -c 'SELECT pg_switch_wal()' < /dev/null | sed -n 2p) \
    || { echo "The database is not running. Going on with what was archived."; return 0; }
  for _ in $(seq 60); do
    [ "$(sql -c "SELECT left(last_archived_wal, 24) >= '$last' FROM pg_stat_archiver" < /dev/null)" = t ] && return 0
    sleep 1
  done
  echo "The last changes could not be put in the backup. Going on with what was archived."
}

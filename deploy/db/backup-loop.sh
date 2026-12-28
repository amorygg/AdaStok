#!/bin/bash
# Makes a backup when it starts and then every night. Changes in between are archived by the database itself, at the
# latest every five minutes, so at most that much is lost.
set -uo pipefail
until pg_isready -q -h /var/run/postgresql; do sleep 1; done
until pgbackrest --stanza=adastok stanza-create; do sleep 5; done
while true; do
  # A full backup on Sunday. On the other days only what changed since then.
  kind=$([ "$(date -u +%u)" = 7 ] && echo full || echo diff)
  if pgbackrest --stanza=adastok --type="$kind" backup; then echo "backup ($kind) finished at $(date -u +%FT%TZ)"
  else echo "BACKUP FAILED at $(date -u +%FT%TZ). The next try is in one hour."; sleep 3600; continue; fi
  # 19:00 UTC is two in the morning in Jakarta.
  now=$(date -u +%s); next=$(date -u -d '19:00' +%s); [ "$next" -le "$now" ] && next=$((next + 86400))
  sleep $((next - now))
done

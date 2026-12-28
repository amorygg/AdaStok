#!/bin/bash
# The whole life of a server on one machine: set up, used by a new shop, backed up, restored beside itself, and brought
# back to a moment before a mistake. It uses the scripts in deploy as they are. For the build server only.
set -euo pipefail
cd "$(dirname "$0")/../../deploy"
[ -e secrets ] && { echo "This folder belongs to a real server."; exit 1; }
work=$(mktemp -d); chmod 755 "$work"
step() { echo; echo "== $*"; }
trap 'code=$?; [ $code = 0 ] || docker compose logs --tail 60; exit $code' EXIT

step "Set up"
./setup.sh localhost
./setup.sh localhost && { echo "setup.sh replaced secrets"; exit 1; } || true
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=Rehearsal" -keyout "$work/ca.key" -out "$work/ca.crt" 2> /dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=mail" -keyout "$work/mail.key" -out "$work/mail.csr" 2> /dev/null
openssl x509 -req -in "$work/mail.csr" -CA "$work/ca.crt" -CAkey "$work/ca.key" -days 2 -extfile <(echo "subjectAltName=DNS:mail") -out "$work/mail.crt" 2> /dev/null
chmod 644 "$work"/*
sed -i 's/^Smtp__Host=.*/Smtp__Host=mail/; s/^Smtp__Port=.*/Smtp__Port=1025/; s/^Smtp__User=.*/Smtp__User=x/; s/^Smtp__Password=.*/Smtp__Password=x/; s/^Smtp__From=.*/Smtp__From=adastok@example.test/' secrets/app.env
export TLS_FOLDER="$work" COMPOSE_FILE="compose.yaml:../tests/server/compose.test.yaml"
docker compose up -d --build --wait --quiet-pull 2>&1 | tail -20
docker compose ps --format '{{.Service}} {{.Status}}'

step "Reachable only the way it should be"
# The proxy needs a moment for its certificate.
for _ in $(seq 60); do curl -skf -o /dev/null https://localhost/health && break; sleep 1; done
curl -sk -o /dev/null -w '%{http_code}\n' https://localhost/sign-in | grep -x 200
curl -s -o /dev/null -w '%{redirect_url}\n' http://localhost/sign-in | grep -x https://localhost/sign-in
curl -sk -H 'Host: jahat.example' https://localhost/sign-in | grep -q AdaStok && { echo "answers to any name"; exit 1; } || echo "answers only to its own name"
curl -skI https://localhost/sign-in | grep -i '^strict-transport-security\|^content-security-policy' || true
docker compose exec -T db psql -h 127.0.0.1 -U adastok_app -d adastok -c 'SELECT 1' < /dev/null 2>&1 | grep -q 'password' && echo "the database asks for a password"

step "A new shop starts, and the first backup is made"
python3 ../tests/server/smoke.py create "$work/satu.json"
for _ in $(seq 120); do docker compose logs backup | grep -q 'finished at' && break; sleep 1; done
docker compose logs backup | grep 'finished at'

step "More work after the backup, then a mistake"
python3 ../tests/server/smoke.py create "$work/dua.json"
sleep 2; moment=$(docker compose exec -T db psql -U postgres -Atc 'SELECT now()'); sleep 2
docker compose exec -T db psql -q -U postgres -d adastok -c "UPDATE identity.users SET email_confirmed = false; UPDATE adastok.businesses SET status = 'closed'; SELECT pg_switch_wal()" > /dev/null
docker compose run --rm -T app check | grep 'businesses=0'

step "The backup is restored beside the running server, to the moment before the mistake"
timeout 120 ./drill.sh "$moment" > "$work/drill.txt" 2>&1 || { cat "$work/drill.txt"; exit 1; }
tail -3 "$work/drill.txt"
grep 'businesses=2 documents=2 movements=2 .*disagree=0' "$work/drill.txt"
docker ps -a --format '{{.Names}}' | grep -x adastok-drill && { echo "The copy was not removed"; exit 1; }

step "A moment that cannot be reached is refused, and the server goes on as it was"
for wrong in "$(date -u -d tomorrow +%FT%TZ)" yesterdayish; do
  { ! timeout 60 ./drill.sh "$wrong"; } | grep 'not a moment in the past'
  { ! timeout 60 ./restore.sh "$wrong" --yes; } | grep 'not a moment in the past'
done
timeout 300 ./restore.sh "2020-01-01 00:00+00" --yes > "$work/early.txt" 2>&1 && { echo "restore.sh went back to before the first backup"; exit 1; }
tail -3 "$work/early.txt"; grep -q 'running again as it was before' "$work/early.txt"
docker compose run --rm -T app check | grep 'businesses=0'
for _ in $(seq 60); do curl -skf -o /dev/null https://localhost/health && break; sleep 1; done
curl -skf -o /dev/null https://localhost/health && echo "the server answers again"

step "The server itself goes back to that moment"
echo wrong | ./restore.sh "$moment" && { echo "restore.sh went on with a wrong answer"; exit 1; } || true
echo localhost | ./restore.sh "$moment" 2>&1 | tail -15
for _ in $(seq 60); do curl -skf -o /dev/null https://localhost/health && break; sleep 1; done
python3 ../tests/server/smoke.py verify "$work/satu.json"
python3 ../tests/server/smoke.py verify "$work/dua.json"
python3 ../tests/server/smoke.py create "$work/tiga.json"

step "Nothing secret in the log, and little memory used"
docker compose logs app | grep -iE 'token=|/invite/|password=' && { echo "A secret is in the log"; exit 1; } || echo "no secrets"
docker stats --no-stream --format '{{.Name}} {{.MemUsage}}'

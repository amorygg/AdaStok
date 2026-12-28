#!/bin/bash
# Makes the secrets of a new server: setup.sh <domain>. It never replaces secrets that are already there.
set -euo pipefail
cd "$(dirname "$0")"
domain=${1:?Name the domain people open, for example: ./setup.sh stok.example.com}
[ -e secrets ] && { echo "The folder secrets exists. Without the secrets in it nobody can read the old data, so nothing was changed."; exit 1; }
umask 077
random() { openssl rand -hex 24; }
owner=$(random) app=$(random) keys=$(random)
mkdir -p secrets/keys
openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=AdaStok keys" -keyout secrets/key.tmp -out secrets/cert.tmp 2>/dev/null
openssl pkcs12 -export -inkey secrets/key.tmp -in secrets/cert.tmp -out secrets/keys/keys.pfx -passout "pass:$keys"
rm secrets/key.tmp secrets/cert.tmp
# The app runs as user 1654 in its container and only reads this file.
chmod 755 secrets/keys && chmod 644 secrets/keys/keys.pfx
cat > secrets/db.env <<END
POSTGRES_PASSWORD=$(random)
ADASTOK_OWNER_PASSWORD=$owner
ADASTOK_APP_PASSWORD=$app
# Encrypts the backups. Keep a copy of this file somewhere else.
PGBACKREST_REPO1_CIPHER_PASS=$(random)
# To send the backups to storage in another place, fill these in and start again.
#PGBACKREST_REPO1_TYPE=s3
#PGBACKREST_REPO1_S3_ENDPOINT=
#PGBACKREST_REPO1_S3_REGION=
#PGBACKREST_REPO1_S3_BUCKET=
#PGBACKREST_REPO1_S3_KEY=
#PGBACKREST_REPO1_S3_KEY_SECRET=
END
echo "ConnectionStrings__Owner=Host=db;Database=adastok;Username=adastok_owner;Password=$owner;Gss Encryption Mode=Disable" > secrets/owner.env
cat > secrets/app.env <<END
ConnectionStrings__App=Host=db;Database=adastok;Username=adastok_app;Password=$app;Maximum Pool Size=60;Gss Encryption Mode=Disable
KeyCertificate__Password=$keys
# The mail server that sends confirmations, invitations and password links.
Smtp__Host=
Smtp__Port=587
Smtp__User=
Smtp__Password=
Smtp__From=
END
echo "ADASTOK_DOMAIN=$domain" > .env
echo "Secrets are ready. Fill in the mail server in deploy/secrets/app.env, copy the folder secrets to a safe place, then run: docker compose up -d --build"

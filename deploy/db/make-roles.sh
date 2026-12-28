#!/bin/bash
# Runs once, when the database is created. The app never gets the password of the owner.
set -euo pipefail
psql -v ON_ERROR_STOP=1 -U postgres -v owner_password="$ADASTOK_OWNER_PASSWORD" -v app_password="$ADASTOK_APP_PASSWORD" -f /opt/adastok/roles.sql

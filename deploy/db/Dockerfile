# PostgreSQL with pgBackRest, which encrypts the backups and can restore any moment between them.
FROM postgres:17
RUN apt-get update && apt-get install -y --no-install-recommends pgbackrest && rm -rf /var/lib/apt/lists/*
RUN mkdir -p /var/lib/pgbackrest /restore && chown postgres:postgres /var/lib/pgbackrest /restore
COPY db/pgbackrest.conf /etc/pgbackrest/pgbackrest.conf
COPY db/make-roles.sh /docker-entrypoint-initdb.d/10-roles.sh
COPY db/backup-loop.sh /usr/local/bin/backup-loop
COPY roles.sql /opt/adastok/roles.sql
RUN chmod 755 /docker-entrypoint-initdb.d/10-roles.sh /usr/local/bin/backup-loop

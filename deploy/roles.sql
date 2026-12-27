-- Run once per PostgreSQL server as an administrator, before the first migration:
--   psql -v owner_password=... -v app_password=... -f deploy/roles.sql
-- adastok_owner runs migrations. adastok_app runs the web app: it owns nothing and cannot bypass row policies.
\set ON_ERROR_STOP on
CREATE ROLE adastok_owner LOGIN NOSUPERUSER NOCREATEROLE NOCREATEDB NOBYPASSRLS PASSWORD :'owner_password';
CREATE ROLE adastok_app LOGIN NOSUPERUSER NOCREATEROLE NOCREATEDB NOBYPASSRLS PASSWORD :'app_password';
CREATE DATABASE adastok OWNER adastok_owner;
REVOKE ALL ON DATABASE adastok FROM PUBLIC;
GRANT CONNECT ON DATABASE adastok TO adastok_app;

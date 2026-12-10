#!/usr/bin/env bash
# Runs once, when the postgres volume is first created (docker-entrypoint-initdb.d).
# Makes the two roles of decision 14: the migrator owns the schema, the app role gets only what
# the migrations grant. Creating roles needs a superuser, which is why the migrator can't.
set -euo pipefail

: "${MIGRATOR_DB_PASSWORD:?set MIGRATOR_DB_PASSWORD in .env}"
: "${APP_DB_PASSWORD:?set APP_DB_PASSWORD in .env}"

# Passwords go in as psql variables (:'name' quotes them), never pasted into the SQL text.
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  -v migrator_password="$MIGRATOR_DB_PASSWORD" -v app_password="$APP_DB_PASSWORD" <<'SQL'
CREATE ROLE access_review_migrator LOGIN PASSWORD :'migrator_password';
CREATE ROLE access_review_app LOGIN PASSWORD :'app_password';
CREATE DATABASE access_review OWNER access_review_migrator;
REVOKE ALL ON DATABASE access_review FROM PUBLIC;
GRANT CONNECT ON DATABASE access_review TO access_review_app;
SQL

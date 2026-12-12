#!/bin/sh
# Runs once, on the first start of an empty data directory.
# ledgerlite_owner: owns the schema, used by migrations (DDL).
# ledgerlite_app:   data access only, used by api, worker and report-cron.
set -eu
psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" \
  -v db="$POSTGRES_DB" -v owner_pw="$OWNER_PASSWORD" -v app_pw="$APP_PASSWORD" <<'SQL'
CREATE ROLE ledgerlite_owner LOGIN PASSWORD :'owner_pw';
CREATE ROLE ledgerlite_app LOGIN PASSWORD :'app_pw';
ALTER DATABASE :"db" OWNER TO ledgerlite_owner;
REVOKE ALL ON DATABASE :"db" FROM PUBLIC;
GRANT CONNECT ON DATABASE :"db" TO ledgerlite_app;
GRANT USAGE ON SCHEMA public TO ledgerlite_app;
ALTER DEFAULT PRIVILEGES FOR ROLE ledgerlite_owner IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO ledgerlite_app;
ALTER DEFAULT PRIVILEGES FOR ROLE ledgerlite_owner IN SCHEMA public
  GRANT USAGE, SELECT ON SEQUENCES TO ledgerlite_app;
SQL

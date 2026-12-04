#!/bin/sh
# Runs once, when the data volume is empty (the postgres image's
# /docker-entrypoint-initdb.d hook). Follows the install steps in the
# subspace-stats-db README: the roles, the database, the change scripts in
# date order, then one login for the zone server and one for the web server.
set -eu

: "${STATS_DB_NAME:=subspacestats}"
: "${STATS_DB_ZONE_USER:=ss_zone}"
: "${STATS_DB_WEB_USER:=ss_web}"
: "${STATS_DB_ZONE_PASSWORD:?set STATS_DB_ZONE_PASSWORD (see .env.example)}"
: "${STATS_DB_WEB_PASSWORD:?set STATS_DB_WEB_PASSWORD (see .env.example)}"

psql_admin() {
    psql -v ON_ERROR_STOP=1 --no-psqlrc --username "$POSTGRES_USER" "$@"
}

echo "stats-db: creating roles and database $STATS_DB_NAME"
psql_admin --dbname postgres \
    -v db="$STATS_DB_NAME" \
    -v zone_user="$STATS_DB_ZONE_USER" -v zone_pw="$STATS_DB_ZONE_PASSWORD" \
    -v web_user="$STATS_DB_WEB_USER" -v web_pw="$STATS_DB_WEB_PASSWORD" <<'SQL'
CREATE ROLE ss_developer WITH NOLOGIN NOSUPERUSER INHERIT NOCREATEDB NOCREATEROLE NOREPLICATION;
CREATE ROLE ss_web_server WITH NOLOGIN NOSUPERUSER INHERIT NOCREATEDB NOCREATEROLE NOREPLICATION;
CREATE ROLE ss_zone_server WITH NOLOGIN NOSUPERUSER INHERIT NOCREATEDB NOCREATEROLE NOREPLICATION;

CREATE USER :"zone_user" WITH PASSWORD :'zone_pw';
GRANT ss_zone_server TO :"zone_user";
CREATE USER :"web_user" WITH PASSWORD :'web_pw';
GRANT ss_web_server TO :"web_user";

CREATE DATABASE :"db" WITH OWNER = ss_developer ENCODING = 'UTF8' LOCALE_PROVIDER = 'libc';
ALTER DATABASE :"db" SET search_path TO ss;
SQL

for script in /schema/*.sql; do
    echo "stats-db: applying $(basename "$script")"
    PGOPTIONS='-c client_min_messages=warning' \
        psql_admin --quiet --dbname "$STATS_DB_NAME" --file "$script" >/dev/null
done

psql_admin --dbname "$STATS_DB_NAME" --tuples-only --no-align \
    -c "select 'stats-db: schema ' || major || '.' || minor || '.' || patch || ' ready'
        from migration.db_change_log order by db_change_log_id desc limit 1"

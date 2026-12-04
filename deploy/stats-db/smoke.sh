#!/usr/bin/env bash
# Smoke check for the stats DB: build and start it from scratch, store one
# invented 2v2 match as the zone server's login (the way PostgreSqlGameStats
# does, through ss.save_game_bytea), then read the players' ratings back
# through ss.get_player_rating. Everything is torn down afterwards, volume
# included. Needs Docker with compose; touches no other project.
set -euo pipefail

cd "$(dirname "$0")"

export COMPOSE_PROJECT_NAME="stats-db-smoke-$$"
# Throwaway credentials for this run only.
POSTGRES_PASSWORD="$(od -An -N12 -tx1 /dev/urandom | tr -d ' \n')"
STATS_DB_ZONE_PASSWORD="$(od -An -N12 -tx1 /dev/urandom | tr -d ' \n')"
STATS_DB_WEB_PASSWORD="$(od -An -N12 -tx1 /dev/urandom | tr -d ' \n')"
export POSTGRES_PASSWORD STATS_DB_ZONE_PASSWORD STATS_DB_WEB_PASSWORD
export STATS_DB_ZONE_USER=ss_zone STATS_DB_WEB_USER=ss_web STATS_DB_NAME=subspacestats
# Port 0: let Docker pick a free loopback port, so a local PostgreSQL on 5432
# does not get in the way.
export STATS_DB_PORT=0

cleanup() {
    status=$?
    if [ "$status" -ne 0 ]; then
        docker compose logs db | tail -n 60 || true
    fi
    docker compose down --volumes --rmi local >/dev/null 2>&1 || true
    exit "$status"
}
trap cleanup EXIT

echo "== build and start"
docker compose up -d --build --wait --wait-timeout 300

# Run SQL as the zone server's login, over TCP with its password, as the
# zone would connect.
as_zone() {
    docker compose exec -T -e PGPASSWORD="$STATS_DB_ZONE_PASSWORD" db \
        psql -v ON_ERROR_STOP=1 --no-psqlrc -h 127.0.0.1 -U "$STATS_DB_ZONE_USER" \
        -d "$STATS_DB_NAME" --tuples-only --no-align "$@"
}

echo "== store an invented 2v2 match as $STATS_DB_ZONE_USER"
# Game type 2 is the schema's seeded "2v2 public" team versus type. All the
# names and values are invented.
# psql substitutes :'game' only in SQL it reads, not in -c, so pipe it in.
game_id="$(echo "select ss.save_game_bytea(convert_to(:'game', 'UTF8'));" |
    as_zone -v game="$(cat smoke-game.json)")"
case "$game_id" in
    '' | *[!0-9]*) echo "FAIL: save_game_bytea returned '$game_id'"; exit 1 ;;
esac
echo "game_id $game_id"

echo "== read the ratings back"
ratings="$(as_zone -F ' ' \
    -c "select player_name, rating from ss.get_player_rating(2, '{alpha one,bravo two,charlie three,delta four}') order by player_name")"
echo "$ratings"
expected="alpha one 512
bravo two 508
charlie three 492
delta four 488"
if [ "$ratings" != "$expected" ]; then
    echo "FAIL: expected"
    echo "$expected"
    exit 1
fi

echo "== the web login cannot write"
if docker compose exec -T -e PGPASSWORD="$STATS_DB_WEB_PASSWORD" db \
    psql -v ON_ERROR_STOP=1 --no-psqlrc -h 127.0.0.1 -U "$STATS_DB_WEB_USER" -d "$STATS_DB_NAME" \
    -c "select ss.save_game_bytea(convert_to('{}', 'UTF8'))" >/dev/null 2>&1; then
    echo "FAIL: $STATS_DB_WEB_USER could call save_game_bytea"
    exit 1
fi

echo "stats-db smoke: ok"

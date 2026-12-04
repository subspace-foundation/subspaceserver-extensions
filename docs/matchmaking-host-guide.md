# Hosting matchmaking with stats

SubspaceServer ships matchmaking modules: queues (`?next`), premade groups
(`?group`), team matches with lives and lag-outs, and stats. On their own they
keep nothing between matches. With the **PostgreSqlGameStats** module and the
[subspace-stats-db](https://github.com/gigamon-dev/subspace-stats-db) schema,
every finished match is saved, and players get ratings that the queues use to
balance teams.

This guide sets up that database with one command and wires a zone to it. It
is for a zone you run yourself; nothing here touches anyone else's server.

## 1. Start the database

You need Docker with the compose plugin.

```sh
cd deploy/stats-db
cp .env.example .env      # then set the three passwords in .env
docker compose up -d --build --wait
```

This builds PostgreSQL 17 with the subspace-stats-db schema at a pinned
commit. Each change script is fetched by URL and checked against its sha256
before it is used, then applied in date order. It creates:

| Role | Login (default name) | What it is for |
|---|---|---|
| `ss_zone_server` | `ss_zone` | The zone's PostgreSqlGameStats module: saves games, reads ratings. |
| `ss_web_server` | `ss_web` | A stats web site such as subspace-stats-web: read-only views. |
| `ss_developer` | none | Owns the schema. Use the `postgres` superuser for maintenance. |

The passwords come from `.env`, which git ignores. The database listens on
`127.0.0.1:5432` only (change `STATS_DB_PORT` if that port is taken). Data
lives in the `stats-db-data` volume, so it survives `docker compose down` and
restarts.

To check it from scratch, `deploy/stats-db/smoke.sh` builds a throwaway copy,
saves an invented match as the zone login, reads the ratings back, checks that
the web login cannot write, and removes everything. CI runs it on every push.

## 2. Point the zone at it

In `conf/global.conf`:

```ini
[SS.Matchmaking]
DatabaseConnectionString = Host=127.0.0.1;Port=5432;Database=subspacestats;Username=ss_zone;Password=<STATS_DB_ZONE_PASSWORD>
SaveGameFallbackFolderPath = data/SaveGameErrors
```

Use the zone login, never `postgres`. If a save fails (the database is down,
say), the module logs an error and writes the match to
`SaveGameFallbackFolderPath`, so it can be saved again later.

If the zone runs on another machine, publish the port on an address that
machine can reach, allow it through your firewall for that machine only, and
add a `pg_hba.conf` entry for it. Do not publish the database to the internet.

## 3. Load the modules

In `conf/Modules.config`, the matchmaking block should load these (the stock
file already has most of them; PostgreSqlGameStats is commented out):

```xml
<module type="SS.Matchmaking.Modules.PostgreSqlGameStats" path="bin/modules/Matchmaking/SS.Matchmaking.dll"/>
<module type="SS.Matchmaking.Modules.PlayerGroups" path="bin/modules/Matchmaking/SS.Matchmaking.dll"/>
<module type="SS.Matchmaking.Modules.MatchmakingQueues" path="bin/modules/Matchmaking/SS.Matchmaking.dll"/>
<module type="SS.Matchmaking.Modules.TeamVersusStats" path="bin/modules/Matchmaking/SS.Matchmaking.dll" />
<module type="SS.Matchmaking.Modules.TeamVersusMatch" path="bin/modules/Matchmaking/SS.Matchmaking.dll" />
<module type="SS.Matchmaking.Modules.MatchLvz" path="bin/modules/Matchmaking/SS.Matchmaking.dll" />
```

- **PostgreSqlGameStats** connects to the database. Load it before the modules
  that use it.
- **PlayerGroups** lets players form premade groups.
- **MatchmakingQueues** runs the queues. Every matchmaking module needs it.
- **TeamVersusMatch** runs team matches; **TeamVersusStats** records their
  stats and hands them to PostgreSqlGameStats when a match ends.
- **MatchLvz** shows the match state (scores, lives) on screen.

## 4. Give each match type a game type

Team matches are set up in `conf/TeamVersus.conf`. `[Matchmaking]` lists the
match types; each one has its own section, and `GameTypeId` there says which
game type its stats are saved under:

```ini
[Matchmaking]
Match1 = 2v2pub
Match2 = 3v3pub
Match3 = 4v4pub

[2v2pub]
GameTypeId = 2
Queue = 2v2pub
```

The schema comes with these team game types already defined:

| `GameTypeId` | Game type | Ratings |
|---|---|---|
| 2 | 2v2 public | monthly, starting at 500 |
| 3 | 3v3 public | monthly, starting at 500 |
| 4 | 4v4 public | monthly, starting at 500 |
| 12 | 4v4 league | per league season |
| 14 | Team FFA, 2 players per team | none |

Games are also counted in a lifetime period for every type. Ratings come from
the rows in `ss.stat_tracking`, which is where you turn them on for another
game type.

Two match types may share a game type (a practice queue that counts towards the
same ratings, for example). A match type whose `GameTypeId` is missing from
`ss.game_type` cannot be saved: add the game type first (the stock
`TeamVersus.conf` names 15 for its commented-out `2v2league`, which the schema
does not define).

## 5. Check that it works

1. Start the zone and look for errors from `PostgreSqlGameStats` in its log.
   A wrong password or an unreachable host shows up here when the first match
   ends.
2. In game, `?next -l` lists the queues and `?next 2v2pub` joins one. Players
   who want to queue together use `?group` first. `?cancelnext` leaves the
   queue.
3. Play a match to the end, then ask the database:

   ```sh
   docker compose exec db psql -U postgres -d subspacestats \
     -c "select game_id, game_type_id, time_played from ss.game order by game_id desc limit 5"
   ```

   The match should be there, and `ss.get_player_rating(2, '{<name>}')` should
   show its players' new ratings.

## Turning it off

- **Stop saving stats, keep matchmaking:** comment out the PostgreSqlGameStats
  line in `Modules.config` and restart the zone. Queues and matches keep
  working without ratings.
- **Turn off matchmaking:** comment out the matchmaking block in
  `Modules.config` as well.
- **Stop the database, keep the data:** `docker compose down` in
  `deploy/stats-db`. `docker compose up -d --wait` brings it back.
- **Delete the data:** `docker compose down --volumes` removes the volume and
  every saved game with it. Take a dump first if you might want them:
  `docker compose exec db pg_dump -U postgres -Fc subspacestats > stats.dump`.

## Moving to a newer schema

The image applies the change scripts only to an empty volume. To move an
existing database to a newer subspace-stats-db release, follow that release's
change-script instructions against the running database (back it up first),
then update the pinned commit and scripts in `deploy/stats-db/Dockerfile` so
that new installs match.

# subspaceserver-extensions

Open SubSpace extensions for [SubspaceServer](https://github.com/gigamon-dev/SubspaceServer),
the .NET zone server: a plugin that speaks the extension frame and capability handshake
specified in [subspace-extensions](https://github.com/subspace-foundation/subspace-extensions),
the same bytes the Rust client and server use.

The extension module answers `CAPS`, serves the zone's packs, holds arena entry until a
client has the packs an arena requires, and routes `DATA` frames to other modules. Classic
clients (Continuum, or any client that never sends `CAPS`) play as before in arenas that
require no packs. The voice module serves the Voice Menu pack on top of it. The Lua
module runs sandboxed server module scripts per arena. The positions module relays
positions as `POS_EXT` to clients granted `positions_ext`.

## Layout

| Path | What |
|---|---|
| `src/OpenSubSpace.Extensions/` | The extension frame, Voice Menu, `POS_EXT` and `TILE_LAYER` codecs. No SubspaceServer dependency. |
| `src/OpenSubSpace.Lua/` | The Lua sandbox and server module API on MoonSharp. No SubspaceServer dependency. |
| `src/OpenSubSpace.Extensions.Plugin/` | The SubspaceServer plugin: `ExtensionModule`, the `IExtensions` interface, and the `[Packs]` and handshake rules in `Packs/`; `VoiceModule` and its rules in `Voice/`; `LuaModule` in `Lua/`; `PositionsExtModule` and `PositionRateModule` in `Positions/`; `TileLayerModule` and `ITileLayer` in `TileLayers/`; `ViewCapModule` and its rules in `ViewCap/`; `AntiCheatModule` and its rules in `AntiCheat/`; `CommandsModule` in `Commands/`. |
| `tests/OpenSubSpace.Extensions.Tests/` | Conformance vectors against the codec and the `[Packs]` parser; the handshake and entry rules; the module loaded through SubspaceServer's module manager, driven frame by frame. |
| `tests/smoke/zone-smoke.sh` | Boots a SubspaceServer zone with the plugin and one pack and drives it with real clients (see below). |
| `examples/lua/kill-announcer/` | A sample Lua server module: announces kills and streaks, answers `!kills`. |
| `tests/smoke/lua/` | The smoke test's module scripts: a sample greeting and a runaway module. |
| `tests/smoke/probe/` | `oss-ext-probe`, the smoke test's client, built on oss-client's session layer at the commit in `tests/smoke/pins.env`. |
| `patches/subspaceserver/` | Changes SubspaceServer needs for the module to receive `0x40` (see below). |
| `vendor/subspace-extensions/` | Conformance vectors copied from subspace-extensions, with the commit they came from. |
| `external/SubspaceServer/` | SubspaceServer as a git submodule, pinned to one commit. |

## Build and test

Needs the .NET 10 SDK; the smoke test also needs a Rust toolchain (1.88+) and network
access to fetch oss-client and oss-core.

```sh
git submodule update --init
dotnet build SubspaceServerExtensions.slnx -c Release
dotnet test SubspaceServerExtensions.slnx -c Release --no-build
tests/smoke/zone-smoke.sh
```

The `ci` workflow runs exactly these.

## Installing in a zone

Build the plugin into the zone's modules folder:

```sh
dotnet build src/OpenSubSpace.Extensions.Plugin -c Release -o <zone>/bin/modules/OpenSubSpaceExtensions
```

and add it to `conf/Modules.config`, after the network module:

```xml
<module type="OpenSubSpace.Extensions.Plugin.ExtensionModule" path="bin/modules/OpenSubSpaceExtensions/OpenSubSpace.Extensions.Plugin.dll" />
```

The other modules (`Voice.VoiceModule`, `Lua.LuaModule`, `Positions.PositionRateModule`,
`Positions.PositionsExtModule`, `TileLayers.TileLayerModule`, `AntiCheat.AntiCheatModule`, `Commands.CommandsModule`, each under `OpenSubSpace.Extensions.Plugin`) go after it, from
the same DLL. The anti-cheat module doesn't need the extension module.

## Packs

The zone's packs are declared in `conf/global.conf`; each one is the pack archive
`<id>-<version>.zip` in the packs directory (default `packs`, relative to the zone):

```ini
[ Packs ]
Required = example.voice-menu 1.0.0
Optional = example.lights 0.2.1
Directory = packs
```

That is the catalog offered to every client in `CAPS_ACK`, required packs first. An
arena's own `[ Packs ]` says which of them it needs:

```ini
[ Packs ]
Required = example.voice-menu 1.0.0
```

- An arena with nothing required is open to everyone, classic clients included.
- A client that completed `CAPS` but doesn't hold a required pack yet is told the packs are
  downloading and placed in another arena, as for any refused entry. Once the packs have
  been sent with `PACK_BLOB` it is sent to the arena it asked for.
- A classic client, or one that can't get a required pack, is refused with a message.
- An arena whose `[ Packs ]` is invalid, or requires a pack the catalog doesn't have, logs
  an error and admits nobody.

The module grants no capabilities yet (no compression, no larger datagrams).

## For other modules: IExtensions

```csharp
IExtensions ext = broker.GetInterface<IExtensions>();
ext.AddDataHandler("example.voice-menu", (player, payload) => { /* ... */ });
ext.SendData(player, "example.voice-menu", bytes);
bool has = ext.HasPack(player, "example.voice-menu");
Capabilities granted = ext.Granted(player);          // what its CAPS_ACK granted
ext.SendControl(player, body, NetSendFlags.Reliable); // a control frame (pack_idx 0xFFFF)
ext.SendControlLarge(player, body);                   // as a datagram, or a sized transfer if too big
ext.AddControlHandler(ExtMsg.CmdListReq, (player, body) => { /* ... */ }); // control frames from clients
```

`DATA` frames are routed by the pack index the client was given for that pack.

## Extended positions (POS_EXT)

`PositionsExtModule` is the server side of the spec page `positions-ext` (0.1.0). The
extension module grants `positions_ext` to a client that offers it, unless
`global.conf` turns it off:

```ini
[ Extensions ]
PositionsExt = 1   ; the default; 0 grants it to nobody
```

From then on that client is sent every relayed position as a `POS_EXT` record and never
S2C `0x28`, `0x05`, `0x39` or `0x3A`. SubspaceServer still decides who is sent which update,
with the same range, radar share, energy and extra-data rules as for every other client: the
module is a position advisor that takes each update the server is about to send to a granted
client, queues it as a record, and drops the original. Once a tick (10 ms) each client's
records go out in as few frames as fit the datagram frame limit, unreliably. A record carries
what the original packet would have: the energy or extra-data tail that client may see, the
weapon word, the bounty and the latency, with coordinates at full precision (pixels × 256).

Clients that never send `CAPS`, and those not granted `positions_ext`, are relayed exactly
as before. Load it after the extension module. Other position advisors loaded after it don't
see the updates it takes for `POS_EXT` clients, so load `ViewCapModule` (see View cap) before it.

## Position rate

`PositionRateModule` is the server side of the spec page `position-rate` (0.2.0), as in
oss-server. The extension module grants `position_rate` (cap `0x08`) to a client that offers
it, with a delay of the longer of the client's offer and `Extensions:PositionDelay`, at most
100 ticks:

```ini
[ Extensions ]
PositionDelay = 5             ; the default (20 positions a second); 0 grants it to nobody
PositionRateRecipients = 32   ; the default; 0 for no cap
```

The grant travels in `CAPS_ACK` only. The settings packet is unchanged, so Continuum and
classic clients keep the arena's `Misc:SendPositionDelay`. A granted client then sends
positions every `delay` ticks, and SubspaceServer relays each one as usual. The module, a
position advisor, decides which of them each recipient gets:

- A recipient that holds the grant itself and has the sender on screen (within its
  `Xres + Yres`), spectates it or rides it as a turret gets every update.
- In a crowd, only the nearest `Extensions:PositionRateRecipients` granted recipients on
  screen get the updates that aren't due (ties go to the lower player id); the rest get the
  due ones, as below. Spectators of the sender and its turrets are never capped and take no
  place. 0 turns the cap off. oss-server has the same setting and default.
- Every other recipient SubspaceServer chose (classic clients, and granted ones that see the
  sender only on radar) gets the updates that are due on the spec's slot grid: about one per
  `Misc:SendPositionDelay` (0 counts as 10), as if the sender were classic.
- Weapons, flashes and safe-zone transitions are always due, and so never thinned. So are
  the positions a player is sent as it enters the game. Classic senders are never touched.

One difference from oss-server: SubspaceServer sends a random share of antiwarp positions to
everyone, and advisors can't see which. Such a packet from a fast sender can be thinned for
a far recipient; the next due one follows within an interval.

Load it after the extension module and **before** `PositionsExtModule`, which takes its
clients' updates in its own advisor:

```xml
<module type="OpenSubSpace.Extensions.Plugin.Positions.PositionRateModule" path="bin/modules/OpenSubSpaceExtensions/OpenSubSpace.Extensions.Plugin.dll" />
```

## Tile layer (TILE_LAYER)

`TileLayers.TileLayerModule` is the server side of the spec page `tile-layer` (0.1.1): a
server-owned overlay of map tiles per arena that other modules change at run time through
`ITileLayer`, sent as `TILE_LAYER` (`msg` `0x11`) to every client granted `tile_layer`. The
extension module grants `tile_layer` to a client that offers it, unless `global.conf` turns
it off:

```ini
[ Extensions ]
TileLayer = 1   ; the default; 0 grants it to nobody
```

```csharp
ITileLayer tiles = broker.GetInterface<ITileLayer>();
tiles.Set(arena, [new TileChange(512, 300, 5)]); // a wall tile; 0 clears a cell
tiles.Fill(arena, 100, 200, 1, 4, 1);            // a 1 x 4 wall
tiles.Reset(arena);                              // clear the whole overlay
```

Cells hold 0 (no overlay), a wall tile 1–160 or the safe-zone tile 171; anything else is
refused and changes nothing. A granted client entering an arena is sent the whole overlay
right after S2C `0x02` (runs of equal cells as `FILL`, the rest as `SET`), then every change
in the order it was made, reliably, each message within one datagram. The map file and map
checksum are untouched. Clients that never send `CAPS`, and those not granted `tile_layer`,
are never sent the message and see no overlay; nothing treats them as cheating. A module that
simulates movement for granted clients uses `ITileLayer.Effective`. Load it after the
extension module.

## Command discovery (commands)

`CommandsModule` is the server side of the spec page `commands` (0.1.0). A client granted
`commands` (capability `0x09`) asks with `CMD_LIST_REQ` and is sent a `CMD_LIST` of the
commands its player may use now, by datagram or, when too big, by sized transfer:

- A command is listed when the player has `cmd_<name>` (typed in public chat: targets
  `none` and `arena`) or `privcmd_<name>` (sent to a player or a team: `player`, `team`),
  the capabilities SubspaceServer's command manager checks when the command is typed.
  Arena-only commands are listed in their arena only.
- `targets` are those its `[CommandHelp]` declares, cut to the ways the player may use it;
  a command with no target information is listed for public chat only.
- `args` is `[CommandHelp].Args`; `summary` the first line of its description and `help`
  the whole description (empty when it says no more). `category` is the module (the
  handler's class). Text the page can't carry is cleaned, names it can't are left out, and
  a list too big for one body loses its longest help texts first.
- Asking again with the revision held gets `unchanged`. Players who have asked are checked
  once a second: when their arena, group or the registered commands changed and so did the
  list, its revision goes up and `CMD_LIST_CHANGED` is sent (at most once a second).

`ICommandManager` has no way to list commands, so the module reads the command manager's
own table, under its own lock, by reflection, checked once at load. If the zone's command
manager isn't one it knows, it logs `Command discovery off` and `commands` is not granted;
the zone runs as before. `Extensions:Commands = 0` also turns the grant off. Load it after
the extension module:

```xml
<module type="OpenSubSpace.Extensions.Plugin.Commands.CommandsModule" path="bin/modules/OpenSubSpaceExtensions/OpenSubSpace.Extensions.Plugin.dll" />
```

## Anti-cheat

`AntiCheatModule` runs per-packet plausibility checks with a per-player trust score: the
checks of oss-server's `anticheat` module that need no physics, with its setting names,
defaults and weights. An open client makes the exe checksum worthless, so the server has to
notice what a modified client does.

It is **off by default**, and log-only when on: nothing happens to a player unless `Action`
is raised.

```ini
[ AntiCheat ]
Enabled = 0              ; run the checks
Action = 0               ; 0 log only, 1 spec below SpecTrust, 2 also kick below KickTrust
SpecTrust = 40
KickTrust = 10
RecoverPerMinute = 10    ; trust regained per minute
Cooldown = 5             ; seconds: each check counts at most once per this
ClockWindow = 20         ; seconds
ClockWindows = 2         ; drifting windows in a row before the clock check counts
ClockDrift = 5           ; percent the client's clock may run fast
FireDelaySlack = 2       ; ticks forgiven on fire delays
MaxPositionsPerSecond = 100
ClockWeight = 30         ; trust lost per finding
FireRateWeight = 10
WeaponLevelWeight = 25
FloodWeight = 10
ItemWeight = 50
```

| Check | Finds |
|---|---|
| clock | Position timestamps running more than `ClockDrift` percent ahead of the server's clock over `ClockWindows` windows in a row (a timer speed hack). A timestamp that goes backwards starts a new window. |
| fire rate | Bullets, bombs or mines, on the client's own timestamps, closer than `BulletFireDelay`/`MultiFireDelay`, `BombFireDelay` or `LandmineFireDelay` less `FireDelaySlack`. A duplicated packet is not a second shot. |
| weapon level | Guns or bombs above `MaxGuns`/`MaxBombs`, with one more for flag carriers and, with `Soccer:UseFlagger`, ball carriers. |
| flood | More than `MaxPositionsPerSecond` position packets in a second. |
| item | A repel, burst, decoy, thor or brick used when the ship can't hold one. The bound is what the ship spawns with (every item's maximum when `InitialBounty` hands out random prizes), plus greens, kill greens and a teammate's green shared under `PrizeShareLimit`, less the uses seen. A multiprize makes every item unknown again. |

Ship values are the player's effective client settings, overrides included. Players with
`bypasssecurity` and bots are exempt. A player specced by `Action = 1` can't take a ship until
trust is back above `SpecTrust`; staff get a moderator message, and `?trust [-r]` shows a
player's trust and recent findings, or resets them.

What SubspaceServer already does, and the module leaves to it:

- **Fast bombing.** `Misc:CheckFastBombing` judges bomb, mine and thor delays (alert, filter,
  kick). Where it is on, the fire rate check leaves bombs and mines to it and checks bullets
  only; where it is off (its default), the module checks all three.
- **Position checksums.** Packets with a bad checksum are dropped before the module sees
  them.
- **Client checksums.** The `Security` module's exe, settings and map checksums
  (`Security:SecurityKickoff`).
- **Lag.** `[Lag]` specs or ignores the weapons of players over its ping and loss limits.
- **Deaths without firing.** `Security:MaxDeathWithoutFiring`.

SubspaceServer raises its position callback only for players in a ship, so the clock and
flood checks judge ships, not spectators. Prizes given with `IGame.GivePrize` (`?prize`,
other modules) are invisible to the plugin; a module that gives prizes should also call
`IAntiCheat.PrizeGiven`, or a later use of the item may count. The physics checks (speed,
walls, energy, flash jumps) need oss-sim and are not ported.

## Voice Menu

`VoiceModule` is the server side of the `example.voice-menu` pack (spec page
`voice-menu`). Load it after the extension module:

```xml
<module type="OpenSubSpace.Extensions.Plugin.Voice.VoiceModule" path="bin/modules/OpenSubSpaceExtensions/OpenSubSpace.Extensions.Plugin.dll" />
```

and offer the pack in the zone's `[Packs]`. A player holding the pack sends `PLAY_REQ`
for a clip. If the request is valid, every player in the arena who holds the pack is
sent `PLAY` (clip and pid), the requester included. An arena can set:

```ini
[ VoiceMenu ]
; clip ids served are 1 to Clips (at most 255)
Clips = 3
; ticks (1/100 s) between counted requests from one player; 0 turns the limit off
Interval = 200
```

- A clip id outside 1 to `Clips` is answered with `NACK` 1 to the requester alone, and
  still counts against the rate.
- Requests inside the interval are dropped without an answer.
- Requests from a player not yet playing in an arena, payloads that don't decode, and
  `PLAY` or `NACK` sent by a client are dropped.

The behaviour matches oss-server's `voice` module.

## Lua server modules

`LuaModule` runs server module scripts (spec pages `lua-sandbox` and `lua-server-api`):
Lua reacting to players entering and leaving, to pack `DATA`, to kills and chat, and
allowing or denying ship and freq changes, each in its own sandbox. Load it after the extension module:

```xml
<module type="OpenSubSpace.Extensions.Plugin.Lua.LuaModule" path="bin/modules/OpenSubSpaceExtensions/OpenSubSpace.Extensions.Plugin.dll" />
```

An arena lists its modules, each optionally tied to a pack:

```ini
; arena.conf
[ Lua ]
Modules = greeting shop:example.shop
; global.conf, optional
[ Lua ]
Directory = lua
StoreDirectory = data/lua
```

A module's files are `lua/<name>/main.lua` and, for `require`, `lua/<name>/scripts/`.
Its saved data (`store`) is `data/lua/<arena>/<name>.json`. Modules start and stop with
their arena; when the arena's configuration changes they reload from disk, and a failed
reload keeps the running version.

The events are `player.enter`, `player.leave`, `ext.data`, `player.kill`, `chat.message`,
`ship_change.request`, `freq_change.request` and `module.unload`. `player.kill` comes from
SubspaceServer's kill callback, after the kill is recorded. `chat.message` comes from its
chat callback, which runs only for messages the server accepted (never for a muted player's
or a command), and is passed on for public chat and macros (`"public"`), the sender's own
team (`"team"`) and another frequency (`"freq"`) only: private, remote, channel, moderator
and the zone's own arena messages never reach a module. A sample:

```lua
on('player.enter', function(p)
  server.message(p.pid, 'Welcome, ' .. p.name)
end)
on('ship_change.request', function(p, ship)
  return ship ~= 7 -- no Sharks here
end)
on('player.kill', function(killer, killed, bounty)
  server.arena_message(killer.name .. ' killed ' .. killed.name .. ' (' .. bounty .. ')')
end)
```

`examples/lua/kill-announcer/` is a fuller sample (copy it to `lua/kill-announcer/` and list
`kill-announcer` in `[Lua] Modules`).

The sandbox gives each call an instruction budget (100,000) and a memory cap (12 MiB);
a script over either is stopped with an error it cannot catch, and the zone keeps
running. Three overruns within a minute disable the module until it is reloaded; a
disabled or failing module never blocks a request. Strings, patterns, sources and timers
are capped as the spec says. The tests run every `lua-sandbox` and `lua-server-api`
vector; the `lua-client-api` ones are for client packs.

### MoonSharp and the spec

MoonSharp 2.0 implements Lua 5.2. Where it differs from the sandbox spec, the host
provides its own:

- `error`, `pcall`, `xpcall`: errors carry any value, and the budget and memory errors
  pass through them uncaught.
- `tostring` and `pairs`: MoonSharp's own fail when called from another host function
  (`pcall(tostring, t)` with `__tostring`).
- `string.byte`, `string.char`: strings are bytes (MoonSharp's encode characters).
- `string.find`, `match`, `gmatch`, `gsub`: a port of Lua's matcher. MoonSharp's
  fails with "pattern too complex" past 200 steps.
- `string.lower`, `upper`: ASCII only.
- `tonumber`: reads `0x` hexadecimal without a base.
- The instruction budget counts VM instructions through MoonSharp's debugger hook;
  memory is counted as bytes allocated during the call plus the size of the script's
  globals, so it is an estimate rather than the live heap.

## View cap

`ViewCapModule` matches oss-server's arena view cap. `Misc:MaxViewWidth` and
`Misc:MaxViewHeight` (game pixels, 0 = no cap, the default) bound how much of the map a
client is relayed, however large its window. It needs no other plugin module, but load it
**before** `PositionsExtModule`: both are position advisors, which run in load order, and
`POS_EXT` takes its clients' updates in its own advisor, so a cap loaded after it would not
apply to them.

```xml
<module type="OpenSubSpace.Extensions.Plugin.ViewCap.ViewCapModule" path="bin/modules/OpenSubSpaceExtensions/OpenSubSpace.Extensions.Plugin.dll" />
```

```ini
[ Misc ]
MaxViewWidth = 1024
MaxViewHeight = 768
```

- **Relay.** SubspaceServer relays a position to a recipient within its `Xres + Yres`.
  Under a cap, a position advisor drops what lies beyond
  `min(Xres, MaxViewWidth) + min(Yres, MaxViewHeight)`, so a large window is relayed what a
  window the cap's size is. Weapon range, spectators and turrets of the sender, mines,
  flashes, safe-zone transitions, the antiwarp and radar shares, and see-all bots keep
  SubspaceServer's rules. The two shares are random in SubspaceServer; the module rolls its
  own at the same odds.
- **To clients.** The cap goes out in the settings packet, in the zone-wide 16-bit slots
  `Unused:Unused2` (width) and `Unused:Unused1` (height), as arena overrides written only
  for an axis that is capped. With no cap the packet is byte for byte unchanged. Players
  in the arena are sent their settings again when the cap changes.
- Negative values mean no cap; values above 65535 are clamped. SubspaceServer's own
  `Misc:MaxXres`/`MaxYres`, which refuse a ship to a client whose screen is too large, are
  a different setting and are left alone.

## Packet type 0x40 in SubspaceServer

SubspaceServer keeps game packet handlers in a table for types `0x00`–`0x3F`.
`INetwork.AddPacket` ignores any type above that, and an incoming packet of such a type
is logged as an unknown packet type and dropped (the client is not disconnected). So on
an unmodified server the module loads but receives no frames.
`patches/subspaceserver/0001-handle-game-packet-types-above-0x3f.patch` widens the table;
the smoke test applies it to a copy of the pinned server. Apply it to your server build
until SubspaceServer handles these types itself.

## Matchmaking stats database

SubspaceServer's matchmaking modules can save every match and rate players
through its PostgreSqlGameStats module. `deploy/stats-db` starts the database
it needs with one command (`docker compose up -d --build --wait`), with the
[subspace-stats-db](https://github.com/gigamon-dev/subspace-stats-db) schema
pinned to one commit and separate logins for the zone and a web site.
[docs/matchmaking-host-guide.md](docs/matchmaking-host-guide.md) covers
wiring a zone to it, checking it works, and turning it off.
`deploy/stats-db/smoke.sh` checks it from scratch; the `stats-db` CI job runs
it.

## Smoke test

`tests/smoke/zone-smoke.sh` runs a patched zone on `127.0.0.1:47000` (override with
`SMOKE_PORT`) and checks, with real clients:

1. a client completes `CAPS`, downloads the pack and is sent into an arena that requires it;
2. a classic client enters a public arena;
3. a classic client asking for the pack arena is refused;
4. malformed extension frames are dropped and the zone keeps answering;
5. a client with the pack cached completes `CAPS` and loads it from its cache;
6. an entry held for a pack resumes once the pack is sent;
7. Voice Menu: two clients with the pack both get `PLAY` for clip 1; the sender's spam
   is dropped and clip 4 is answered with `NACK` to the sender alone; a classic client
   in the same arena gets nothing and stays connected;
8. Lua: a client entering the `lua` arena is greeted by the sample module, beside a
   runaway module the budget stops; a second visitor is counted from the module's
   saved data;
9. command discovery: a client granted `commands` gets the commands an ordinary player may
   use and none of the staff's, and `unchanged` when it asks again with that revision;
10. the zone is still running and logged no exception, with the anti-cheat module checking
   every arena (log-only).

## Licence

GPL-2.0, as SubspaceServer. The vendored vectors are MIT, from subspace-extensions.

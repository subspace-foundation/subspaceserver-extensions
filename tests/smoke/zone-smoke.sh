#!/usr/bin/env bash
# Boots a SubspaceServer zone (the pinned submodule, stock configuration, with the
# patches in patches/subspaceserver applied to a copy) with the plugin and one pack,
# then drives it with oss-ext-probe, a client built on oss-client's session layer:
#
#   1. an extension client completes CAPS, downloads the pack and enters an arena
#      that requires it (entry is held until the pack is sent);
#   2. a classic client (no CAPS) enters a public arena;
#   3. a classic client asking for the pack arena is refused;
#   4. malformed extension frames are dropped and the zone keeps answering;
#   5. a client with the pack cached loads it without asking;
#   6. an entry held for a pack resumes, into the pack arena, once the pack is sent;
#   7. Voice Menu: two clients with the pack both get PLAY for clip 1; the sender's
#      spam is dropped and clip 4 is answered with NACK to the sender alone; a
#      classic client in the same arena gets nothing and stays connected;
#   8. the Voice Menu pack oss-client ships (examples/voice-menu.zip), run by
#      oss-bot clients that execute its Lua script: one opens the menu (F3) and
#      asks for clip 2, and both pack holders play sounds/clip2.wav; a classic
#      oss-bot in the arena gets nothing and stays on; a reconnect takes the pack
#      from the cache;
#   9. position_rate: an extension client is granted it (5 ticks, the default
#      Extensions:PositionDelay), a classic client is not, and both are sent the
#      same settings packet (the arena's SendPositionDelay is unchanged); with
#      Extensions:PositionRateRecipients = 1, of two granted watchers up close to a
#      granted sender only the nearer gets its every update, the other about half;
#  10. command discovery: a client granted `commands` is sent the commands an ordinary
#      player may use (?arena, ?help, ?commands), none of the staff's, and `unchanged`
#      when it asks again with that revision;
#  11. the zone is still running and logged no exception;
#  12. after a restart offering version 1.0.1, the pack is downloaded again.
#
# Usage: tests/smoke/zone-smoke.sh [work-dir]
# Needs the .NET 10 SDK, a Rust toolchain (1.88+), git, zip and unzip.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
work="${1:-$root/artifacts/zone-smoke}"
module_type="OpenSubSpace.Extensions.Plugin.ExtensionModule"
voice_type="OpenSubSpace.Extensions.Plugin.Voice.VoiceModule"
lua_type="OpenSubSpace.Extensions.Plugin.Lua.LuaModule"
posext_type="OpenSubSpace.Extensions.Plugin.Positions.PositionsExtModule"
rate_type="OpenSubSpace.Extensions.Plugin.Positions.PositionRateModule"
anticheat_type="OpenSubSpace.Extensions.Plugin.AntiCheat.AntiCheatModule"
commands_type="OpenSubSpace.Extensions.Plugin.Commands.CommandsModule"
module_dir="bin/modules/OpenSubSpaceExtensions"
timeout_s=90
port="${SMOKE_PORT:-47000}"
# shellcheck source=pins.env
source "$root/tests/smoke/pins.env"
# Run on a newer runtime only when .NET 10 is not installed.
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"

rm -rf "$work/zone" "$work/server" "$work/ss-src" "$work/server.log"
mkdir -p "$work"

step() { echo; echo "== $*"; }

# ---- the server ----------------------------------------------------------------

step "SubspaceServer $(git -C "$root/external/SubspaceServer" rev-parse --short HEAD), patched"
cp -R "$root/external/SubspaceServer/src" "$work/ss-src"
for p in "$root"/patches/subspaceserver/*.patch; do
  echo "applying $(basename "$p")"
  patch -d "$work/ss-src" -p2 --quiet < "$p"
done
dotnet build "$work/ss-src/SubspaceServer/SubspaceServer.csproj" -c Release -o "$work/server" --nologo -v q
cp -R "$root/external/SubspaceServer/src/SubspaceServer/Zone" "$work/zone"
dotnet build "$root/src/OpenSubSpace.Extensions.Plugin/OpenSubSpace.Extensions.Plugin.csproj" -c Release -o "$work/zone/$module_dir" --nologo -v q

zone="$work/zone"

# Drop SubspaceServer's own optional plug-ins (not built here), and add ours as the
# last modules, after the network module they depend on; voice needs the extension module.
config="$zone/conf/Modules.config"
dll="$module_dir/OpenSubSpace.Extensions.Plugin.dll"
entry="	<module type=\"$module_type\" path=\"$dll\" />"
voice_entry="	<module type=\"$voice_type\" path=\"$dll\" />"
lua_entry="	<module type=\"$lua_type\" path=\"$dll\" />"
posext_entry="	<module type=\"$posext_type\" path=\"$dll\" />"
rate_entry="	<module type=\"$rate_type\" path=\"$dll\" />"
anticheat_entry="	<module type=\"$anticheat_type\" path=\"$dll\" />"
commands_entry="	<module type=\"$commands_type\" path=\"$dll\" />"
awk -v entry="$entry" -v voice="$voice_entry" -v lua="$lua_entry" -v rate="$rate_entry" -v posext="$posext_entry" -v anticheat="$anticheat_entry" -v commands="$commands_entry" '/<module [^>]*path="bin\/modules\// { next } /<\/modules>/ { print entry; print voice; print lua; print rate; print posext; print commands; print anticheat } { print }' "$config" > "$config.new"
mv "$config.new" "$config"
grep -q "$module_type" "$config"
grep -q "$voice_type" "$config"
grep -q "$lua_type" "$config"
grep -q "$posext_type" "$config"
grep -q "$rate_type" "$config"
grep -q "$anticheat_type" "$config"
grep -q "$commands_type" "$config"

# Anti-cheat on, log-only, in every arena: the honest clients below must never be specced or
# kicked, and its handlers must log no exception (step 9).
printf '\n[ AntiCheat ]\nEnabled = 1\n' >> "$zone/arenas/(default)/arena.conf"

# Cap the fast recipients of a position_rate sender at 1, so step 9 can see the cap.
printf '\n[ Extensions ]\nPositionRateRecipients = 1\n' >> "$zone/conf/global.conf"

# Listen on loopback, on a port away from the default 5000 (often taken on developer machines).
perl -0pi -e "s/\[ Listen \]\nPort = \d+\nBindAddress = /[ Listen ]\nPort = $port\nBindAddress = 127.0.0.1/" "$zone/conf/global.conf"
grep -q "Port = $port" "$zone/conf/global.conf"

# One pack in the zone's catalog, and an arena that requires it. Public arenas require nothing.
# The pack is oss-client's shipped examples/voice-menu.zip, copied in once the client is fetched.
mkdir -p "$zone/packs" "$zone/arenas/packs"
printf '\n[ Packs ]\nOptional = example.voice-menu 1.0.0\n' >> "$zone/conf/global.conf"
printf '#include arenas/(default)/arena.conf\n\n[ Packs ]\nRequired = example.voice-menu 1.0.0\n' > "$zone/arenas/packs/arena.conf"

# Lua server modules in arena "lua": a runaway one first (its enter handler never ends,
# so the budget stops it each time), then the sample greeting from tests/smoke/lua.
mkdir -p "$zone/arenas/lua"
cp -R "$root/tests/smoke/lua" "$zone/lua"
printf '#include arenas/(default)/arena.conf\n\n[ Lua ]\nModules = runaway greeting\n' > "$zone/arenas/lua/arena.conf"

# ---- the client ----------------------------------------------------------------

step "oss-ext-probe on oss-client ${OSS_CLIENT_COMMIT:0:7}, oss-core ${OSS_CORE_COMMIT:0:7}"
fetch() { # repo commit dir
  if [ ! -d "$3/.git" ]; then
    git init -q "$3"
    git -C "$3" remote add origin "$1"
  fi
  if [ "$(git -C "$3" rev-parse -q --verify HEAD 2>/dev/null || true)" != "$2" ]; then
    git -C "$3" fetch -q --depth 1 origin "$2"
    git -C "$3" checkout -q --force FETCH_HEAD
  fi
}
fetch "$OSS_CORE_REPO" "$OSS_CORE_COMMIT" "$work/rust/oss-core"
fetch "$OSS_CLIENT_REPO" "$OSS_CLIENT_COMMIT" "$work/rust/oss-client"
rm -rf "$work/rust/oss-client/crates/oss-ext-probe"
cp -R "$root/tests/smoke/probe" "$work/rust/oss-client/crates/oss-ext-probe"
cargo build --release --quiet --manifest-path "$work/rust/oss-client/Cargo.toml" -p oss-ext-probe -p oss-bot
probe="$work/rust/oss-client/target/release/oss-ext-probe"
bot="$work/rust/oss-client/target/release/oss-bot"
pack_zip="$work/rust/oss-client/examples/voice-menu.zip"
cp "$pack_zip" "$zone/packs/example.voice-menu-1.0.0.zip"

# ---- run -------------------------------------------------------------------------

step "zone"
log="$work/server.log"
dotnet "$work/server/SubspaceServer.dll" "$zone" > "$log" 2>&1 &
pid=$!
stop_zone() { kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; }
trap stop_zone EXIT

loaded="Loaded module \[$anticheat_type\]"
for _ in $(seq "$timeout_s"); do
  grep -q "$loaded" "$log" && grep -q "Opened listening socket\|Listening on\|LISTEN" "$log" && break
  grep -q "$loaded" "$log" && sleep 2 && break
  if ! kill -0 "$pid" 2>/dev/null; then
    echo "zone exited before loading the module" >&2
    tail -n 50 "$log" >&2
    exit 1
  fi
  sleep 1
done
if ! grep -q "$loaded" "$log"; then
  echo "module not loaded within ${timeout_s}s" >&2
  tail -n 50 "$log" >&2
  exit 1
fi
grep -a "ExtensionModule\|VoiceModule\|LuaModule\|PositionsExtModule\|PositionRateModule\|AntiCheatModule\|CommandsModule" "$log"

failed=0
run_probe() { # label args...
  local label="$1"; shift
  step "$label"
  if ! "$probe" "$@" --server "127.0.0.1:$port" --timeout 60; then
    echo "FAILED: $label" >&2
    failed=1
  fi
}

rm -rf "$work/probe-cache" "$work"/settings-*.sha
run_probe "extension client: CAPS, pack download, entry to a pack arena" caps --name ExtProbe --arena packs --cache "$work/probe-cache"
run_probe "classic client: public arena" classic --name ClassicProbe \
  --expect-position-rate 0 --settings-out "$work/settings-classic.sha"
run_probe "classic client: refused from the pack arena" refused --name RefusedProbe --arena packs
run_probe "malformed extension frames" malformed --name JunkProbe
run_probe "extension client again: pack from its cache, public arena" caps --name ExtProbe2 --cache "$work/probe-cache" \
  --expect-position-rate 5 --settings-out "$work/settings-ext.sha"

# position_rate travels in CAPS_ACK only: the settings packet is the same for both clients.
step "position_rate: granted in CAPS_ACK, settings packet unchanged"
if [ ! -s "$work/settings-ext.sha" ] || ! cmp -s "$work/settings-ext.sha" "$work/settings-classic.sha"; then
  echo "FAILED: the extension and classic clients were sent different settings packets" >&2
  failed=1
else
  echo "same settings packet: $(cat "$work/settings-ext.sha")"
fi
if ! grep -a -q "position_rate 5 granted" "$log"; then
  echo "FAILED: the zone logged no position_rate grant" >&2
  failed=1
fi

# The cap: a granted sender at (8192, 8192), granted watchers 100 and 500 pixels away, all on
# screen. Only the nearer gets the sender's every update (20 a second); the farther gets those
# due at the arena's SendPositionDelay (10 ticks: 10 a second).
step "position_rate: the cap of 1 keeps only the nearer watcher at the full rate"
rate_watch() { # name x
  "$probe" rate-watch --name "$1" --at "$2,8192" --from RateSender --wait-players 2 --listen 12 \
    --server "127.0.0.1:$port" --timeout 60 > "$work/$1.out" 2>&1
}
rate_watch RateNear 8292 & near_pid=$!
rate_watch RateFar 8692 & far_pid=$!
if ! "$probe" rate-send --name RateSender --at 8192,8192 --wait-players 2 --listen 10 \
  --server "127.0.0.1:$port" --timeout 60; then
  echo "FAILED: position_rate sender" >&2
  failed=1
fi
wait "$near_pid" || { echo "FAILED: RateNear" >&2; failed=1; }
wait "$far_pid" || { echo "FAILED: RateFar" >&2; failed=1; }
cat "$work/RateNear.out" "$work/RateFar.out"
near=$(sed -n 's/^probe: heard \([0-9]*\) update.*/\1/p' "$work/RateNear.out")
far=$(sed -n 's/^probe: heard \([0-9]*\) update.*/\1/p' "$work/RateFar.out")
echo "updates heard from the sender: nearer ${near:-?}, farther ${far:-?}"
if [ -z "$near" ] || [ -z "$far" ] || [ "$far" -eq 0 ] || [ $((near * 2)) -lt $((far * 3)) ]; then
  echo "FAILED: expected the nearer watcher to hear at least 1.5 times the farther's updates" >&2
  failed=1
fi

run_probe "held entry: sent into the pack arena once the pack is sent" held --name HeldProbe --arena packs --pack-file "$pack_zip"

# Voice Menu, in the public arena: two listeners (one with the pack, one classic)
# stay while the sender plays clip 1, spams, then asks for clip 4. Each downloads the
# pack afresh: oss-client does not yet list cached packs in CAPS, so a zone never
# learns that a client holds a cached pack.
step "voice menu: two pack holders get PLAY; spam and clip 4 ignored; classic client unaffected"
voice_listen() { # name mode
  "$probe" "$2" --name "$1" --server "127.0.0.1:$port" --listen 25 --timeout 60 > "$work/$1.out" 2>&1
}
voice_listen VoiceListen voice-listen & listen_pid=$!
voice_listen VoiceClassic voice-classic & classic_pid=$!
if ! "$probe" voice-send --name VoiceSend --server "127.0.0.1:$port" --wait-players 2 --timeout 60; then
  echo "FAILED: voice sender" >&2
  failed=1
fi
for who in listen:$listen_pid classic:$classic_pid; do
  if ! wait "${who#*:}"; then
    echo "FAILED: voice ${who%%:*}" >&2
    failed=1
  fi
done
cat "$work/VoiceListen.out" "$work/VoiceClassic.out"

# The same pack end to end, as a player's client runs it: oss-bot downloads it, runs its
# Lua script, presses F3 then 2 for it, and logs each sound the script plays.
step "voice menu pack: oss-client's examples/voice-menu.zip run by its Lua script"
bot_run() { # log-name name args...
  local name="$1"; shift
  "$bot" --server "127.0.0.1:$port" --name "$name" --new-user -v "$@" > "$work/$name.log" 2>&1
}
bot_expect() { # log-name text
  if ! grep -q -- "$2" "$work/$1.log"; then
    echo "FAILED: $1: expected \"$2\"" >&2
    cat "$work/$1.log" >&2
    failed=1
  fi
}
bot_refuse() { # log-name text
  if grep -q -- "$2" "$work/$1.log"; then
    echo "FAILED: $1: did not expect \"$2\"" >&2
    failed=1
  fi
}
rm -rf "$work/bot-cache-a" "$work/bot-cache-b"
# --duration counts from the start, --key from arrival in the arena; SubspaceServer
# sends the map slowly (about 4 s here), so the runs leave room for it.
bot_run PackListen --pack-cache "$work/bot-cache-a" --duration 26 & bot_listen_pid=$!
bot_run PackClassic --no-extensions --duration 26 & bot_classic_pid=$!
sleep 2
bot_run PackAsker --pack-cache "$work/bot-cache-b" --key 2:F3 --key 2.5:2 --duration 20 || true
wait "$bot_listen_pid" || true
wait "$bot_classic_pid" || true
bot_expect PackListen "pack example.voice-menu 1.0.0 ready (downloaded)"
bot_expect PackAsker "Voice Menu: press F3"
bot_expect PackAsker "pack example.voice-menu plays sounds/clip2.wav"
bot_expect PackListen "pack example.voice-menu plays sounds/clip2.wav"
bot_refuse PackListen "plays sounds/clip1.wav"
bot_refuse PackListen "plays sounds/clip3.wav"
bot_refuse PackClassic "pack example.voice-menu"
bot_refuse PackClassic "disconnected:"
bot_expect PackClassic "time is up"
grep -h "pack example.voice-menu\|Voice Menu\|key " "$work"/Pack*.log || true

step "voice menu pack: a reconnect takes it from the cache"
bot_run PackAgain --pack-cache "$work/bot-cache-a" --duration 5 || true
bot_expect PackAgain "pack example.voice-menu 1.0.0 ready (from the cache)"

run_probe "lua module: greeting on arena enter, beside a runaway module" greet --name LuaProbe --arena lua --expect "Welcome to the Lua arena, LuaProbe"
run_probe "lua module: the zone still serves a second visitor" greet --name LuaProbe2 --arena lua --expect "visitor #2"
if ! grep -a -q "runaway: .*budget" "$log"; then
  echo "FAILED: the runaway module was not reported stopped" >&2
  failed=1
fi

# Command discovery: an ordinary player (the stock default group) is listed what it may
# type, and nothing only staff may.
run_probe "command discovery: an ordinary player's list, then unchanged" commands --name CmdProbe \
  --expect arena,help,commands --forbid shutdown,kick,setcm
if ! grep -a -q "Command discovery on" "$log"; then
  echo "FAILED: the zone did not turn command discovery on" >&2
  failed=1
fi

step "zone health"
if ! kill -0 "$pid" 2>/dev/null; then
  echo "FAILED: the zone is not running" >&2
  failed=1
fi
if grep -a -n "Exception" "$log"; then
  echo "FAILED: the zone logged an exception" >&2
  failed=1
fi
echo "--- extension log lines"
grep -a "ExtensionModule\|VoiceModule\|LuaModule\|PositionsExtModule\|PositionRateModule\|AntiCheatModule\|CommandsModule" "$log" || true

# A new version of the pack: the zone restarts offering 1.0.1, and a client whose cache
# holds 1.0.0 downloads it again.
step "voice menu pack: version 1.0.1 is downloaded again"
stop_zone
rm -rf "$work/pack-101"
mkdir -p "$work/pack-101"
(cd "$work/pack-101" && unzip -q "$pack_zip" \
  && sed -i.orig 's/^version = "1.0.0"$/version = "1.0.1"/' manifest.toml && rm manifest.toml.orig \
  && zip -q -X -r "$zone/packs/example.voice-menu-1.0.1.zip" manifest.toml scripts sounds)
perl -pi -e 's/example\.voice-menu 1\.0\.0/example.voice-menu 1.0.1/' "$zone/conf/global.conf" "$zone/arenas/packs/arena.conf"
log="$work/server-101.log"
dotnet "$work/server/SubspaceServer.dll" "$zone" > "$log" 2>&1 &
pid=$!
for _ in $(seq "$timeout_s"); do
  grep -q "$loaded" "$log" && sleep 2 && break
  kill -0 "$pid" 2>/dev/null || break
  sleep 1
done
bot_run PackBumped --pack-cache "$work/bot-cache-a" --duration 5 || true
bot_expect PackBumped "pack example.voice-menu 1.0.1 ready (downloaded)"
if grep -a -n "Exception" "$log"; then
  echo "FAILED: the restarted zone logged an exception" >&2
  failed=1
fi

if [ "$failed" -ne 0 ]; then
  echo "--- server log tail" >&2
  tail -n 80 "$log" >&2
  exit 1
fi
echo
echo "zone smoke test passed"

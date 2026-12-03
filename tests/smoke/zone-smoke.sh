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
#   8. the zone is still running and logged no exception.
#
# Usage: tests/smoke/zone-smoke.sh [work-dir]
# Needs the .NET 10 SDK, a Rust toolchain (1.88+) and git.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
work="${1:-$root/artifacts/zone-smoke}"
module_type="OpenSubSpace.Extensions.Plugin.ExtensionModule"
voice_type="OpenSubSpace.Extensions.Plugin.Voice.VoiceModule"
lua_type="OpenSubSpace.Extensions.Plugin.Lua.LuaModule"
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
awk -v entry="$entry" -v voice="$voice_entry" -v lua="$lua_entry" '/<module [^>]*path="bin\/modules\// { next } /<\/modules>/ { print entry; print voice; print lua } { print }' "$config" > "$config.new"
mv "$config.new" "$config"
grep -q "$module_type" "$config"
grep -q "$voice_type" "$config"
grep -q "$lua_type" "$config"

# Listen on loopback, on a port away from the default 5000 (often taken on developer machines).
perl -0pi -e "s/\[ Listen \]\nPort = \d+\nBindAddress = /[ Listen ]\nPort = $port\nBindAddress = 127.0.0.1/" "$zone/conf/global.conf"
grep -q "Port = $port" "$zone/conf/global.conf"

# One pack in the zone's catalog, and an arena that requires it. Public arenas require nothing.
mkdir -p "$zone/packs" "$zone/arenas/packs"
cp "$root/vendor/subspace-extensions/conformance/fixtures/pack-format/voice-menu.zip" "$zone/packs/example.voice-menu-1.0.0.zip"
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
cargo build --release --quiet --manifest-path "$work/rust/oss-client/Cargo.toml" -p oss-ext-probe
probe="$work/rust/oss-client/target/release/oss-ext-probe"

# ---- run -------------------------------------------------------------------------

step "zone"
log="$work/server.log"
dotnet "$work/server/SubspaceServer.dll" "$zone" > "$log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true' EXIT

loaded="Loaded module \[$lua_type\]"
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
grep -a "ExtensionModule\|VoiceModule\|LuaModule" "$log"

failed=0
run_probe() { # label args...
  local label="$1"; shift
  step "$label"
  if ! "$probe" "$@" --server "127.0.0.1:$port" --timeout 60; then
    echo "FAILED: $label" >&2
    failed=1
  fi
}

rm -rf "$work/probe-cache"
run_probe "extension client: CAPS, pack download, entry to a pack arena" caps --name ExtProbe --arena packs --cache "$work/probe-cache"
run_probe "classic client: public arena" classic --name ClassicProbe
run_probe "classic client: refused from the pack arena" refused --name RefusedProbe --arena packs
run_probe "malformed extension frames" malformed --name JunkProbe
run_probe "extension client again: pack from its cache, public arena" caps --name ExtProbe2 --cache "$work/probe-cache"
run_probe "held entry: sent into the pack arena once the pack is sent" held --name HeldProbe --arena packs --cache "$work/probe-cache"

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

run_probe "lua module: greeting on arena enter, beside a runaway module" greet --name LuaProbe --arena lua --expect "Welcome to the Lua arena, LuaProbe"
run_probe "lua module: the zone still serves a second visitor" greet --name LuaProbe2 --arena lua --expect "visitor #2"
if ! grep -a -q "runaway: .*budget" "$log"; then
  echo "FAILED: the runaway module was not reported stopped" >&2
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
grep -a "ExtensionModule\|VoiceModule\|LuaModule" "$log" || true

if [ "$failed" -ne 0 ]; then
  echo "--- server log tail" >&2
  tail -n 80 "$log" >&2
  exit 1
fi
echo
echo "zone smoke test passed"

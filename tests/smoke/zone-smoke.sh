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
#   7. the zone is still running and logged no exception.
#
# Usage: tests/smoke/zone-smoke.sh [work-dir]
# Needs the .NET 10 SDK, a Rust toolchain (1.88+) and git.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
work="${1:-$root/artifacts/zone-smoke}"
module_type="OpenSubSpace.Extensions.Plugin.ExtensionModule"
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
# last module, after the network module it depends on.
config="$zone/conf/Modules.config"
entry="	<module type=\"$module_type\" path=\"$module_dir/OpenSubSpace.Extensions.Plugin.dll\" />"
awk -v entry="$entry" '/<module [^>]*path="bin\/modules\// { next } /<\/modules>/ { print entry } { print }' "$config" > "$config.new"
mv "$config.new" "$config"
grep -q "$module_type" "$config"

# Listen on loopback, on a port away from the default 5000 (often taken on developer machines).
perl -0pi -e "s/\[ Listen \]\nPort = \d+\nBindAddress = /[ Listen ]\nPort = $port\nBindAddress = 127.0.0.1/" "$zone/conf/global.conf"
grep -q "Port = $port" "$zone/conf/global.conf"

# One pack in the zone's catalog, and an arena that requires it. Public arenas require nothing.
mkdir -p "$zone/packs" "$zone/arenas/packs"
cp "$root/vendor/subspace-extensions/conformance/fixtures/pack-format/voice-menu.zip" "$zone/packs/example.voice-menu-1.0.0.zip"
printf '\n[ Packs ]\nOptional = example.voice-menu 1.0.0\n' >> "$zone/conf/global.conf"
printf '#include arenas/(default)/arena.conf\n\n[ Packs ]\nRequired = example.voice-menu 1.0.0\n' > "$zone/arenas/packs/arena.conf"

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

loaded="Loaded module \[$module_type\]"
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
grep -a "ExtensionModule" "$log"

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
grep -a "ExtensionModule" "$log" || true

if [ "$failed" -ne 0 ]; then
  echo "--- server log tail" >&2
  tail -n 80 "$log" >&2
  exit 1
fi
echo
echo "zone smoke test passed"

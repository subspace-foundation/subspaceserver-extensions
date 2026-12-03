#!/usr/bin/env bash
# Boots a SubspaceServer zone (the pinned submodule, stock configuration) with the
# plugin added to Modules.config, and checks that the server reports the module loaded.
# Usage: tests/smoke/zone-smoke.sh [work-dir]
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
work="${1:-$root/artifacts/zone-smoke}"
module_type="OpenSubSpace.Extensions.Plugin.ExtensionModule"
module_dir="bin/modules/OpenSubSpaceExtensions"
timeout_s=90
port="${SMOKE_PORT:-47000}"
# Run on a newer runtime only when .NET 10 is not installed.
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"

rm -rf "$work"
mkdir -p "$work"

dotnet build "$root/external/SubspaceServer/src/SubspaceServer/SubspaceServer.csproj" -c Release -o "$work/server" --nologo -v q
cp -R "$root/external/SubspaceServer/src/SubspaceServer/Zone" "$work/zone"
dotnet build "$root/src/OpenSubSpace.Extensions.Plugin/OpenSubSpace.Extensions.Plugin.csproj" -c Release -o "$work/zone/$module_dir" --nologo -v q

# Drop SubspaceServer's own optional plug-ins (not built here), and add ours as the
# last module, after the network module it depends on.
config="$work/zone/conf/Modules.config"
entry="	<module type=\"$module_type\" path=\"$module_dir/OpenSubSpace.Extensions.Plugin.dll\" />"
awk -v entry="$entry" '/<module [^>]*path="bin\/modules\// { next } /<\/modules>/ { print entry } { print }' "$config" > "$config.new"
mv "$config.new" "$config"
grep -q "$module_type" "$config"

# Listen on loopback, on a port away from the default 5000 (often taken on developer machines).
perl -0pi -e "s/\[ Listen \]\nPort = \d+\nBindAddress = /[ Listen ]\nPort = $port\nBindAddress = 127.0.0.1/" "$work/zone/conf/global.conf"
grep -q "Port = $port" "$work/zone/conf/global.conf"

log="$work/server.log"
dotnet "$work/server/SubspaceServer.dll" "$work/zone" > "$log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true' EXIT

loaded="Loaded module \[$module_type\]"
for _ in $(seq "$timeout_s"); do
  if grep -q "$loaded" "$log"; then
    break
  fi
  if ! kill -0 "$pid" 2>/dev/null; then
    echo "zone exited before loading the module" >&2
    tail -n 50 "$log" >&2
    exit 1
  fi
  sleep 1
done

if ! grep -q "$loaded" "$log"; then
  echo "module not loaded within ${timeout_s}s" >&2
  grep -n "ExtensionModule\|OpenSubSpace" "$log" >&2 || true
  tail -n 50 "$log" >&2
  exit 1
fi

grep -n "OpenSubSpace\|ExtensionModule" "$log"
echo "zone smoke test passed"

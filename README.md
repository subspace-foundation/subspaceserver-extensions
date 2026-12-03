# subspaceserver-extensions

Open SubSpace extensions for [SubspaceServer](https://github.com/gigamon-dev/SubspaceServer),
the .NET zone server: a plugin that speaks the extension frame and capability handshake
specified in [subspace-extensions](https://github.com/subspace-foundation/subspace-extensions),
the same bytes the Rust client and server use.

The extension module answers `CAPS`, serves the zone's packs, holds arena entry until a
client has the packs an arena requires, and routes `DATA` frames to other modules. Classic
clients (Continuum, or any client that never sends `CAPS`) play as before in arenas that
require no packs. The Lua runtime builds on it.

## Layout

| Path | What |
|---|---|
| `src/OpenSubSpace.Extensions/` | The extension frame codec. No SubspaceServer dependency. |
| `src/OpenSubSpace.Extensions.Plugin/` | The SubspaceServer plugin: `ExtensionModule`, the `IExtensions` interface, and the `[Packs]` and handshake rules in `Packs/`. |
| `tests/OpenSubSpace.Extensions.Tests/` | Conformance vectors against the codec and the `[Packs]` parser; the handshake and entry rules; the module loaded through SubspaceServer's module manager, driven frame by frame. |
| `tests/smoke/zone-smoke.sh` | Boots a SubspaceServer zone with the plugin and one pack and drives it with real clients (see below). |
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
```

`DATA` frames are routed by the pack index the client was given for that pack.

## Packet type 0x40 in SubspaceServer

SubspaceServer keeps game packet handlers in a table for types `0x00`–`0x3F`.
`INetwork.AddPacket` ignores any type above that, and an incoming packet of such a type
is logged as an unknown packet type and dropped (the client is not disconnected). So on
an unmodified server the module loads but receives no frames.
`patches/subspaceserver/0001-handle-game-packet-types-above-0x3f.patch` widens the table;
the smoke test applies it to a copy of the pinned server. Apply it to your server build
until SubspaceServer handles these types itself.

## Smoke test

`tests/smoke/zone-smoke.sh` runs a patched zone on `127.0.0.1:47000` (override with
`SMOKE_PORT`) and checks, with real clients:

1. a client completes `CAPS`, downloads the pack and is sent into an arena that requires it;
2. a classic client enters a public arena;
3. a classic client asking for the pack arena is refused;
4. malformed extension frames are dropped and the zone keeps answering;
5. a client with the pack cached completes `CAPS` and loads it from its cache;
6. an entry held for a pack resumes once the pack is sent;
7. the zone is still running and logged no exception.

## Licence

GPL-2.0, as SubspaceServer. The vendored vectors are MIT, from subspace-extensions.

# subspaceserver-extensions

Open SubSpace extensions for [SubspaceServer](https://github.com/gigamon-dev/SubspaceServer),
the .NET zone server: a plugin that speaks the extension frame and capability handshake
specified in [subspace-extensions](https://github.com/subspace-foundation/subspace-extensions),
the same bytes the Rust client and server use.

This is the skeleton. The plugin loads as a SubspaceServer module, registers for the
extension frame and decodes it; the CAPS handshake, packs and the Lua runtime build on it.

## Layout

| Path | What |
|---|---|
| `src/OpenSubSpace.Extensions/` | The extension frame codec. No SubspaceServer dependency. |
| `src/OpenSubSpace.Extensions.Plugin/` | The SubspaceServer plugin: `ExtensionModule`. |
| `tests/OpenSubSpace.Extensions.Tests/` | Conformance vectors against the codec; loading the module through SubspaceServer's module manager. |
| `tests/smoke/zone-smoke.sh` | Boots a stock SubspaceServer zone with the plugin and checks it loads. |
| `vendor/subspace-extensions/` | Conformance vectors copied from subspace-extensions, with the commit they came from. |
| `external/SubspaceServer/` | SubspaceServer as a git submodule, pinned to one commit. |

## Build and test

Needs the .NET 10 SDK.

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

## Packet type 0x40 in SubspaceServer

SubspaceServer keeps game packet handlers in a table for types `0x00`–`0x3F`.
`INetwork.AddPacket` ignores any type above that, and an incoming packet of such a type
is logged as an unknown packet type and dropped (the client is not disconnected). So
the module registers for `0x40` and loads, but receives no frames on an unmodified
server until that table covers `0x40`. The codec and its conformance tests do not
depend on this.

## Licence

GPL-2.0, as SubspaceServer. The vendored vectors are MIT, from subspace-extensions.

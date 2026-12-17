# Vendored conformance vectors

Copied unchanged from
[subspace-foundation/subspace-extensions](https://github.com/subspace-foundation/subspace-extensions)
at commit `5ce6b0f76ee9ecba149701791c3ba1ebeca2c671`, under that repository's MIT licence
(see [LICENSE](LICENSE)).

| Path | Spec page |
|---|---|
| `conformance/vectors/voice-menu/messages.json` | `spec/voice-menu.md` 0.1.0 |
| `conformance/vectors/lua-sandbox/` | `spec/lua-sandbox.md` 0.1.0 |
| `conformance/vectors/lua-server-api/api.json` | `spec/lua-server-api.md` 0.1.0 |
| `conformance/fixtures/lua-sandbox/` | the sandbox's source-size cases |
| `conformance/fixtures/pack-format/voice-menu.zip` | a valid pack (invented), served by the tests and the zone smoke test |

`conformance/vectors/positions-ext/` (`spec/positions-ext.md` 0.1.0) was copied unchanged
at commit `d02f396fd80d77da3bbfff9681a3acf396e74ce5`.

These were copied unchanged at commit `616d369d` (see the table for the full id):

| Path | Spec page |
|---|---|
| `conformance/vectors/extension-packet/` | `spec/extension-packet.md` 0.3.0 |
| `conformance/vectors/position-rate/thin.json` | `spec/position-rate.md` 0.1.0 |

`conformance/vectors/tile-layer/` (`spec/tile-layer.md` 0.1.1) was copied unchanged at
commit `d02f396fd80d77da3bbfff9681a3acf396e74ce5`.

`conformance/vectors/commands/` (`spec/commands.md` 0.1.0) was copied unchanged at commit
`02ab871522209b48fd99d72539fa87f3218051be`.

`conformance/vectors/lua-server-api/game-events.json` (`spec/lua-server-api.md` 0.2.0, the
`player.kill` and `chat.message` events) was copied unchanged at commit
`4c19040dfcb8b08d112b41352c2d6f80be323608`.

The test project runs every case in these files. To update them,
copy the files from a newer commit, change the commit above, and run the tests.

`conformance/vectors/pack-format/zone-declaration.json` (`spec/pack-format.md` 0.6.0, the `[Packs]`
setting) was copied unchanged at commit `c9b20b9109af88633f5e5b7857f44cac21697e40`.

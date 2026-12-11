# TF.Net

TF.Net is the specification of the network protocol spoken by [TF.EX](https://github.com/Fcornaire/TF.EX)
(the TowerFall netplay mod) and its matchmaking server: the `/ws` messages (identity, lobbies, Quick Play,
ranked), WebRTC signaling and ping measurement, the server relay, the GGRS datagrams between peers, and
the client behaviour these depend on (lobby mods, checksums, match reports, input delay).

The protocol was written down from TF.EX **v0.31.0** and the fork [Lilisdev/TF.EX](https://github.com/Lilisdev/TF.EX)
as they are. TF.Net adds no message, field, hash, handshake or state machine.

## Direction of the dependency

TF.Net depends on nothing. Implementations depend on TF.Net and carry their own conformance tests
against `protocol/`:

- TF.EX: the fork [Lilisdev/TF.EX](https://github.com/Lilisdev/TF.EX), branch `tfnet-m1`, holds the
  adapter between TF.EX's models and TF.Net's records, and the tests that run every example through TF.EX's
  own classes and serializer.
- The matchmaking server: [Lilisdev/tf-ex-matchmaking-server](https://github.com/Lilisdev/tf-ex-matchmaking-server),
  branch `tfnet-m1`, checks its Rust types against the same examples in `src/protocol_examples.rs`.

Apart from this README, nothing in this repository names an implementation.

## What is here

| Part | Where | What it holds |
|---|---|---|
| Specification | [`docs/protocol.md`](docs/protocol.md) | the protocol, the client behaviour around it, the optional extensions, and what conformance means (§14) |
| Protocol folder | [`protocol/`](protocol) | JSON Schemas (`schema/v0`), one example per message case (`examples/v0`, indexed by `examples/manifest.json`: 88 examples) and the schema validator |
| C# records | `src/TF.Net` (BCL only) | records of the v0 lobby model and the `/ws` bodies that carry it (`Lobby`, `Player`, `GameData`, `CustomMod`, `Series`, `RankedSeat`, `EndGameVote`, `MatchEnded`, `SeatStats`) |
| Tests | `tests/TF.Net.Tests` | the BCL-only rule, and every example the records type read and written back unchanged |

## Rules (checked)

1. `TF.Net` references only the BCL (`System.*`, `netstandard`, `mscorlib`): no `PackageReference`,
   `ProjectReference` or `Reference` (`tests/TF.Net.Tests/DependencyTests.cs`, on the DLL and the project).
2. Every example validates against its schema (`protocol/conformance/validate_examples.py`).

## Running the checks

```sh
python3 -I protocol/conformance/validate_examples.py protocol     # schemas (jsonschema >= 4.18)

dotnet build tests/TF.Net.Tests -c Release
dotnet tests/TF.Net.Tests/bin/Release/net10.0/TF.Net.Tests.dll protocol .
```

No file of the game is needed or included.

## Licence

GPL-3.0, like TF.EX and the matchmaking server (see [`LICENSE`](LICENSE)).

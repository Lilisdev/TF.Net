# TF.Net

An open protocol for online matches between copies of a game: servers, lobbies, matchmaking, a relay,
and the input exchange between devices (rollback or lockstep). It does not know any game: rules,
inputs, states and results are opaque data the game defines.

**Status: draft, version 1.** Licence: [MIT](LICENSE).

## Read

1. [docs/protocol.md](docs/protocol.md): the protocol, starting with a one-page overview.
2. [docs/discovery.md](docs/discovery.md): finding servers without a central list (signed server
   cards, indexes on IPFS or HTTPS).

## What is here

| folder | what |
| --- | --- |
| `docs/` | the specification |
| `protocol/` | JSON schemas, examples and test vectors (checked by `protocol/check.py`) |
| `src/TfNet/` | C# client library (.NET 10, no dependency outside the .NET base library) |
| `tests/TfNet.Tests/` | end-to-end tests of the C# library, through its public API only |
| `server/` | Rust reference server; every feature can be turned off |
| `docs/notes/` | how each implementation reads the open points of the draft, and its mutation tests |

## Quick start

Prerequisites: .NET 10 SDK (pinned by `global.json`), Rust 1.85 (pinned by `server/rust-toolchain.toml`), Python 3.10 or newer with `jsonschema`.

```sh
python3 -m pip install -r protocol/requirements.txt
python3 protocol/check.py                       # schemas, examples, vectors
dotnet test tests/TfNet.Tests -c Release
cargo test --manifest-path server/Cargo.toml
```

Run the server (all features on), or turn some off:

```sh
cargo run --manifest-path server/Cargo.toml -- --listen 127.0.0.1:8080
TFNET_FEATURES=-ranked,-reports cargo run --manifest-path server/Cargo.toml
```

## Using the C# library

```csharp
using TfNet;

using var client = new TfNetClient(new TfNetClientOptions());
await foreach (var server in client.DiscoverAsync(["/ipns/k51q…/index.json"]))
    Console.WriteLine($"{server.Name} {server.Id[..8]} {(server.Verified ? "verified" : server.Problem)}");
```

The library is built in layers: the public API (`TfNet`) drives use cases, which reach the network only
through ports implemented by adapters (HTTPS, WebSocket, UDP). Logs go through `ITfNetLog`; traces and
metrics use the .NET `ActivitySource` and `Meter` named `TfNet`. Nothing logs addresses, secrets or
player names.

## In a game mod

TF.Net is a plain library: reference the `TfNet` package and ship `TfNet.dll` in your mod's folder.
It has no game code and no shared state, so each mod carries its own copy; no extra mod to install.

## Contributing

Issues and pull requests are welcome. A change to the protocol updates the document, the schema, an
example and a test in the same pull request.

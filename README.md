# TF.Net

The open online protocol for **TowerFall** ("TF" in the name): servers, lobbies, matchmaking, a relay,
and the input exchange between devices (rollback or lockstep), so that TowerFall players on PCs,
browsers (Hyperfold) and phones can play online together, and bots can take a seat like any player.

The wire format itself carries no TowerFall rule: rules, inputs, states and results are opaque data
the game defines and computes. Nothing stops another game from using it, but TowerFall is the game it
is made for and the one its choices are checked against. TF.Net contains no TowerFall code or file.

**Status: draft 2, version 1.** Licence: [MIT](LICENSE).

## Layout

| folder | what |
| --- | --- |
| [`protocols/`](protocols/) | the specification ([protocol.md](protocols/protocol.md), [discovery.md](protocols/discovery.md), [p2p.md](protocols/p2p.md)), JSON schemas, examples, test vectors and their checker |
| [`peerlib/`](peerlib/) | C# library `TfNet.Peer`: what devices send each other during a match (input datagrams, relay client) |
| [`clientlib/`](clientlib/) | C# library `TfNet.Client`: talking to a server (discovery, session, lobbies, queues, match agreement); uses `peerlib` |
| [`serverapp/`](serverapp/) | the Rust reference server; every feature can be turned off |
| [`fortrisemod/`](fortrisemod/) | TF.Net as a FortRise mod: other mods declare it as a dependency and share the two C# libraries |

Start with [protocols/protocol.md §1](protocols/protocol.md): one page with the whole flow.

## Quick start

Prerequisites: .NET 10 SDK (pinned by `global.json`), Rust 1.85 (pinned by
`serverapp/rust-toolchain.toml`), Python 3.10 or newer.

```sh
python3 -m pip install -r protocols/requirements.txt
python3 protocols/check.py                     # schemas, examples, vectors
dotnet test TfNet.slnx -c Release              # both C# libraries
cargo test --manifest-path serverapp/Cargo.toml
```

Run the server:

```sh
cargo run --manifest-path serverapp/Cargo.toml -- --listen 127.0.0.1:8080
TFNET_FEATURES=-queues,-reports cargo run --manifest-path serverapp/Cargo.toml -- --listen 127.0.0.1:8080
```

The server speaks plain HTTP and WebSocket and keeps its signing key in its data folder (by default
under `~/.local/share/tfnet-server`). In production put it behind a TLS proxy and give its public
address with `--public-ws wss://host/tfnet/1`; clients only connect over `wss://`. `--help` lists
every option.

## As a FortRise mod

Install [`fortrisemod/`](fortrisemod/) as `Mods/TF.Net/`, then declare it in your own mod's `meta.json`:

```json
"dependencies": [ { "name": "FortRise", "version": "5.5.0-beta.4" }, { "name": "TF.Net", "version": "1.0.0" } ]
```

FortRise then loads TF.Net first, and refuses your mod when it is missing. Do not ship the libraries yourself.

## Using the C# libraries

```csharp
using TfNet;

using var client = new TfNetClient(new TfNetClientOptions { SequenceStore = myStore });
var servers = await client.DiscoverAsync(["/ipns/k51q…/index.json"]);
foreach (var s in servers)
    Console.WriteLine($"{s.Name} {s.Id[..8]} {(s.Verified ? "verified" : s.Problem)}");
```

`myStore` keeps server card sequence numbers across restarts (discovery.md §2 rule 4); the default
store forgets them. For a local test server set `AllowPrivateAddresses = true`.

Both libraries use only the .NET base library. They are built in layers: a public API by feature,
use cases that reach the network only through ports, and HTTPS, WebSocket and UDP adapters. Public
types are in `TfNet.Peer` (peerlib) and in `TfNet`, `TfNet.Discovery` and `TfNet.Session` (clientlib).
Logs go through `TfNet.Peer.ITfNetLog`, shared by both; traces and metrics use the .NET
`ActivitySource` and `Meter` named `TfNet`.
Nothing logs addresses, secrets, tokens or player names.

**In a game mod**: build the libraries (`dotnet pack TfNet.slnx -c Release` gives `TfNet.Peer` and
`TfNet.Client` packages), reference both DLLs (`TfNet.Client.dll` needs `TfNet.Peer.dll`) and
ship them in your mod's folder. They hold no game code and no shared state, so each mod carries its own
copy; there is no extra mod to install.

## Security

Please report vulnerabilities privately, through GitHub's "Report a vulnerability" on this repository,
not in a public issue. The protocol's threat model is in [protocols/protocol.md §13](protocols/protocol.md).

## Contributing

Issues and pull requests are welcome. A change to the protocol updates the document, the schema, an
example and a test in the same pull request. Each implementation lists, in its own `NOTES.md`, how it
reads what the specification leaves to implementations, and the faults its tests were checked against.

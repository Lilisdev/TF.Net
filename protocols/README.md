# protocols

The TF.Net specification (the online protocol for TowerFall) and everything needed to check an implementation against it.

| file | what |
| --- | --- |
| [protocol.md](protocol.md) | the protocol: capabilities, session, lobbies, queues, match start, peer link, input exchange, end of match |
| [discovery.md](discovery.md) | finding servers: self-signed server cards, untrusted indexes on IPFS or HTTPS |
| [p2p.md](p2p.md) | the default way to meet, draft, not implemented: lobbies, invitations and unrated matchmaking over libp2p, without a TF.Net server |
| `schema/` | JSON Schema (2020-12) of every message and discovery document |
| `examples/` | one valid example per message |
| `vectors/p2p.json` | the same for p2p.md: PeerIds, seed drawn together, agreement with `peer_id`, rank, signatures, datagrams |
| `vectors/vectors.json` | recomputable test vectors: signatures, hashes, agreement, datagram and relay bytes, JSON that must be refused |
| `check.py` | checks all of the above (`pip install -r requirements.txt`, then `python3 check.py`) |
| `make_examples.py` | regenerates `examples/` and `vectors/` from fixed test keys |

A change to the protocol updates the document, the schema, an example and, when bytes or hashes are
involved, a vector, in the same pull request.

# TF.Net 1 — protocol

Status: **draft**. Version `1`. The key words MUST, MUST NOT, SHOULD, SHOULD NOT and MAY are to be
read as in RFC 2119 and RFC 8174 when, and only when, they appear in capitals.

## 1. At a glance

TF.Net lets the copies of one game on several devices play a match together. It is **network
communication only**: it never simulates, predicts or computes game state. Rules, choices, inputs,
state hashes and results are **opaque bytes or JSON** that the game defines and computes.

```text
 device A                       server                        device B
    │ GET /.well-known/tfnet ──►  │                               │
    │ ◄── capabilities            │                               │
    │ ══ WebSocket ═════════════► │ ◄═════════════ WebSocket ════ │
    │ hello / identify            │            hello / identify   │
    │ lobby.create ─────────────► │ ◄──────────────── lobby.join  │
    │ ◄──────────── lobby.state ──┼── lobby.state ──────────────► │
    │ match.start ──────────────► │                               │
    │ ◄─ match.prepare (seed) ────┼── match.prepare (seed) ─────► │
    │ match.ready (agreement) ──► │ ◄── match.ready (agreement)   │
    │ ◄──────────── match.go ─────┼── match.go ─────────────────► │
    │ ◄════ peer link: direct (WebRTC) or through the relay (UDP) ════► │
    │        INPUT / ACK / STATE datagrams every tick                │
    │ match.result ─────────────► │ ◄──────────────── match.result│
```

1. **Capabilities** (§3): what this server offers, before connecting.
2. **Session** (§4): one WebSocket per device; `hello`, then an optional proven identity.
3. **Lobbies and queues** (§5, §6): seats, several players per device, bots, rules.
4. **Match start** (§7): the server fixes the seed; every device proves it agrees before play.
5. **Peer link** (§8): a direct channel, or the server relay.
6. **Input exchange** (§9): rollback or lockstep over a small binary datagram format.
7. **End** (§10): results, rating, reports.

Discovery of servers (signed server cards, IPFS indexes) is in [discovery.md](discovery.md).

## 2. Conventions

- **Device**: one running copy of the game; it holds one session (one WebSocket).
- **Player**: a person or a bot on a seat. A device MAY have several local players (§5.2).
- **Tick**: one step of the game simulation. The game declares its tick rate (`tick_hz`).
- Hashed or signed strings are their UTF-8 bytes.
- JSON messages are UTF-8 text frames, one object each, with a `type` member. Unknown members MUST be
  ignored. Unknown `type` values MUST be answered with `error{code:"unknown_type"}` and otherwise ignored.
- A request MAY carry `"id": <uint32>`; the answer carries `"re": <same id>`.
- 64-bit integers (seeds, ticks over 2^53) are sent as **decimal strings**. Binary data in JSON is
  **base64url without padding**.
- IDs: `server_id`, `player_id`: 32 lowercase hex digits (128 bits). `lobby`, `match`: 22-character
  base64url of 16 random bytes. They are unguessable, but only the session proves who is who.

## 3. Capabilities

`GET https://<host>/.well-known/tfnet` answers `200`, `application/json`, with
`Access-Control-Allow-Origin: *`, no cookie and no authentication:

```json
{
  "tfnet": 1,
  "server_id": "8f0c2a…(32 hex)",
  "name": "EXAMPLE",
  "ws": "wss://play.example/tfnet/1",
  "games": [{ "id": "example-game", "versions": ["1.4"] }],
  "features": { "lobbies": true, "queues": ["casual", "ranked"], "relay": true, "turn": false,
                "spectators": 4, "server_bots": ["example-bot@3"], "reports": true, "leaderboard": true },
  "limits": { "frame_bytes": 65536, "messages_per_second": 20, "local_players": 4, "seats": 8 }
}
```

- A feature that is off, or that failed to start, MUST read `false` (or `[]`, `0`).
- A server MUST refuse the messages of a feature it announces off with `error{code:"feature_off"}`.
- `server_id` is the ID of the server's signing key (discovery.md §2). A client that found the server
  through a card MUST check the two match.

## 4. Session

### 4.1 Hello

The client opens `ws` and sends first:

```json
{ "type": "hello", "tfnet": [1], "game": { "id": "example-game", "version": "1.4", "build": "b7c1…" },
  "features": ["relay", "spectators"], "resume": null }
```

The server answers `welcome` or `error` then closes:

```json
{ "type": "welcome", "tfnet": 1, "session": "…", "challenge": "…(32 bytes)", "heartbeat_s": 5,
  "resume_s": 30, "features": ["lobbies", "relay"] }
```

- `features` in `welcome` is the intersection both sides will use.
- `game.build` identifies the exact game content (a hash the game defines). Matches only group devices
  with equal `game.id`, `game.version` and `build`.
- Errors at this step: `version_unsupported`, `game_unsupported`, `busy`.

### 4.2 Identity

Identity is **optional** (`anonymous` players MAY play unrated lobbies) and **proven**:

```json
{ "type": "identify", "id": 1, "key": "…(P-256 public key, 65-byte uncompressed point)", "name": "LILI",
  "signature": "…" }
```

- `signature` = ECDSA P-256 with SHA-256, IEEE P1363 form (64 bytes), over the bytes `"tfnet1/identify" ‖ server_id (16 bytes) ‖ challenge`.
- `player_id` = the first 16 bytes of SHA-256(key), in hex. The server answers
  `identified{re, player_id}` or `error{code:"bad_signature"}`.
- `name`: 1 to 16 printable characters; it is a display name, not unique, never an identifier.
- The client keeps the private key. Losing it loses the identity (and its rating).

### 4.3 Liveness and resume

- Either side sends WebSocket ping frames every `heartbeat_s`; a side that hears nothing for
  3 × `heartbeat_s` MUST close.
- `welcome.session` is a secret. A client that reconnects within `resume_s` with
  `hello{resume: session}` gets its seats and lobby back; after that, they are released.
- A new session for the same `player_id` replaces the older one (the older one is closed with
  `error{code:"replaced"}`). Servers SHOULD NOT limit sessions to one per IP address.

### 4.4 Errors

`{ "type": "error", "re": 7, "code": "lobby_full", "message": "free text, for logs" }`

Codes (clients branch on `code`, never on `message`):

| code | meaning |
| --- | --- |
| `unknown_type`, `bad_message` | not understood / does not match the schema |
| `feature_off`, `version_unsupported`, `game_unsupported` | not offered here |
| `rate_limited`, `too_large`, `busy` | limits (§12) |
| `not_allowed` | the sender does not own what it tried to change |
| `bad_signature`, `replaced` | identity |
| `not_found`, `lobby_full`, `wrong_code`, `wrong_state`, `stale_revision` | lobbies and matches |

## 5. Lobbies

### 5.1 Model

```json
{ "type": "lobby.state", "lobby": "…", "revision": 12,
  "host": "d1", "visibility": "public", "code": null,
  "rules": { "…": "opaque, defined by the game" }, "rules_hash": "…(32 bytes)",
  "seats": [
    { "seat": 0, "kind": "human", "device": "d1", "player_id": "…", "name": "LILI", "local": 0,
      "choice": { "…": "opaque" }, "ready": true },
    { "seat": 1, "kind": "bot", "device": "server", "bot": "example-bot@3", "name": "BOT", "ready": true },
    { "seat": 2, "kind": "empty" }
  ],
  "spectators": 1 }
```

- `device` values (`d1`, `d2`…) are short handles valid inside this lobby only. They are not network
  addresses and give no right to anything.
- `rules_hash` = SHA-256 of the RFC 8785 canonical JSON of `rules`.
- Every change bumps `revision`; the server sends the full `lobby.state` to every member.

Who may change what (a server MUST refuse anything else with `not_allowed`):

| member | owner |
| --- | --- |
| `lobby`, `revision`, `device`, `player_id`, `spectators` | server |
| `rules`, `visibility`, `code`, seat count, bot seats, kicking | host |
| a seat's `choice`, `ready`, `name` | the device on that seat |

### 5.2 Several players on one device

`lobby.join{lobby, code?, players:[{local:0, player_id?}, {local:1}]}` asks for one seat per local
player. `local` is the device's own index for that controller. A local player without `player_id` is a
**guest** of the device: unrated, shown as `name` + index. One device's local players share its link and
its datagrams (§9 sends one input per seat).

### 5.3 Messages

| client → server | effect |
| --- | --- |
| `lobby.create{visibility, rules, seats, players}` | creates it; the sender is host |
| `lobby.list{game?, filter?}` → `lobby.list.result{lobbies:[summary]}` | summary = `lobby, name, rules, seats_used, seats, spectators`; never devices or player IDs |
| `lobby.join{lobby, code?, players}` / `lobby.spectate{lobby, code?}` | joins or watches |
| `lobby.leave{}` | frees the device's seats |
| `lobby.update{revision, rules?, visibility?, seats?}` | host; refused with `stale_revision` if not current |
| `seat.update{seat, choice?, ready?}` | the seat's device |
| `seat.bot{seat, bot, where:"server"\|"device"}` / `seat.kick{seat}` | host |

A changed `rules` sets every `ready` to `false`.

### 5.4 Bots

A bot is one more controller on a seat; TF.Net does not know how it decides.

- **On a device** (`where: "device"`): the device runs the bot and sends its inputs like any local
  player's (§9). The seat's `device` is that device.
- **On the server** (`where: "server"`): the host asks for one of the bots the server lists in
  `features.server_bots`; the server answers `not_found` for any other. The server runs it as a peer of
  its own (`device: "server"` in `match.prepare.peers`): it joins the agreement (§7), exchanges inputs
  over the relay (§8.2) and sends no `match.result`. A server bot never changes a human rating (§10).

## 6. Queues (matchmaking)

`queue.join{queue, rules_hash, players}` puts the device's players in a queue the server announced.
The server answers `queue.status{queue, waiting_s, estimate_s?}` and later sends `lobby.state` for a new
lobby with `host: "server"`, then goes straight to §7. `queue.leave{}` leaves. For a `ranked` queue
every player MUST be identified (§4.2).

## 7. Match start: agreement before play

1. The host sends `match.start{revision}` when every human seat is `ready`. The server refuses with
   `stale_revision` if the lobby changed in between.
2. The server freezes the lobby and sends every member:

```json
{ "type": "match.prepare", "match": "…", "seed": "9876543210123456789",
  "rules": { "…": "same as the lobby" }, "rules_hash": "…", "seats": [ "…as in lobby.state…" ],
  "peers": [ { "peer": 0, "device": "d1", "seats": [0] }, { "peer": 1, "device": "d2", "seats": [2] } ],
  "input": { "mode": "rollback", "tick_hz": 60, "input_bytes": 4, "delay": 2, "max_prediction": 8,
             "state_every": 60 },
  "link": { "relay": true, "direct": true } }
```

3. Each device computes
   `agreement = SHA-256("tfnet1/match\n" ‖ canonical({"build", "input", "match", "rules_hash", "seats", "seed"}))`,
   where `build` is its own `game.build` and the other members are copied from `match.prepare`;
   canonical = the JSON encoding of RFC 8785. It sends `match.ready{match, agreement}`.
4. When every peer sent the same value the server sends `match.go{match, report_token}`; if one
   differs or a peer is silent for 10 s, `match.abort{match, reason}` and the lobby reopens.

- The seed is drawn by the server from a cryptographic generator, new for every match.
- Server-hosted bots are peers too (`device: "server"`, §5.4); the server computes their agreement itself.
- Nothing in the lobby changes until `match.end` (§10).

## 8. Peer link

Each pair of peers needs a channel for §9 datagrams. Peers try in this order the ways `link` allows:

### 8.1 Direct (WebRTC)

`signal{match, to: <peer>, data}` sends `data` (an SDP offer, answer or ICE candidate) to one peer of
the same match; the server delivers it as `signal{match, from, data}` and refuses other targets. The
lower `peer` number makes the offer. One data channel, label `tfnet`, unordered, no retransmission.

ICE candidates reveal IP addresses to the other peers. A client SHOULD offer a "relay only" setting
that sends no candidate and goes to §8.2 or TURN.

### 8.2 Relay

`relay.open{match}` → `relay.ticket{match, udp: "relay.example:7000", token, expires_s}`.

UDP datagrams to the relay, big-endian:

| bytes | field |
| --- | --- |
| 2 | magic `0x544E` ("TN") |
| 1 | version `1` |
| 1 | type: `1` HELLO, `2` DATA, `3` BYE |
| 16 | token |
| 1 | `to` peer (DATA only) |
| … | payload: one §9 datagram (DATA only) |

- The first valid HELLO **binds** the token to its source address and port; the relay answers HELLO
  (with no payload) and ignores the token from any other address. A client whose address changes asks
  for a new ticket over the WebSocket.
- The relay forwards a DATA payload to the bound address of `to`, prefixed with `0x544E 01 02` and
  the sender's peer number, and never sends more bytes than it received.
- A datagram MUST NOT exceed 1200 bytes. Limits per token: §12.
- HELLO is repeated every 500 ms until answered, then every 15 s to keep NAT mappings open.

### 8.3 TURN

When `turn` is on: `turn.request{match}` → `turn.credentials{urls, username, credential, ttl_s}`.
`ttl_s` MUST NOT exceed 600; `username` = `<expiry unix>:<match>`; `credential` =
base64(HMAC-SHA1(secret, username)) as in the TURN REST convention. The TURN server MUST refuse to
relay to loopback, private and link-local addresses.

## 9. Input exchange

The game runs one simulation per device. Every tick each peer reads `input_bytes` of input for each of
its seats; peers exchange them so every device simulates the same inputs.

- **rollback**: a peer runs ahead up to `max_prediction` ticks with guessed remote inputs (repeat the
  last one), then rewinds and replays when the real ones arrive.
- **lockstep**: `max_prediction` = 0; a peer waits for every input of a tick.
- `delay`: local inputs are applied `delay` ticks after they are read.

### 9.1 Datagrams (big-endian)

Every datagram starts with `version (1) = 1`, `type (1)`, `match_tag (4)` = the first 4 bytes of
SHA-256 of the UTF-8 `match` string, and `from (1)` = sender peer.

| type | body |
| --- | --- |
| `1` INPUT | `first_tick (4)`, `count (1)`, then `count` × (`seats × input_bytes`), seats in the sender's `peers[].seats` order |
| `2` ACK | `tick (4)`: the highest tick up to which every input from the receiver is held |
| `3` STATE | `tick (4)`, `hash (8)`: a hash of its state the **game** computed at a confirmed tick (8 bytes); TF.Net only carries and compares it |
| `4` PING / `5` PONG | `nonce (4)`, `sent_ms (4)` |
| `6` QUIT | `reason (1)` |

- A peer resends every input that is not yet acknowledged in each INPUT (at most 32 ticks).
- `STATE` is sent every `state_every` ticks once that tick is confirmed (every input known). A peer whose
  own hash differs sends `match.desync{match, tick}` to the server and SHOULD stop the match.
- A datagram with an unknown `match_tag`, version or type MUST be dropped.

### 9.2 Disconnection

A peer that hears nothing from another for 5 s marks it **interrupted**; after 15 s, **disconnected**:
its seats then read the neutral input (all zero bytes) for the rest of the match, and the server is told
`match.peer_lost{match, peer}`. A peer that comes back within the window (new session resumed, same
`match`) receives every input from the tick it missed and catches up.

### 9.3 Spectators

A spectator joins with `lobby.spectate`. It receives `match.prepare` without being a peer, opens the
relay with `role: "spectator"`, and receives the confirmed INPUT stream from the relay (the relay keeps
the confirmed inputs of the match). A spectator sends nothing to peers. Late spectators replay the
match from tick 0 at their own speed.

## 10. End of match

Each device sends
`match.result{match, tick, outcome, scores:[{seat, score}], state_hash}` where `tick` is the first
confirmed tick at which the game decided the result, `outcome` is opaque and `state_hash` is §9.1's
hash at that tick.

- The server compares the results of every human device. When they agree it sends
  `match.end{match, outcome, scores, rated}`; otherwise `match.end{…, disputed: true}`, unrated.
- A match is **rated** only in a ranked queue, with ≥ 2 human devices that agree. Bot seats never change
  a human rating; bot ratings are kept apart.
- After `match.end` the lobby reopens with `ready` false.
- **Reports**: `POST https://<host>/tfnet/1/report` with header `Authorization: Bearer <report_token>`
  (from `match.go`), body ≤ `limits.report_bytes`. One report per device and match. A report holds
  what the game chooses (logs, replay); the server MUST say how long it keeps them (`limits.report_days`).

## 11. Leaderboard and profiles

`leaderboard.get{queue, offset, count ≤ 100}` → `leaderboard{queue, rows:[{rank, player_id, name,
rating, deviation, matches}]}`. `profile.get{player_id}` → `profile{player_id, name, ratings}`.
Ratings use Glicko-2 by default; a server announces its system in `features.rating`.

## 12. Limits and timers

| what | value | when exceeded |
| --- | --- | --- |
| WebSocket frame | `limits.frame_bytes` (≥ 16 KiB) | `too_large`, frame dropped |
| messages per second per session | `limits.messages_per_second` (≥ 10) | `rate_limited`; close after 10 s over |
| `lobby.list`, `leaderboard.get` | 1 per 2 s | `rate_limited` |
| joining with a code | 5 tries per minute | `rate_limited` |
| relay datagram | 1200 bytes | dropped |
| relay rate per token | 1000 datagrams/s and 512 KiB/s | dropped |
| heartbeat | `heartbeat_s` × 3 silent | close |
| resume | `resume_s` | seats released |
| `match.ready` | 10 s | `match.abort` |
| peer interrupted / disconnected | 5 s / 15 s | §9.2 |

## 13. Security and privacy

- **What proves what.** The session secret proves the device; the P-256 signature proves the player.
  Lobby, match and peer IDs are never credentials.
- **IP addresses.** Direct links show each peer's address to the others; the relay and TURN do not.
- **Results.** Rated results need agreement between devices; a single device cannot rate a match.
- **Stored data.** A server stores: `player_id`, display name, ratings, match results and reports. It
  SHOULD publish how to have them deleted.
- **Abuse.** Every limit in §12 applies per session and per IP address prefix (/24 IPv4, /56 IPv6).

## 14. Versioning

`tfnet` is an integer. Additions that old peers can ignore (new optional members, new features) keep
the version; anything else bumps it. `hello.tfnet` lists the versions a client speaks; the server picks
one.

# TF.Net 1 — protocol

Status: **draft**. Version `1`. The key words MUST, MUST NOT, SHOULD, SHOULD NOT and MAY are to be
read as in RFC 2119 and RFC 8174 when, and only when, they appear in capitals.

## 1. At a glance

TF.Net is the online protocol for TowerFall: it lets the copies of the game on several devices play a
match together. It is **network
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

**Two ways to meet.** By default a game proposes [p2p.md](p2p.md): lobbies and unrated matchmaking over
libp2p, without a TF.Net server (draft, not implemented here yet). A server, as described here, is the other
way, and the only one that offers rated play, server bots, a relay that hides addresses, and reports. A
client SHOULD offer both, and MUST show which one a lobby or a search uses. Servers are found through
[discovery.md](discovery.md) (signed cards, IPFS indexes).

## 2. Conventions

- **Device**: one running copy of the game; it holds one session (one WebSocket).
- **Player**: a person or a bot on a seat. A device MAY have several local players (§5.2).
- **Tick**: one step of the game simulation, at `input.tick_hz` per second.
- Hashed or signed strings are their UTF-8 bytes. `‖` is concatenation.
- JSON messages are UTF-8 text frames, one object each, with a `type` member. Unknown members MUST be
  ignored. An unknown `type` is answered with `error{code:"unknown_type"}` and otherwise ignored.
- **Requests and answers.** A client request MAY carry `"id": <uint32>`, unique among its requests still
  waiting for an answer. The server answers a request that has an `id` exactly once, with the message
  named in §5.3 or with `ok{re}` / `error{re, code}`; that answer carries `"re": <same id>`. Only answers
  carry `re`; broadcasts never do.
- 64-bit integers (seeds) are sent as **decimal strings** up to 2^64 − 1. Binary data in JSON is
  **base64url without padding**, canonical (unused bits zero); each field states its exact byte length.
- IDs: `server_id`, `player_id`: 32 lowercase hex digits (128 bits). `lobby`, `match`: 22-character
  base64url of 16 random bytes. They are unguessable, but only the session proves who is who.
- **Hashable JSON.** JSON that is hashed (`rules`, the agreement object, results) MUST be valid I-JSON
  (RFC 7493): no duplicate member names, no lone surrogates, only finite numbers, and integers within
  ±2^53. Anything else is refused, never approximated. `canonical(x)` is the RFC 8785 encoding of `x`.
- **Names** (`name` of players, bots, lobbies): 1 to 16 Unicode scalar values (servers 32), in NFC, with
  no control or format character (general categories Cc, Cf). Names are for display, never identifiers.
- **Clocks.** Durations and timeouts use a monotonic clock; only card and credential expiry use UTC.

## 3. Capabilities

`GET https://<host>/.well-known/tfnet` answers `200`, `application/json`, with
`Access-Control-Allow-Origin: *`, no cookie and no authentication:

```json
{
  "tfnet": [1],
  "server_id": "8f0c2a…(32 hex)",
  "name": "EXAMPLE",
  "ws": "wss://play.example/tfnet/1",
  "games": [{ "id": "example-game", "versions": ["1.4"] }],
  "features": { "lobbies": true, "relay": true, "turn": false, "direct": true, "spectators": 4,
                "server_bots": ["example-bot@3"], "reports": true, "replays": ["tfrep"], "leaderboard": true, "rating": "glicko2",
                "queues": [{ "name": "ranked", "game": "example-game", "players": 2, "rated": true,
                             "input": { "…": "as in §7" } }] },
  "limits": { "frame_bytes": 65536, "messages_per_second": 20, "local_players": 4, "seats": 8,
              "report_bytes": 1048576, "report_days": 30, "replay_bytes": 4194304 }
}
```

- A feature that is off, or that failed to start, MUST read `false`, `[]` or `0`. A client reads a
  missing feature as off and a missing limit as the minimum in §12.
- A server MUST refuse the messages of a feature that is off with `error{code:"feature_off"}`.
- At least one of `direct` and `relay` MUST be on, or no match can start.
- `replays` lists the replay formats the server may ask for after a match (§10.1).
- `p2p`, when present, describes the libp2p bootstrap node this server runs (p2p.md §6).
- `server_id` is the ID of the server's signing key (discovery.md §1). A client that found the server
  through a card MUST check that the two match, then check `welcome.proof` (§4.1).

## 4. Session

### 4.1 Hello

The client opens `ws` and sends first:

```json
{ "type": "hello", "id": 1, "tfnet": [1], "game": { "id": "example-game", "version": "1.4", "build": "b7c1…" },
  "features": ["relay", "spectators"], "nonce": "…(32 bytes)", "resume": null }
```

The server answers `welcome`, or `error` and closes:

```json
{ "type": "welcome", "re": 1, "tfnet": 1, "session": "…(32 bytes)", "challenge": "…(32 bytes)",
  "heartbeat_s": 5, "resume_s": 30, "features": ["relay"], "key": "…(65 bytes)", "proof": "…(64 bytes)" }
```

- `tfnet`: the client lists the versions it speaks; the server picks the highest one it also speaks, or
  answers `version_unsupported`.
- `features`: what the client wants among `lobbies`, `queues`, `relay`, `turn`, `direct`, `spectators`,
  `server_bots`, `reports`, `leaderboard`. Absent = everything. `welcome.features` is the intersection with
  what the server has on; unknown names are ignored. A client that leaves out `direct` never gets a
  direct link (§8.1).
- `game.build` identifies the exact game content (a hash the game defines). Lobbies, queues and matches
  only group devices with equal `tfnet`, `game.id`, `game.version` and `game.build`.
- `proof` = ECDSA signature (as in §4.2) by the server's signing key `key` over
  `"tfnet1/server" ‖ nonce ‖ SHA-256(ws URL)`. A client that knows the server's `server_id` MUST check
  that it is derived from `key` and that `proof` verifies; otherwise it treats the server as unverified.
- Errors at this step: `version_unsupported`, `game_unsupported`, `busy`, `bad_message`.

### 4.2 Identity

Identity is **optional** (anonymous devices MAY play unrated lobbies) and **proven**. A session has at
most one identity:

```json
{ "type": "identify", "id": 2, "key": "…(65 bytes)", "name": "LILI", "signature": "…(64 bytes)" }
```

- `key`: a P-256 public key, the 65-byte uncompressed point. `signature` = ECDSA P-256 with SHA-256,
  IEEE P1363 form (64 bytes), over `"tfnet1/identify" ‖ server_id (16 bytes) ‖ challenge`.
- `player_id` = the first 16 bytes of SHA-256(key), in hex. The answer is `identified{re, player_id}`
  or `error{code:"bad_signature"}`.
- `identify` is allowed only outside lobbies and queues (`wrong_state` otherwise), and once per session
  unless it proves the same `player_id` again.
- The client keeps the private key. Losing it loses the identity (and its rating).

### 4.3 Liveness and resume

- The server sends a WebSocket ping every `heartbeat_s`; the client answers with a pong (WebSocket
  libraries do so). Any frame counts as life. Either side closes after 3 × `heartbeat_s` of silence.
- `welcome.session` is a secret. A client that reconnects within `resume_s` with
  `hello{resume: session}` gets its seats back; the server then resends the current `lobby.state` and,
  during a match, `match.prepare` and `match.go` for that match. After `resume_s` its seats are freed.
- A new session for the same `player_id` replaces the older one, which is closed with
  `error{code:"replaced"}`. Servers SHOULD NOT limit sessions to one per IP address.

### 4.4 Errors

`{ "type": "error", "re": 7, "code": "lobby_full", "message": "free text, for logs", "retry_after_s": 2 }`

Codes (clients branch on `code`, never on `message`; `retry_after_s` only with `rate_limited`):

| code | meaning |
| --- | --- |
| `unknown_type`, `bad_message` | not understood / does not match the schema |
| `feature_off`, `version_unsupported`, `game_unsupported` | not offered here |
| `rate_limited`, `too_large`, `busy` | limits (§12) |
| `not_allowed` | the sender does not own what it tried to change |
| `bad_signature`, `replaced` | identity |
| `not_found`, `lobby_full`, `wrong_code`, `wrong_state`, `stale_revision`, `bad_rules`, `bad_input` | lobbies and matches |

## 5. Lobbies

### 5.1 Model

```json
{ "type": "lobby.state", "lobby": "…", "revision": 12, "you": "d2",
  "host": "d1", "visibility": "private", "code": "K7QX2P",
  "rules": { "…": "opaque, defined by the game" }, "rules_hash": "…(32 bytes)",
  "input": { "…": "as in §7" },
  "seats": [
    { "seat": 0, "kind": "human", "device": "d1", "player_id": "…", "name": "LILI", "local": 0,
      "choice": { "…": "opaque" }, "ready": true },
    { "seat": 1, "kind": "bot", "device": "server", "bot": "example-bot@3", "name": "BOT", "ready": true },
    { "seat": 2, "kind": "empty" }
  ],
  "spectators": 1 }
```

- `device` values (`d1`, `d2`…) are short handles valid inside this lobby only, never reused in it.
  They are not network addresses and give no right to anything. `you` is the recipient's own handle
  (`null` for a spectator); it is the only field that differs between recipients.
- `rules_hash` = SHA-256(canonical(`rules`)).
- Every change bumps `revision`; the server sends the full `lobby.state` to every member.
- `code` exists only for `private` lobbies. The server draws it: at least 6 characters from
  `ABCDEFGHJKMNPQRSTUVWXYZ23456789` (≥ 29 bits). Every member sees it so that anyone may invite.

Who may change what (a server MUST refuse anything else with `not_allowed`):

| member | owner |
| --- | --- |
| `lobby`, `revision`, `you`, `device`, `player_id`, `code`, `spectators` | server |
| `rules`, `input`, `visibility`, seat count, bot seats, kicks, a new code | host |
| a seat's `choice`, `ready`, and `name` for a guest seat | the device on that seat |

### 5.2 Several players on one device

`players: [{local: 0, identified: true}, {local: 1, name: "LILI+1"}]` asks for one seat per local
player. `local` is the device's own index for that controller. At most one local player carries
`identified: true`: its seat gets the session's proven `player_id` (§4.2); without an identity the
server answers `not_allowed`. Every other local player is a **guest**: unrated, shown as `name`. One
device's local players share its link and its datagrams (§9 sends one input per seat).

### 5.3 Messages

| client → server | answer | effect |
| --- | --- | --- |
| `lobby.create{visibility, rules, input, seats, players}` | `lobby.state` | creates it; the sender is host |
| `lobby.list{game?, filter?}` | `lobby.list.result{lobbies}` | public lobbies only; summary = `lobby, name, rules, input, seats_used, seats, spectators`, `input` holding `mode` and `tick_hz` only |
| `lobby.join{lobby, code?, players}` | `lobby.state` | `wrong_code` without the right code for a private lobby |
| `lobby.spectate{lobby, code?}` | `lobby.state` | watches (§9.3) |
| `lobby.leave{}` | `ok` | frees the device's seats |
| `lobby.update{revision, rules?, input?, visibility?, seats?, new_code?}` | `ok` | host; `stale_revision` if not current |
| `seat.update{seat, choice?, ready?, name?}` | `ok` | the seat's device |
| `seat.bot{seat, bot, where:"server"\|"device"}` / `seat.clear{seat}` / `seat.kick{seat}` | `ok` | host |

- `seats` (a count) may shrink only over empty seats. `seat.kick` frees every seat of that seat's device.
- A change of `rules`, `input` or seat count sets every `ready` to `false`.
- `lobby.update` checks `input` (§9.1 size bound) and refuses a bad one with `bad_input`.
- A device that leaves, is kicked, or whose lobby closes receives
  `lobby.left{lobby, reason: "left"|"kicked"|"closed"}` and no more `lobby.state`.
- **Host.** When the host device leaves, the host passes to the remaining device with the lowest handle
  that holds a human seat; a lobby with no human seat closes.

### 5.4 Bots

A bot is one more controller on a seat; TF.Net does not know how it decides.

- **On a device** (`where: "device"`): the device runs the bot and sends its inputs like any local
  player's (§9). The seat's `device` is that device; the device sets its `ready` like a human seat's.
- **On the server** (`where: "server"`): the host asks for one of `features.server_bots`; the server
  answers `not_found` for any other. The server runs it as a peer of its own (`device: "server"`, always
  ready): it joins the agreement (§7), exchanges inputs over the relay (§8.2) and sends no
  `match.result`. A server bot never changes a human rating (§10).

## 6. Queues (matchmaking)

`queue.join{queue, rules, players}` puts the device's players in one of the server's `features.queues`.
The server checks `rules` (hashable, accepted by the game's rules for that queue, else `bad_rules`) and
answers `queue.status{queue, waiting_s, estimate_s?}`, then again every 10 s while waiting. Entries are
grouped only with equal `tfnet`, game triple and `rules_hash`, until the queue's `players` seats are
filled; the queue's `input` is used. The server then creates a lobby with `host: "server"`, sends its
`lobby.state` to every member and goes straight to §7. `queue.leave{}` (answer `ok`) leaves; a
`queue.leave` after the lobby was made is answered `wrong_state`. In a `rated` queue every player MUST be
the identified one of its device (§5.2). A queue lobby closes when its match ends.

## 7. Match start: agreement before play

1. The host sends `match.start{revision}` when every non-empty seat is `ready`. The server refuses with
   `stale_revision` if the lobby changed in between, and `wrong_state` if a seat is not ready.
2. The server freezes the lobby and sends every member its own copy:

```json
{ "type": "match.prepare", "match": "…", "seed": "9876543210123456789",
  "game": { "id": "example-game", "version": "1.4", "build": "b7c1…" },
  "rules": { "…": "same as the lobby" }, "rules_hash": "…", "seats": [ "…as in lobby.state…" ],
  "peers": [ { "peer": 0, "device": "d1", "seats": [0] }, { "peer": 1, "device": "d2", "seats": [2] } ],
  "input": { "mode": "rollback", "tick_hz": 60, "input_bytes": 4, "neutral": "AAAAAA", "delay": 2,
             "max_prediction": 8, "state_every": 60 },
  "link": { "relay": true, "direct": true }, "self": 1 }
```

   - `peers` is sorted by `peer` (0, 1, 2…); each lists its seats in ascending order; every non-empty seat
     belongs to exactly one peer. `self` is the recipient's own `peer` (`null` for a spectator).
   - `link.direct` is true only when the server offers it and every device asked for it (§4.1).

3. Each peer checks `match.prepare`: `rules_hash` = SHA-256(canonical(`rules`)), `game` equals its own
   game, and `peers`/`seats` are consistent. If any check fails it sends
   `match.reject{match, reason: "rules_hash"|"game"|"invalid"}` and the server aborts at once. Otherwise
   it computes

   `agreement = SHA-256("tfnet1/match\n" ‖ canonical({"game", "input", "match", "peers", "rules_hash", "seats", "seed", "tfnet"}))`

   with `tfnet` the session's version and the rest copied from `match.prepare`, and sends
   `match.ready{match, agreement}`.
4. When every peer sent the same value the server sends `match.go{match, report_token?}`; if one differs,
   one rejects, or one is silent for 10 s after `match.prepare`, `match.abort{match, reason}` and the
   lobby reopens with `ready` false.

- The seed is drawn by the server from a cryptographic generator, new for every match.
- Server-hosted bots are peers too (`device: "server"`, §5.4); the server computes their agreement itself.
- Nothing in the lobby changes until `match.end` or `match.abort` (§10).

### 7.1 States

| state | client messages accepted | leaves on |
| --- | --- | --- |
| `idle` | `identify`, `lobby.*`, `queue.join`, `leaderboard.get`, `profile.get` | join/create → `lobby`; queue → `queued` |
| `queued` | `queue.leave` | lobby made → `lobby`; leave → `idle` |
| `lobby` | `lobby.update`, `lobby.leave`, `seat.*`, `match.start` | `match.prepare` → `preparing`; `lobby.left` → `idle` |
| `preparing` | `match.ready`, `match.reject`, `lobby.leave` | `match.go` → `playing`; `match.abort` → `lobby` |
| `playing` | `signal`, `relay.open`, `turn.request`, `match.desync`, `match.peer_silent`, `match.result`, `lobby.leave` | `match.end` / `match.abort` → `lobby` |

Messages outside their state get `wrong_state`. `lobby.leave` during a match also ends the device's
part in it (§9.2). A second `match.ready` or `match.result` for the same match is ignored if equal and
answered `wrong_state` if different. Anything about an ended match is ignored.

## 8. Peer link

Each pair of peers needs a channel for §9 datagrams. Peers try, in this order, the ways `link` allows:
direct WebRTC (§8.1), WebRTC through TURN (§8.3), then the TF.Net UDP relay (§8.2).

### 8.1 Direct (WebRTC)

`signal{match, to: <peer>, data}` sends `data` (an SDP offer, answer or ICE candidate) to one other peer
of the same match; the server delivers it as `signal{match, from, data}` and refuses other targets with
`not_allowed`. The lower `peer` number makes the offer. One data channel, label `tfnet`, unordered, no
retransmission.

ICE candidates reveal IP addresses to the other peers. A client that must not reveal its address leaves
`direct` out of `hello.features`; it then uses WebRTC with `iceTransportPolicy: "relay"` (TURN
candidates only, §8.3) or the UDP relay.

### 8.2 Relay

`relay.open{match}` → `relay.ticket{re, match, udp: "relay.example:7000", token, expires_s}`. `token` is
16 random bytes bound to (match, peer). Each peer has one token: a new `relay.open` kills the old one.
A token dies at its expiry, at `BYE`, and at `match.end`/`match.abort`.

UDP datagrams, big-endian. **Client → relay:**

| bytes | field |
| --- | --- |
| 2 | magic `0x544E` ("TN") |
| 1 | version `1` |
| 1 | type: `1` HELLO, `2` DATA, `3` BYE |
| 16 | token |
| 1 | `to` peer (DATA only) |
| … | payload: one §9 datagram (DATA only) |

**Relay → client:** HELLO answer = the client's 20-byte HELLO, unchanged. DATA =
`0x544E`, `01`, `02`, `from` peer (1 byte), payload. BYE has no answer.

- The first HELLO **binds** the token to its source address and port; the relay ignores the token from
  any other address. A client whose address changes asks for a new ticket over the WebSocket.
- DATA is forwarded only from a bound token, to the bound address of `to` in the same match, never to the
  sender; the relay never sends more bytes than it received.
- A datagram MUST NOT exceed 1200 bytes, relay header included. Limits: §12.
- HELLO is repeated every 500 ms until answered, then every 15 s to keep NAT mappings open.
- The relay sees and could alter the payloads; TF.Net does not encrypt them. A game that needs privacy
  or integrity against the server encrypts its inputs itself.

### 8.3 TURN

When `turn` is on: `turn.request{match}` → `turn.credentials{re, urls, username, credential, ttl_s}`.
`ttl_s` MUST NOT exceed 600; `username` = `<expiry unix>:<16 random bytes, base64url>`, unique per
request and mapped by the server to (match, peer); `credential` = **standard, padded** base64 of
HMAC-SHA1(secret, username), as in the TURN REST convention (the only exception to §2's base64url). A
peer may ask once per 60 s. The TURN server MUST refuse to relay to loopback, private and link-local
addresses, and SHOULD end allocations when the match ends.

## 9. Input exchange

The game runs one simulation per device. Every tick each peer reads `input_bytes` of input for each of
its seats; peers exchange them so every device simulates the same inputs. TF.Net carries the bytes; the
game predicts, rolls back and simulates.

- **rollback**: a peer may run up to `max_prediction` ticks past its confirmed tick with guessed remote
  inputs, then rewinds and replays when the real ones arrive.
- **lockstep**: `max_prediction` = 0; a peer waits for every input of a tick.
- `delay`: an input read at tick *t* is the input of tick *t* + `delay`. Ticks below `delay` use `neutral`.
- **Confirmed tick**: the highest tick for which a peer holds every input of every seat.
- `neutral`: `input_bytes` bytes the game defines as "nothing pressed"; it is part of `input`, hence of the
  agreement.
- A peer MUST NOT read input for a tick more than `delay + max_prediction` (≤ 62) past its confirmed
  tick. Two peers' views of a third then differ by at most 124 ticks, so every peer keeps at least the
  last **128** ticks of every peer's inputs, its own included.

### 9.1 Datagrams (big-endian)

Every datagram starts with `version (1) = 1`, `type (1)`, `match_tag (4)` = the first 4 bytes of
SHA-256 of the UTF-8 `match` string, and `from (1)` = sender peer.

| type | body | rule |
| --- | --- | --- |
| `1` INPUT | `first_tick (4)`, `count (1)`, then `count` × (`seats × input_bytes`), seats in the sender's `peers[].seats` order | resend what is not acknowledged, oldest first, `count` ≤ 32 per datagram |
| `2` ACK | `tick (4)` | the highest tick up to which the sender holds **every** input of the receiver (contiguous); 0xFFFFFFFF = none yet |
| `3` STATE | `tick (4)`, `hash (8)` | the game's own hash of its state at confirmed tick `tick`; TF.Net only carries and compares it |
| `4` PING | `nonce (4)`, `sent_ms (4)` | answered by a PONG with the same body |
| `5` PONG | `nonce (4)`, `sent_ms (4)` | counts only if it echoes an outstanding PING |
| `6` QUIT | `reason (1)` | `1` leaving, `2` desync, `3` error; the sender stops sending |
| `7` GAME | | only over libp2p, for a game with its own input exchange (p2p.md §4.3) |

- The input object is valid only if one INPUT for one tick fits: 7 + 5 + `seats × input_bytes` + 21
  (relay header) ≤ 1200 bytes for every peer. A sender puts as many ticks in one INPUT as fit.
- A receiver drops a datagram whose `match_tag`, version, type or `from` is unknown, whose body length is
  wrong, whose `count` is 0 or above 32, or whose ticks are more than 128 past what it holds. A repeated
  input with equal bytes is ignored; one with different bytes for a held tick is a desync.
- `STATE` is sent every `state_every` ticks once that tick is confirmed. A peer whose own hash differs
  sends `match.desync{match, tick}` to the server and `QUIT(2)` to the peers.
- Ticks are 32-bit; a match MUST end before tick 2^31.

### 9.2 Interruption and drop

- A peer that hears nothing from another for 2 s shows it as **interrupted**; it keeps resending and
  simply cannot advance past the limit above. A peer that comes back (same link, a new relay ticket, or a
  resumed session, §4.3) catches up through the ordinary resend: nothing else is needed.
- After 15 s of silence from peer *p*, a peer sends `match.peer_silent{match, peer: p, held, inputs}`:
  `held` = the highest contiguous tick it holds from *p*, `inputs` = *p*'s inputs (base64url, ticks
  `held − 127 … held`, those ≥ 0) as they would appear in an INPUT body.
- The server **drops** *p* when every other device peer has reported it silent, or when *p*'s session is
  released (§4.3). It sends `match.drop{match, peer: p, from_tick, first_tick, inputs}`: `from_tick` =
  the highest reported `held` + 1, and `inputs` the reported inputs of the peer that held most (`first_tick`
  = their first tick). Every peer fills what it lacks from `inputs`; from `from_tick` on *p*'s seats read
  `neutral`. A peer that still lacks a tick before `from_tick` sends `match.reject{match, reason:"history"}`.
- If some peers report *p* and others do not within 15 s, the link is split: the server aborts the match
  (`match.abort{reason:"link"}`). A dropped peer cannot rejoin that match.

### 9.3 Spectators

A spectator joins with `lobby.spectate`; it receives `lobby.state`, `match.prepare` (`self: null`) and
`match.end`. Live input streams for spectators are not part of version 1.

## 10. End of match

Each device peer sends
`match.result{match, tick, outcome, places, state_hash}`:

- `tick`: the first confirmed tick at which the game decided the match;
- `outcome`: hashable JSON the game defines (who won, its own counts…); TF.Net only compares it;
- `places`: one `{seat, place}` per non-empty seat, sorted by seat, `place` = 1 for first, 2 for second…,
  equal places for a tie. It is the only thing a server needs to rate a match; TF.Net knows nothing else
  about the game's scoring;
- `state_hash`: the game's 8-byte hash (§9.1) at `tick`.

- The server compares canonical(`{tick, outcome, places, state_hash}`) of every device peer. It waits
  for all of them, at most 30 s after the first. When all agree it sends
  `match.end{match, outcome, places, rated}`; otherwise `match.end{match, disputed: true, rated: false}`.
- A match is **rated** only in a `rated` queue, when every device peer sent the same result, with no
  `match.desync` and no drop. Bot seats and guests are never rated, and never change a rating.
- **Agreement is not anti-cheat.** It stops one device from inventing a result, but any player can make a
  match disputed (a different result, none, or `match.desync`). A server MUST record disputes, desyncs and
  missing results per player, and SHOULD stop rating or matching players who cause them often.
- After `match.end` the lobby reopens with `ready` false.
- **Reports** (when `reports` is on): `match.go.report_token` is 24 random bytes for that device and match,
  valid 6 h, single use, the same after a resume. `POST https://<host>/tfnet/1/report` with
  `Authorization: Bearer <token>`, `Content-Type: application/octet-stream`, body ≤ `limits.report_bytes`:
  `204` stored, `401` bad or used token, `413` too large (the token stays usable). A report holds what
  the game chooses (logs, replay); see §13.

### 10.1 Replays the server asks for

Status: specified, not yet in the reference server nor in the C# library (nor is `input` in `lobby.list.result`).

A server with a non-empty `replays` MAY ask some or all device peers for the replay of the match that just
ended, by adding to their `match.end`:

```json
"replay": { "token": "…(24 bytes)", "formats": ["tfrep"], "max_bytes": 4194304, "expires_s": 600,
            "purpose": "checking a disputed result" }
```

- The client answers with `POST https://<host>/tfnet/1/replay?format=<one of formats>`, with the headers and
  status codes of a report; `415` means a format that was not asked for. The body is the replay file as the
  game wrote it: TF.Net does not look inside.
- **The player decides.** A client MUST NOT send a replay unless the player agreed, once for this server or
  for each match, after being shown `purpose` (1 to 100 characters, plain text). Refusing sends nothing.
- A server MUST NOT make play, rating or matchmaking depend on the answer, and MUST NOT read a missing replay
  as a sign of cheating. It treats replays as reports (§13), and a file from one peer as that peer's claim.

## 11. Leaderboard and profiles

`leaderboard.get{queue, offset, count ≤ 100}` → `leaderboard{re, queue, rows:[{rank, player_id, name,
rating, deviation, matches}]}`. `profile.get{player_id}` → `profile{re, player_id, name, ratings}`.
How ratings are computed is the server's own choice, named in `features.rating` (for example `glicko2`);
it is not part of the protocol.

## 12. Limits and timers

| what | value | when exceeded |
| --- | --- | --- |
| WebSocket frame | `limits.frame_bytes` (≥ 16 KiB) | `too_large`, frame dropped |
| messages per second per session | `limits.messages_per_second` (≥ 10), burst 2 s | `rate_limited`; close after 10 s over |
| `lobby.list`, `leaderboard.get` | 1 per 2 s per session | `rate_limited` |
| joining with a code | 5 tries per minute per session, 20 per lobby | `rate_limited` |
| `relay.open`, `turn.request` | 1 per 2 s / 1 per 60 s per session | `rate_limited` |
| relay datagram | 1200 bytes | dropped |
| relay rate | 1000 datagrams/s and 512 KiB/s per token | dropped |
| heartbeat | 3 × `heartbeat_s` silent | close |
| resume | `resume_s` | seats freed |
| `match.ready` | 10 s after `match.prepare` | `match.abort` |
| peer interrupted / silent report | 2 s / 15 s | §9.2 |
| results | 30 s after the first | `match.end` |

Servers MAY also cap per IP address or prefix, set well above the per-session limits so that a school,
a carrier NAT or a VPN is not locked out, and cap totals (sessions, lobbies, relay bandwidth) globally.

## 13. Security and privacy

- **What proves what.** The session secret proves the device; the player's P-256 signature proves the
  player; `welcome.proof` proves the server holds its card key. Lobby, match, peer and device IDs are
  never credentials.
- **IP addresses.** Direct links show each peer's address to the others; the relay and TURN do not.
- **The server is trusted** to relay honestly, draw seeds and compare results. Peers check what they can:
  the rules, the agreement, state hashes. Inputs are not encrypted (§8.2).
- **Results.** See §10: agreement prevents forgery, not disputes.
- **Stored data.** A server stores `player_id`, display name, ratings, match results, abuse counters and
  reports. Reports and replays may hold personal data: a server keeps them private to its operators, deletes them
  after `limits.report_days`, and SHOULD publish a privacy page (linked from its card's `contact`) that
  says how to have data deleted. A client SHOULD tell the player what a report contains and leave out
  addresses and secrets.
- **Logs.** Implementations SHOULD NOT log addresses, secrets, tokens or names.

## 14. Versioning

`tfnet` is an integer. Additions that old peers can ignore (new optional members, new features, new
error codes that old clients treat as generic failures) keep the version; anything else bumps it. A
server MAY speak several versions; it never puts devices of different versions in one lobby or match.
Server cards (`card/1`) and indexes (`index/1`) are versioned on their own.

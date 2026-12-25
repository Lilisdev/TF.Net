# TF.Net 1 — lobbies and matchmaking over libp2p

Status: **draft, the default way to meet**. Schemas (`schema/p2p-*.json`), examples and test vectors (`vectors/p2p.json`)
exist; **not implemented** in this repository. Key words as in [protocol.md](protocol.md).

The main protocol needs a TF.Net server: it lists lobbies, groups players, draws seeds and relays.
This profile lets devices **meet and play without a TF.Net server**, over [libp2p](https://libp2p.io):
public lobbies, invitations and unrated matchmaking. It still needs public libp2p nodes to start from
(§2.1): browsers cannot find each other out of nothing.

```text
 A (host) ── bootstrap nodes: topic members + relays ── B
    │  topic tfnet/1/<game>/lobbies: lobby.announce ──►  │
    │ ◄── stream /tfnet/1/lobby: hello, lobby.join ───── │   through a relay circuit
    │ ── lobby.state ──────────────────────────────────► │
    │ ◄─► stream /tfnet/1/peer: commit, reveal, signal ◄─► │   between every two peers
    │ ◄══ WebRTC data channel "tfnet": protocol.md §9 ══► │   direct
```

It gives no rating, no neutral referee, and no protection of IP addresses against other players (§7).

## 1. libp2p stack

Every device: Noise, Yamux, Identify, Ping, GossipSub v1.1 or later, and the Circuit Relay v2 client.

| dialer → target | how | status |
| --- | --- | --- |
| browser → browser | WebRTC (private-to-private), signalled through a relay | js-libp2p |
| browser → public desktop or node | secure WebSocket, WebRTC Direct or WebTransport | supported |
| browser → desktop behind NAT | WebRTC (private-to-private), only if the desktop runs js-libp2p (Node.js) | otherwise unsupported |
| desktop → desktop | QUIC or TCP, with hole punching where the library has it | supported |

- **Every device** MUST accept the streams of §3 and §4 over a relayed (limited) connection, and MUST be able to
  open them over one: it is the one way that any two devices share. They stay under 64 KiB per match.
- Browsers and desktops SHOULD also accept private-to-private WebRTC. It is not required: a browser has no WebRTC in
  a worker, where a game may keep its network code.
- A device that others cannot dial MUST hold a reservation on a relay.
- Relays cut a limited connection, often after two minutes. This is ordinary: the streams are opened again (§4.4).
- The game's own data channel (§4.3) is separate from these libp2p connections.
- **PeerId.** Each device has an Ed25519 key pair; its PeerId names the device here, not the player.
  Where this document compares or hashes a PeerId, it uses its multihash bytes; JSON uses the usual text form.

## 2. Meeting

### 2.1 Bootstrap nodes

A device takes addresses from its game's built-in list and from TF.Net servers whose capabilities have
`features.p2p` (§6).

- A bootstrap node MUST subscribe to the topics of the games it serves and forward their messages,
  MUST offer Circuit Relay v2, and SHOULD stay connected to at least two other nodes of the list. Without
  this the network splits and devices never see each other.
- A device MUST keep a direct connection to at least one topic member and SHOULD keep two, on different
  nodes. If it has none for 10 s, its UI says that no network was found rather than showing an empty list.

### 2.2 Topics

| topic | carries |
| --- | --- |
| `tfnet/1/<game>/lobbies` | public lobbies (§3.1) |
| `tfnet/1/<game>/queue/<queue>` | seeks (§5) |

`<game>` is `game.id`, which here MUST match `[a-z0-9-]{1,32}`; `<queue>` matches `[a-z0-9_-]{1,32}` and is
defined by the game, with its `players`, `rules` and `input`. GossipSub signing is `StrictSign`.

### 2.3 Topic messages

One UTF-8 JSON object, at most 2 KiB, with `type`, `peer` (the sender's PeerId) and `expires`.

| result | when |
| --- | --- |
| **reject** | bad signature, `peer` is not the signed `from`, over 2 KiB, not JSON, a known `type` with bad fields |
| **ignore** | expired, `expires` more than 60 s ahead, over the rate below, unknown `type` |

GossipSub charges a rejected message to the neighbour that forwarded it, not to its author, so only
faults that every honest node sees the same way are rejected. Unknown extra members are allowed. Clocks
may differ by 10 s.

- **Rate:** one message per `peer`, topic and 5 s, plus one `lobby.closed`. A sender groups its changes.
- **Storage:** at most 500 live entries per topic, and one lobby per PeerId.
- Bootstrap nodes MUST use GossipSub peer scoring and a message budget per neighbour, loose enough for a
  school or a carrier NAT behind one address. Identities are free: this bounds spam, it does not stop it.
- `player` is optional: `{player_id, key, sig}`, `sig` being the P-256 signature (protocol.md §4.2 form)
  over `"tfnet1/p2p-player\n" ‖ peer ‖ "\n" ‖ expires`, with `player_id` derived from `key`. Clients check it
  only for entries they show. A name is never proven by it.

### 2.4 Addresses

`addrs` holds at most 3 multiaddrs. In topic messages and invitations they MUST be relay-circuit addresses
unless the player chose to publish the device's own. Before dialing a received address a client MUST
check that it ends with the expected PeerId and apply the address rules of discovery.md §4; it tries at
most 3, for 10 s in total.

## 3. Lobbies

### 3.1 Public lobbies

```json
{ "type": "lobby.announce", "peer": "12D3KooW…", "expires": "2026-12-22T10:00:30Z",
  "lobby": "…(22 characters)", "revision": 4, "name": "LILI'S ROOM", "tfnet": 1,
  "game": { "id": "towerfall", "version": "…", "build": "…" }, "rules_hash": "…", "rules": { "…": "…" },
  "input": { "mode": "rollback", "tick_hz": 240 },
  "seats_used": 1, "seats": 4, "addrs": [ "/dns4/relay.example/tcp/443/wss/p2p/…/p2p-circuit/webrtc/p2p/12D3KooW…" ] }
```

- Sent every 10 s with `expires` 30 s ahead. `rules` is left out when its canonical form exceeds 512 bytes;
  the client then reads it in the lobby.
- An empty `addrs` means that the lobby was found here but cannot be joined over libp2p. Clients leave it out, or show
  it as such.
- `input` holds `mode` and `tick_hz` of the lobby's network rules (protocol.md §9), so that a list can show them.
- A client MUST show for each entry that it was found over libp2p, its rules and its `input`.
- Clients keep the highest `revision` per `(peer, lobby)` until it expires.
- `lobby.closed{peer, expires, lobby, revision}` removes the lobby; clients remember it for 70 s, so that a
  late announcement cannot bring it back.

### 3.2 Private lobbies

Never announced. The host shares an invitation: `{v: 1, peer, addrs, lobby, code, game, expires}` as
base64url JSON in the fragment of the game page (`https://<page>/#tfnet-p2p=…`), which browsers do not send
to the web server. Joining needs `lobby` and `code`; a wrong one of either is answered `not_found`. Tries are
limited per PeerId as in protocol.md §12, 20 per lobby in all; the host may then draw a new code.

A code alone does not lead to the host: nothing maps codes to devices, and a topic that did would let anyone try them
all. A client that lets its player type a code says that the invitation is needed.

### 3.3 The lobby stream

The guest opens a stream `/tfnet/1/lobby` to the host. Messages are JSON, each preceded by its length as an
unsigned varint, at most 16 KiB.

1. The device that opened the stream: `hello{tfnet, game, addrs, nonce, resume?}`, `tfnet` being the list of versions it
   speaks (protocol.md §4.1) and `nonce` 16 bytes: those of its seek if it has one. The other: `welcome{tfnet, challenge}`
   with the version it picked and 32 bytes, or `error` with `version_unsupported` or `game_unsupported`, then it closes.
   libp2p has already proven both PeerIds. `resume` is for a stream that was cut (§4.4).
2. Optional: `identify` as in protocol.md §4.2, signing
   `"tfnet1/p2p-identify\n" ‖ host PeerId ‖ device PeerId ‖ challenge`.
3. Then the messages of protocol.md §5, the **host answering in the server's place** and applying the same
   rights. Requests that need a server (`queue.*`, `relay.open`, `turn.request`, `leaderboard.get`,
   `profile.get`) get `feature_off`; a server bot gets `not_found`. Device bots work as usual.

In an ordinary lobby (not a queue's, §5):

- a public lobby has no `code`, and `lobby.join` needs none; a lobby that takes nobody answers `lobby_full`;
- a player who joins is not ready, unless `lobby.join` says `ready: true`;
- the host starts the first match when its player asks for it and every seat is ready: there is no `match.start` on the
  wire, `match.prepare` is the first that a guest hears of it;
- when `rules` change, a guest checks the new `rules_hash` and that `input` is one it can play before it is ready again;
- a device that was kicked is answered `not_allowed`.

A guest whose stream is closed and not opened again within 30 s is removed, except during a match while its peer link
works. A stream whose device no longer answers (libp2p Ping every 10 s) counts as closed. When the host leaves, the
lobby closes.

## 4. Match

### 4.1 Drawing the seed together

1. The host draws `match`, freezes the lobby and sends `match.prepare` (protocol.md §7) with `seed: null`,
   `link: {relay: false, direct: true}`, a `peer_id` in each entry of `peers`, and `addrs: {"<peer>": […]}`
   beside them. The host is `d1` and peer 0. Each peer checks the message as in protocol.md §7, that its own entry is
   right, and that `match` is new to it; if not, it sends `match.reject`.
2. Every two peers open a stream `/tfnet/1/peer` (lower `peer` number dials), framed like §3.3.
3. Each peer draws 32 random bytes `r` and sends every other peer `match.commit{match, c}`, with
   `c = SHA-256("tfnet1/commit\n" ‖ match ‖ peer_id ‖ r)`. Equal commits are refused.
4. A peer that holds every commit sends `match.reveal{match, r}` to all, at once, without waiting for other
   reveals. Every reveal is checked against its commit.
5. `seed` = the first 8 bytes, big-endian, of SHA-256(`"tfnet1/seed\n"` ‖ every `r` in `peer` order).
6. `agreement` is computed as in protocol.md §7 with that seed (a decimal string); `peer_id`, in text form, **is** part
   of `peers`, `addrs` is not. Each peer sends `match.ready` to the host, whose `match.go{match, agreements}` carries
   every peer's `agreement` in `peer` order. A peer starts only if all equal its own.

Each step has 10 s, counted by each peer from its previous step. On a failure the host sends
`match.abort{match, reason: "seed"}`. Commits and reveals travel directly, so every peer knows who was
missing: clients show it, do not restart by themselves, and skip that PeerId (and proven `player_id`) for
5 minutes. A device keeps its PeerId that long after a failure, or skipping would mean nothing between honest devices.

A device whose player is no longer ready when `match.prepare` comes (the two messages crossed) answers
`match.reject{reason: "invalid"}`. The host aborts with reason `reject`, the lobby reopens, and this is not a failure in
the sense above.

### 4.2 During and after the match

The host also does the server's part of protocol.md §9.2 and §10: `match.peer_silent`, `match.drop`,
`match.desync`, `match.result` (which peers MUST send) and `match.end`, always with `rated: false`. The lobby
then reopens with every `ready` false; its next match starts when all are ready again, without `match.start`.

- Nothing here is rated, so a game that does not know them MAY leave `tick` and `state_hash` out of `match.result`. The
  host compares the members that every peer sent.
- If the peer links are not open 15 s after `match.go`, the match aborts with reason `link`.
- **Two devices.** When the link of a two-device match is lost, nobody can tell whose fault it is, and the host is a
  party. It MUST NOT send `match.drop`: if the link is not made again in time (§4.4), the match aborts with reason
  `link` and has no result.
- **Host silent.** If neither the lobby stream nor the peer link brings anything from the host for 15 s, each remaining
  peer ends the match locally with reason `link`. It MAY wait up to 30 s while it tries to make the link again.
- **Leaving.** A guest sends `lobby.leave`. The host sends `match.abort{reason: "left"}`, then
  `lobby.left{reason: "closed"}`. What leaving by choice means for the score is the game's to say.
- **Giving up.** A device that cannot go on, without its player's choice, says so first: a guest sends
  `match.reject{reason: "invalid"}` before `lobby.leave`, the host any other reason of `match.abort`. Such a match has
  no result. A lobby that closes without a word on its match gives none either.

### 4.3 Peer link

Direct WebRTC, as in protocol.md §8.1, signalled on `/tfnet/1/peer` after `match.go` by `signal{match, data}`, where
`data` is `{"type": "offer"|"answer", "sdp": "…"}` or `{"candidate": …}` (the browser's `RTCIceCandidateInit`, `null`
at the end). The lower `peer` creates the `tfnet` channel in-band. STUN servers come from the game's own
configuration, and TURN too if it has any; there is no relay fallback.

- A new `offer` replaces the link before it, if any: the candidates that follow it on the stream are its own.
- The link MAY stay open from one match of the lobby to the next. The first bytes of each datagram say which match it
  is for (`match_tag`); a datagram for another match is dropped, but shows that the link works.
- Each side sends a `PING` at least every 3 s, answers those it gets, and takes a link that brings nothing for 7 to 15 s
  for lost.

**A game with its own input exchange.** Some games already have one, with packets of their own. Such a game says
`"exchange": "game"` in `input`, hence in the agreement, and sends no `INPUT`, `ACK` or `STATE`. Its packets travel in:

| type | body | rule |
| --- | --- | --- |
| `7` GAME | `stream (1)`, then the game's bytes | opaque; what each `stream` means is the game's to define |

A datagram SHOULD stay within 1200 bytes and MUST NOT exceed 16 KiB. The other members of `input` keep their
constraints and describe the game's exchange. A device that does not know the exchange of a game MUST NOT join it.

### 4.4 What was cut is opened again

**The lobby stream.** The guest opens a new `/tfnet/1/lobby` stream and sends `hello` with `resume: <lobby>`, whichever
side opened the first one. The host answers `welcome` if this very PeerId has a seat there, else `not_found`. The PeerId
is the proof: no secret is needed. The new stream replaces the old one. The host then sends the current `lobby.state`
and, for a match under way, `match.prepare` and, once sent, `match.go`; if a match has just ended or was
refused, its `match.end` or `match.abort`. The guest sends again what may be lost: its `seat.update` if the state does
not show it, its `match.ready` or `match.reject`, its `match.result`.

**The peer stream.** The lower `peer` opens a new one while the match lasts. During §4.1 each side then sends again its
commit and, if already sent, its reveal.

A message that repeats an earlier one word for word is ignored; a different one in its place is a fault, as in §4.1.

**The peer link.** The lower `peer` sends a new `offer`. The other one asks for it with `signal{match, data: null}`.
The match stands still meanwhile. A device waits for at most 30 s each time, and SHOULD limit how often and how long in all
one match may wait.

## 5. Matchmaking (unrated)

```json
{ "type": "seek", "peer": "12D3KooW…", "expires": "…", "tfnet": 1, "game": { "…": "…" },
  "rules_hash": "…", "players": 1, "level": 1080, "nonce": "…(16 bytes)", "addrs": [ "…" ] }
```

Sent every 10 s while searching. Two seeks **fit** when `tfnet`, `game` and `rules_hash` are equal and the
sum of `players` does not exceed the queue's size. `level` is a self-declared hint: closer is preferred.

- **Who proposes.** The device with the lower SHA-256(`nonce` ‖ PeerId); `nonce` is new for each search, so the
  host role changes between honest devices. After 15 s without a proposal the other one MAY propose.
- **One reservation.** A device holds at most one proposal, sent **or** received. Meanwhile it answers
  `busy`. If two proposals cross, the lower hash's one stands. A proposal lapses after 5 s; the device then
  waits a random 0 to 2 s.
- **Proposal.** On `/tfnet/1/lobby`, after `hello`:
  `match.propose{queue, lobby, code, rules, input, players}`, `code` as in protocol.md §5.1. The receiver checks
  `rules` against its `rules_hash` and `input` against the queue, then sends `lobby.join` on the same stream. The
  proposer is the host and answers `lobby.state` (`visibility: "private"`): the two are now in the lobby.
- **Ready.** Joining a queue lobby counts as `ready`, unless a player of `lobby.join` says `ready: false`: a game may let
  its players choose a character once they know whom they meet. The host's own seats MAY start so too. Each such seat is
  made ready with `seat.update` (the host's, by a new `lobby.state`), and the host sends `match.prepare` once all are.
- **More than two.** A lobby that is not full keeps seeking, with `players` = its total. Two such lobbies may
  merge: the accepting host sends its guests `lobby.left{reason: "closed", next: {peer, addrs, lobby, code}}`.
  A lobby still not full after 30 s releases everyone, who seek again.

## 6. Servers that help

A TF.Net server MAY run a bootstrap node and say so in its capabilities document:

```json
"features": { "p2p": { "peer_id": "12D3KooW…", "games": ["towerfall"],
                        "addrs": ["/dns4/play.example/tcp/443/wss/p2p/12D3KooW…"] } }
```

The node follows §2.1 and caps reservations and relayed bytes per peer. It hosts no lobby and draws no
seed. Relayed streams are encrypted end to end: it sees who talks to whom, not what they say.

## 7. Security and privacy

- **Addresses.** Bootstrap nodes and relays see a device's IP address, and so do the players it plays with.
  Clients MUST say so before the first use. Hiding it from players needs TURN for the game channel **and**
  for libp2p's own WebRTC connections (`iceTransportPolicy: "relay"`).
- **Seed.** Nobody can choose the seed, but the last to reveal can compute it first and abort if it does
  not suit them. §4.1 makes this visible and slow; it does not prevent it, since a new PeerId is free.
- **Host.** It can close, refuse or stall a match, not change its rules or seed unnoticed. With no rating
  there is little to win; this is why rated play stays on servers.
- Implementations SHOULD NOT log addresses with PeerIds, nor invitations.

## 8. Versioning

Topics and stream names carry the version. Additions that old devices can ignore keep it.

## 9. What is not shown yet

- A trial of two browsers behind different NATs.
- An implementation of lobbies (§3) and of queues of more than two devices (§5).

Libraries, December 2026: js-libp2p has every transport of §1 and GossipSub (`@libp2p/gossipsub`,
formerly `@chainsafe/libp2p-gossipsub`). In rust-libp2p, browser-to-browser WebRTC is still an open pull
request. dotnet-libp2p has TCP, QUIC, WebSocket and GossipSub; its WebRTC Direct and Circuit Relay are
unfinished, so a .NET desktop game cannot use this profile alone yet.

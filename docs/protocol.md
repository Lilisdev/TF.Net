# TF.Net protocol specification (v0)

This document specifies the v0 network protocol of a TowerFall netplay **client** (a game peer), the
**matchmaking server** (`/ws`), the **signaling** endpoints (`/room`, `/ping_measurement`), the **relay**
(`/relay/...` and UDP) and the peer-to-peer channel between clients (GGRS datagrams). It also specifies the
client behaviour that the protocol depends on (lobby mods, checksums, match reports, input delay).

The specification describes the protocol as deployed: it adds no message, field, hash, handshake or state
machine. Implementations depend on it and carry their own conformance tests against `protocol/` (§14).

Words: "client" = a game peer that speaks `/ws`, signaling, relay and GGRS. "Server" = a matchmaking
server (it also serves signaling, the relay and `/report`). "Extended server" = a server that implements
the extensions marked **Extension** below; "base-only server" = a server that implements the ranked
messages of §4 and none of the extensions. MUST / SHOULD / MAY have their usual meaning.

Contents:
0. Principles: one shared definition, rules
1. Layers
2. Connection, identity, keep-alive, version (`/ws`)
3. Lobbies
4. Matchmaking: Quick Play, Ranked, ratings
5. WebRTC signaling and ping measurement
6. Server relay (UDP and WebSocket control)
7. Match lifecycle, end-of-match votes, reports
8. Peer ↔ peer: GGRS
9. Client behaviour: lobby mods, desync-risk mods, game files, GGRS checksum and desync, match report,
   netplay settings, input flags
14. Conformance
15. Running this repository's checks

(Sections 10-13 are not used.)

---

## 0. Principles

### 0.1 One shared definition (`tfnet-protocol`)

Every server and every client is checked against **one** description of the protocol. That description
is a folder, `protocol/`:

```
protocol/
  schema/v0/                 JSON Schema 2020-12 of the v0 wire format
    client.json              client -> server messages on /ws
    server.json              server -> client messages on /ws
    lobby.json               Lobby, Player, GameData, CustomMod, Series, SkinChunk, SeatStats
    signaling-request.json, signaling-event.json   matchbox signaling (/room, /ping_measurement)
    relay-event.json         relay control events (/relay/room)
    relay-udp.json           relay UDP datagrams, as test vectors
  examples/v0/               one JSON file per message case, plus examples/manifest.json
  conformance/validate_examples.py   checks every example against its schema
  vectors/v0/                game-state test vectors: the captured bytes (.bin) and their checksum (.json)
  conformance/check_vectors.py       checks each vector's size and SHA-256 (§9.5)
```

`examples/manifest.json` (format `tfnet-protocol examples manifest 2`) lists every example with these keys:

| key | meaning |
|---|---|
| `file` | path under `examples/` |
| `message` | the message tag (or event / datagram name) |
| `direction` | `client` (C→S on `/ws`), `server` (S→C on `/ws`), `signaling-request`, `signaling-event`, `relay-event`, `relay-udp`; it selects the schema |
| `version` | always `v0` |
| `servers` | absent: every server. `extended`: only extended servers know this message (an **Extension** of §3-4). `base-only`: only base-only servers know it (the ranked messages of §4); an extended server does not |
| `parse` | how a server implementation must treat the example (below) |
| `note` | optional, why the example looks the way it does |

`parse` values:

| value | a server must |
|---|---|
| `client` | parse it as a client message (`/ws`, C→S) |
| `client-unknown` | **not** parse it as a client message: it is unknown to that server, logged and ignored (§0.2 rule 2) |
| `server` | parse it as a server message **and serialize it back to the same JSON** |
| `none` (server direction) | not parse it as a server message: base-only servers send it, an extended server never does |
| `signaling-request`, `signaling-event` | parse it as a matchbox_protocol request / event and write it back unchanged |
| `relay-event` | parse it as a relay control event and write it back unchanged |
| `relay-udp` | decode the datagram bytes and encode them back unchanged |

A client implementation checks the `client` and `server` examples against its own message types: every
message it sends must be read and written back unchanged, apart from members it does not know (rule 3) and
members it writes with a default value (§3, Lobby object).

**Checking, not generation.** The wire format belongs to the implementations. TF.Net does not generate or
replace their types; it checks them. A message type without an example, or a field mismatch in a round
trip, fails the implementation's conformance test.

**Where it lives.** Here; a server MAY keep a copy pinned by commit. Such a copy must be byte-identical
(`diff -r` empty).

### 0.2 Rules

1. **Encoding.** On `/ws`, one WebSocket text frame carries one JSON message, encoded as an externally
   tagged enum, `{"MessageName": {fields}}`. Message fields are snake_case. `Lobby` and its children are
   PascalCase. A message without fields is written `{}` or `[]` (servers write `{}`; clients may write
   `[]`, see 2.4), and every implementation MUST accept both.
2. **Unknown messages are ignored.** A server logs `Error receiving message` and continues. A client
   ignores tags it does not dispatch on.
3. **Unknown fields are ignored** on both sides: an implementation skips members it does not know, without
   error. A client that drops such members when it writes a lobby back is conforming.
4. **New fields are optional.** A new field is read with a default value when absent. It never changes the
   meaning of an existing field.

---

## 1. Layers

```
 Client (game peer) ..... UI, /ws session, GGRS session, state capture, /report upload
                          │ speaks
 Wire format ............ /ws JSON, matchbox signaling, relay control + UDP, GGRS datagrams, /report
                          │ specified by
 TF.Net ................. docs/protocol.md + protocol/ (schemas, examples, manifest)
                          + src/TF.Net: BCL-only C# records of the v0 lobby model and /ws bodies
 Servers ................ /ws, signaling, relay, /report; checked against the same examples
```

TF.Net computes no state, runs no rollback, sends nothing and changes no behaviour. It describes.

---

## 2. Connection, identity, keep-alive, version: `GET /ws?version=X.Y.Z`

Transport: WebSocket, JSON text frames. A client connects to `{server}/ws?version={client version}`. A
browser client goes through its page's WebSocket bridge.

Every HTTP route refuses a request that has an `Origin` header with **403**. This is why browsers reach a
server only through a page bridge or a server with an allowed origin.

| Order | Direction | Message | Notes |
|---|---|---|---|
| 0 | C→S | HTTP upgrade `?version=` | missing version while a minimum is set → **426**; older → upgrade, then `UpdateRequired` + close. Draining server → **404**. Same IP already connected → closed at once. |
| 1 | S→C | `UpdateRequired{version}` | only for outdated clients ([example](../protocol/examples/v0/server/UpdateRequired.json)) |
| 2 | C→S | `Identify{player_id,name}` | `player_id` ∈ `steam:…`, `local:…`, `hf:NAME#secret6` (≤ 64 chars); otherwise refused in the log only, and the client stays unidentified ([example](../protocol/examples/v0/client/Identify.json)) |
| every 3 s | S→C | `KeepAlive{}` | keep-alive interval 3 s ([example](../protocol/examples/v0/server/KeepAlive.json)) |
| reply | C→S | `KeepAlive{}` | a client echoes the frame unchanged (so `{}`); 6 missed → `timeout` disconnect ([example](../protocol/examples/v0/client/KeepAlive.json)) |
| any | S→C | `Notice{text}` | server drain/update, shown as a notification ([example](../protocol/examples/v0/server/Notice.json)) |

On disconnect, the server removes the client from queues and lobbies. A keep-alive `timeout` counts as
a disconnection (ranked loss rules), and a clean close as leaving.

### 2.4 Empty messages

A client MAY write a field-less message as **`[]`**: `{"GetLobbies":[]}`, `{"StartLobbyChoice":[]}`,
and so on. A server MUST accept it. (A serde server accepts it when it parses from the frame bytes,
`serde_json::from_slice`, which reads a struct variant from a JSON sequence; `serde_json::from_value`
refuses it, so a conformance test must parse examples from the frame bytes.) The schema allows `{}` and
`[]` for every field-less message.

A client is not required to read a `{}` body into a message type. It MUST dispatch the field-less server
messages (`KeepAlive`, `StartLobby`, `RematchLobby`, `ArcherSelectLobby`, `SeriesLobby`, `RankedReady`)
on their tag only. **Rule:** a server must never give a field-less message a body that a client would
have to deserialize. See §14.

---

## 3. Lobbies (on `/ws`)

| Message | Dir | Fields | Answer / effect | Examples |
|---|---|---|---|---|
| `GetLobbies` | C→S | — | `GetLobbiesResponse{lobbies}` (visible lobbies only) | [c](../protocol/examples/v0/client/GetLobbies.json) [s](../protocol/examples/v0/server/GetLobbiesResponse.json) |
| `CreateLobby` | C→S | `lobby: Lobby`, `local_players` (default 1) | leaves queues and stale lobbies, then `CreateLobbyResponse{success,message,lobby}` | [c](../protocol/examples/v0/client/CreateLobby.json) [ok](../protocol/examples/v0/server/CreateLobbyResponse.json) [refused](../protocol/examples/v0/server/CreateLobbyResponse-refused.json) |
| `JoinLobby` | C→S | `room_id`, `name`, `is_player`, `local_players` | `JoinLobbyResponse{success,message,room_peer_id,lobby}`, then `LobbyUpdate` to all; a spectator also triggers `SpectatorJoined` to the host | [c](../protocol/examples/v0/client/JoinLobby.json) [ok](../protocol/examples/v0/server/JoinLobbyResponse.json) [full](../protocol/examples/v0/server/JoinLobbyResponse-full.json) |
| `JoinPrivate` | C→S | `code` (5 chars from `ABCDEFGHJKLMNPQRSTUVWXYZ23456789`), `name`, `is_player`, `local_players` | `PrivateJoinResult{…}` (same fields); 3 s cooldown between attempts | [c](../protocol/examples/v0/client/JoinPrivate.json) [ok](../protocol/examples/v0/server/PrivateJoinResult.json) [bad code](../protocol/examples/v0/server/PrivateJoinResult-invalid.json) |
| `UpdatePlayer` | C→S | `player: Player` | `LobbyUpdate` to all; may start a series game | [c](../protocol/examples/v0/client/UpdatePlayer.json) |
| `UpdateLobbySettings` | C→S | `max_players`, `game_data`, `mods: [CustomMod]` | host only; `LobbyUpdate` | [c](../protocol/examples/v0/client/UpdateLobbySettings.json) |
| `LeaveLobby` | C→S | `link_lost` (default false) | `LeaveLobbyResponse{success,message}`; `link_lost` = game link lost | [c](../protocol/examples/v0/client/LeaveLobby.json) [link lost](../protocol/examples/v0/client/LeaveLobby-link-lost.json) [s](../protocol/examples/v0/server/LeaveLobbyResponse.json) |
| `LobbyUpdate` | S→C | `lobby` | full lobby after every change | [s](../protocol/examples/v0/server/LobbyUpdate.json) [series](../protocol/examples/v0/server/LobbyUpdate-series.json) [votes](../protocol/examples/v0/server/LobbyUpdate-end-game-votes.json) |
| `KickedFromLobby` | S→C | `reason` | texts: `"The lobby leader removed you from the lobby"`, `"The lobby leader left"`, `"Connection failed, check your firewall"`, `"Server updated, try again"` | [s](../protocol/examples/v0/server/KickedFromLobby.json) |
| `SpectatorJoined` | S→C | `room_peer_id` | to the host, which adds the late spectator to its session | [s](../protocol/examples/v0/server/SpectatorJoined.json) |
| `SkinChunk` | C→S / S→C | `chunk{bundle_id,custom_archer_id,chunk_index,chunk_count,data(base64)}`, S→C adds `from` | relayed to the lobby, size-limited | [c](../protocol/examples/v0/client/SkinChunk.json) [s](../protocol/examples/v0/server/SkinChunk.json) |

**Extension: host controls (extended servers only; manifest `servers: extended`).** Each one answers with
a `LobbyUpdate`, or logs a refusal and sends nothing back. A server without the extension ignores them
(§0.2 rule 2).

| Message | Fields | Refusals (log text) | Example |
|---|---|---|---|
| `SetHostEditing` | `editing` | "Only the host can do that", "Ranked lobbies can't change" | [c](../protocol/examples/v0/client/SetHostEditing.json) |
| `SetSeatClosed` | `seat`, `closed` | + "Lobby already started", "No seat N", "Seat N is taken" | [c](../protocol/examples/v0/client/SetSeatClosed.json) |
| `KickSeat` | `seat` | + "The host can't kick itself" | [c](../protocol/examples/v0/client/KickSeat.json) |
| `GiveCrown` | `seat` | + "Already the host", "No main player on that device" | [c](../protocol/examples/v0/client/GiveCrown.json) |
| `SetVisibility` | `visibility` ∈ `public`/`private`/`off` | "This lobby's visibility can't change", "Unknown visibility X" | [c](../protocol/examples/v0/client/SetVisibility.json) |
| `SetJoinCode` | `code?` (absent = new random code) | "Codes use 5 letters or digits, without I, O, 0 or 1", "That code is taken", "This lobby has no code" | [new](../protocol/examples/v0/client/SetJoinCode-new.json) [given](../protocol/examples/v0/client/SetJoinCode-given.json) |
| `AddBot` / `RemoveBot` | `seat` | "No seat left for a bot", seat errors | [add](../protocol/examples/v0/client/AddBot.json) [remove](../protocol/examples/v0/client/RemoveBot.json) |

**Lobby object.** The schema is `protocol/schema/v0/lobby.json`. Servers and clients write a few members
differently; both forms are part of v0, every implementation accepts both, and the examples test them:
- `JoinCode`: servers send `null` when there is no code; clients write `""`.
- `EndGameChoice`: servers send `null` before the first match; clients write `[]`.
- `MissingVariants` is written by clients only (computed client-side, §9.1). Clients write it back;
  servers ignore it.
- `RankedSeats[].Bot` is sent by extended servers; clients may drop it.
  `RankedSeats[].FavoriteArcher` may be written by clients (`null`); servers ignore it.
- `Mods: [CustomMod{Name, Data}]`. Entries in use: `Teuria.WiderSet {IsWide, Version}`, one entry
  `{Version}` per owner of a custom variant in use (§9.1), and, written by extended clients,
  `Hyperfold.Netplay {Ticks, Forecast, Delay}` (§9.6). What clients do with these entries: §9.1.

---

## 4. Matchmaking: Quick Play, Ranked, ratings

| Message | Dir | Fields | Notes | Examples |
|---|---|---|---|---|
| `EnterQuickPlay` | C→S | `name`, `is_wide`, `local_players`; **Extension** (extended servers): `opponents` (`humans` default, `bots`, `any`, `bot:R` with R ∈ 1200/1500/1800) | a client without the extension omits `opponents`; a server without it ignores the field | [base](../protocol/examples/v0/client/EnterQuickPlay.json) [extended](../protocol/examples/v0/client/EnterQuickPlay-opponents.json) |
| `QuickPlayStatus` | S→C | `queued`, `searching_standard`, `searching_wide`, `message` | answer to enter/exit; `queued:false` + `message` = refusal | [ok](../protocol/examples/v0/server/QuickPlayStatus.json) [refused](../protocol/examples/v0/server/QuickPlayStatus-refused.json) |
| `QuickPlayMatchFound` | S→C | `lobby`, `room_peer_id` | to both paired players, or at once for bots; the bot = a `Player` named `BOT` with the host's `RoomPeerId` and next `LocalIndex` | [bot](../protocol/examples/v0/server/QuickPlayMatchFound-bot.json) |
| `ExitQuickPlay` | C→S | — | answered with `QuickPlayStatus{queued:false}` | [c](../protocol/examples/v0/client/ExitQuickPlay.json) |
| `EnterRanked` / `ExitRanked` | C→S | `name`, `is_wide` | an extended server always answers `RankedStatus{queued:false, message:"RANKED IS NOT AVAILABLE ON THIS SERVER"}` | [enter](../protocol/examples/v0/client/EnterRanked.json) [exit](../protocol/examples/v0/client/ExitRanked.json) [s](../protocol/examples/v0/server/RankedStatus-unavailable.json) |
| `RankedMatchFound`, `RankedReady` | S→C | `lobby`, `room_peer_id` / — | sent by base-only servers only; extended servers can parse them but never send them | [s](../protocol/examples/v0/server/RankedMatchFound.json) [ready](../protocol/examples/v0/server/RankedReady.json) |
| `RankedAccept`, `RankedNoContestOffer`, `RankedNoContestAccept`, `RankedPingReport{rtt,spike,loss_percent,samples}` | C→S | | **base-only servers only**: unknown to extended servers, so ignored (`parse: client-unknown`) | [accept](../protocol/examples/v0/client/RankedAccept.json) [offer](../protocol/examples/v0/client/RankedNoContestOffer.json) [no-contest accept](../protocol/examples/v0/client/RankedNoContestAccept.json) [ping](../protocol/examples/v0/client/RankedPingReport.json) |
| `RankedConfirm{seconds,is_decline_free}`, `RankedNoContestOffered{seconds}` | S→C | | **base-only servers only**: extended servers have no such message (`parse: none`) | [s](../protocol/examples/v0/server/RankedConfirm.json) [no contest](../protocol/examples/v0/server/RankedNoContestOffered.json) |
| `GetLeaderboard` → `Leaderboard{entries,own,around,total}` | C→S/S→C | entry `{rank,name,rating,matches,provisional}` | 2 s cooldown; clients may drop `provisional` | [c](../protocol/examples/v0/client/GetLeaderboard.json) [s](../protocol/examples/v0/server/Leaderboard.json) |
| `GetPlayerProfile{rank?}` → `PlayerProfile{rank,profile}` | C→S/S→C | profile members flattened into `profile` | 250 ms cooldown; `profile:null` if unidentified; clients may drop `provisional`, `matches` | [c](../protocol/examples/v0/client/GetPlayerProfile.json) [rank](../protocol/examples/v0/client/GetPlayerProfile-rank.json) [s](../protocol/examples/v0/server/PlayerProfile.json) [unidentified](../protocol/examples/v0/server/PlayerProfile-unidentified.json) |

Ratings (extended servers): Glicko-2, tau 0.5, start 1500/350/0.06, provisional below 10 rated matches;
only `QuickPlay` lobbies whose `MatchEnded` reports agree are rated. On the wire they appear as
`Lobby.RankedSeats[{Seat,Rating,Provisional,Delta,Bot}]`, filled just before `StartLobby` and after a rated
result.

---

## 5. WebRTC signaling and ping measurement

| Endpoint | Purpose |
|---|---|
| `GET /room/:room_id?peer=<uuid>&next=<n>` | matchbox signaling for the match session |
| `GET /ping_measurement/:room_id?peer=<uuid>` | separate signaling room used only to measure ping between lobby members before the match |

Admission: `peer` must be the `room_peer_id` that the server gave this client for this room. Otherwise
the response is **404**. A peer whose matchmaking client leaves the room is disconnected within 3 s.

Messages follow `matchbox_protocol` 0.15 with JSON (`JsonPeerRequest` / `JsonPeerEvent`):

| Dir | Message | Example |
|---|---|---|
| C→S | `"KeepAlive"` (a bare JSON string) | [ex](../protocol/examples/v0/signaling/request-KeepAlive.json) |
| C→S | `{"Signal":{"receiver":uuid,"data":…}}`, where `data` is opaque to the server; matchbox_socket and `matchbox.js` use `{"Offer":sdp}`, `{"Answer":sdp}`, `{"IceCandidate":json-string or "null"}` | [offer](../protocol/examples/v0/signaling/request-Signal-offer.json) [ice](../protocol/examples/v0/signaling/request-Signal-ice.json) |
| S→C | `{"IdAssigned":uuid}` (first event, = the requested `peer`) | [ex](../protocol/examples/v0/signaling/event-IdAssigned.json) |
| S→C | `{"NewPeer":uuid}` (to peers already in the room: they become offerers) | [ex](../protocol/examples/v0/signaling/event-NewPeer.json) |
| S→C | `{"PeerLeft":uuid}` | [ex](../protocol/examples/v0/signaling/event-PeerLeft.json) |
| S→C | `{"Signal":{"sender":uuid,"data":…}}` | [ex](../protocol/examples/v0/signaling/event-Signal-answer.json) |

A signal to an unknown receiver is dropped with a log entry. After signaling, `PeerMeasured
{room_peer_id}` (C→S on `/ws`, [example](../protocol/examples/v0/client/PeerMeasured.json)) tells the
server that a peer pair was reached (connectivity check).

ICE servers: desktop clients use matchbox_socket defaults. Browser clients use `matchbox.js`, with Google
STUN by default and the page's own TURN server when the matchmaking host is the page's own host. The data
channel is `id 0`, `matchbox_socket_0`, negotiated, unordered, and has no retransmits.

---

## 6. Server relay

Used when two peers cannot reach each other directly. The server decides (`Lobby.RelayedPairs`,
`Lobby.IsCheckingConnections`).

**Control: `GET /relay/room/:room_id?peer=<uuid>`** (also `/relay/ping_measurement/:room_id`).
Admission is the same as for signaling, and the response is 404 when the relay is disabled.
Server → client events are JSON text:

| Event | Meaning | Example |
|---|---|---|
| `Welcome{token:u64, udp_port}` | your secret relay token and the UDP port to use | [ex](../protocol/examples/v0/relay/event-Welcome.json) |
| `UdpConfirmed{}` | the server received your UDP HELLO | [ex](../protocol/examples/v0/relay/event-UdpConfirmed.json) |
| `PeerConnected{peer, id:u8}` | `peer` is reachable through the relay as destination `id` | [ex](../protocol/examples/v0/relay/event-PeerConnected.json) |
| `PeerDisconnected{peer}` | | [ex](../protocol/examples/v0/relay/event-PeerDisconnected.json) |
| `SpectatorsFull{}` | refusal: the room already has 2 relayed spectators (the maximum), and the socket closes | [ex](../protocol/examples/v0/relay/event-SpectatorsFull.json) |

**Data: UDP** on `udp_port` (default 4537), binary format:

| Datagram | Bytes | Example |
|---|---|---|
| client → relay HELLO | `[0x01][token u64 LE]` | [ex](../protocol/examples/v0/relay/udp-hello.json) |
| client → relay GAME | `[0x02][token u64 LE][dst u8][payload…]` | [ex](../protocol/examples/v0/relay/udp-game-upstream.json) |
| relay → client GAME | `[0x02][src u8][payload…]` | [ex](../protocol/examples/v0/relay/udp-game-downstream.json) |
| relay → relay PORT_CHECK | `[0x03][check id u64 LE][port u16 LE]` | (internal: public port detection) |

A relay counts drops by reason (`Malformed`, `UnknownToken`, `RateLimited`, `NoDestination`,
`SendFailed`). The payload is a GGRS datagram, opaque to the relay.

**Browsers.** A page cannot send UDP, so browsers use WebRTC with a TURN server. A relay that is UDP-only
cannot serve browsers.

---

## 7. Match lifecycle, end-of-match votes, reports

Order:

```
host: StartLobbyChoice ──► server: checks (host, ≥2 devices, connections checked, series)
                           ──► LobbyUpdate (series only) ──► StartLobby{} to every member
every peer: signaling /room ──► GGRS session ──► match …
every device: MatchEnded{winner_seat, frame, checksum, scores, stats, tower}
server: compares reports, starts the end-of-match countdown (15 s, 10 s ranked)
players: RematchLobbyChoice | ArcherSelectChoice | SeriesContinueChoice | SeriesPickMap{map_id}
server: votes in Lobby.EndGameChoice[{RoomPeerId, Choice: Rematch|Archer|Continue}]
        ──► RematchLobby{} | ArcherSelectLobby{} | SeriesLobby{} to the remaining members
```

Examples: [StartLobbyChoice](../protocol/examples/v0/client/StartLobbyChoice.json),
[StartLobby](../protocol/examples/v0/server/StartLobby.json),
[RematchLobbyChoice](../protocol/examples/v0/client/RematchLobbyChoice.json),
[ArcherSelectChoice](../protocol/examples/v0/client/ArcherSelectChoice.json),
[SeriesContinueChoice](../protocol/examples/v0/client/SeriesContinueChoice.json),
[SeriesPickMap](../protocol/examples/v0/client/SeriesPickMap.json),
[RematchLobby](../protocol/examples/v0/server/RematchLobby.json),
[ArcherSelectLobby](../protocol/examples/v0/server/ArcherSelectLobby.json),
[SeriesLobby](../protocol/examples/v0/server/SeriesLobby.json).

- `StartLobbyChoice` refusals are logged only: "Only the host can start the lobby", "Lobby already
  started", "Waiting for another player", "Connections are still being checked", "Ranked matches
  start automatically", "Series already running". Quick Play starts on its own when every player is
  ready (with a 5 s grace period, none for bot matches).
- `MatchEnded` ([full](../protocol/examples/v0/client/MatchEnded.json),
  [lockstep](../protocol/examples/v0/client/MatchEnded-lockstep-null-checksum.json),
  [bot](../protocol/examples/v0/client/MatchEnded-bot.json)). `checksum` = SHA-256 of the last captured
  state as uppercase hex (§9.5). In lockstep no state is captured, so it is `null`. Every field is
  optional and nullable; an absent field reads as `null`. The server compares checksums only when both
  reports carry the same `frame`, and treats `null` as agreeing. A disagreement is logged (warning). In a
  series, a result mismatch aborts with `"RESULT MISMATCH"`. A `MatchEnded` without `winner_seat` only
  starts the countdown.
- End-of-match votes are resolved when everyone voted, the host chose Archer, or the countdown forced it.
  With all Rematch votes the result is `RematchLobby`, otherwise `ArcherSelectLobby`. Undecided players
  are dropped from the lobby.
- Reports: `POST /report?group=&name=&kind=desync|disconnect|crash` with a zip body (≤ 32 MiB).
  Answers: 201, 400 (empty group/name/body), 404 (disabled), 507 (storage full).
- Rejoin: only as a spectator (`JoinLobby{is_player:false}` → `SpectatorJoined` to the host, which adds a
  late spectator to GGRS).
- What `checksum` and `frame` are exactly, and when a client sends a `desync` or `disconnect` report:
  §9.4, §9.5.

---

## 8. Peer ↔ peer

### 8.1 GGRS

Peers speak GGRS (the fork `Fcornaire/ggrs` c510c22, driven through `Fcornaire/ggrs-ffi` 2f8a45a, with
`matchbox_socket` 0.15.0). Its datagrams are opaque to TF.Net and to servers: `SyncRequest/SyncReply`,
`Input{start_frame, ack_frame, bytes}` (delta-compressed), `InputAck`, `QualityReport/QualityReply`
(ping, frame advantage), `ChecksumReport{frame, checksum:u128}`, and `KeepAlive`, behind a per-session
`magic: u16`. They travel on WebRTC channel `id 0` (unordered, no retransmits) or through the UDP relay as
the GAME payload.

The per-frame input is the struct `Input`: `jump_check`, `jump_pressed`, `shoot_check`, `shoot_pressed`,
`alt_shoot_check`, `alt_shoot_pressed`, `dodge_check`, `dodge_pressed`, `arrow_pressed`, `move_x`,
`move_y`, `aim_axis{X,Y}`, `aim_right_axis{X,Y}`, `disconnected`. The input-flags extension carries host
flags in bits 1-7 of `arrow_pressed` (§9.7).

Disconnects: GGRS raises `NetworkInterrupted`, then `Disconnected` (session disconnect timeout 15 s). A
client bounds the initial synchronization and the wait for peers with a connection timeout of 30000 ms.
Checksums and desync detection: §9.4.

There is no other peer-to-peer channel.

---

## 9. Client behaviour around the protocol

This section specifies what a client does with the data above. Items marked **local** put nothing on the
wire; they are specified so that clients behave alike. Items marked **Extension** are optional.

### 9.1 Lobby mods (`Lobby.Mods`, `CustomMod`)

- **Model.** `CustomMod{Name: string, Data: map string → string}` with one well-known key, `"Version"`.
  On the wire: `"Mods":[{"Name":…,"Data":{…}}]` inside the PascalCase lobby object, sent in `CreateLobby`
  (whole lobby) and `UpdateLobbySettings{mods}`. The server stores and relays it unchanged.
- **What the host writes**, when creating the lobby and when editing it, in this order:
  1. The list is cleared, then one entry per **owner of an enabled custom variant** (a variant key
     `Owner/Title` whose title is enabled; owner = text before the first `/`), `Data = {"Version":
     <owner's loaded FortRise mod version, or "">}` (the loaded mod whose `meta.json` name matches,
     case-insensitive).
  2. Only when the Teuria.WiderSet mod's API is available, one entry `Name = "Teuria.WiderSet"`,
     `Data = {"IsWide": "True"|"False", "Version": <version or "">}`.
  A base client lists no other mod. (An extended client adds `Hyperfold.Netplay`, §9.6.)
- **What a joiner does with it.**
  - Before joining (the lobby list does the same to grey out lobbies): for the `Teuria.WiderSet` entry,
    the joiner refuses with `"WIDERSET MOD MISSING VALUE"`, `"WIDERSET MOD REQUIRED"`, `"WIDERSET MOD ON
    WIDE REQUIRED"` or `"WIDERSET MOD NOT WIDE REQUIRED"`; a lobby without mods refuses a wide joiner with
    `"WIDERSET MOD ON OFF REQUIRED"`. Then every variant title of `GameData.Variants` must exist locally,
    otherwise `"MISSING CUSTOM VARIANTS"` (`Lobby.MissingVariants` holds the missing ones). These are the
    only **refusals** a client derives from mods.
  - After joining: every entry with a non-empty `Version` whose mod is loaded locally with another version
    is listed as `"<short name> <local> (HOST <host>)"`; the first one (+ `" +N MORE"`) is shown as a
    notification `"… - MAY NOT WORK"`. An entry whose mod is not loaded locally is skipped. **Nothing is
    refused.**
- **Not compared:** any mod that is neither a variant owner nor WiderSet, DLLs, game files (see 9.3).

### 9.2 Desync-risk mods (local)

Over every loaded FortRise mod, a mod is **exempt** when: it has no DLL, or it is netplay-safe by name
(`FortRise`, `FortRise.*`, the netplay client mod itself, `TF.State`, `TF.Replay`, `TF.InputDisplayer`,
`Teuria.WiderSet`), or it registered state save/load events with the
client's state capture. Exemption then spreads to every dependency and optional dependency of an exempt
mod, until stable. The rest, by name, are the risk mods.

Use: once, on entering the netplay menu, the client logs `Mods with desync risk in netplay: …` and shows
`"NON-COSMETIC MODS CAN DESYNC NETPLAY"` + `"DETECTED: …"`. **Nothing is sent on the wire, nothing is
compared between peers.**

### 9.3 Game files and platform (`Player.HaveModifiedGameFiles`, `Player.Platform`)

- `Player.HaveModifiedGameFiles` = the result of a scan of the game folder, **Windows only**; on other
  OSes it is `false`. `Player.Platform` = `"Windows"`, `"Linux"`, `"macOS"` or `"Unknown"`. Both are
  written on every `UpdatePlayer` and on the host's own player at lobby creation.
- Use, local warnings only: on the lobby screen, once per other player, `"<NAME> HAS MODIFIED GAME FILES -
  NETPLAY MAY DESYNC"` and `"<NAME> IS PLAYING ON <PLATFORM> - NETPLAY MAY DESYNC"` when it differs from
  ours; the same two reasons again at match start; and our own `"YOUR GAME FILES ARE MODIFIED - NETPLAY
  MAY DESYNC"` in the netplay menu. **Nothing is refused.**

### 9.4 In-match desync detection: the GGRS checksum

- **What is checksummed.** At each GGRS `SaveGameState` request the client captures the game state,
  remembers the current frame and the captured bytes (the "last captured state"), and hands the bytes, as
  they are, to GGRS. The checksum is **Fletcher-16** (`sum1 = (sum1 + byte) % 255`,
  `sum2 = (sum2 + sum1) % 255`, result `(sum2 << 8) | sum1`) over the bincode 1.3 serialization of the
  state bytes (a `Vec<u8>` encoded as its u64 little-endian length followed by the bytes), widened to
  `u128`.
- **When it is exchanged.** The session runs with desync detection on, interval `120 × fps / 60` ticks
  (at 240 fps, every 480 ticks = 2 s of game). Once a saved frame at or after the next interval is
  confirmed, GGRS sends a `ChecksumReport{checksum: u128, frame}` to every remote, and compares each
  received report with its own checksum of that frame once the frame is confirmed. A difference raises
  the event `DesyncDetected{frame, local_checksum, remote_checksum, addr}`.
- **What a client does on `DesyncDetected`.** The event is surfaced as the string `"DesyncDetected from
  <addr> at frame <F> , local checksum <L> , remote checksum <R>"`. The client logs it as a warning and
  marks the match as desynced. **The match goes on**: nothing is resynchronized, aborted or sent to the
  server at that moment. When the match's replay is exported, a marked match uploads a report
  `POST /report?group=…&name=…&kind=desync` (`kind` is `desync` if marked, else `disconnect` when the
  match has no winner, else nothing is sent; `crash` on a crash; the group = sorted player names).
- **Sync test mode** (local test of determinism, not netplay): GGRS's sync test session resimulates and
  returns a mismatched-checksum error ("Detected checksum mismatch during rollback on frame …"), surfaced
  as `"GGRSError : …"`. The client then compares the stored states of that frame field by field and, in
  test mode, logs `Sync test desync detected`, plays `ui_invalid` and returns to the title. The non-test
  branch (`Cross-peer desync detected`, back to the netplay menu, notification `"DESYNC DETECTED - match
  ended"`) is reached only if a P2P session ever returned that error; in a P2P session GGRS reports a
  desync through the event above, not through this error.

### 9.5 End-of-match report: `MatchEnded.checksum` and `frame`

A client sends `MatchEnded` once per match: `winner_seat`; `frame` = the frame of the last `SaveGameState`
request; `checksum` = **SHA-256 of the last captured state, as uppercase hex** (64 characters), or `null`
when no state was captured (lockstep captures nothing); `scores`, `stats`, `tower`. **Extension: co-op
end** — at the end of a co-op game, an extended client sends `MatchEnded{frame}` only. The server compares
the reports as described in §7: checksums only at equal `frame`, `null` agrees with anything, a difference
is logged. Clients never compare checksums from `MatchEnded`.

**Test vector.** `protocol/vectors/v0/match-end-state-versus-lms.bin` is a state captured at the
result of an online Versus match (Last Man Standing, 2 players), identical on both peers of the match;
its `.json` gives its size and its `checksum` (`0A3E3526…D91B78`, 1400 bytes).
`conformance/check_vectors.py` recomputes it. The bytes name the loaded mods and the level, so another
client setup produces other bytes: the vector checks the checksum rule, not a client's state.

### 9.6 Netplay settings

- **Input delay** is the only netplay setting on the wire. `Player.InputDelay: int?`, in **GGRS frames at
  240/s**, written on every `UpdatePlayer`: the session value if one was set, else the preference
  `ceil(ms × 240 / 1000)` (default 20 ms → 5 frames). In a series lobby the host's value wins: the host
  player's `InputDelay` is the series input delay, and the session uses it when set. Otherwise each peer
  uses its own value: input delays are **not** agreed between peers.
- **Local, never sent, identical in every client:** maximum input delay 332 ms = 80 frames; `fps = 240`;
  maximum prediction 15 frames; connection timeout 30000 ms. The GGRS session uses, with
  `scale(n) = n × fps / 60`: prediction window `scale(15)` = 60 ticks, rollback window `scale(45)`,
  disconnect timeout 15 s, max frames behind `scale(50)`, catch-up speed `scale(4)`, desync interval
  §9.4. These agree by construction, not by negotiation.
- **Extension: `Hyperfold.Netplay {Ticks, Forecast, Delay}`** lobby mod entry (§3), written by extended
  clients. Other clients carry it in `Lobby.Mods` like any entry; it has no `Version` key, so the version
  check of §9.1 skips it, and nothing else reads it.

### 9.7 Extension: input flags

A client with this extension sends host UI flags in bits 1-7 of `Input.arrow_pressed` and reads bit 0
only as the arrow button. A client without it reads `arrow_pressed` as a bool. Peers with and without the
extension therefore must not play together while flags are set. There is no capability exchange that
would detect this.

---

### 9.8 Co-op (quest) matches

Co-op needs no message of its own: it is a lobby like any other, and the mode says which game is
played. In `Lobby.GameData`, `Mode` is the match mode and `MapId` the level; for a quest co-op lobby
`Mode` is the quest mode and `MapId` indexes the quest levels, `Seed` seeding the level.

The start is what makes both peers play the same game: every member receives the same `Mode`,
`MapId`, `Seed` and the same seat/archer assignment (the host decides, as for versus). A peer that
started a quest with its own idea of the seats or archers diverges within a few hundred frames — the
in-match checksum (§9.4) reports it, and the fix is always on the start's content, never on the
level.

## 14. Conformance

An implementation conforms to v0 when it passes, against `protocol/`:

- **Schemas.** Every message it sends validates against `protocol/schema/v0` (direction as in the
  manifest), and every example validates (`protocol/conformance/validate_examples.py`).
- **Server examples.** Every example is treated as its manifest `parse` value says (§0.1): `client`
  examples parse, `client-unknown` examples do not, `server` examples parse and serialize back to the
  same JSON, `none` examples do not parse, signaling and relay examples round-trip. Every client and
  server message type of the server has at least one example. Parse from the frame bytes (§2.4).
- **Client examples.** Every `client` and `server` example of a message the client knows is read and
  written back unchanged, except members it does not know (§0.2 rule 3) and the members it writes in the
  client form of §3 (`JoinCode ""`, `EndGameChoice []`, `MissingVariants`,
  `RankedSeats[].FavoriteArcher`). Members a client may drop: `RankedSeats[].Bot`,
  `Leaderboard.*.provisional`, `PlayerProfile.profile.{provisional,matches}`, `EnterQuickPlay.opponents`.
  Every message type of the client has at least one example.
- **Empty messages.** `{}` and `[]` are both accepted for every field-less message. Field-less server
  messages are dispatched on their tag only (§2.4); a server never gives them a body a client must read.
- **Version.** `protocol/examples` holds only v0; a test fails on any other version.
- **Extensions.** A server without the extensions ignores `extended` client messages; an extended server
  ignores `base-only` client messages and never sends `base-only` server messages.

TF.Net's own records (`src/TF.Net`) write every v0 example they type back unchanged, and reference only
the BCL; `tests/TF.Net.Tests` checks both.

---

## 15. Running this repository's checks

`protocol/examples/manifest.json` is the index (88 examples: 41 client, 32 server, 7 signaling, 8 relay).

```sh
python3 -I protocol/conformance/validate_examples.py protocol      # schemas (jsonschema ≥ 4.18)
dotnet build tests/TF.Net.Tests -c Release
dotnet tests/TF.Net.Tests/bin/Release/net10.0/TF.Net.Tests.dll protocol .
```

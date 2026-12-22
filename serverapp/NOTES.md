# Rust reference server: notes

`server/` (`tfnet-server`, MIT) implements [protocol.md](../protocol.md) draft 2. It relays and compares
opaque values and keeps lobby and match bookkeeping; it never computes game state. This file lists what the
protocol leaves to servers and the reading taken where the text allows more than one.

## Running it

`cargo run --manifest-path server/Cargo.toml -- --help` prints every option on standard output. Each option
also reads `TFNET_<OPTION>`. The server speaks plain HTTP and WebSocket: in production put a TLS proxy in
front and pass `--public-ws wss://host/tfnet/1`, which is announced as `ws` and signed in `welcome.proof`.
It refuses to start on a non-loopback `--listen` without `--public-ws`; on loopback it announces
`wss://<listen>/tfnet/1` and logs a warning (local tests only).

- **Data directory**: `--data-dir`, default `$XDG_DATA_HOME/tfnet-server` or `~/.local/share/tfnet-server`.
  It holds `server.key` (created with mode 0600; an existing key readable by group or others is refused),
  `ratings.json` and `reports/`.
- **TURN secret**: only `TFNET_TURN_SECRET` or `--turn-secret-file`, never a flag; `Config`'s `Debug` redacts it.
  TURN is on only with a secret and `--turn-urls`.
- **Features**: `TFNET_FEATURES=-relay,-turn` turns features off (`lobbies`, `queues`, `ranked`, `relay`, `turn`,
  `direct`, `spectators`, `server_bots`, `reports`, `leaderboard`). `direct` and `relay` cannot both be off.
  A relay socket that fails to bind reads off; `server_bots` needs the relay.
- **Logs**: `RUST_LOG` (default `info`). Info logs only startup and stop; nothing logs addresses, secrets,
  tokens or names. SIGTERM or Ctrl-C stops accepting, sends every open session a Close frame and writes
  pending ratings.
- **Games**: `--games id:v1,v2;id2:v` limits `hello`; queues serve the first game listed.

## Queues

Two queues, `casual` and `ranked` (`rated: true`), 2 players, with the server's default `input` (rollback,
60 Hz, 4 bytes, `neutral` all zero, delay 2, prediction 8, state every 60). Entries are matched first in,
first out: the oldest entry whose queue, `tfnet`, game triple and `rules_hash` can fill the seats exactly is
grouped with the next compatible entries. The queue lobby carries the first entry's `rules`, is hosted by
`server` and closes after its match ends or aborts.

## Limits

| what | value |
| --- | --- |
| `hello` deadline | 5 s; control frames do not count; the connection gets `bad_message` and closes |
| connections (before `hello`) | 20 000; more get HTTP 503 |
| sessions | 10 000 in all, 256 per /24 (IPv4) or /56 (IPv6) prefix |
| outbox per connection | 512 messages; a full outbox closes the connection (the session waits `resume_s`) |
| blocked write | 3 × `heartbeat_s`, then the connection closes |
| messages | `limits.messages_per_second` (20); over it, one `rate_limited` per second, close after 10 s over |
| code tries | 5 per minute per session, 20 per minute per lobby, 100 per minute per address prefix |
| `lobby.list`, `leaderboard.get` | 1 per 2 s each; `relay.open` 1 per 2 s; `turn.request` 1 per 60 s |
| relay | 1000 datagrams/s and 512 KiB/s per token, 8 × that per address prefix; tokens live 1 h |
| reports | 1 MiB each, deleted after `report_days` (30) and beyond 1 GiB in all, oldest first; swept daily |

`retry_after_s` is the time left in the window that refused the request (at least 1). Only a request that
would otherwise succeed spends a `relay.open` or `turn.request` budget.

## Rating

Glicko-2 (τ = 0.5, start 1500/350/0.06), one rating per queue, one rating period per match. Only matches of a
`rated` queue are rated, and only when every device peer sent the same result, nobody reported
`match.desync` and no peer was dropped. From `places`, each pair of identified human seats is one game: the
better (lower) place wins, equal places draw. Bot seats and guests never count; a match with fewer than two
identified seats changes nothing.

Every ended match also updates per-player counters in `ratings.json` (`conduct`): `disputes` (for every
identified player of a disputed match: the server cannot tell who lied), `desyncs` (the player's device
reported one) and `missing_results` (its device sent none). The server does not act on them; an operator may.

## Storage

`ratings.json` is written atomically (temporary file, then rename) at most every 500 ms, from a snapshot taken
under the hub lock and written outside it. Reports are files `reports/<match>-<random>.bin`; nothing else is
stored. Sessions, lobbies and matches live in memory only.

## Readings taken

1. **Answers.** Every request with an `id` gets exactly one answer. Besides the `ok` of §5.3 (`lobby.leave`,
   `lobby.update`, `seat.*`), `match.start`, `match.ready`, `match.reject`, `match.peer_silent`,
   `match.result`, `match.desync`, `queue.leave` and `signal` are answered `ok`. Answers go out before the broadcasts they cause; `lobby.state` and `match.prepare` broadcasts never
   carry `re`. `lobby.create`/`join`/`spectate` are answered by the sender's `lobby.state`.
2. **State table (§7.1).** `lobby.*` in `idle` means `lobby.create`, `lobby.list`, `lobby.join`,
   `lobby.spectate`. A spectator counts as in the lobby; its `seat.*` and `match.ready` get `not_allowed`.
   Messages about a match that ended in the last 10 minutes are ignored (a request id still gets `ok`).
3. **`seat.clear`** empties a bot seat (`ok` on an already empty seat); a human seat answers `wrong_state`
   (use `seat.kick`). The host cannot kick its own seat.
4. **`input` size check.** At lobby time peers are unknown, so the check assumes one peer holds every seat:
   33 + seats × `input_bytes` ≤ 1200.
5. **Drop after a released session.** `match.drop` needs a held tick and inputs, which only a report gives;
   a released peer is dropped at the first `match.peer_silent` about it. A dropped peer sends nothing more
   and its result is not taken.
6. **Split reports.** The 15 s window starts at the first report about a peer; reports still incomplete then
   abort the match with `link`.
7. **`places`** must list every non-empty seat (bot seats included), sorted by seat, places from 1.
8. **Hello.** A missing or malformed `nonce` is `bad_message`. `welcome.features` keeps the server's order.
9. **TURN usernames** are mapped to (match, peer) in the match's bookkeeping; the server does not run TURN,
   so ending allocations at match end is left to the TURN server's own expiry (600 s).
10. **Identity.** A claimed `player_id` in `players` is an unknown member and ignored; only
    `identified: true` gives a seat the session's proven ID.

## Spec questions

1. §5.3 has no answer for `match.start`; §7 sends `match.prepare` to every member. This server answers `ok`
   so that the prepare stays a broadcast without `re` (§2). Should the table say so?
2. §7.1 does not place spectators in the table. Should a spectator be `lobby`, or a state of its own?
3. §9.2 drops a released peer without any report, but `match.drop` needs `from_tick` and `inputs` that only a
   report can give. Should the server wait for one report (as here), or send `match.drop` with no inputs?
4. When no device asked for `direct` and the relay is off, `link` allows nothing. Should `match.start` be
   refused (`feature_off`?) instead of starting a match no one can play?
5. §8.3 says a TURN server SHOULD end allocations at match end; TF.Net has no message to a TURN server. Is the
   600 s credential expiry enough?
6. §10 asks servers to record disputes per player, but a dispute has no culprit in the protocol. Counting it
   for everyone (as here) punishes the honest side too.

## Mutations

Each fault was applied alone to a copy of the sources, then only the named test was run; each failed on the
assertion shown, none by timeout. The sources were not changed by this; the full suite passes on them.

| id | file | fault | failing test | assertion |
| --- | --- | --- | --- | --- |
| M1 | keys.rs | `welcome.proof` signs without the nonce | vectors `server_proof_vector_verifies_over_nonce_and_ws_hash` | signed bytes equal the vector's |
| M2 | matches.rs | agreement object without `peers` | vectors `server_agreement_function_reproduces_the_vector_and_covers_peers` | the agreement object takes exactly the §7 members |
| M3 | matches.rs | `match.reject` does not abort | stage4 `match_reject_aborts_at_once` | the reject aborts at once |
| M4 | matches.rs | `match.drop` takes the report that held least | stage4 `a_peer_reported_silent_by_every_other_peer_is_dropped_with_the_best_history` | `match.drop` equals the best report |
| M5 | matches.rs | one silence report is enough to drop | same test | one report of two drops nothing |
| M6 | ending.rs | results compared on `outcome` only | stage4 `differing_results_make_the_match_disputed_and_unrated` | places differ: disputed |
| M7 | ratings.rs | the worse place wins | unit `ratings::places_rate_every_pair_…` | first beats both |
| M8 | relay.rs | HELLO answered with 4 bytes | unit `relay::relay_vector_hello_echo_data_framing_and_bye` | HELLO answer = the client's own HELLO |
| M9 | relay.rs | a reissued token leaves the old one alive | stage4 `relay_tickets_are_for_peers_only_and_a_new_ticket_replaces_the_old_one` | the replaced token is dead |
| M10 | lobby.rs | `you` is the first device for everyone | stage2 `several_local_players_and_guests_share_one_device` | `you` = d2 |
| M11 | matches.rs | `self` is the first peer for everyone | stage3 `match_start_sends_prepare_with_a_fresh_decimal_seed_and_freezes_the_lobby` | guest's `self` = 1 |
| M12 | lobbies.rs | `identified` without an identity makes a guest | stage2 `several_local_players_and_guests_share_one_device` | `not_allowed` |
| M13 | handlers.rs | a queued session may send `lobby.list` | stage2 `messages_outside_their_state_get_wrong_state` | `wrong_state` |
| M14 | session.rs | no `hello` deadline | stage1 `a_connection_without_hello_is_closed_after_the_hello_deadline_even_while_it_pings` | a connection that never says hello is closed |
| M15 | hub.rs | a full outbox neither closes nor detaches | stage1 `a_client_that_stops_reading_is_disconnected` | the connection whose outbox filled is closed |
| M16 | limits.rs | a window computes `now - period` | unit `limits::windows_never_reach_before_the_first_hit` | `Instant - Duration` underflow |
| M17 | relay.rs | idle@1 sends zero bytes instead of `neutral` | unit `relay::bot_answers_inputs_with_…` | the agreed neutral input, not zeros |
| M18 | matches.rs | a different repeated `match.ready` is ignored | stage3 `match_start_sends_prepare_…` | a different repeat is refused |
| M19 | matches.rs | `link.direct` when any device asked for it | stage3 `link_direct_needs_every_device_to_ask_for_direct` | one device left out direct |

## Progress

draft 2 stage 1 done: 75 tests pass
draft 2 stage 2 done: 83 tests pass
draft 2 stage 3 done: 92 tests pass
draft 2 stage 4 done: 101 tests pass
draft 2 stage 5 done: 101 tests pass; 19 of 19 single faults killed by their intended assertion

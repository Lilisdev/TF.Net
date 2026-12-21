stage 1 done: 20 tests pass
stage 2 done: 36 tests pass
stage 3 done: 49 tests pass
stage 4 done: 68 tests pass
stage 5 done: 68 tests pass; 22 of 22 single faults killed by their intended assertion

# Rust reference server: notes

Crate: `server/` (`tfnet-server`, edition 2021, MIT). Run: `cargo run --manifest-path server/Cargo.toml -- --listen 127.0.0.1:8080`.
Flags (each also read from `TFNET_<FLAG>`): `--listen`, `--relay-udp`, `--relay-public`, `--public-ws`, `--name`,
`--data-dir`, `--key-file`, `--games id:v1,v2;id2:v`, `--turn-secret`, `--turn-urls`. `TFNET_FEATURES=-a,-b` turns
features off (lobbies, queues, ranked, relay, turn, spectators, server_bots, reports, leaderboard); a bare or
unknown name stops startup with exit code 2.

Tests (`cargo test`): 8 unit tests in `src/`, end-to-end tests in `server/tests/` (`stage1_session`,
`stage2_lobbies`, `stage3_matches`, `stage4_relay_end`, `vectors`) against a real server on ephemeral TCP and UDP ports,
spoken to over raw HTTP/1.1, tokio-tungstenite and UDP sockets.

## Mutations (stage 5)

Each fault was applied alone to a pristine copy on the build host, then the named test was run; every one failed on
the assertion shown (none by timeout). Sources were restored afterwards and the full suite passed again (68).

| id | file | fault | failing test | assertion |
| --- | --- | --- | --- | --- |
| M1 | keys.rs | `server_id` left out of the identify signed bytes | stage2 `identify_returns_the_key_derived_player_id…` | :14 identified expected |
| M2 | ids.rs | `player_id` from the last 16 bytes of SHA-256 | vectors `identify_vector_verifies…` | :24 player_id |
| M3 | canonical.rs | object keys not sorted (RFC 8785) | unit `canonical::sorts_keys_by_utf16…` | canonical.rs:147 |
| M4 | features.rs | `-spectators` still announces spectators | stage1 `features_turned_off_read_false…` | :70 spectators = 0 |
| M5 | lobbies.rs | `lobby.update` skips the revision check | stage2 `revisions_bump_…stale_updates_are_refused` | :192 stale_revision |
| M6 | lobbies.rs | `seat.update` skips the seat-owner check | stage2 `ownership_table_is_enforced_with_not_allowed` | :168 not_allowed |
| M7 | lobbies.rs | code tries per minute 500 instead of 5 | stage2 `code_joins_check_the_code_and_limit_tries` | :251 rate_limited |
| M8 | lobby.rs | list summary leaks the host device handle | stage2 `list_summaries_leak_no_device…` | :218 summary keys |
| M9 | matches.rs | differing agreements never abort | stage3 `a_different_agreement_aborts…` | :80 match.abort expected |
| M10 | matches.rs | server bot agreement over a wrong seed | stage3 `a_server_bot_is_a_server_peer…` | :125 match.go expected |
| M11 | matches.rs | `signal` may target the sender itself | stage3 `signal_reaches_only_another_peer…` | :163 not_allowed |
| M12 | queues.rs | ranked accepts a guest next to an identified player | stage3 `ranked_queue_needs_identified_players…` | :244 not_allowed |
| M13 | relay.rs | bound token accepted from any address | stage4 `relay_binds_on_hello_and_forwards…` | :53 nothing forwarded |
| M14 | relay.rs | 2400-byte datagrams accepted | stage4 `relay_binds_on_hello_and_forwards…` | :69 not forwarded |
| M15 | relay.rs | HELLO answered with twice its size (amplification) | stage4 `relay_binds_on_hello_and_forwards…` | :37 echo = HELLO |
| M16 | ending.rs | ranked rated with one result | stage4 `a_ranked_match_with_one_result_is_not_rated` | :344 rated false |
| M17 | ending.rs | first result wins instead of disputed | stage4 `differing_results_make_the_match_disputed…` | :260 disputed |
| M18 | ending.rs | report token not consumed | stage4 `reports_take_a_single_use_bearer_token…` | :410 second POST 401 |
| M19 | ending.rs | lobby (non-queue) matches rated | stage4 `bot_seats_never_rate_and_lobby_matches_are_unrated` | :383 rated false |
| M20 | ratings.rs | Glicko-2 rating step uses φ instead of φ² | stage4 `ranked_matches_…rated_with_glicko2…` | :300 rating 1662.3 |
| M21 | session.rs | frame cap 4 × `frame_bytes` | stage1 `oversized_frames_get_too_large…` | :224 too_large |
| M22 | hub.rs | replaced session closed without `error{replaced}` | stage2 `a_new_session_for_the_same_player_replaces…` | :48 replaced |

Pitfall found while doing this: restoring sources with `tar xf` keeps old mtimes, so cargo reused the mutated build
and a clean test seemed to fail. The build and mutation scripts extract with `tar xmf`.

## Ambiguities and the reading taken (safest first)

1. **`lobby.leave`, `queue.leave`, closed lobbies.** The spec defines no answer or "left/closed" message. `lobby.leave`
   is answered with the last `lobby.state` (without the leaver; with every seat empty if the lobby closed).
   `queue.leave` has no answer; a second one gets `wrong_state`. A kicked device gets one last `lobby.state`.
2. **Host leaves.** Host passes to the next device that still holds a human seat; a lobby with no human device closes.
   A queue lobby (`host: "server"`) closes after its match ends or aborts, since nobody can start it again.
3. **Device handles** (`d1`…) are never reused inside a lobby: a device that leaves and rejoins gets a new handle.
4. **`match.prepare.input` and `link`.** The spec does not say where `input` comes from; the server uses a configured
   value (default rollback, 60 Hz, 4 bytes, delay 2, prediction 8, state every 60). `link.direct` is always true;
   `link.relay` follows the relay feature.
5. **Server bot agreement build.** The server peer uses the lobby's `game.build` (every member shares it, §4.1).
6. **`match.start` with one human** is allowed (e.g. against a server bot). Device-run bot seats must be `ready` too.
7. **Results.** Compared as {tick, outcome, scores, state_hash} by JSON equality. The match ends when every non-lost
   device peer sent one, or `timers.results` (30 s) after the first. Rated only when: ranked queue, ≥ 2 agreeing human
   devices, every device peer reported, no `match.desync` was received, and ≥ 2 identified seats have scores.
   Disputed `match.end` carries no outcome/scores. Each pair of rated players counts as one game (higher score wins).
   Guests and bot seats are never rated; no separate bot ratings are kept (none are ever produced).
8. **Lobby matches are never rated**: §10 says rated only "in a ranked queue".
9. **Peer loss.** The server cannot observe §9.2 silence (peers talk directly or over UDP); a device whose session is
   released (`resume_s` passed, or `lobby.leave`) during play is announced with `match.peer_lost`. A resumed session gets
   `lobby.state`, `match.prepare` and its own `match.go` (same report token) again.
10. **Spectator relay stream (§9.3)** needs the relay to keep confirmed inputs; it is not implemented:
    `relay.open{role:"spectator"}` answers `feature_off`. Spectators get `lobby.state`, `match.prepare` and `match.end`.
11. **Ready timeout** counts from `match.prepare`, not per peer.
12. **Queues.** FIFO: the oldest entry whose queue, game triple and `rules_hash` can fill exactly `queue_players` (2)
    seats is matched with the next compatible entries. `queue.join` may carry `rules` (checked against `rules_hash`) so
    the lobby can show them; without it the queue lobby's `rules` is `null`. `queue.status` is sent once at join.
13. **Identity changes.** `identify` is refused (`wrong_state`) inside a lobby or queue unless it re-proves the same
    player. A `players[].player_id` must be the session's own proven ID, on at most one local player.
14. **Relay.** HELLO is answered with the 20-byte header (never larger than the HELLO). DATA is forwarded only from a
    bound token, to a bound token of the same match, never to the sender itself. A new `relay.open` for the same peer
    kills its previous token. BYE releases the token. Tokens live one hour (`expires_s` 3600) and die with the match.
    Limits per token (1000 datagrams/s, 512 KiB/s) and, more loosely (8×), per address prefix.
15. **idle@1** answers INPUT with zero inputs for the same ticks plus an ACK, and PING with PONG, only through the relay
    and capped to the bytes received. It never sends on its own, so it cannot be used to amplify.
16. **TURN** is on only with both `--turn-secret` and `--turn-urls`; `ttl_s` is 600, `credential` is standard (padded)
    base64 as in the TURN REST convention. The server does not run TURN; the TURN server must refuse private targets.
17. **Reports.** Bodies over `limits.report_bytes` (default 1 MiB) get 413 and do not spend the token; tokens are
    single use and expire 6 h after `match.go`; stored as files under `<data>/reports/`. Retention (`report_days`, 30)
    is announced; deletion of old reports is left to the operator.
18. **Rate limits.** Over `messages_per_second`, one `rate_limited` per second is sent and the messages are dropped; the
    session closes after 10 s over. `lobby.list` and `leaderboard.get` share no budget (1 per 2 s each). Code tries:
    5 per minute per session and 50 per minute per address prefix. Sessions: at most 256 per address prefix.
19. **Heartbeat.** The server pings every `heartbeat_s` and closes after 3 × `heartbeat_s` without any frame.
20. **`server_bots` needs the relay**: with the relay off or unbindable, `server_bots` reads `[]`.
21. **`ws` in capabilities** defaults to `wss://<listen><path>`; set `--public-ws` behind a TLS proxy (the server speaks
    plain HTTP and expects a proxy for TLS).
22. **Logging.** At info level only startup (server_id, features) and stopping; no addresses, secrets or names anywhere.

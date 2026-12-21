# C# library notes

## Ambiguities (safest reading chosen)

- Canonical JSON: integer literals above 2^53, non-finite numbers, lone surrogates and duplicate member names cannot be hashed (§2 sends big integers as strings); the hash is refused, never approximated.
- Dates in cards: RFC 3339 with seconds and an explicit `Z` or offset; anything else is malformed.
- Base64url: non-canonical encodings (unused trailing bits set) are refused, so one value has one spelling.

- §9 ACK: an ACK for a tick this device never sent is dropped; inputs more than 256 ticks past the held tick are dropped (bounded memory).
- §9 ticks before `delay` read the neutral input (all zero) for every seat; the first INPUT starts at tick `delay`.
- §9 STATE: TF.Net keeps the last 32 local and per-peer hashes; the game reports its hash only for confirmed ticks (`SetStateHash` throws otherwise).

- Discovery: a card whose ID differs from the index entry's `id` is refused (`WrongServerId`): an index cannot relabel a card.
- Discovery §2.1: the old ID's entry is dropped only when its successor's own card is verified in the same run; the successor entry carries `PreviousId` so the game moves its favourite. A successor is followed once (no chains).
- Revocation: stored with its `expires`; any card for that ID is refused (`Revoked`) until then, even a newer one.
- Rule 4 rollback: compared with the stored sequence before raising it; the store is only raised for a card that passed rules 1–5 and the index id check.
- Capabilities: a missing or non-boolean feature reads off; missing limits read the §12 minimum; `ws` must be `wss://` without credentials, query or fragment.
- §4 private addresses: also refused: 100.64/10, 192.0.0/24, 198.18/15, multicast, NAT64 and 6to4 (they can embed private IPv4 targets), and IPv4-mapped IPv6 is judged as IPv4.
- §4 time limits: 10 s per document and 60 s per discovery by default; entries unfinished at the deadline end with `Timeout`; caller cancellation throws.

- §4/§7 own device handle: the protocol never tells a device its `d1`/`d2` handle, which §7 peers need (local peer number). The client learns it from `lobby.state.host` after `lobby.create`, from the identified player's seat, or after `lobby.join` when exactly one device holds exactly the requested players; otherwise `LocalPeer` stays null.
- §7 agreement: the client also checks that `rules` hash to `rules_hash`; if not, it sends no `match.ready` (the server then aborts after 10 s) and `MatchPrepare.Agreement` is null.
- §7 `match.prepare` that answers `match.start` may carry `re`; it is published as an event and `match.ready` is sent in both cases.
- §8.2 HELLO answer: accepted as the 4-byte header alone or followed by our own token ("with no payload" is read as no DATA payload).
- §8.2 BYE is sent when a `RelayClient` is disposed; the token is never logged (`RelayTicket.ToString` hides it, as do `MatchGoEvent` and `TurnCredentials`).
- §4.3 heartbeats: the WebSocket keep-alive pings every 5 s and closes after 15 s without a pong (KeepAliveTimeout); the `welcome.heartbeat_s` value is exposed but the socket option is fixed at connect time.
- Session events go through a bounded queue (1024) that drops the oldest event if the game stops reading, so the receive loop never blocks.
- Requests time out after `SessionOptions.RequestTimeout` (30 s) and then throw `ConnectionClosed`; caller cancellation throws `OperationCanceledException`.

- Observability: metric and trace tags are fixed codes (kind, source `ipfs`/`https`, outcome, known message types; any other type reads `other`), never a host, URL, address, token, session secret or name. `ITfNetLog.IsEnabled` lets disabled logs cost nothing.
- Architecture test: TfNet.dll may reference only assemblies that carry a .NET framework public key token and exist in the running shared framework; Domain may not mention `System.Net.*`, Application or Adapters (base types, interfaces, fields, properties, events, signatures, attributes, locals, decoded IL operands, generic arguments); Application may not mention Adapters.
- README: `dotnet run --project tests/TfNet.Tests` does not run xUnit 2 tests (the generated entry point is empty); use `dotnet test tests/TfNet.Tests -c Release`. README left unchanged (not in the brief's scope).

## Mutations

Each fault was applied alone, the named tests were run remotely, then the file was restored (source diffed against a backup afterwards: identical). All 20 made the intended test FAIL on an assertion or on the expected typed error; none timed out.

| # | fault | failing test | failure |
| --- | --- | --- | --- |
| M1 | skip card signature check | Card_with_an_altered_byte_is_refused_as_bad_signature | killed: Assert.Equal() Failure: Values differ |
| M2 | INPUT first_tick little-endian | Input_datagram_bytes_match | killed: Assert.Equal() Failure: Strings differ |
| M3 | resend window off by one (33 ticks) | Resend_window_is_at_most_32_ticks_oldest_first | killed: Assert.Equal() Failure: Values differ |
| M4 | follow redirects | Redirect_is_refused_and_not_followed | killed: Assert.Equal() Failure: Values differ |
| M5 | agreement prefix without newline | Agreement_matches | killed: Assert.Equal() Failure: Strings differ |
| M6 | agreement build and seed swapped | Agreement_matches | killed: Assert.Equal() Failure: Strings differ |
| M7 | drop sequence persistence | Rolled_back_card_is_refused_and_sequence_persists_in_the_store | killed: Assert.Equal() Failure: Values differ |
| M8 | loopback allowed | Loopback_private_and_link_local_targets_are_refused_after_dns | killed: Assert.Empty() Failure: Collection was not empty |
| M9 | size cap 65 KiB | Documents_over_64_KiB_are_refused | killed: Assert.Equal() Failure: Values differ |
| M10 | desync on equal hashes | Different_state_hashes_raise_desync_once, Equal_state_hashes_raise_no_desync | killed: Assert.Equal() Failure: Collections differ |
| M11 | accept ACK beyond sent | Ack_reports_the_highest_contiguous_tick_held | killed: Assert.False() Failure |
| M12 | identify signs wrong prefix | Identify_with_a_good_signature_returns_player_id | killed: TfNet.Session.TfNetSessionException : TF.Net session error: BadSignature |
| M13 | ready sent without rules_hash check | Prepare_whose_rules_do_not_match_rules_hash_gets_no_ready | killed: Assert.Null() Failure: Value is not null |
| M14 | expiry ignored | Forged_altered_and_expired_cards_cost_only_their_entry | killed: Assert.Equal() Failure: Values differ |
| M15 | revocation not kept | Revocation_drops_the_old_id_and_is_kept_until_it_expires | killed: Assert.Equal() Failure: Values differ |
| M16 | unbounded parallel fetches | Fetches_run_in_parallel_at_most_eight_at_once | killed: Assert.InRange() Failure: Value not in range |
| M17 | input delay ignored | Local_inputs_apply_delay_ticks_after_they_are_read | killed: Assert.Equal() Failure: Values differ |
| M18 | not_found mapped to lobby_full | Errors_map_to_codes_and_requests_get_distinct_ids | killed: Assert.Equal() Failure: Values differ |
| M19 | Domain uses System.Net | Domain_types_use_no_networking_types | killed: Domain uses: TfNet.Domain.AddressPolicy.IsPublic IL: System.Net.IPAddress, TfNet.Domain.AddressPolicy.IsPublic IL: System.Net.Sockets.AddressFamily |
| M20 | rule 4 sequence not tied to issued | Card_rules_two_to_five_are_enforced | killed: Assert.Equal() Failure: Values differ |

M12 fails through the session API: the test server rejects the identify with `bad_signature`, which surfaces as `TfNetSessionException(BadSignature)` inside the test that expects a player_id.

## Progress

stage 1 done: 14 tests pass
stage 2 done: 33 tests pass
stage 3 done: 69 tests pass
stage 4 done: 88 tests pass
stage 5 done: 95 tests pass
stage 6 done: 95 tests pass (20 of 20 mutations killed)

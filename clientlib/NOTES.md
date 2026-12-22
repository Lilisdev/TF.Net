# TfNet.Client notes

How the client library (`clientlib/src/TfNet.Client`) reads the points that
[protocol.md](../protocols/protocol.md) and [discovery.md](../protocols/discovery.md) leave open, how its
tests were checked, and where it stands. The input exchange and the relay client are in
[peerlib/NOTES.md](../peerlib/NOTES.md).

## Scope and API

- **What is here.** Discovery, capabilities, server cards, sessions, lobbies, queues, match agreement,
  player identity, canonical JSON, observability, and the `TfNetClient` facade.
- **Namespaces.** Kept as before the split, the least disruptive choice for games: `TfNet` (facade,
  options), `TfNet.Discovery`, `TfNet.Session`; layers stay internal in `TfNet.Domain`,
  `TfNet.Application` and `TfNet.Adapters.*`. The former `TfNet.Input` and `TfNet.Relay` types, and the
  log port (`ITfNetLog`, `TfNetDiagnostics`…), moved to `TfNet.Peer`: a game adds `using TfNet.Peer;`.
- **References.** The BCL and `TfNet.Peer` (ProjectReference), through its public API only: no
  `InternalsVisibleTo` (an architecture test checks there is none). `TfNetClient.OpenRelayAsync(ticket)`
  calls `RelayClient.OpenAsync` with this client's address policy, clock and log.
- **Inverted dependencies.** The 1200-byte input limit checked on `match.prepare` is
  `TfNet.Peer.InputLimits.MaxInputBytesPerTick`; the address policy is `TfNet.Peer.AddressPolicy`.
  `TfNetSession.ReportPeerSilentAsync` takes `TfNet.Peer.PeerSilentReport`; TfNet.Peer only names the
  session in prose.

## Readings of open points

- **Unverified servers (§4.1).** Without an expected `server_id` (from a card) the client cannot check
  `welcome.proof`; it still requires a well-formed `key` and `proof`, names the server by the ID of
  `welcome.key` (used to sign `identify`) and reports `ServerVerified = false`. The proof is checked over the
  `ws` URL exactly as the caller gave it (`Uri.OriginalString`), so a game should pass the capabilities'
  `ws` string unchanged.
- **Hello answers (§2).** `hello` carries `id` 1 and `welcome.re` must equal it when present.
- **`ok` versus a later message.** `match.start` is answered by `match.prepare`; if a server answers `ok`
  first, the client keeps waiting for the `match.prepare`.
- **Agreement inputs (§7).** The agreement copies `game`, `input`, `match`, `peers`, `rules_hash`, `seats`
  and `seed` as JSON values from `match.prepare` and adds the session's `tfnet`; members it does not know are
  ignored. A seat `choice` that is not hashable JSON makes the prepare `invalid`.
- **Reject order (§7 step 3).** Checks run in the order `rules_hash`, `game`, `invalid`, and the first failure
  is the reason sent. A `match.prepare` that cannot be read at all, but has a `match`, is rejected `invalid`.
  A spectator (`self: null`) sends neither `match.ready` nor `match.reject`.
- **Peers/seats consistency (§7).** `invalid` when: peer numbers are not exactly 0, 1, 2…; a peer has no seat,
  unsorted seats, a seat of another device or an empty seat; a non-empty seat belongs to no peer; one INPUT
  tick of a peer would not fit 1200 bytes with the relay header; or `self` is not a peer.
- **Capabilities (§3).** A queue in `features.queues` that is not well formed is left out (it costs only
  itself); a document whose `tfnet` list does not contain 1 is refused.
- **Names (§2).** "Control or format character" is read as Unicode categories Cc and Cf, plus surrogates,
  private-use, unassigned, line and paragraph separators; a name of only spaces is refused. Card and
  capabilities names allow 32 scalars, names the client sends 16; all must be NFC.
- **Timeouts.** `RequestTimeout` bounds each request and the whole `ConnectAsync` (TCP, TLS, upgrade and
  welcome); both end with `SessionErrorCode.Timeout`. Caller cancellation throws `OperationCanceledException`.
- **Heartbeats (§4.3).** The WebSocket keep-alive pings every 5 s and closes after 15 s without a pong;
  `welcome.heartbeat_s` is exposed but does not change that socket option after connecting.
- **Events.** Session events go through a bounded queue (1024) that drops the oldest event if the game stops
  reading, so the receive loop never blocks.

## Spec questions

- **Integer bound wording.** protocol.md §2 says "integers within ±2^53", while `protocols/canonical.py` and the
  `canonical_refused` vector refuse 2^53 itself (bound ±(2^53 − 1)). The library follows the code and the
  vector; the text could say ±(2^53 − 1).
- **`canonical.py` message.** Its error text still says "integers above 2^53" although it refuses 2^53.
- **Server proof URL form.** §4.1 hashes "the ws URL" without saying which spelling (as published in
  capabilities, or as normalised). Hashing the exact capabilities string seems intended; saying so would
  avoid mismatches on trailing slashes or default ports.
- **`ok` before `match.prepare`.** §5.3 lists answers for lobby messages but not for `match.start`; the
  example flow implies `match.prepare` is its answer. Stating it would settle whether `ok` may come first.

## Mutations

The stage 4 mutation set, re-run on the split code (faults M1–M3, M11, M13–M16 and M20 live in this
library; the others are in [peerlib/NOTES.md](../peerlib/NOTES.md)). Each fault was applied alone, the named
test was run on the build host with `dotnet test --filter`, and the file was restored (the source tree was
compared with a copy afterwards: identical). Every fault made the intended test fail on its assertion; none
failed by timing out.

| # | fault | failing test | failure |
| --- | --- | --- | --- |
| M1 | `welcome.proof` not verified | A_bad_proof_or_another_server_id_fails_with_server_not_verified | Assert.Throws: no exception thrown |
| M2 | `rules_hash` not compared | Prepare_whose_rules_do_not_match_rules_hash_is_rejected_without_ready | Assert.Null: value is not null |
| M3 | `peers` left out of the agreement | Agreement_matches | Assert.Equal: strings differ |
| M11 | `ConnectAsync` without its deadline | Connect_fails_with_timeout_when_welcome_never_comes | Assert.Throws: exception type not an exact match |
| M13 | identified player sent as `identified: false` | Identified_local_player_gets_the_proven_player_id_and_guests_none | Assert.Throws: no exception thrown |
| M14 | `LocalPeer` not from `self` | Match_prepare_sends_ready_with_the_agreement_and_server_goes | Assert.Equal: values differ |
| M15 | canonical JSON accepts ±2^53 | Canonical_json_integer_bound_is_two_to_the_53_minus_one (2 cases) | Assert.Equal: values differ |
| M16 | `places` not sorted by seat | Results_desync_silent_report_and_drop_reach_their_side | Assert.Equal: strings differ |
| M20 | `direct` kept with no direct link | No_direct_link_leaves_direct_out_of_hello_and_the_match | Assert.Contains: filter not matched |

M11 relies on the test's own 10 s token: without the library's deadline that token cancels, and the
assertion sees `TaskCanceledException` instead of `TfNetSessionException(Timeout)`. That is the intended
assertion failing (the exception type), not a test timeout.

## Tests

`clientlib/tests/TfNet.Client.Tests`: 96 test cases (discovery, session, vectors, observability, and
8 architecture tests). Before the split the single project had 129 cases; the 122 behavioural cases are
now 34 in TfNet.Peer.Tests and 88 here, and the 7 architecture tests became 8 per library (dependency,
type-separation and namespace rules for each).

## Progress

draft 2 stage 1 done: 108 tests pass
draft 2 stage 2 done: 121 tests pass
draft 2 stage 3 done: 129 tests pass
draft 2 stage 4 done: 129 tests pass (20 of 20 mutations killed)
draft 2 split done: TfNet.Client 1.0.0-draft.2, 96 tests pass (9 of 9 mutations killed); TfNet.Peer 42

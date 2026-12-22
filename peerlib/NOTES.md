# TfNet.Peer notes

How the peer library (`peerlib/src/TfNet.Peer`) reads the points that
[protocol.md](../protocols/protocol.md) leaves open for the §9 input exchange and the §8.2 relay, how its
tests were checked, and where it stands. Sessions, discovery and match agreement are in
[clientlib/NOTES.md](../clientlib/NOTES.md).

## Scope and API

- **What is here.** Everything devices exchange between themselves: the §9.1 datagram codec
  (`PeerDatagrams`, `MatchTag`), `InputExchange` and its options, the input ledger, the §8.2 relay client
  (`RelayClient`, relay frames) and its UDP adapter. No WebSocket, HTTP, discovery or JSON session message.
- **Namespaces.** Public types are all in `TfNet.Peer`; layers are internal, in `TfNet.Peer.Domain`,
  `TfNet.Peer.Application` and `TfNet.Peer.Adapters.Udp`. The library references only the BCL.
- **Shared with TfNet.Client.** The log port (`ITfNetLog`, `TfNetLogLevel`, `NullTfNetLog`), the
  telemetry names (`TfNetDiagnostics`), the address policy (`AddressPolicy.IsPublic`, applied by the
  relay socket here and by the client's HTTPS and WebSocket connections) and `InputLimits.MaxInputBytesPerTick`
  (checked here by `InputExchangeOptions` and by the client on `match.prepare`). Both libraries create their
  own `ActivitySource`/`Meter` under the same `TfNet` names, so one listener sees both.
- **Opening a relay.** `RelayClient.OpenAsync(udp, token, RelayClientOptions)` is public so the client
  does not need internals; `TfNetClient.OpenRelayAsync(ticket)` calls it with the client's address policy,
  clock and log. No `InternalsVisibleTo`: an architecture test checks there is none.

## Readings of open points

- **ACK (§9.1).** An ACK for a tick this device never sent is dropped. Ticks below `delay` count as held, so
  the first ACK can name `delay − 1`.
- **Window (§9, §9.1).** "More than 128 past what it holds" is read against the highest contiguous tick
  held from that peer; a datagram with any such tick is dropped whole. Inputs are kept for
  `HistoryTicks` (≥ 128) ticks behind the confirmed tick, and this device's own inputs until every peer
  still in the match acknowledged them.
- **Conflicting inputs (§9.1).** Different bytes for a tick still held raise `Desync` once per tick. A tick
  already pruned is not compared.
- **QUIT (§9.1).** After a desync the exchange sends QUIT(2) once and then nothing more; a QUIT received
  is reported (`QuitReasonOf`) but does not by itself stop the exchange: §9.2's drop decides that.
- **PING (§9.1).** `TakeOutgoing` adds one PING per peer every `PingInterval` (1 s by default); up to 8 are
  outstanding per peer. Only a PONG echoing one of them gives a round-trip time.
- **Silent report (§9.2).** `PeerSilent` is raised once when a peer crosses 15 s of silence (again only after
  it was heard and fell silent anew). `held` is `0xFFFFFFFF` when nothing is held yet; ticks below `delay`
  appear in `inputs` as `neutral`. The library raises the event; the game sends it with TfNet.Client's
  `TfNetSession.ReportPeerSilentAsync`, as the game owns the session.
- **Drop (§9.2).** `ApplyDrop` uses `inputs` only for ticks below `from_tick`, ignores ticks it already holds
  with equal bytes, raises `Desync` for different ones, and stops all datagrams to and from that peer. It
  returns false when a tick before `from_tick` is still missing; the game then sends
  `match.reject{reason:"history"}`.
- **Relay (§8.2).** Only our own 20-byte HELLO, echoed, binds; a 4-byte header or another token does not.
  `Dispose` sends BYE without waiting; `DisposeAsync` waits up to 1 s for it.

## Mutations

The stage 4 mutation set, re-run on the split code (faults M4–M10, M12, M17–M19 live in this library; the
others are in [clientlib/NOTES.md](../clientlib/NOTES.md)). Each fault was applied alone, the named test was
run on the build host with `dotnet test --filter`, and the file was restored (the source tree was compared
with a copy afterwards: identical). Every fault made the intended test fail on its assertion; none failed by
timing out.

| # | fault | failing test | failure |
| --- | --- | --- | --- |
| M4 | ticks below `delay` read zeros, not `neutral` | Local_inputs_apply_delay_ticks_after_they_are_read | Assert.Equal: collections differ |
| M5 | ACK = highest tick held, not contiguous | Inputs_with_a_gap_are_held_but_not_confirmed | Assert.Equal: values differ |
| M6 | resend newest ticks first | Resend_window_is_at_most_32_ticks_oldest_first | Assert.Equal: values differ |
| M7 | receive window 129 ticks | Inputs_are_kept_for_128_ticks_and_far_future_ticks_are_dropped | Assert.False failure |
| M8 | conflicting input ignored | Conflicting_input_for_a_held_tick_is_a_desync_and_sends_quit_2 | Assert.Equal: collections differ |
| M9 | `match.drop` inputs not used | Match_drop_fills_missing_ticks_then_reads_neutral | Assert.True failure |
| M10 | relay HELLO answer = 4-byte header | A_header_only_or_foreign_hello_answer_does_not_bind | Assert.Throws: no exception thrown |
| M12 | Domain uses `TfNet.Peer.MatchTag` | Domain_uses_no_public_api_types | Domain uses the public API: InputLedger..ctor IL: TfNet.Peer.MatchTag |
| M17 | desync sends QUIT(1) | Conflicting_input_for_a_held_tick_is_a_desync_and_sends_quit_2 | Assert.Equal: values differ |
| M18 | RTT from any PONG | Pong_counts_only_when_it_echoes_an_outstanding_ping | Assert.Null: value present |
| M19 | silent report after 16 s | Silent_peer_is_interrupted_after_2_s_and_reported_after_15_s | Assert.Equal: values differ |

## Tests

`peerlib/tests/TfNet.Peer.Tests`: 42 test cases (input exchange 30 including theory cases, relay 3, §9.1
vector 1, architecture 8). `MetadataScan.cs` (the metadata reader behind the architecture tests) lives
here and is linked by TfNet.Client.Tests.

## Progress

draft 2 split done: TfNet.Peer 1.0.0-draft.2, 42 tests pass (11 of 11 mutations killed)

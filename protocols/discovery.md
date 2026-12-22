# TF.Net 1 — finding servers

Status: **draft**. Key words as in [protocol.md](protocol.md).

No one decides which servers exist. **Each server signs its own card**; anyone may publish an
**index** that lists cards; clients merge several indexes and check every card themselves. An index can
hide a server from its readers, never forge one.

## 1. Server key

A server has an ECDSA P-256 key pair; keys are sent as the 65-byte uncompressed point. `server_id` = the first 16 bytes of SHA-256(public key), in hex
(32 digits). Its capabilities document (protocol.md §3) carries the same `server_id`.

## 2. Card

```json
{
  "tfnet": "card/1",
  "key": "…(P-256 public key, base64url)",
  "sequence": 1797811200,
  "issued": "2026-12-21T00:00:00Z",
  "expires": "2027-01-20T00:00:00Z",
  "name": "EXAMPLE",
  "capabilities": "https://play.example/.well-known/tfnet",
  "region": "FR",
  "contact": "https://play.example/about",
  "successor": null
}
```

Signed envelope: `{"card": base64url(exact bytes), "signature": base64url(ECDSA P-256 / SHA-256, IEEE P1363,
over "tfnet1/card" ‖ exact bytes)}`. Signing exact bytes avoids any JSON canonicalisation.

A client accepts a card when every rule holds:

1. The signature verifies with `key`. The card's `server_id` is derived from `key` and MUST equal the
   index entry's `id` (§3); an index cannot relabel a card.
2. `capabilities` is `https://<host>/.well-known/tfnet`, no credentials, query or fragment.
3. `issued` − 10 min ≤ now < `expires`, and `expires` − `issued` ≤ 30 days.
4. `sequence` is the Unix time of `issued` in seconds. It is higher than the last one the client
   stored for this `server_id`, or equal with byte-identical card bytes; an equal sequence with
   different bytes is refused. Clients MUST store the sequence of every accepted card atomically and
   keep it across restarts.
5. `name`: a name as in protocol.md §2, up to 32 characters. `region`: ISO 3166-1 alpha-2 or absent.
   Dates are RFC 3339 with seconds and `Z` or an offset.
6. Before showing the server as verified, the client fetches `capabilities`, checks that its
   `server_id` equals the card's, and on connecting checks `welcome.proof` (protocol.md §4.1).

Rule 4 ties the sequence to time, so a stolen key cannot push it years ahead and lock the owner out.

### 2.1 Changing key

To move to a new key, the operator signs, with the **old** key, a card whose `successor` is the new
public key, then publishes cards signed by the new key. A client that trusted the old `server_id`
moves the favourite once the successor's own card and capabilities verify, and keeps the old one until
then. A successor is followed once per discovery (no chains).

A card with `"successor"` and `"name": null` is a **revocation**: the client drops the old ID and
keeps a local tombstone for it, which only the user can clear; no later card of that key is accepted.

**Stolen key.** Signatures cannot tell the owner from a thief who holds the same key: the thief can
publish a successor of its own. An operator whose key is stolen publishes a revocation and tells its
players through another channel (its website, `contact`); players then trust the new `server_id` by
hand.

## 3. Index

```json
{ "tfnet": "index/1", "servers": [ { "id": "8f0c…(32 hex)", "card": "/ipns/k51q…/card.json" } ] }
```

- `card` is `/ipns/<name>/<path>`, `/ipfs/<cid>/<path>` or an `https://` URL.
- An index MAY be published on IPFS (IPNS name or pinned CID) or HTTPS. It carries no trust.
- Clients SHOULD read several indexes, deduplicate by `id`, and keep the accepted card with the highest
  `sequence` (rule 4 decides ties). Keeping or blocking a server is a local choice.

## 4. Fetching

- IPFS content is read through any HTTPS gateway (`https://<gateway>/ipns/<name>/…`) or a local node.
  Gateways are untrusted transports.
- HTTPS only; no redirect followed; no cookie or credential sent; at most 64 KiB per document; a time
  limit per document and for the whole discovery.
- At most 512 entries per index and 1024 cards per discovery; fetches in parallel, at most 8 at once.
- Clients MUST refuse to connect to loopback, private, link-local, shared (100.64/10), benchmark
  (198.18/15), multicast and reserved addresses, and to IPv6 forms that embed them (IPv4-mapped, NAT64,
  6to4), checking every address DNS returns at connection time (so a name cannot rebind to the local
  network). A client MAY allow them for a server the user typed in by hand.
- A malformed or hostile document costs only its own entry.

## 5. Limits of this design

It does not rank servers, prove that a server is honest, or hide a server's address. A server listed
nowhere stays reachable by its URL.

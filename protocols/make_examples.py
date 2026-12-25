#!/usr/bin/env python3
"""Writes protocols/examples/ and protocols/vectors/ (run once; the output is committed).

Vectors use fixed test keys, so anyone can recompute them. Never use these keys elsewhere."""
import base64, hashlib, hmac, json, sys
from pathlib import Path
from cryptography.hazmat.primitives.asymmetric import ec, ed25519
from cryptography.hazmat.primitives.asymmetric.utils import decode_dss_signature
from cryptography.hazmat.primitives import hashes, serialization

sys.path.insert(0, str(Path(__file__).parent))
from canonical import canonical  # noqa: E402

here = Path(__file__).parent
b64 = lambda b: base64.urlsafe_b64encode(b).rstrip(b'=').decode()
uid = lambda n: b64(bytes([n] * 16))


def key(seed):
    k = ec.derive_private_key(int.from_bytes(hashlib.sha256(seed).digest(), 'big') % (2**256 - 2**224 - 1) + 1, ec.SECP256R1())
    pub = k.public_key().public_bytes(serialization.Encoding.X962, serialization.PublicFormat.UncompressedPoint)
    return k, pub


def sign(k, data):
    # RFC 6979 deterministic nonces: the same input always gives the same signature.
    r, s = decode_dss_signature(k.sign(data, ec.ECDSA(hashes.SHA256(), deterministic_signing=True)))
    return r.to_bytes(32, 'big') + s.to_bytes(32, 'big')


def write(path, obj):
    p = here / path
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_text(json.dumps(obj, indent=2, ensure_ascii=False) + '\n')


server_k, server_pub = key(b'tfnet1 test server key - do not use')
server_id = hashlib.sha256(server_pub).digest()[:16]
player_k, player_pub = key(b'tfnet1 test player key - do not use')
player_id = hashlib.sha256(player_pub).digest()[:16].hex()
challenge = hashlib.sha256(b'challenge').digest()

rules = {"mode": "versus", "map": 3, "rounds": 5}
rules_hash = b64(hashlib.sha256(canonical(rules)).digest())
seats = [
    {"seat": 0, "kind": "human", "device": "d1", "player_id": player_id, "name": "LILI", "local": 0, "choice": {"character": 2}, "ready": True},
    {"seat": 1, "kind": "human", "device": "d1", "name": "LILI+1", "local": 1, "choice": {"character": 5}, "ready": True},
    {"seat": 2, "kind": "human", "device": "d2", "name": "ROBIN", "local": 0, "choice": {"character": 0}, "ready": True},
    {"seat": 3, "kind": "bot", "device": "server", "bot": "example-bot@3", "name": "BOT", "ready": True},
]
peers = [{"peer": 0, "device": "d1", "seats": [0, 1]}, {"peer": 1, "device": "d2", "seats": [2]}, {"peer": 2, "device": "server", "seats": [3]}]
inp = {"mode": "rollback", "tick_hz": 60, "input_bytes": 2, "neutral": b64(bytes(2)), "delay": 2, "max_prediction": 8, "state_every": 60}
game = {"id": "example-game", "version": "1.4", "build": "b7c1e0"}
ws = "wss://play.example/tfnet/1"
nonce = hashlib.sha256(b"nonce").digest()
match, seed = uid(7), "9876543210123456789"

places = [{"seat": 0, "place": 1}, {"seat": 1, "place": 3}, {"seat": 2, "place": 2}, {"seat": 3, "place": 3}]

# Client examples.
write('examples/client/hello.json', {"type": "hello", "id": 1, "tfnet": [1], "game": game, "features": ["lobbies", "relay", "direct"], "nonce": b64(nonce), "resume": None})
sig = sign(player_k, b'tfnet1/identify' + server_id + challenge)
write('examples/client/identify.json', {"type": "identify", "id": 2, "key": b64(player_pub), "name": "LILI", "signature": b64(sig)})
two = [{"local": 0, "identified": True}, {"local": 1, "name": "LILI+1"}]
write('examples/client/lobby.create.json', {"type": "lobby.create", "id": 3, "visibility": "private", "rules": rules, "input": inp, "seats": 4, "players": two})
write('examples/client/lobby.list.json', {"type": "lobby.list", "id": 4, "game": "example-game"})
write('examples/client/lobby.join.json', {"type": "lobby.join", "id": 5, "lobby": uid(1), "code": "K7QX2P", "players": [{"local": 0, "name": "ROBIN"}]})
write('examples/client/lobby.spectate.json', {"type": "lobby.spectate", "id": 6, "lobby": uid(1)})
write('examples/client/lobby.leave.json', {"type": "lobby.leave"})
write('examples/client/lobby.update.json', {"type": "lobby.update", "id": 7, "revision": 12, "rules": rules})
write('examples/client/seat.update.json', {"type": "seat.update", "id": 8, "seat": 0, "choice": {"character": 2}, "ready": True})
write('examples/client/seat.bot.json', {"type": "seat.bot", "id": 9, "seat": 3, "bot": "example-bot@3", "where": "server"})
write('examples/client/seat.kick.json', {"type": "seat.kick", "id": 10, "seat": 2})
write('examples/client/seat.clear.json', {"type": "seat.clear", "id": 17, "seat": 3})
write('examples/client/queue.join.json', {"type": "queue.join", "id": 11, "queue": "ranked", "rules": rules, "players": [{"local": 0, "identified": True}]})
write('examples/client/queue.leave.json', {"type": "queue.leave"})
write('examples/client/match.start.json', {"type": "match.start", "id": 12, "revision": 14})


def agreement_doc(peers):
    return {"game": game, "input": inp, "match": match, "peers": peers, "rules_hash": rules_hash, "seats": seats, "seed": seed, "tfnet": 1}


def agreement(peers):
    return hashlib.sha256(b'tfnet1/match\n' + canonical(agreement_doc(peers))).digest()


agree = agreement(peers)
swapped = [dict(peers[0], peer=1), dict(peers[1], peer=0), peers[2]]
write('examples/client/match.ready.json', {"type": "match.ready", "match": match, "agreement": b64(agree)})
write('examples/client/signal.json', {"type": "signal", "match": match, "to": 1, "data": {"sdp": "v=0…", "kind": "offer"}})
write('examples/client/relay.open.json', {"type": "relay.open", "id": 13, "match": match})
write('examples/client/match.reject.json', {"type": "match.reject", "match": match, "reason": "rules_hash"})
write('examples/client/match.peer_silent.json', {"type": "match.peer_silent", "match": match, "peer": 1, "held": 1200, "inputs": b64(bytes([0, 1]) * 128)})
write('examples/client/turn.request.json', {"type": "turn.request", "id": 14, "match": match})
write('examples/client/match.desync.json', {"type": "match.desync", "match": match, "tick": 3600})
write('examples/client/match.result.json', {"type": "match.result", "match": match, "tick": 9123, "outcome": {"winner": 0}, "places": places, "state_hash": b64(bytes(range(8)))})
write('examples/client/leaderboard.get.json', {"type": "leaderboard.get", "id": 15, "queue": "ranked", "offset": 0, "count": 50})
write('examples/client/profile.get.json', {"type": "profile.get", "id": 16, "player_id": player_id})

# Server examples.
proof = sign(server_k, b'tfnet1/server' + nonce + hashlib.sha256(ws.encode()).digest())
write('examples/server/welcome.json', {"type": "welcome", "re": 1, "tfnet": 1, "session": b64(bytes(range(32))), "challenge": b64(challenge), "heartbeat_s": 5, "resume_s": 30, "features": ["lobbies", "relay", "direct"], "key": b64(server_pub), "proof": b64(proof)})
write('examples/server/ok.json', {"type": "ok", "re": 8})
write('examples/server/lobby.left.json', {"type": "lobby.left", "lobby": uid(1), "reason": "kicked"})
write('examples/server/identified.json', {"type": "identified", "re": 2, "player_id": player_id})
write('examples/server/error.json', {"type": "error", "re": 5, "code": "lobby_full", "message": "no free seat"})
write('examples/server/lobby.state.json', {"type": "lobby.state", "re": 3, "lobby": uid(1), "revision": 14, "you": "d1", "host": "d1", "visibility": "private", "code": "K7QX2P", "input": inp, "rules": rules, "rules_hash": rules_hash, "seats": seats, "spectators": 1})
write('examples/server/lobby.list.result.json', {"type": "lobby.list.result", "re": 4, "lobbies": [{"lobby": uid(2), "name": "ROBIN", "rules": rules, "seats_used": 2, "seats": 4, "spectators": 0, "input": {"mode": "rollback", "tick_hz": 60}}]})
write('examples/server/queue.status.json', {"type": "queue.status", "queue": "ranked", "waiting_s": 12, "estimate_s": 30})
write('examples/server/match.prepare.json', {"type": "match.prepare", "match": match, "seed": seed, "game": game, "rules": rules, "rules_hash": rules_hash, "seats": seats, "peers": peers, "input": inp, "link": {"relay": True, "direct": True}, "self": 0})
write('examples/server/match.go.json', {"type": "match.go", "match": match, "report_token": b64(bytes([9] * 24))})
write('examples/server/match.abort.json', {"type": "match.abort", "match": match, "reason": "agreement"})
write('examples/server/match.drop.json', {"type": "match.drop", "match": match, "peer": 1, "from_tick": 1201, "first_tick": 1073, "inputs": b64(bytes([0, 1]) * 128)})
write('examples/server/match.end.json', {"type": "match.end", "match": match, "outcome": {"winner": 0}, "places": places, "rated": False,
    "replay": {"token": b64(bytes([7] * 24)), "formats": ["tfrep"], "max_bytes": 4194304, "expires_s": 600, "purpose": "checking a disputed result"}})
write('examples/server/signal.json', {"type": "signal", "match": match, "from": 0, "data": {"sdp": "v=0…", "kind": "offer"}})
write('examples/server/relay.ticket.json', {"type": "relay.ticket", "re": 13, "match": match, "udp": "relay.example:7000", "token": b64(bytes(range(16))), "expires_s": 3600})
turn_user = '1797811800:' + uid(5)
write('examples/server/turn.credentials.json', {"type": "turn.credentials", "re": 14, "urls": ["turns:turn.example:5349?transport=tcp"], "username": turn_user, "credential": base64.b64encode(hmac.new(b'example secret', turn_user.encode(), 'sha1').digest()).decode(), "ttl_s": 600})
write('examples/server/leaderboard.json', {"type": "leaderboard", "re": 15, "queue": "ranked", "rows": [{"rank": 1, "player_id": player_id, "name": "LILI", "rating": 1612.4, "deviation": 61.2, "matches": 48}]})
write('examples/server/profile.json', {"type": "profile", "re": 16, "player_id": player_id, "name": "LILI", "ratings": {"ranked": {"rating": 1612.4, "deviation": 61.2, "matches": 48}}})

# HTTP documents (capabilities, card, index).
write('examples/http/capabilities.json', {"tfnet": [1], "server_id": server_id.hex(), "name": "EXAMPLE", "ws": ws,
    "games": [{"id": "example-game", "versions": ["1.4"]}],
    "features": {"lobbies": True, "queues": [{"name": "ranked", "game": "example-game", "players": 2, "rated": True, "input": inp}], "relay": True, "turn": False, "direct": True, "spectators": 4, "server_bots": ["example-bot@3"], "reports": True, "replays": ["tfrep"], "leaderboard": True, "rating": "glicko2",
        "p2p": {"peer_id": "12D3KooWEyoppNCUx8Yx66oV9fJnriXwCcXwDDUA2kj6vnc6iDEp", "games": ["example-game"], "addrs": ["/dns4/play.example/tcp/443/wss/p2p/12D3KooWEyoppNCUx8Yx66oV9fJnriXwCcXwDDUA2kj6vnc6iDEp"]}},
    "limits": {"frame_bytes": 65536, "messages_per_second": 20, "local_players": 4, "seats": 8, "report_bytes": 1048576, "report_days": 30, "replay_bytes": 4194304}})
card = {"tfnet": "card/1", "key": b64(server_pub), "sequence": 1797811200, "issued": "2026-12-21T00:00:00Z", "expires": "2027-01-20T00:00:00Z",
        "name": "EXAMPLE", "capabilities": "https://play.example/.well-known/tfnet", "region": "FR", "contact": "https://play.example/about", "successor": None}
card_bytes = json.dumps(card, separators=(',', ':')).encode()
write('examples/http/card.json', card)
env = {"card": b64(card_bytes), "signature": b64(sign(server_k, b'tfnet1/card' + card_bytes))}
write('examples/http/envelope.json', env)
write('examples/http/index.json', {"tfnet": "index/1", "servers": [{"id": server_id.hex(), "card": "/ipns/k51qzi5uqu5dexample/card.json"}]})

# Vectors: inputs and expected outputs, recomputable by any implementation.
datagram_input = bytes([1, 1]) + hashlib.sha256(match.encode()).digest()[:4] + bytes([0]) + (120).to_bytes(4, 'big') + bytes([2]) + bytes([0x01, 0x00, 0x00, 0x02, 0x01, 0x00, 0x00, 0x03])
write('vectors/vectors.json', {
    "note": "Test keys only. Signatures use RFC 6979 deterministic nonces; any valid signature is accepted, so implementations check that these verify and recompute every hash.",
    "identify": {"server_id": server_id.hex(), "challenge": b64(challenge), "key": b64(player_pub), "signature": b64(sig),
                 "signed_bytes": b64(b'tfnet1/identify' + server_id + challenge), "player_id": player_id},
    "server_proof": {"key": b64(server_pub), "server_id": server_id.hex(), "nonce": b64(nonce), "ws": ws, "proof": b64(proof),
                     "signed_bytes": b64(b'tfnet1/server' + nonce + hashlib.sha256(ws.encode()).digest())},
    "card": {"envelope": env, "server_id": server_id.hex()},
    "rules_hash": {"rules": rules, "canonical": canonical(rules).decode(), "rules_hash": rules_hash},
    "agreement": {"object": agreement_doc(peers), "canonical": canonical(agreement_doc(peers)).decode(), "agreement": b64(agree),
                  "with_peers_swapped": {"peers": swapped, "agreement": b64(agreement(swapped))}},
    "datagram_input": {"match": match, "match_tag": hashlib.sha256(match.encode()).digest()[:4].hex(), "from": 0, "first_tick": 120,
                       "count": 2, "seats": 2, "input_bytes": 2, "inputs_hex": ["01000002", "01000003"], "bytes_hex": datagram_input.hex()},
    "relay": {"token_hex": bytes(range(16)).hex(),
              "hello_hex": (bytes([0x54, 0x4E, 1, 1]) + bytes(range(16))).hex(),
              "data_to_1_hex": (bytes([0x54, 0x4E, 1, 2]) + bytes(range(16)) + bytes([1]) + datagram_input).hex(),
              "forwarded_from_0_hex": (bytes([0x54, 0x4E, 1, 2, 0]) + datagram_input).hex(),
              "bye_hex": (bytes([0x54, 0x4E, 1, 3]) + bytes(range(16))).hex()},
    "canonical_refused": ['{"a":1,"a":2}', '{"a":"\\ud800"}', '[1e400]', '[9007199254740993]'],
})

# Over libp2p (p2p.md): three devices, two of them in a match. Only the messages that differ from protocol.md's have an example here.
B58 = '123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz'


def base58(raw):
    n, text = int.from_bytes(raw, 'big'), ''
    while n:
        n, d = divmod(n, 58)
        text = B58[d] + text
    return '1' * (len(raw) - len(raw.lstrip(b'\0'))) + text


def device(seed):
    """(PeerId as text, its multihash bytes) of an Ed25519 test key: identity multihash of the protobuf public key."""
    k = ed25519.Ed25519PrivateKey.from_private_bytes(hashlib.sha256(seed).digest())
    pub = k.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    raw = b'\x00\x24\x08\x01\x12\x20' + pub
    return base58(raw), raw


(host_id, host_raw), (guest_id, guest_raw) = device(b'tfnet1 test device 0 - do not use'), device(b'tfnet1 test device 1 - do not use')
node_id = '12D3KooWEyoppNCUx8Yx66oV9fJnriXwCcXwDDUA2kj6vnc6iDEp'
relay = f'/dns4/relay.example/tcp/443/wss/p2p/{node_id}/p2p-circuit/p2p/'
expires, code2 = '2026-12-22T10:00:30Z', 'K7QX2P'
seek_nonce, seek_nonce2 = (hashlib.sha256(x).digest()[:16] for x in (b'seek nonce 0', b'seek nonce 1'))
sha = lambda *parts: hashlib.sha256(b''.join(parts)).digest()
rank = lambda n, raw: sha(n, raw)
inp2 = {**inp, 'exchange': 'game'}
lobby2, match2 = uid(20), uid(21)
seats2 = [{"seat": 0, "kind": "human", "device": "d1", "name": "LILI", "local": 0, "choice": {"character": 2}, "ready": True},
          {"seat": 1, "kind": "human", "device": "d2", "name": "ROBIN", "local": 0, "choice": {"character": 0}, "ready": True}]
peers2 = [{"peer": 0, "device": "d1", "seats": [0], "peer_id": host_id}, {"peer": 1, "device": "d2", "seats": [1], "peer_id": guest_id}]
r2 = [hashlib.sha256(b'reveal 0').digest(), hashlib.sha256(b'reveal 1').digest()]
commits = [sha(b'tfnet1/commit\n', match2.encode(), raw, r) for raw, r in zip((host_raw, guest_raw), r2)]
seed2 = str(int.from_bytes(sha(b'tfnet1/seed\n', *r2)[:8], 'big'))
doc2 = {"game": game, "input": inp2, "match": match2, "peers": peers2, "rules_hash": rules_hash, "seats": seats2, "seed": seed2, "tfnet": 1}
agree2 = sha(b'tfnet1/match\n', canonical(doc2))
player_sig = sign(player_k, b'tfnet1/p2p-player\n' + host_id.encode() + b'\n' + expires.encode())
identify_signed = b'tfnet1/p2p-identify\n' + host_raw + guest_raw + challenge

write('examples/p2p-topic/lobby.announce.json', {"type": "lobby.announce", "peer": host_id, "expires": expires, "lobby": uid(1), "revision": 4, "name": "LILI'S ROOM", "tfnet": 1,
    "game": game, "rules_hash": rules_hash, "rules": rules, "input": {"mode": "rollback", "tick_hz": 60}, "seats_used": 1, "seats": 4, "addrs": [relay + host_id],
    "player": {"player_id": player_id, "key": b64(player_pub), "sig": b64(player_sig)}})
write('examples/p2p-topic/lobby.closed.json', {"type": "lobby.closed", "peer": host_id, "expires": expires, "lobby": uid(1), "revision": 5})
write('examples/p2p-topic/seek.json', {"type": "seek", "peer": host_id, "expires": expires, "tfnet": 1, "game": game, "rules_hash": rules_hash, "players": 1, "level": 1080, "nonce": b64(seek_nonce), "addrs": [relay + host_id]})
write('examples/p2p-lobby/hello.json', {"type": "hello", "tfnet": [1], "game": game, "addrs": [relay + host_id], "nonce": b64(seek_nonce)})
write('examples/p2p-lobby/welcome.json', {"type": "welcome", "tfnet": 1, "challenge": b64(challenge)})
write('examples/p2p-lobby/match.propose.json', {"type": "match.propose", "queue": "casual", "lobby": lobby2, "code": code2, "rules": rules, "input": inp2, "players": 1})
write('examples/p2p-lobby/lobby.join.json', {"type": "lobby.join", "lobby": lobby2, "code": code2, "players": [{"local": 0, "name": "ROBIN", "ready": False}]})
write('examples/p2p-lobby/lobby.state.json', {"type": "lobby.state", "lobby": lobby2, "revision": 1, "you": "d2", "host": "d1", "visibility": "private", "code": code2, "rules": rules, "rules_hash": rules_hash,
    "input": inp2, "seats": [{**seats2[0], "ready": False}, {**seats2[1], "ready": False}], "spectators": 0})
write('examples/p2p-lobby/lobby.left.json', {"type": "lobby.left", "lobby": lobby2, "reason": "closed", "next": {"peer": host_id, "addrs": [relay + host_id], "lobby": uid(22), "code": "ABCDEF"}})
write('examples/p2p-lobby/match.prepare.json', {"type": "match.prepare", "match": match2, "seed": None, "game": game, "rules": rules, "rules_hash": rules_hash, "seats": seats2, "peers": peers2, "input": inp2,
    "link": {"relay": False, "direct": True}, "self": 1, "addrs": {"0": [relay + host_id], "1": [relay + guest_id]}})
write('examples/p2p-lobby/match.go.json', {"type": "match.go", "match": match2, "agreements": [b64(agree2)] * 2})
write('examples/p2p-lobby/match.result.json', {"type": "match.result", "match": match2, "outcome": {"winner": 0}, "places": [{"seat": 0, "place": 1}, {"seat": 1, "place": 2}]})
write('examples/p2p-lobby/match.end.json', {"type": "match.end", "match": match2, "outcome": {"winner": 0}, "places": [{"seat": 0, "place": 1}, {"seat": 1, "place": 2}], "rated": False})
write('examples/p2p-peer/match.commit.json', {"type": "match.commit", "match": match2, "c": b64(commits[1])})
write('examples/p2p-peer/match.reveal.json', {"type": "match.reveal", "match": match2, "r": b64(r2[1])})
write('examples/p2p-peer/signal.json', {"type": "signal", "match": match2, "data": {"type": "offer", "sdp": "v=0…"}})
invitation = {"v": 1, "peer": host_id, "addrs": [relay + host_id], "lobby": uid(1), "code": code2, "game": game, "expires": expires}
write('examples/p2p-invitation/invitation.json', invitation)

tag2 = sha(match2.encode())[:4]
write('vectors/p2p.json', {
    "note": "Test keys only. Bytes are hex; a PeerId is hashed as its multihash bytes and written in JSON as its usual text.",
    "devices": [{"peer_id": host_id, "multihash_hex": host_raw.hex()}, {"peer_id": guest_id, "multihash_hex": guest_raw.hex()}],
    "seed": {"match": match2, "r": [b64(r) for r in r2], "c": [b64(c) for c in commits], "seed": seed2,
             "with_reveals_swapped": str(int.from_bytes(sha(b'tfnet1/seed\n', *reversed(r2))[:8], 'big'))},
    "agreement": {"object": doc2, "canonical": canonical(doc2).decode(), "agreement": b64(agree2)},
    "rank": {"seeks": [{"peer_id": host_id, "nonce": b64(seek_nonce), "rank_hex": rank(seek_nonce, host_raw).hex()},
                       {"peer_id": guest_id, "nonce": b64(seek_nonce2), "rank_hex": rank(seek_nonce2, guest_raw).hex()}],
             "proposes": min((rank(seek_nonce, host_raw), host_id), (rank(seek_nonce2, guest_raw), guest_id))[1]},
    "player": {"peer": host_id, "expires": expires, "key": b64(player_pub), "player_id": player_id, "sig": b64(player_sig)},
    "identify": {"host": host_id, "device": guest_id, "challenge": b64(challenge), "key": b64(player_pub), "signed_hex": identify_signed.hex(), "signature": b64(sign(player_k, identify_signed))},
    "invitation": {"object": invitation, "fragment": "#tfnet-p2p=" + b64(json.dumps(invitation, separators=(',', ':')).encode())},
    "datagram_game": {"match": match2, "from": 1, "stream": 1, "payload_hex": "c0ffee", "bytes_hex": (bytes([1, 7]) + tag2 + bytes([1, 1]) + bytes.fromhex('c0ffee')).hex()},
    "datagram_ping": {"match": match2, "from": 0, "nonce": 7, "sent_ms": 1000, "bytes_hex": (bytes([1, 4]) + tag2 + bytes([0]) + (7).to_bytes(4, 'big') + (1000).to_bytes(4, 'big')).hex(),
                      "pong_hex": (bytes([1, 5]) + tag2 + bytes([1]) + (7).to_bytes(4, 'big') + (1000).to_bytes(4, 'big')).hex()},
})
print('examples and vectors written')

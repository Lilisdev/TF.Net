#!/usr/bin/env python3
"""Writes protocol/examples/ and protocol/vectors/ (run once; the output is committed).

Vectors use fixed test keys, so anyone can recompute them. Never use these keys elsewhere."""
import base64, hashlib, json, sys
from pathlib import Path
from cryptography.hazmat.primitives.asymmetric import ec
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
inp = {"mode": "rollback", "tick_hz": 60, "input_bytes": 2, "delay": 2, "max_prediction": 8, "state_every": 60}
match, seed, build = uid(7), "9876543210123456789", "b7c1e0"

# Client examples.
write('examples/client/hello.json', {"type": "hello", "id": 1, "tfnet": [1], "game": {"id": "example-game", "version": "1.4", "build": build}, "features": ["relay", "spectators"], "resume": None})
sig = sign(player_k, b'tfnet1/identify' + server_id + challenge)
write('examples/client/identify.json', {"type": "identify", "id": 2, "key": b64(player_pub), "name": "LILI", "signature": b64(sig)})
two = [{"local": 0, "player_id": player_id}, {"local": 1, "name": "LILI+1"}]
write('examples/client/lobby.create.json', {"type": "lobby.create", "id": 3, "visibility": "private", "rules": rules, "seats": 4, "players": two})
write('examples/client/lobby.list.json', {"type": "lobby.list", "id": 4, "game": "example-game"})
write('examples/client/lobby.join.json', {"type": "lobby.join", "id": 5, "lobby": uid(1), "code": "K7QX2", "players": [{"local": 0}]})
write('examples/client/lobby.spectate.json', {"type": "lobby.spectate", "id": 6, "lobby": uid(1)})
write('examples/client/lobby.leave.json', {"type": "lobby.leave"})
write('examples/client/lobby.update.json', {"type": "lobby.update", "id": 7, "revision": 12, "rules": rules})
write('examples/client/seat.update.json', {"type": "seat.update", "id": 8, "seat": 0, "choice": {"character": 2}, "ready": True})
write('examples/client/seat.bot.json', {"type": "seat.bot", "id": 9, "seat": 3, "bot": "example-bot@3", "where": "server"})
write('examples/client/seat.kick.json', {"type": "seat.kick", "id": 10, "seat": 2})
write('examples/client/queue.join.json', {"type": "queue.join", "id": 11, "queue": "ranked", "rules_hash": rules_hash, "players": [{"local": 0, "player_id": player_id}]})
write('examples/client/queue.leave.json', {"type": "queue.leave"})
write('examples/client/match.start.json', {"type": "match.start", "id": 12, "revision": 14})


def agreement(match, seed, rules_hash, build, seats, inp):
    doc = {"build": build, "input": inp, "match": match, "rules_hash": rules_hash, "seats": seats, "seed": seed}
    return hashlib.sha256(b'tfnet1/match\n' + canonical(doc)).digest()


agree = agreement(match, seed, rules_hash, build, seats, inp)
write('examples/client/match.ready.json', {"type": "match.ready", "match": match, "agreement": b64(agree)})
write('examples/client/signal.json', {"type": "signal", "match": match, "to": 1, "data": {"sdp": "v=0…", "kind": "offer"}})
write('examples/client/relay.open.json', {"type": "relay.open", "id": 13, "match": match, "role": "peer"})
write('examples/client/turn.request.json', {"type": "turn.request", "id": 14, "match": match})
write('examples/client/match.desync.json', {"type": "match.desync", "match": match, "tick": 3600})
write('examples/client/match.result.json', {"type": "match.result", "match": match, "tick": 9123, "outcome": {"winner": 0}, "scores": [{"seat": 0, "score": 5}, {"seat": 2, "score": 3}], "state_hash": b64(bytes(range(8)))})
write('examples/client/leaderboard.get.json', {"type": "leaderboard.get", "id": 15, "queue": "ranked", "offset": 0, "count": 50})
write('examples/client/profile.get.json', {"type": "profile.get", "id": 16, "player_id": player_id})

# Server examples.
write('examples/server/welcome.json', {"type": "welcome", "re": 1, "tfnet": 1, "session": b64(bytes(range(32))), "challenge": b64(challenge), "heartbeat_s": 5, "resume_s": 30, "features": ["lobbies", "relay"]})
write('examples/server/identified.json', {"type": "identified", "re": 2, "player_id": player_id})
write('examples/server/error.json', {"type": "error", "re": 5, "code": "lobby_full", "message": "no free seat"})
write('examples/server/lobby.state.json', {"type": "lobby.state", "lobby": uid(1), "revision": 14, "host": "d1", "visibility": "private", "code": "K7QX2", "rules": rules, "rules_hash": rules_hash, "seats": seats, "spectators": 1})
write('examples/server/lobby.list.result.json', {"type": "lobby.list.result", "re": 4, "lobbies": [{"lobby": uid(2), "name": "ROBIN", "rules": rules, "seats_used": 2, "seats": 4, "spectators": 0}]})
write('examples/server/queue.status.json', {"type": "queue.status", "queue": "ranked", "waiting_s": 12, "estimate_s": 30})
write('examples/server/match.prepare.json', {"type": "match.prepare", "match": match, "seed": seed, "rules": rules, "rules_hash": rules_hash, "seats": seats, "peers": peers, "input": inp, "link": {"relay": True, "direct": True}})
write('examples/server/match.go.json', {"type": "match.go", "match": match, "report_token": b64(bytes([9] * 24))})
write('examples/server/match.abort.json', {"type": "match.abort", "match": match, "reason": "agreement"})
write('examples/server/match.peer_lost.json', {"type": "match.peer_lost", "match": match, "peer": 1})
write('examples/server/match.end.json', {"type": "match.end", "match": match, "outcome": {"winner": 0}, "scores": [{"seat": 0, "score": 5}, {"seat": 2, "score": 3}], "rated": True})
write('examples/server/signal.json', {"type": "signal", "match": match, "from": 0, "data": {"sdp": "v=0…", "kind": "offer"}})
write('examples/server/relay.ticket.json', {"type": "relay.ticket", "re": 13, "match": match, "udp": "relay.example:7000", "token": b64(bytes(range(16))), "expires_s": 3600})
write('examples/server/turn.credentials.json', {"type": "turn.credentials", "re": 14, "urls": ["turns:turn.example:5349?transport=tcp"], "username": f"1766275800:{match}", "credential": "c2VjcmV0", "ttl_s": 600})
write('examples/server/leaderboard.json', {"type": "leaderboard", "re": 15, "queue": "ranked", "rows": [{"rank": 1, "player_id": player_id, "name": "LILI", "rating": 1612.4, "deviation": 61.2, "matches": 48}]})
write('examples/server/profile.json', {"type": "profile", "re": 16, "player_id": player_id, "name": "LILI", "ratings": {"ranked": {"rating": 1612.4, "deviation": 61.2, "matches": 48}}})

# HTTP documents (capabilities, card, index).
write('examples/http/capabilities.json', {"tfnet": 1, "server_id": server_id.hex(), "name": "EXAMPLE", "ws": "wss://play.example/tfnet/1",
    "games": [{"id": "example-game", "versions": ["1.4"]}],
    "features": {"lobbies": True, "queues": ["casual", "ranked"], "relay": True, "turn": False, "spectators": 4, "server_bots": ["example-bot@3"], "reports": True, "leaderboard": True, "rating": "glicko2"},
    "limits": {"frame_bytes": 65536, "messages_per_second": 20, "local_players": 4, "seats": 8, "report_bytes": 8388608, "report_days": 30}})
card = {"tfnet": "card/1", "key": b64(server_pub), "sequence": 1766275200, "issued": "2026-12-21T00:00:00Z", "expires": "2027-01-20T00:00:00Z",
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
    "card": {"envelope": env, "server_id": server_id.hex()},
    "rules_hash": {"rules": rules, "canonical": canonical(rules).decode(), "rules_hash": rules_hash},
    "agreement": {"match": match, "seed": seed, "rules_hash": rules_hash, "build": build, "seats": seats, "input": inp,
                  "canonical": canonical({"build": build, "input": inp, "match": match, "rules_hash": rules_hash, "seats": seats, "seed": seed}).decode(), "agreement": b64(agree)},
    "datagram_input": {"match": match, "match_tag": hashlib.sha256(match.encode()).digest()[:4].hex(), "from": 0, "first_tick": 120,
                       "count": 2, "seats": 2, "input_bytes": 2, "inputs_hex": ["01000002", "01000003"], "bytes_hex": datagram_input.hex()},
})
print('examples and vectors written')

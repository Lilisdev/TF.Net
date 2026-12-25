#!/usr/bin/env python3
"""Checks protocols/: every example against its schema, every message type has an example, every
documented error code is in the schema, and the vectors recompute (hashes, signatures, bytes).

Usage: python3 protocols/check.py        Exit status 1 on any failure."""
import base64
import hashlib
import json
import re
import sys
from pathlib import Path

from jsonschema import Draft202012Validator
from referencing import Registry, Resource

here = Path(__file__).resolve().parent
sys.path.insert(0, str(here))
from canonical import canonical  # noqa: E402

failures = []


def fail(what):
    failures.append(what)
    print('FAIL', what)


def unb64(s):
    return base64.urlsafe_b64decode(s + '=' * (-len(s) % 4))


schemas = {p.name: json.loads(p.read_text()) for p in sorted((here / 'schema').glob('*.json'))}
registry = Registry().with_resources((s['$id'], Resource.from_contents(s)) for s in schemas.values())
validators = {n: Draft202012Validator(s, registry=registry) for n, s in schemas.items()}
for name, schema in schemas.items():
    Draft202012Validator.check_schema(schema)

checked = 0
which = {'client': 'client.json', 'server': 'server.json', 'p2p-topic': 'p2p-topic.json', 'p2p-lobby': 'p2p-lobby.json', 'p2p-peer': 'p2p-peer.json'}
http = {'capabilities.json': 'capabilities.json', 'card.json': 'card.json', 'envelope.json': 'envelope.json', 'index.json': 'index.json', 'invitation.json': 'p2p-invitation.json'}
seen = {side: set() for side in which}
for path in sorted((here / 'examples').rglob('*.json')):
    rel = path.relative_to(here / 'examples')
    doc = json.loads(path.read_text())
    schema = which.get(rel.parts[0]) or http.get(rel.name)
    if not schema:
        fail(f'{rel}: no schema for this example')
        continue
    errors = sorted(validators[schema].iter_errors(doc), key=lambda e: list(e.path))
    for e in errors:
        fail(f'{rel}: {"/".join(map(str, e.path))}: {e.message[:160]}')
    if rel.parts[0] in seen:
        seen[rel.parts[0]].add(doc.get('type'))
        if doc.get('type') + '.json' != rel.name:
            fail(f'{rel}: file name does not match type {doc.get("type")}')
    checked += 1

# On a libp2p lobby stream most messages are protocol.md's own: their example is that of the schema they point to.
borrowed = {c['if']['properties']['type']['const'] for c in schemas['p2p-lobby.json']['allOf'] if list(c['then']) == ['$ref']}
for t in sorted(borrowed):
    side = 'client' if t in seen['client'] else 'server'
    for e in validators['p2p-lobby.json'].iter_errors(json.loads((here / 'examples' / side / f'{t}.json').read_text())):
        fail(f'p2p-lobby, {side}/{t}: {e.message[:160]}')
for side, schema in which.items():
    missing = set(schemas[schema]['properties']['type']['enum']) - seen[side] - (borrowed if side == 'p2p-lobby' else set())
    for t in sorted(missing):
        fail(f'{side} message {t} has no example')

# Documented error codes (protocol.md §4.4) = schema enum.
doc = (here / 'protocol.md').read_text()
table = doc[doc.index('### 4.4'):doc.index('## 5.')]
documented = set(re.findall(r'`([a-z_]+)`', table.split('| --- | --- |')[1]))
enum = set(next(c['then']['properties']['code']['enum'] for c in schemas['server.json']['allOf'] if c['if']['properties']['type']['const'] == 'error'))
if documented != enum:
    fail(f'error codes differ: only in doc {sorted(documented - enum)}, only in schema {sorted(enum - documented)}')

# Vectors.
from cryptography.exceptions import InvalidSignature  # noqa: E402
from cryptography.hazmat.primitives import hashes  # noqa: E402
from cryptography.hazmat.primitives.asymmetric import ec  # noqa: E402
from cryptography.hazmat.primitives.asymmetric.utils import encode_dss_signature  # noqa: E402


def verify(pub, sig, data):
    key = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), pub)
    try:
        key.verify(encode_dss_signature(int.from_bytes(sig[:32], 'big'), int.from_bytes(sig[32:], 'big')), data, ec.ECDSA(hashes.SHA256()))
        return True
    except InvalidSignature:
        return False


v = json.loads((here / 'vectors' / 'vectors.json').read_text())
i = v['identify']
signed = b'tfnet1/identify' + bytes.fromhex(i['server_id']) + unb64(i['challenge'])
if unb64(i['signed_bytes']) != signed:
    fail('identify: signed bytes')
if not verify(unb64(i['key']), unb64(i['signature']), signed):
    fail('identify: signature does not verify')
if verify(unb64(i['key']), unb64(i['signature']), signed + b'x'):
    fail('identify: signature verifies altered bytes')
if hashlib.sha256(unb64(i['key'])).digest()[:16].hex() != i['player_id']:
    fail('identify: player_id')

c = v['card']
card_bytes = unb64(c['envelope']['card'])
card = json.loads(card_bytes)
if not verify(unb64(card['key']), unb64(c['envelope']['signature']), b'tfnet1/card' + card_bytes):
    fail('card: signature does not verify')
if hashlib.sha256(unb64(card['key'])).digest()[:16].hex() != c['server_id']:
    fail('card: server_id')
import datetime  # noqa: E402
issued = datetime.datetime.fromisoformat(card['issued'].replace('Z', '+00:00'))
if card['sequence'] != int(issued.timestamp()):
    fail('card: sequence is not the Unix time of issued (discovery.md §2 rule 4)')
for e in validators['card.json'].iter_errors(card):
    fail(f'card: {e.message[:160]}')

r = v['rules_hash']
if canonical(r['rules']).decode() != r['canonical'] or base64.urlsafe_b64encode(hashlib.sha256(canonical(r['rules'])).digest()).rstrip(b'=').decode() != r['rules_hash']:
    fail('rules_hash')

a = v['agreement']
if canonical(a['object']).decode() != a['canonical']:
    fail('agreement: canonical form')
h = lambda o: base64.urlsafe_b64encode(hashlib.sha256(b'tfnet1/match\n' + canonical(o)).digest()).rstrip(b'=').decode()
if h(a['object']) != a['agreement']:
    fail('agreement: hash')
if sorted(a['object']) != ['game', 'input', 'match', 'peers', 'rules_hash', 'seats', 'seed', 'tfnet']:
    fail('agreement: members differ from protocol.md §7')
swapped = dict(a['object'], peers=a['with_peers_swapped']['peers'])
if h(swapped) != a['with_peers_swapped']['agreement'] or h(swapped) == a['agreement']:
    fail('agreement: peer order must change the hash')
prep = json.loads((here / 'examples' / 'server' / 'match.prepare.json').read_text())
ready = json.loads((here / 'examples' / 'client' / 'match.ready.json').read_text())
if any(prep[k] != a['object'][k] for k in ('game', 'match', 'seed', 'rules_hash', 'seats', 'input', 'peers')) or ready['agreement'] != a['agreement']:
    fail('agreement: examples and vector disagree')
if base64.urlsafe_b64encode(hashlib.sha256(canonical(prep['rules'])).digest()).rstrip(b'=').decode() != prep['rules_hash']:
    fail('match.prepare: rules_hash')
if len(unb64(prep['input']['neutral'])) != prep['input']['input_bytes']:
    fail('match.prepare: neutral is not input_bytes long')
for peer in prep['peers']:
    if 7 + 5 + len(peer['seats']) * prep['input']['input_bytes'] + 21 > 1200:
        fail('match.prepare: one tick does not fit in 1200 bytes')

sp = v['server_proof']
signed = b'tfnet1/server' + unb64(sp['nonce']) + hashlib.sha256(sp['ws'].encode()).digest()
if unb64(sp['signed_bytes']) != signed or not verify(unb64(sp['key']), unb64(sp['proof']), signed):
    fail('server_proof: does not verify')
if hashlib.sha256(unb64(sp['key'])).digest()[:16].hex() != sp['server_id'] or sp['server_id'] != c['server_id']:
    fail('server_proof: key is not the card key')
welcome = json.loads((here / 'examples' / 'server' / 'welcome.json').read_text())
if welcome['proof'] != sp['proof'] or welcome['key'] != sp['key']:
    fail('server_proof: welcome example disagrees')

from canonical import parse  # noqa: E402
for text in v['canonical_refused']:
    try:
        parse(text)
        fail(f'canonical: accepted {text}')
    except ValueError:
        pass

d = v['datagram_input']
tag = hashlib.sha256(d['match'].encode()).digest()[:4]
built = bytes([1, 1]) + tag + bytes([d['from']]) + d['first_tick'].to_bytes(4, 'big') + bytes([d['count']]) + b''.join(bytes.fromhex(x) for x in d['inputs_hex'])
if tag.hex() != d['match_tag'] or built.hex() != d['bytes_hex']:
    fail('datagram_input: bytes')

rl = v['relay']
tok = bytes.fromhex(rl['token_hex'])
if bytes.fromhex(rl['hello_hex']) != b'TN\x01\x01' + tok or bytes.fromhex(rl['bye_hex']) != b'TN\x01\x03' + tok:
    fail('relay: HELLO/BYE bytes')
if bytes.fromhex(rl['data_to_1_hex']) != b'TN\x01\x02' + tok + b'\x01' + built or bytes.fromhex(rl['forwarded_from_0_hex']) != b'TN\x01\x02\x00' + built:
    fail('relay: DATA bytes')

# Over libp2p (vectors/p2p.json), from the raw values only.
w = json.loads((here / 'vectors' / 'p2p.json').read_text())
B58 = '123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz'
sha = lambda *parts: hashlib.sha256(b''.join(parts)).digest()
b64 = lambda b: base64.urlsafe_b64encode(b).rstrip(b'=').decode()


def multihash(peer_id):
    n = 0
    for ch in peer_id:
        n = n * 58 + B58.index(ch)
    return b'\0' * (len(peer_id) - len(peer_id.lstrip('1'))) + n.to_bytes((n.bit_length() + 7) // 8, 'big')


for x in w['devices']:
    raw = multihash(x['peer_id'])
    if raw.hex() != x['multihash_hex'] or raw[:6] != bytes.fromhex('002408011220') or len(raw) != 38:
        fail('p2p devices: the multihash is not that of an Ed25519 PeerId')
ids = [multihash(x['peer_id']) for x in w['devices']]
sd = w['seed']
reveals = [unb64(r) for r in sd['r']]
if any(len(r) != 32 for r in reveals) or [b64(sha(b'tfnet1/commit\n', sd['match'].encode(), i, r)) for i, r in zip(ids, reveals)] != sd['c']:
    fail('p2p seed: commits')
if str(int.from_bytes(sha(b'tfnet1/seed\n', *reveals)[:8], 'big')) != sd['seed']:
    fail('p2p seed: seed')
if str(int.from_bytes(sha(b'tfnet1/seed\n', *reveals[::-1])[:8], 'big')) != sd['with_reveals_swapped'] or sd['with_reveals_swapped'] == sd['seed']:
    fail('p2p seed: the order of the reveals must change it')
pa = w['agreement']
if canonical(pa['object']).decode() != pa['canonical'] or h(pa['object']) != pa['agreement']:
    fail('p2p agreement: hash')
if sorted(pa['object']) != sorted(a['object']) or [p.get('peer_id') for p in pa['object']['peers']] != [x['peer_id'] for x in w['devices']]:
    fail('p2p agreement: members, or a peer without its peer_id')
if pa['object']['seed'] != sd['seed'] or pa['object']['match'] != sd['match']:
    fail('p2p agreement: not the seed that was drawn')
game_ok = pa['object']['game']
ex = lambda name: json.loads((here / 'examples' / name).read_text())
prep = ex('p2p-lobby/match.prepare.json')
if any(prep[k] != pa['object'][k] for k in ('game', 'match', 'rules_hash', 'seats', 'input', 'peers')) or b64(sha(canonical(prep['rules']))) != prep['rules_hash']:
    fail('p2p agreement: match.prepare example and vector disagree')
if ex('p2p-lobby/match.go.json')['agreements'] != [pa['agreement']] * len(prep['peers']):
    fail('p2p agreement: match.go example')
if ex('p2p-peer/match.commit.json')['c'] != sd['c'][1] or ex('p2p-peer/match.reveal.json')['r'] != sd['r'][1]:
    fail('p2p seed: examples and vector disagree')
ranks = [(sha(unb64(x['nonce']), multihash(x['peer_id'])), x) for x in w['rank']['seeks']]
if any(r.hex() != x['rank_hex'] for r, x in ranks) or min(ranks, key=lambda t: t[0])[1]['peer_id'] != w['rank']['proposes']:
    fail('p2p rank')
pl = w['player']
if not verify(unb64(pl['key']), unb64(pl['sig']), f"tfnet1/p2p-player\n{pl['peer']}\n{pl['expires']}".encode()) or hashlib.sha256(unb64(pl['key'])).digest()[:16].hex() != pl['player_id']:
    fail('p2p player: signature or player_id')
ident = w['identify']
signed = b'tfnet1/p2p-identify\n' + multihash(ident['host']) + multihash(ident['device']) + unb64(ident['challenge'])
if ident['signed_hex'] != signed.hex() or not verify(unb64(ident['key']), unb64(ident['signature']), signed):
    fail('p2p identify: does not verify')
inv = w['invitation']
if not inv['fragment'].startswith('#tfnet-p2p=') or json.loads(unb64(inv['fragment'].split('=', 1)[1])) != inv['object'] or inv['object'] != ex('p2p-invitation/invitation.json'):
    fail('p2p invitation: fragment')
g, pi = w['datagram_game'], w['datagram_ping']
head = lambda kind, x, sender: bytes([1, kind]) + hashlib.sha256(x['match'].encode()).digest()[:4] + bytes([sender])
if (head(7, g, g['from']) + bytes([g['stream']]) + bytes.fromhex(g['payload_hex'])).hex() != g['bytes_hex']:
    fail('p2p datagram: GAME')
body = pi['nonce'].to_bytes(4, 'big') + pi['sent_ms'].to_bytes(4, 'big')
if (head(4, pi, 0) + body).hex() != pi['bytes_hex'] or (head(5, pi, 1) + body).hex() != pi['pong_hex']:
    fail('p2p datagram: PING, PONG')

# What the p2p schemas must refuse.
refused = [('p2p-lobby', 'match.prepare', {'seed': '1'}), ('p2p-lobby', 'match.prepare', {'peers': [{k: v for k, v in prep['peers'][0].items() if k != 'peer_id'}]}),
           ('p2p-lobby', 'match.prepare', {'link': {'relay': True, 'direct': True}}), ('p2p-lobby', 'match.go', {'agreements': None}), ('p2p-lobby', 'match.end', {'rated': True}),
           ('p2p-lobby', 'hello', {'tfnet': 1}), ('p2p-lobby', 'match.propose', {'code': 'abc'}), ('p2p-lobby', 'lobby.join', {'type': 'player'}),
           ('p2p-peer', 'signal', {'data': {'type': 'pranswer', 'sdp': ''}}), ('p2p-peer', 'match.commit', {'c': 'x'}), ('p2p-topic', 'seek', {'players': 0}), ('p2p-topic', 'lobby.announce', {'game': {**game_ok, 'id': 'Bad Id'}})]
for side, name, change in refused:
    if validators[which[side]].is_valid({**ex(f'{side}/{name}.json'), **change}):
        fail(f'{side}/{name}: accepted {change}')

# Canonical form edge cases (RFC 8785 §3.2): key order by UTF-16 code units, numbers.
cases = [({"b": 1, "a": [True, None, "é"]}, '{"a":[true,null,"é"],"b":1}'),
         ({"\u20ac": 1, "\U0001F600": 2, "\uFB33": 4, "a": 3}, '{"a":3,"\u20ac":1,"\U0001F600":2,"\uFB33":4}'),
         ([1.5, 100.0, 1e21, 1e-7], '[1.5,100,1e+21,1e-7]')]
for value, expected in cases:
    if canonical(value).decode() != expected:
        fail(f'canonical {value!r}: {canonical(value).decode()} != {expected}')

print(f'{len(refused)} p2p messages refused')
print(f'{checked} examples, {len(schemas)} schemas, vectors checked, {len(failures)} failure(s)')
sys.exit(1 if failures else 0)

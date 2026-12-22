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
which = {'client': 'client.json', 'server': 'server.json'}
http = {'capabilities.json': 'capabilities.json', 'card.json': 'card.json', 'envelope.json': 'envelope.json', 'index.json': 'index.json'}
seen = {'client': set(), 'server': set()}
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

for side, schema in which.items():
    missing = set(schemas[schema]['properties']['type']['enum']) - seen[side]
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

# Canonical form edge cases (RFC 8785 §3.2): key order by UTF-16 code units, numbers.
cases = [({"b": 1, "a": [True, None, "é"]}, '{"a":[true,null,"é"],"b":1}'),
         ({"\u20ac": 1, "\U0001F600": 2, "\uFB33": 4, "a": 3}, '{"a":3,"\u20ac":1,"\U0001F600":2,"\uFB33":4}'),
         ([1.5, 100.0, 1e21, 1e-7], '[1.5,100,1e+21,1e-7]')]
for value, expected in cases:
    if canonical(value).decode() != expected:
        fail(f'canonical {value!r}: {canonical(value).decode()} != {expected}')

print(f'{checked} examples, {len(schemas)} schemas, vectors checked, {len(failures)} failure(s)')
sys.exit(1 if failures else 0)

"""RFC 8785 JSON canonicalisation for the values TF.Net hashes (objects, arrays, strings, integers,
booleans, null; finite floats with the ECMAScript number form)."""
import json
import math


def _number(n):
    if isinstance(n, bool):
        raise TypeError('bool is not a number')
    if isinstance(n, int):
        if abs(n) > 2**53 - 1:
            raise ValueError('integers above 2^53 must be sent as strings')
        return str(n)
    if not math.isfinite(n):
        raise ValueError('NaN and infinities are not JSON')
    if n == int(n) and abs(n) < 1e21:
        return str(int(n))
    r = repr(n)  # shortest round-trip form, then the ECMAScript exponent form
    if 'e' in r:
        m, e = r.split('e')
        return f"{m}e{'+' if int(e) > 0 else '-'}{abs(int(e))}"
    return r


def _encode(v):
    if v is None:
        return 'null'
    if v is True:
        return 'true'
    if v is False:
        return 'false'
    if isinstance(v, (int, float)):
        return _number(v)
    if isinstance(v, str):
        if any(0xD800 <= ord(c) <= 0xDFFF for c in v):
            raise ValueError('lone surrogate')
        return json.dumps(v, ensure_ascii=False)
    if isinstance(v, list):
        return '[' + ','.join(_encode(x) for x in v) + ']'
    if isinstance(v, dict):
        keys = sorted(v, key=lambda k: k.encode('utf-16-be'))
        return '{' + ','.join(json.dumps(k, ensure_ascii=False) + ':' + _encode(v[k]) for k in keys) + '}'
    raise TypeError(type(v).__name__)


def canonical(value):
    return _encode(value).encode('utf-8')


def _no_duplicates(pairs):
    keys = [k for k, _ in pairs]
    if len(keys) != len(set(keys)):
        raise ValueError('duplicate member name')
    return dict(pairs)


def _big(text):
    f = float(text)
    if not math.isfinite(f):
        raise ValueError('number out of range')
    return f


def parse(text):
    """Parses hashable JSON (protocol.md §2): refuses duplicate names, lone surrogates, non-finite numbers
    and integers beyond ±(2^53 − 1)."""
    value = json.loads(text, object_pairs_hook=_no_duplicates, parse_float=_big,
                       parse_constant=lambda c: (_ for _ in ()).throw(ValueError(c)))
    canonical(value)
    return value

"""RFC 8785 JSON canonicalisation for the values TF.Net hashes (objects, arrays, strings, integers,
booleans, null; finite floats with the ECMAScript number form)."""
import json
import math


def _number(n):
    if isinstance(n, bool):
        raise TypeError('bool is not a number')
    if isinstance(n, int):
        if abs(n) > 2**53:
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
        return json.dumps(v, ensure_ascii=False)
    if isinstance(v, list):
        return '[' + ','.join(_encode(x) for x in v) + ']'
    if isinstance(v, dict):
        keys = sorted(v, key=lambda k: k.encode('utf-16-be'))
        return '{' + ','.join(json.dumps(k, ensure_ascii=False) + ':' + _encode(v[k]) for k in keys) + '}'
    raise TypeError(type(v).__name__)


def canonical(value):
    return _encode(value).encode('utf-8')

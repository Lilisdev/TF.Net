"""Checks the state vectors of protocol/vectors/: each .json names a .bin, its size and its SHA-256
(the MatchEnded.checksum rule of section 9.5: SHA-256 of the captured state, uppercase hex).

Usage: python3 -I protocol/conformance/check_vectors.py protocol
"""
import hashlib
import json
import pathlib
import sys


def main(root):
    failures = []
    entries = sorted((pathlib.Path(root) / "vectors").rglob("*.json"))
    for meta in entries:
        v = json.loads(meta.read_text())
        data = (meta.parent / v["file"]).read_bytes()
        if len(data) != v["bytes"]:
            failures.append(f"{meta.name}: {len(data)} bytes, expected {v['bytes']}")
        digest = hashlib.sha256(data).hexdigest().upper()
        if digest != v["sha256"]:
            failures.append(f"{meta.name}: sha256 {digest}, expected {v['sha256']}")
    for f in failures:
        print("FAIL", f)
    print(f"{len(entries)} vector(s), {len(failures)} failure(s)")
    return 1 if failures or not entries else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1] if len(sys.argv) > 1 else "protocol"))

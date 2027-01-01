"""Shared immutable inputs for the Runner K16 adapter."""
import hashlib
import json


def read(path):
    return json.loads(path.read_bytes())


def write(path, value):
    temp = path.with_suffix(path.suffix + ".new")
    temp.write_text(json.dumps(value, ensure_ascii=False, sort_keys=True), encoding="utf8")
    temp.replace(path)


def digest(path, algorithm="sha256"):
    h = hashlib.new(algorithm)
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(block)
    return h.hexdigest()


def check(ok, reason):
    if not ok:
        raise ValueError(reason)

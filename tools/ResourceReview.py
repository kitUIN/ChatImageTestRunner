"""Review a worker's content-addressed inventory without sending local paths or credentials.

No file is released by default. An approval is scoped to exact SHA-256s in the
reviewed catalog. The license decision must be made by the resource owner.
"""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re


def read(path):
    return json.loads(path.read_bytes())


def resources(catalog):
    index = read(catalog)
    if index["version"] != 1:
        raise ValueError("Unsupported catalog")
    items = {}
    for item, profile in index["profiles"].items():
        key = profile["files"]["sha256"]
        if not re.fullmatch("[0-9a-f]{64}", key):
            raise ValueError("Invalid digest")
        raw = (catalog.parent/"objects"/key).read_bytes()
        if hashlib.sha256(raw).hexdigest() != key:
            raise ValueError("Incorrect manifest " + item)
        for file in json.loads(raw):
            sha = file["sha256"]
            if not re.fullmatch("[0-9a-f]{64}",sha):
                raise ValueError("Invalid object digest")
            record = items.setdefault(sha,dict(size=file["size"], names=[], items=[]))
            if item not in record["items"]:
                record["items"].append(item)
            if file["path"] not in record["names"]:
                record["names"].append(file["path"])
    return items


def group(name):
    first = name.split("/")[0]
    if first == "py":
        return "python"
    if re.fullmatch(r"j\d+",first):
        return "java"
    if name in ("observer.jar","observer.json","client.json","server.json","CIPlayerTrace.jar","server/CIChannelAudit.jar"):
        return "test-driver"
    if first == "mods":
        return "product"
    if first == "assets":
        return "assets"
    if name.startswith("game/libraries/"):
        return "libraries"
    return first


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--catalog",type=Path,required=True)
    p.add_argument("--missing",type=Path)
    p.add_argument("--report",type=Path)
    p.add_argument("--allow",action="append",default=[],help="explicitly reviewed group name or individual SHA-256")
    p.add_argument("--output",type=Path)
    args=p.parse_args()
    items=resources(args.catalog)
    missing=set(read(args.missing)) if args.missing else set(items)
    if missing-set(items):
        raise ValueError("Worker requested objects outside this inventory")
    details=[dict(sha256=sha,**items[sha],groups=sorted(set(map(group,items[sha]["names"])))) for sha in sorted(missing)]
    counts=Counter(g for row in details for g in row["groups"])
    if args.report:
        with args.report.open("x",encoding="utf8") as stream:
            json.dump(details,stream,indent=2)
    if set(args.allow)-set(counts)-set(missing):
        raise ValueError("Unknown group or object")
    allowed=[row["sha256"] for row in details if row["sha256"] in args.allow or set(row["groups"])<=set(args.allow)]
    if args.output:
        with args.output.open("x",encoding="ascii") as stream:
            stream.writelines(sha+"\n" for sha in allowed)
    print(json.dumps(dict(groups=counts,objects=len(missing),allowed=len(allowed),denied=len(missing)-len(allowed))))


if __name__=="__main__":
    main()

"""Prepare unsigned V44 network and recovery observer replacements without launching the game."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

from BuildNativeRecovery import pack, require, verified
from BuildPartner import PINS

SOURCE = Path(__file__).resolve().parent / "observers/v44"
BASE = "45e631c33790bb9efa99be2476628f7691073b93f0a4a297cbab50c4cc264ebc"
RECOVERY = "82744f2459cd7dfe2e4b170d787a2e6d8a68aa835ebf7b3e4611da9591146874"
R05 = "ec1fc9a89df94045f75622173895ec17b1bcb2c5d7f045a507c4529ff407801a"
PRODUCT = "9ed8d1faa3dbd696e6de6c675f524f522fc785a16c5aaa3fb09f0ba46051224f"
CLIENT = "f3490c884ea442e5581ef2305f17c2a1bfa469d2a3c70a5b54b4853e84a9af45"
LOADER = "14738ecbf2b5322536c78c0a1de678ba457b3244a891f31efb5bac89eadee172"
WIRE_FIXED = {
    BASE: "7108f0ca578c34d3b277c13692cc3e67d38b28a6243572a51eb05ec5205b27c8",
    RECOVERY: "cef1024eda332aaed51e6fe75391cbde829e2975a76b16ff494d02aaff3cf9c5",
    R05: "d1c1fc07c1527b0b7bd354de48d31b7bf2b9f24d1fbe9dc0b1078560f4305778",
}
NETWORK = "chatimage/tests/ChatImageNetwork.class"
WIRE = "chatimage/tests/ChatImageWire.class"
HELPER = "chatimage/tests/V44Payload.class"


def sha(raw):
    return hashlib.sha256(raw).hexdigest()


def read(objects, pin):
    src = objects / pin["sha256"]
    require(src.stat().st_size == pin["size"], "unexpected file size")
    return verified(src, pin["sha256"]).read_bytes()


def compile_tools(jdk, temp, objects, files):
    libs = temp / "libs"
    libs.mkdir()
    mapping = {item["path"]: item for item in files}
    cfg = json.loads(read(objects, mapping["client.json"]))
    require((cfg["mc"], cfg["build"], cfg["client"]) == ("1.20.2", "20.2.93", "V44"), "wrong client")
    with zipfile.ZipFile(verified(objects / PRODUCT, PRODUCT)) as jar:
        core, = [f for f in jar.namelist() if f.endswith("/ChatImageCode-2.0.0.jar")]
        (libs / "core.jar").write_bytes(jar.read(core))
    mapped, = [path for path in mapping if path.startswith("game/libraries/net/minecraft/client/")
               and path.endswith("-srg.jar")]
    dependencies = [CLIENT, LOADER, PRODUCT, mapping[mapped]["sha256"],
                    *(mapping[path]["sha256"] for path in cfg["classpath"])]
    for i, digest in enumerate(dict.fromkeys(dependencies)):
        shutil.copyfile(verified(objects / digest, digest), libs / f"{i}.jar")
    name = "asm-9.10.1.jar"
    cache = Path.home() / ".gradle/caches/modules-2/files-2.1/org.ow2.asm/asm/9.10.1"
    asm, = cache.glob("*/" + name)
    shutil.copyfile(verified(asm, PINS[name]), temp / name)
    cp = os.pathsep.join([".", name, "libs/*"])

    def run(tool, *argv):
        evidence = Path(tempfile.mkdtemp(dir=temp))
        env = dict(os.environ, CHATIMAGE_ROLE="network-A", CHATIMAGE_EVIDENCE=str(evidence))
        subprocess.run([jdk / "bin" / (tool + ".exe"), *argv], cwd=temp, check=True,
                       timeout=90, env=env, stdin=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)

    run("javac", "-proc:none", "--release", "17", "-encoding", "UTF-8", "-cp", cp, "-d", ".",
        SOURCE / "PatchWire.java", SOURCE / "V44Payload.java", SOURCE / "CheckWire.java",
        SOURCE / "PatchStartup.java", SOURCE / "CheckStartup.java")

    helper = (temp / HELPER).read_bytes()
    (temp / HELPER).unlink()  # CheckWire must load this class from the new observer jar.

    def patch(raw):
        previous = sha(raw)
        old = temp / (previous + ".jar")
        old.write_bytes(raw)
        with zipfile.ZipFile(old) as jar:
            entries = {n: jar.read(n) for n in jar.namelist()}
        wire_fixed = previous in WIRE_FIXED.values()
        require((HELPER in entries) == wire_fixed and WIRE in entries and NETWORK in entries,
                "unexpected V44 observer")
        targets = [(NETWORK, "PatchStartup")]
        if not wire_fixed:
            targets.append((WIRE, "PatchWire"))
            entries[HELPER] = helper
        for target, tool in targets:
            src, dst = temp / (previous + tool + ".old"), temp / (previous + tool + ".new")
            src.write_bytes(entries[target])
            run("java", "-cp", cp, tool, src, dst)
            entries[target] = dst.read_bytes()
        result = pack(entries)
        new = temp / (sha(result) + ".jar")
        new.write_bytes(result)
        for observer, mode in [(old, "baseline"), (new, "fixed")]:
            args = ("-Xverify:all", "-cp", str(observer) + os.pathsep + cp)
            run("java", *args, "CheckWire", "fixed" if wire_fixed else mode)
            run("java", *args, "CheckStartup", mode)
        print(previous, "->", sha(result), flush=True)
        return result

    return patch


def derive(source, expected, dest, jobs, patched, temp, jdk):
    catalog = json.loads(verified(source / "catalog.json", expected).read_bytes())
    objects = source / "objects"
    output = dest / "objects"
    output.mkdir(parents=True)
    updates = {}

    def store(raw):
        digest = sha(raw)
        path = output / digest
        if not path.exists():
            with path.open("xb") as stream:
                stream.write(raw)
        return dict(sha256=digest, size=len(raw))

    for item, expected_observer in jobs.items():
        profile = catalog["profiles"][item]
        require(profile["driver"] == "network-v1", "unexpected driver")
        pin = profile["files"]
        entries = json.loads(read(objects, pin))
        files = {e["path"]: e for e in entries}
        original = expected_observer
        if files["observer.jar"]["sha256"] == WIRE_FIXED[original]:
            expected_observer = WIRE_FIXED[original]
        require(len(files) == len(entries) and files["observer.jar"]["sha256"] == expected_observer
                and files["mods/ChatImage-2.0.1+1.20.2+neoforge.jar"]["sha256"] == PRODUCT,
                "unexpected V44 observer or product")
        if "patch" not in patched:
            patched["patch"] = compile_tools(jdk, temp, objects, entries)
        if expected_observer not in patched:
            patched[expected_observer] = patched["patch"](read(objects, files["observer.jar"]))
        files["observer.jar"].update(store(patched[expected_observer]))
        current = files["observer.jar"]["sha256"]
        locks = ["network.json", "observer.json"] + (["client.json"] if original != BASE else [])
        for name in locks:
            raw = read(objects, files[name])
            require(raw.count(expected_observer.encode()) == 1, "unexpected observer reference")
            files[name].update(store(raw.replace(expected_observer.encode(), current.encode())))
        profile["files"] = store(json.dumps(entries, separators=(",", ":")).encode())
        updates[item] = dict(old=pin["sha256"], new=profile["files"]["sha256"], observer=current)

    for name, field in [("matrix.csv", "csv"), ("release.json", "manifest")]:
        shutil.copyfile(verified(source / name, catalog[field]), dest / name)
    # Reuse immutable objects only. Verify each hash once across the entire scope.
    linked = {}
    products = {}
    for profile in catalog["profiles"].values():
        pin = profile["files"]
        store_dir = output if (output / pin["sha256"]).exists() else objects
        for entry in [pin, *json.loads(read(store_dir, pin))]:
            digest = entry["sha256"]
            if digest not in linked:
                path = output / digest
                if not path.exists():
                    os.link(verified(objects / digest, digest), path)
                linked[digest] = path.stat().st_size
            require(entry["size"] == linked[digest], "wrong object size")
            if entry.get("path", "").startswith("mods/"):
                product = dest / "2.0.1" / entry["path"][5:]
                require(product.parent == dest / "2.0.1", "unexpected product name")
                if product not in products:
                    product.parent.mkdir(exist_ok=True)
                    os.link(verified(source / "2.0.1" / product.name, digest), product)
                    products[product] = digest
                require(products[product] == digest, "conflicting product lock")
    raw = json.dumps(catalog, separators=(",", ":"), ensure_ascii=False).encode()
    (dest / "catalog.json").write_bytes(raw)
    return dict(parent=expected, catalog=sha(raw), updates=updates)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("native", "extra", "jdk", "output"):
        parser.add_argument("--" + key, type=lambda p: Path(p).resolve(), required=True)
    for key in ("native", "extra"):
        parser.add_argument("--" + key + "-sha256", required=True)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(dir=args.output) as tmp:
        results, patched = {}, {}
        jobs = {"native": {"V44.network-full.V44": BASE},
                "extra": {f"V44.R0{i}.V44": R05 if i == 5 else RECOVERY for i in range(2, 8)}}
        for key, items in jobs.items():
            results[key] = derive(getattr(args, key), getattr(args, key + "_sha256"),
                                  args.output / key / "native-catalog", items, patched, Path(tmp), args.jdk)
    (args.output / "changes.json").write_text(json.dumps(results, indent=2), encoding="utf8")


if __name__ == "__main__":
    main()

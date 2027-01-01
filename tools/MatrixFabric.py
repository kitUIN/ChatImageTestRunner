"""Fabric L2 adapter. Drive the prebuilt in-game observer on a fresh integrated world."""
import datetime
import hashlib
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import threading
import time


def read(path):
    return json.loads(path.read_bytes())


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def v09_runtime(path, api, product):
    # The 1.20.1 observer uses the vanilla files in the Forge distribution.
    meta = read(path)
    require(meta["id"] == "1.20.1", "unexpected V09 game version")
    game = path.parents[2]
    return dict(id="V09", mc=meta["id"], client=str(path.with_suffix(".jar")),
                assets=str(game / "assets"), index=meta["assetIndex"]["id"], api=api, product=product,
                client_sha1=meta["downloads"]["client"]["sha1"], index_sha1=meta["assetIndex"]["sha1"])


def registrations(project, pin, selected, plan, product_for, manifest):
    """Import the already installed single-player probes, independently of old test output."""
    tests = project / "tests"
    local = tests / ".local"
    cache = local / "compat-2125/native/cache"
    apis = {pin(p)["sha256"]: p for p in (cache / "mods").glob("*/*fabric-api*.jar")}
    sources = local / "reports/compat-20261229-203602/sources"
    for base in [local / "compat-2125/history/cross", local / "compat-next-1230/l2"]:
        rows = {p.parent.name: p for p in base.glob("V[0-9][0-9]/runtime.json")}
        if base.name == "cross":
            rows["V09"] = local / "forge-dist/client-1.20.1-47.4.32/versions/1.20.1/1.20.1.json"
        for row, runtime in sorted(rows.items()):
            if selected is not None and row not in selected:
                continue
            try:
                product = product_for(plan[row])
                if row == "V09":
                    api = next(h for h, p in apis.items() if p.name == "fabric-api-0.92.13+1.20.1.jar")
                    spec = v09_runtime(runtime, api, pin(product)["sha256"])
                else:
                    spec = read(runtime)
                require(spec["id"] == row and spec["mc"] == plan[row]["runtime_mc"] and
                        plan[row]["server"] == "Fabric" and plan[row]["build"] == "0.20.1", "runtime ID mismatch")
                version = spec["mc"]
                metadata = next(m for m in read(sources / f"fab-{version}.json") if m["loader"]["version"] == "0.20.1")
                libraries = metadata["launcherMeta"]["libraries"]
                coordinates = [lib["name"] for lib in libraries["common"] + libraries["server"]]
                coordinates.append(metadata["loader"]["maven"])
                if metadata.get("intermediary"):
                    coordinates.append(metadata["intermediary"]["maven"])
                cp = [cache / "lib" / ("-".join(coord.split(":")[1:]) + ".jar") for coord in coordinates]
                if row == "V09":
                    for lib in read(runtime)["libraries"]:
                        if "rules" in lib and not lib["name"].endswith(":natives-windows"):
                            continue
                        artifact = lib["downloads"]["artifact"]
                        path = runtime.parents[2] / "libraries" / artifact["path"]
                        if not path.is_file():
                            group, name, ver, *_ = lib["name"].split(":")
                            folder = Path.home() / ".gradle/caches/modules-2/files-2.1" / group / name / ver
                            path = next(folder.glob("*/" + path.name))
                        require(hashlib.sha1(path.read_bytes()).hexdigest() == artifact["sha1"], "library mismatch")
                        cp.append(path)
                for name in spec.get("libs", []):
                    lib = Path(name)
                    if not lib.name.startswith("asm-") and not name.endswith(("-arm64.jar", "-x86.jar")):
                        require(pin(lib)["sha256"] == spec["hashes"][lib.name], "library mismatch")
                        cp.append(lib)
                major = 25 if version.startswith("26.") else 21 if int(row[1:]) >= 12 else 17
                home = next((Path.home() / ".jdks").glob(f"azul-{major}.*"))
                probe = base / "driver20/probe.jar" if row in ("V08", "V10") else runtime.parent / "probe.jar"
                if row == "V09":
                    probe = base.parent / "single/history-single.jar"
                files = [tests / "fixtures.py", tests / "frames.py", tests / "clients/forge.py",
                         tests / "mc_env.py", manifest, product, home / "bin/java.exe", home / "release"]
                inputs = {p.name: pin(p) for p in files}
                inputs["runtime.json"] = pin(runtime)
                inputs["probe.jar"] = pin(probe)
                inputs.update(api=pin(apis[spec["api"]]), client=pin(Path(spec["client"])),
                              index=pin(Path(spec["assets"]) / "indexes" / (spec["index"] + ".json")))
                inputs.update({f"cp-{i:03}": pin(p) for i, p in enumerate(cp)})
                inputs.update({f"native-{p.name}": pin(p) for p in (runtime.parent / "natives").glob("*.dll")})
                yield dict(items=[f"{row}.single.{row}"], executable=pin(Path(sys.executable)),
                           pythonScript=pin(Path(__file__)), inputs=inputs, timeoutSeconds=720)
            except (StopIteration, OSError, KeyError, ValueError) as error:
                print(row, "single unavailable:", error, file=sys.stderr)


def prepare(data, root):
    item = data["item"]
    paths = {key: Path(name) for key, name in data["inputs"].items()}
    release = paths[item["jars"][0]]
    product_hash = sha(release)
    spec = (v09_runtime(paths["runtime.json"], sha(paths["api"]), product_hash)
            if item["planId"] == "V09" else read(paths["runtime.json"]))
    require(item["case"] == "single" and item["clientLoader"] == "Fabric" and
            item["clientBuild"] == "0.20.1" and item["planId"] == spec["id"] == item["client"] and
            item["minecraft"] == spec["mc"] and item["jarHashes"] == [product_hash] and
            item["checks"] == ["boot", "world", "chat", "media", "gif"] and not item["controls"],
            "wrong single-player branch")
    for key in ("client", "index"):
        require(hashlib.sha1(paths[key].read_bytes()).hexdigest() == spec[key + "_sha1"], "runtime mismatch")
    sys.path.insert(0, str(paths["fixtures.py"].parent))
    from clients import forge
    java = paths["java.exe"].parent.parent
    client = paths["client"]
    observer = paths["probe.jar"]
    game = forge.game_directory(dict(sha256=product_hash, driver_sha256=sha(observer)),
                                release, observer, root / "instance")
    shutil.copyfile(paths["api"], game / "mods" / paths["api"].name)
    require(sha(game / "mods" / paths["api"].name) == spec["api"], "Fabric API mismatch")
    config = dict(cachePath="ChatImageCache", limitWidth=160, limitHeight=135, checkImageUri=True,
                  gifRate=1.0, diskCacheEnabled=True, maxMemoryMB=0, maxTextureMemoryMB=0, maxDiskCacheMB=128)
    (game / "config/chatimageconfig.json").write_text(json.dumps(config), encoding="utf-8")
    cp = [str(paths[key]) for key in sorted(paths) if key.startswith("cp-")] + [str(client)]
    opts = ["-XX:ActiveProcessorCount=3", "-Dfile.encoding=UTF-8", "-Dfabric.gameJarPath=" + str(client),
            "-Duser.language=en", "-Duser.country=US"]
    if spec["mc"].startswith("26."):
        opts.extend(["--enable-native-access=ALL-UNNAMED", "--add-exports=java.base/jdk.internal.misc=ALL-UNNAMED",
                     "-XX:StackShadowPages=32", "-Xss2m"])
    natives = paths["runtime.json"].parent / "natives"
    if natives.is_dir():
        opts.extend(["-Djava.library.path=" + str(natives), "-Dlog4j2.formatMsgNoLookups=true"])
    opts.extend(["-cp", os.pathsep.join(cp), "net.fabricmc.loader.impl.launch.knot.KnotClient",
                 "--assetsDir", spec["assets"], "--assetIndex", spec["index"], "--version", spec["mc"],
                 "--userType", "legacy", "--versionType", "release"])
    run = datetime.datetime.now().strftime("%Y%m%d-%H%M%S-") + data["binding"]["challenge"][:8]
    out = root / run
    (out / "commands").mkdir(parents=True)
    env = forge.gradle_env(java)
    env.update(HISTORY_ROLE="L2", CHATIMAGE_ROLE="history-single", CHATIMAGE_EVIDENCE=str(out),
               CHATIMAGE_EXPECTED_SHA256=product_hash)
    cmd = forge.game_command(java, opts, game, run, spec["id"] + "Solo")
    return game, out, env, cmd


def execute(request):
    data = read(request)
    root = request.parent.resolve()
    require(root == Path.cwd(), "wrong instance directory")
    game, out, env, cmd = prepare(data, root)
    import fixtures
    import frames
    from PIL import Image
    item = data["item"]
    source = root / "sources"
    source.mkdir()
    assets = fixtures.generate(source, out.name[-8:], seed=out.name, role="solo", case_id=item["id"])
    bodies = {"/" + p.name: ("image/" + p.suffix[1:], p.read_bytes()) for k, p in assets.items() if k in fixtures.MEDIA}
    hits = []

    class Media(fixtures.handler_for(bodies)):
        def do_GET(self):
            hits.append((self.path, time.time_ns()))
            super().do_GET()

    seq = 0

    def step(op, timeout=50, **args):
        nonlocal seq
        seq += 1
        temp = out / "commands/next.tmp"
        temp.write_text(json.dumps(dict(op=op, **args)), encoding="utf-8")
        temp.rename(out / "commands" / f"{seq}.json")
        answer = out / f"{seq}.json"
        deadline = time.monotonic() + timeout
        while not answer.exists():
            require(proc.poll() is None and not (out / "error.txt").exists(), "game or probe stopped")
            require(time.monotonic() < deadline, "observer timed out on " + op)
            time.sleep(.1)
        return read(answer)

    report = {}
    with ThreadingHTTPServer(("127.0.0.1", 0), Media) as http, (root / "game.log").open("wb") as log:
        threading.Thread(target=http.serve_forever, daemon=True).start()
        proc = subprocess.Popen(cmd, env=env, cwd=game, creationflags=subprocess.CREATE_NO_WINDOW,
                                stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
        try:
            step("look", timeout=240)
            world = read(out / "world.json")
            require(world["integrated"] and world["creative"] and not world["published"] and world["seed"] == 73
                    and world["world"] == "CI-World-" + out.name, "wrong world")
            for name in ("title.png", "world.png"):
                with Image.open(out / name) as image:
                    image.verify()
            message = "Solo-" + data["binding"]["challenge"][:12]
            sent = step("send", text=message)
            shown = step("look")
            edited = step("type", text=message + "-again")
            events = [json.loads(line) for line in (out / "events.jsonl").read_bytes().splitlines()]
            require(any(e["type"] == "JOINED" for e in events) and
                    sum(e["type"] == "CHAT_SENT" and e["message"] == message for e in events) == 1 and
                    sum(m["text"].count(message) for m in shown["messages"]) == 1 and
                    sent["binding"] and edited["binding"] == sent["binding"] and
                    edited["input"] == message + "-again", "chat evidence mismatch")
            for name in fixtures.MEDIA:
                target = "/" + assets[name].name
                url = f"http://127.0.0.1:{http.server_port}" + target
                step("send", text=f"Solo [[CICode,url={url},name={name.split('.')[0].title()}]]")
                step("look")
                require(not any(path == target for path, _ in hits), "request before hover")
                result = step("collect", asset=name, url=url)
                times = [stamp for path, stamp in hits if path == target]
                require(result["hit"] and len(times) == 1 and times[0] >= result["hitTime"] * 1_000_000 and
                        any(sha(f) == sha(assets[name]) for f in (game / "ChatImageCache/history").glob("*.bin")),
                        "hover, request count or recovered bytes mismatch")
                report[name] = frames.verify_media(out / f"{seq}-media", assets=(name,),
                    manifest=read(source / "fixtures.json"), sources={name: assets[name].read_bytes()})["assets"][name]
                require(report[name]["passed"], "media playback mismatch")
            step("stop")
            require(proc.wait(40) == 0, "abnormal client exit")
        finally:
            http.shutdown()
            if proc.poll() is None:
                proc.kill()
                proc.wait()

    lines = (root / "game.log").read_text(encoding="utf-8", errors="replace").splitlines()
    marker = f"CHATIMAGE_RELEASE {out.name} {item['jarHashes'][0]} {item['minecraft']} {item['clientBuild']} "
    require(sum(line.startswith(marker) for line in lines) == 1 and len(hits) == 3 and
            (game / "saves" / world["world"] / "level.dat").is_file() and
            not any((game / "crash-reports").glob("*")), "release, save or exit evidence mismatch")
    (root / "media.json").write_text(json.dumps(dict(results=report, requests=hits)), encoding="utf-8")
    (root / "exit.json").write_text(json.dumps(dict(code=proc.returncode, world=world["world"])), encoding="utf-8")
    files = dict(environment=root / "game.log", events=out / "events.jsonl", exit=root / "exit.json",
                 frame=out / "world.png", boot=out / "title.png", world=out / "world.json",
                 chat=out / "4.json", media=root / "media.json", gif=root / "media.json")
    evidence = {key: dict(file=p.relative_to(root).as_posix(), sha256=sha(p)) for key, p in files.items()}
    result = dict(binding=data["binding"], status="PASS", jarHashes=item["jarHashes"], checks=item["checks"],
                  controls=[], evidence=evidence)
    (root / "receipt.json").write_text(json.dumps(result), encoding="utf-8")


if __name__ == "__main__":
    execute(Path(sys.argv[1]))

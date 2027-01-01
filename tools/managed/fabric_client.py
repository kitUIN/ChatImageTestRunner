"""Managed Fabric single-player and three independent K01 controls. No checkout imports."""
import datetime
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from PIL import Image
from common import check, digest, read, write
from driver import arguments, check_java_version, java_home
from fixtures import MEDIA, generate
from frames import verify_media
from session import game_command

PATCHES = dict(counter=True, counterCheckStyle=False, compactChat=False, time=False, chatlog=True,
               chatlogSaveInterval=0, search=True, searchDrafting=True, searchEmptyShowsFullChat=False,
               caseSensitive=True, regex=False, vanillaClearing=False)
# MC, API, YACL, partner version, exact target from the plan
PARTNERS = {
    "V08": ("1.20", "0.83.0+1.20", "3.2.2", "8.0.1", "Chat Patches 8.0.1+1.20.1-fabric"),
    "V09": ("1.20.1", "0.92.13+1.20.1", "3.6.6", "8.0.1",
            "Chat Patches 8.0.1+1.20.1-fabric + Chat Heads 0.15.9"),
    "V10": ("1.20.2", "0.91.6+1.20.2", "3.2.1", "202.6.4", "Chat Patches 202.6.4")
}


def contract(item, cfg):
    if cfg.get("loader") in ("Forge", "NeoForge"):
        check(item["kind"] == "native" and item["case"] == "single" and item["layer"] == "L2" and
              item["client"] == item["planId"] == cfg["client"] and
              item["clientLoader"] == item["server"] == cfg["loader"] and
              item["clientBuild"] == item["build"] == cfg["build"] and item["minecraft"] == cfg["mc"] and
              item["deployment"] == "client" and item["id"] == f'{item["planId"]}.single.{item["client"]}' and
              not cfg["api"] and not cfg["addons"] and not item["controls"] and
              item["checks"] == ["boot", "world", "chat", "media", "gif"] and
              len(item["jarHashes"]) == len(item["jars"]) == 1 and cfg["product"] == item["jarHashes"][0] and
              re.fullmatch("[0-9a-f]{64}", cfg["observer"]), "invalid native single-player context")
        return ["solo"]
    check(item["kind"] == "native" and item["clientLoader"] == cfg["loader"] == "Fabric" and
          item["clientBuild"] == cfg["build"] == "0.20.1" and item["planId"] == item["client"] == cfg["client"]
          and item["layer"] == "L2" and item["minecraft"] == cfg["mc"] and len(item["jarHashes"]) == 1,
          "invalid Fabric single-player context")
    if item["case"] in ("single", "single-minimal"):
        if item["case"] == "single-minimal":
            check(cfg.get("api") is None and cfg.get("apiHash") is None,
                  "minimal Fabric profile must not load external Fabric API")
        else:
            check(cfg.get("api") and cfg.get("apiHash"), "missing locked Fabric API")
        check(not cfg["addons"] and not item["controls"] and item["checks"] == ["boot", "world", "chat", "media", "gif"],
              "invalid single-player baseline")
        return ["solo"]
    row = item["planId"]
    check(item["case"] == "K01" and item["checks"] == ["K01", "boot", "world", "chat"]
          and item["controls"] == ["G1", "G2", "G3"], "unsupported Fabric case")
    if row not in PARTNERS:
        c = cfg["control"]
        check(cfg["mc"] == c["mc"] and cfg["addons"] == c["addons"] and cfg["observer"] == c["sha"]
              and item["conditions"].split("。")[0] == "API "+c["api"] and item["clientTarget"] == c["target"]
              and ("chatpatches" in c["mods"] or "wmch" in c["mods"]), "wrong independent add-on configuration")
        return item["controls"]
    mc, api, yacl, _, target = PARTNERS[row]
    check(cfg["mc"] == mc and item["clientTarget"] == target and item["conditions"] == f"API {api}。YACL {yacl}" and
          cfg["java"] == 17 and len(cfg["addons"]) == (3 if row == "V09" else 2), "wrong K01 add-on configuration")
    return item["controls"]


def installed(item, cfg, group):
    result = {"observer.jar": cfg["observer"]}
    if cfg.get("api"):
        result[cfg["api"]] = cfg["apiHash"]
    if group != "G2":
        result[item["jars"][0]] = item["jarHashes"][0]
    if group in ("G2", "G3"):
        result.update(cfg["addons"])
    return result


def check_partner(row, group, log, settings, commands, events, seed, control=None):
    loaded = {line.split()[1]: line.split()[2] for line in log if line.startswith("HISTORY_MOD ")}
    if row in PARTNERS:
        mc, api, yacl, patches, _ = PARTNERS[row]
    else:
        mc, api = control["mc"], control["api"]
        check(all(loaded.get(k) == (None if group=="G1" else v) for k,v in control["mods"].items()),
              "client target and transitive versions differ")
    check(("chatimage" in loaded) == (group != "G2") and loaded["minecraft"] == mc and loaded["fabric-api"] == api and
          (("chatpatches" in loaded or "wmch" in loaded) == (group != "G1")) and ("chat_heads" in loaded) == (group != "G1" and row == "V09"),
          "wrong installed add-on topology")
    if group != "G1" and row in PARTNERS:
        check(loaded["chatpatches"] == patches and loaded["yet_another_config_lib_v3"].split("+")[0] == yacl
              and (row != "V09" or loaded["chat_heads"] == "0.15.9") and
              all(settings[key] == value for key, value in PATCHES.items()), "wrong add-on versions or settings")
    message, repeat = "matrix-" + seed[:12], "count-" + seed[12:24]
    check([e["message"] for e in events if e["type"] == "CHAT_SENT"] == [message, repeat, repeat]
          and sum(e["type"] == "JOINED" for e in events) == 1, "outbound chat or join count")
    check([c["input"] for c in commands] == [message, message + "-edit", repeat, repeat, "continue"] and
          commands[0]["binding"] and all(c["binding"] == commands[0]["binding"] and c["chatClass"] for c in commands)
          and sum(m["text"].count(message) for m in commands[1]["messages"]) == 1, "wrong binding or text")
    combined = [re.sub(r"§.", "", m["text"]) for m in commands[-1]["messages"] if repeat in m["text"]]
    if group == "G1":
        check(len(combined) == 2, "unexpected duplicate merging without partner")
    else:
        check(len(combined) == 1 and re.search(r"x\s*2\)", combined[0], re.I), "Chat Patches counter inactive")
        if row == "V09":
            check(any(p["name"] == "MatrixSolo" and p["opacity"] > 0 for c in commands[1:] for p in c["heads"]),
                  "Chat Heads did not render the sender")


def verify(root, item, cfg, binding):
    summary = read(root / "client-proof.json")
    groups = contract(item, cfg)
    check(summary["binding"] == binding and list(sorted(summary["groups"])) == sorted(groups),
          "wrong lease or group list")
    seed = binding["challenge"]
    seen = set()
    for group in groups:
        base = root / group
        proof = read(base / "proof.json")
        run = proof["run"]
        check(re.fullmatch(r"[0-9]{8}-[0-9]{6}-[a-f0-9]{8}", run) and run not in seen and
              run == summary["groups"][group] and proof["binding"] == binding and proof["code"] == 0 and
              proof["mods"] == installed(item, cfg, group), "wrong run, mods or exit")
        seen.add(run)
        out = base / run
        world = read(out / "world.json")
        check(world["integrated"] and world["creative"] and not world["published"] and world["seed"] == 73 and
              world["world"] == "CI-World-" + run and (group == "solo" or world["player"] == "MatrixSolo") and
              re.fullmatch("[0-9a-f]{64}", proof["savedLevel"]), "wrong integrated world")
        log = (base / "game.log").read_text(encoding="utf8", errors="replace").splitlines()
        product = "absent" if group == "G2" else item["jarHashes"][0]
        marker = f"CHATIMAGE_RELEASE {run} {product} {item['minecraft']} {item['clientBuild']} {cfg['java']}"
        check([line for line in log if line.startswith("CHATIMAGE_RELEASE ")] == [marker], "wrong client release")
        raw = (out / "events.jsonl").read_bytes()
        check(raw.endswith(b"\n"), "incomplete L2 event stream")
        events = [json.loads(line) for line in raw.splitlines()]
        for name in ["title", "world"] + ([] if group == "solo" else [f"{i}-input" for i in range(1, 6)]):
            with Image.open(out / (name + ".png")) as image:
                check(image.format == "PNG" and image.width > 0 and image.height > 0, "invalid game capture")
                image.verify()
        count = 14 if group == "solo" else 6
        results = [read(out / f"{n}.json") for n in range(1, count + 1)]
        check(all(c["cmd"] == read(out / "commands" / f"{n}.json") for n, c in enumerate(results, 1))
              and results[-1]["cmd"]["op"] == "stop", "wrong observer sequence")
        if group != "solo":
            check_partner(item["planId"], group, log, proof["settings"], results[:-1], events, seed, cfg.get("control"))
            continue
        msg = "Solo-" + seed[:12]
        sent, shown, edited = results[1:4]
        check(sum(e["type"] == "JOINED" for e in events) == 1 and
              sum(e["type"] == "CHAT_SENT" and e["message"] == msg for e in events) == 1 and
              sum(m["text"].count(msg) for m in shown["messages"]) == 1 and sent["binding"] and
              edited["binding"] == sent["binding"] and edited["input"] == msg + "-again", "chat evidence mismatch")
        manifest = read(base / "sources/fixtures.json")
        hits = proof["requests"]
        check(len(hits) == len(MEDIA) and manifest["seed"] == run and manifest["case_id"] == item["id"] and
              manifest["role"] == "solo", "unexpected request total or fixture")
        for i, name in enumerate(MEDIA):
            number = 7 + 3 * i
            action = results[number - 1]
            path = "/" + manifest["files"][name]["file"]
            url = proof["origin"] + path
            times = [stamp for requested, stamp in hits if requested == path]
            check(re.fullmatch(r"http://127\.0\.0\.1:\d+", proof["origin"]) and action["cmd"] ==
                  dict(op="collect", asset=name, url=url) and action["hit"] and len(times) == 1 and
                  times[0] >= action["hitTime"] * 1_000_000, "unexpected HTTP request or hover order")
            source = (base / f"sources/{i}.bin").read_bytes()
            check(source == (base / f"cache/{i}.bin").read_bytes(), "recovered cache differs")
            check(verify_media(out / f"{number}-media", assets=(name,), manifest=manifest,
                               sources={name: source})["passed"], "media playback mismatch")


def play(root, data, cfg, args, java, group, probe, extra=None, restart=False):
    item, binding = data["item"], data["binding"]
    seed = binding["challenge"]
    suffix = hashlib.sha256((seed + group + ("-restart" if restart else "")).encode()).hexdigest()[:8]
    run = datetime.datetime.now().strftime("%Y%m%d-%H%M%S-") + suffix
    base, env = root / group, root / "env"
    game = base / "local-game"
    if restart:
        check(group == "solo" and extra is not None and game.is_dir(), "Missing same-instance restart input")
        base = base / "restart"
    else:
        for folder in ("mods", "config", "tmp"):
            (game / folder).mkdir(parents=True)
        for name, sha in installed(item, cfg, group).items():
            sub = "api" if name == cfg.get("api") else "addon" if name in cfg["addons"] else "" if name == "observer.jar" else "mods"
            source = env / sub / name
            check(source.resolve().is_relative_to(env) and digest(source) == sha, "client input differs")
            shutil.copyfile(source, game / "mods" / name)
        (game / "options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
            "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\nskipMultiplayerWarning:true\n",
            encoding="ascii")
        if group in ("G2", "G3"):
            write(game / "config/chatpatches.json", PATCHES)
        if group == "solo":
            write(game / "config/chatimageconfig.json", dict(cachePath="ChatImageCache", limitWidth=160,
                  limitHeight=135, checkImageUri=True, gifRate=1.0, diskCacheEnabled=True, maxMemoryMB=0,
                  maxTextureMemoryMB=0, maxDiskCacheMB=128))
    out = base / run
    (out / "commands").mkdir(parents=True)
    player = item["planId"] + "Solo" if group == "solo" else "MatrixSolo"
    cmd = game_command(java, args, game, run, player)
    cmd[cmd.index("--width") + 1] = "854"
    environment = dict(os.environ, JAVA_HOME=str(java), HISTORY_ROLE="L2", CHATIMAGE_ROLE="history-single",
                       CHATIMAGE_EVIDENCE=str(out),
                       CHATIMAGE_EXPECTED_SHA256="absent" if group == "G2" else item["jarHashes"][0])
    if extra is not None:
        environment.update(CHATIMAGE_SOLO_EXTRA=item["case"])
    sequence = 0

    def step(op, **values):
        nonlocal sequence
        sequence += 1
        command = dict(op=op, **values)
        temp = out / "commands/next.tmp"
        write(temp, command)
        temp.rename(out / "commands" / f"{sequence}.json")
        result = out / f"{sequence}.json"
        deadline = time.monotonic() + (240 if sequence == 1 or op == "world" else 60)
        while not result.exists():
            if (out/"error.txt").is_file():
                error = (out/"error.txt").read_text(encoding="utf8",errors="replace")
                raise ValueError(f"observer {sequence} {op} failed: {error[:320]}")
            check(proc.poll() is None, f"game stopped before {sequence} {op}")
            check(time.monotonic() < deadline, "observer timed out on " + op)
            time.sleep(.1)
        reply = read(result)
        check(reply["cmd"] == command, "observer reply out of order")
        return reply

    hits, origin = [], ""
    with (base / "game.log").open("wb") as log:
        proc = subprocess.Popen(cmd, cwd=game, env=environment, creationflags=subprocess.CREATE_NO_WINDOW,
                                stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
        try:
            if group == "solo":
                step("look")
                if extra is not None and not probe:
                    hits, origin = extra(item, base, out, game, run, step)
                elif not probe:
                    msg = "Solo-" + seed[:12]
                    step("send", text=msg)
                    step("look")
                    step("type", text=msg + "-again")
                    sources = base / "sources"
                    sources.mkdir()
                    (base / "cache").mkdir()
                    generated = game / "tmp"
                    assets = generate(generated, suffix, seed=run, role="solo", case_id=item["id"])
                    shutil.copyfile(generated / "fixtures.json", sources / "fixtures.json")
                    bodies = {"/" + assets[k].name: ("image/" + assets[k].suffix[1:], assets[k].read_bytes()) for k in MEDIA}

                    class Media(BaseHTTPRequestHandler):
                        def do_GET(self):
                            hits.append((self.path, time.time_ns()))
                            if self.path not in bodies:
                                self.send_error(404)
                                return
                            mime, body = bodies[self.path]
                            self.send_response(200)
                            self.send_header("Content-Type", mime)
                            self.send_header("Content-Length", str(len(body)))
                            self.end_headers()
                            self.wfile.write(body)

                        def log_message(self, *unused):
                            pass

                    with ThreadingHTTPServer(("127.0.0.1", 0), Media) as http:
                        origin = f"http://127.0.0.1:{http.server_port}"
                        threading.Thread(target=http.serve_forever, daemon=True).start()
                        try:
                            for i, name in enumerate(MEDIA):
                                url = origin + "/" + assets[name].name
                                step("send", text=f"Solo [[CICode,url={url},name={name.split('.')[0].title()}]]")
                                step("look")
                                check(len(hits) == i, "request before hover")
                                step("collect", asset=name, url=url)
                                original = digest(assets[name])
                                cache = [p for p in (game / "ChatImageCache/history").glob("*.bin") if digest(p) == original]
                                check(len(cache) == 1, "missing or duplicated cache file")
                                shutil.copyfile(cache[0], base / f"cache/{i}.bin")
                                shutil.copyfile(assets[name], base / f"sources/{i}.bin")
                        finally:
                            http.shutdown()
                step("stop")
            else:
                msg, repeat = "matrix-" + seed[:12], "count-" + seed[12:24]
                for op, text in [("send", msg), ("type", msg + "-edit"), ("send", repeat),
                                 ("send", repeat), ("type", "continue"), ("stop", "")]:
                    step(op, text=text)
            check(proc.wait(45) == 0, "abnormal client exit")
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=15)
    world = read(out / "world.json")
    check(world["world"] == "CI-World-" + run and world["integrated"] and not world["published"] and
          not any((game / "crash-reports").glob("*")), "world or shutdown mismatch")
    mods = {p.name: digest(p) for p in (game / "mods").iterdir() if p.is_file()}
    check(mods == installed(item, cfg, group), "unexpected installed mods")
    settings = read(game / "config/chatpatches.json") if group in ("G2", "G3") else {}
    proof = dict(run=run, binding=binding, code=proc.returncode, mods=mods, settings=settings,
                 origin=origin, requests=hits, savedLevel=digest(game / "saves" / world["world"] / "level.dat"))
    if not probe and item["case"] in ("single-settings", "single-life"):
        worlds = {"world": proof["savedLevel"]}
        if item["case"] == "single-life":
            # The first two joins use the same save. Hash each final level after clean shutdown.
            for name, suffix in (("world2", ""), ("world3", "-2")):
                expected = world["world"] + suffix
                check(read(out / (name + ".json"))["world"] == expected, "Unexpected lifecycle world")
                worlds[name] = digest(game / "saves" / expected / "level.dat")
        proof.update(pid=proc.pid, game=hashlib.sha256(str(game.resolve()).encode("utf8")).hexdigest(),
                     worlds=worlds)
    write(base / "proof.json", proof)
    return run


def execute(request):
    root = request.parent.resolve()
    check(root == Path.cwd(), "invalid attempt path")
    data = read(request)
    item, cfg = data["item"], read(root / "env/client.json")
    groups = contract(item, cfg)
    java = java_home("j" + str(cfg["java"]))
    version = subprocess.run([java / "bin/java.exe", "-version"], capture_output=True, check=True,
                             timeout=20, creationflags=subprocess.CREATE_NO_WINDOW)
    check_java_version(version.stderr, str(cfg["java"]))
    args = arguments(root / "env", cfg, item)
    check((root / "env/assets/indexes" / (cfg["index"] + ".json")).is_file(), "missing asset index")
    write(root / "prepared.json", dict(binding=data["binding"], java=cfg["java"]))
    if data["probe"] is False:
        return
    sessions = {g: play(root, data, cfg, args, java, g, data["probe"]) for g in groups}
    write(root / "launch.json", dict(groups=sessions))
    if data["probe"]:
        return
    write(root / "client-proof.json", dict(binding=data["binding"], groups=sessions))
    verify(root, item, cfg, data["binding"])
    base = root / groups[-1]
    out = base / sessions[groups[-1]]
    files = dict(environment=base / "game.log", events=out / "events.jsonl", exit=base / "proof.json",
                 boot=out / "title.png", world=out / "world.json")
    if item["case"] == "K01":
        files.update({g: root / g / "proof.json" for g in groups})
        files.update(chat=out / "2.json", frame=out / "2-input.png", K01=root / "client-proof.json")
    else:
        files.update(chat=out / "4.json", frame=out / "world.png", media=base / "proof.json", gif=base / "proof.json")
    evidence = {key: dict(file=p.relative_to(root).as_posix(), sha256=digest(p)) for key, p in files.items()}
    write(root / "receipt.json", dict(binding=data["binding"], status="PASS", jarHashes=item["jarHashes"],
                                      checks=item["checks"], controls=item["controls"], evidence=evidence))


def replay(archive, verifier=verify):
    item, cfg = read(Path("item.json")), read(Path("env/client.json"))
    with zipfile.ZipFile(archive) as bundle, tempfile.TemporaryDirectory(dir=Path.cwd()) as temp:
        receipt = json.loads(bundle.read("receipt.json"))
        check(receipt["jarHashes"] == item["jarHashes"] and receipt["binding"]["id"] == item["id"], "wrong receipt")
        root = Path(temp).resolve()
        for entry in bundle.infolist():
            parts = entry.filename.split("/")
            if parts[0] not in ("solo", "G1", "G2", "G3", "client-proof.json"):
                continue
            check(all(re.fullmatch(r"[a-zA-Z0-9_+-][a-zA-Z0-9_.+-]*", part) and not part.endswith(".")
                      and not re.match(r"(?i)^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", part) for part in parts),
                  "invalid archive path")
            destination = root.joinpath(*parts)
            check(destination.resolve().is_relative_to(root), "invalid archive location")
            destination.parent.mkdir(parents=True, exist_ok=True)
            with bundle.open(entry) as src, destination.open("xb") as dst:
                shutil.copyfileobj(src, dst)
        verifier(root, item, cfg, receipt["binding"])


if __name__ == "__main__":
    path = Path(sys.argv[1])
    (replay if path.suffix == ".zip" else execute)(path)

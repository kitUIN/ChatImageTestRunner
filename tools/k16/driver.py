"""Managed K16 v1. No imports from game data, old queues or project checkouts."""
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import time
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import server
from common import check as require, digest, read, write


def java_home(key):
    # The host clears inherited variables and supplies only local, verified trees.
    # Replay never launches a JVM or reads this setting.
    homes = json.loads(os.environ["CIT_JAVA_HOMES"])
    home = Path(homes[key])
    require(home.is_absolute() and home.resolve(strict=True) == home, "unverified Java home")
    return home


def arguments(base, cfg, item):
    game = base / "game"
    java = cfg["java"]
    args = ["-XX:ActiveProcessorCount=3", "-Dfile.encoding=UTF-8", "-Duser.language=en",
            "-Duser.country=US", "-Djava.net.preferIPv4Stack=true"]
    if java == 25:
        args += ["--enable-native-access=ALL-UNNAMED", "--add-exports=java.base/jdk.internal.misc=ALL-UNNAMED",
                 "-XX:StackShadowPages=32", "-Xss2m"]
    if java == 8:
        args += ["-Dminecraft.api."+key+".host=https://127.0.0.1:0" for key in ("auth","account","services","session")]
    if (game/"natives").is_dir():
        args += ["-Djava.library.path="+str(game/"natives"), "-Dlog4j2.formatMsgNoLookups=true"]
    cp = [base/name for name in cfg["classpath"]]
    require(cp and all(p.is_file() and p.resolve().is_relative_to(game) for p in cp), "missing classpath")
    args_cp = ["-cp", os.pathsep.join(p.as_posix() for p in cp)]
    if cfg["loader"] == "Fabric":
        version = cfg["mc"]
        args += ["-Dfabric.gameJarPath="+str(game/"client.jar"), *args_cp,
                 "net.fabricmc.loader.impl.launch.knot.KnotClient"]
    else:
        loader = read(base/cfg["version"])
        version = loader["id"]
        require(version.endswith(cfg["build"]) and loader["inheritsFrom"] == cfg["mc"], "wrong loader version")
        values = dict(library_directory=(game/"libraries").as_posix(), version_name=version, classpath_separator=os.pathsep)
        jvm = [s.replace("$", "").format(**values) for s in loader["arguments"]["jvm"]]
        require(all(not x.lower().startswith(("-javaagent", "-agent", "@", "-jar", "-xbootclasspath")) for x in jvm),
                "unexpected loader options")
        if java == 8:
            jvm = [s for s in jvm if not s.startswith("--add-")]
        if "-p" in jvm:
            require(all(Path(p).is_file() for p in jvm[jvm.index("-p")+1].split(os.pathsep)), "missing module path")
        args += [*jvm, *args_cp, loader["mainClass"], *loader["arguments"]["game"]]
    return [*args, "--assetsDir", str(base/"assets"), "--assetIndex", cfg["index"], "--version", version,
            "--userType", "legacy", "--versionType", "release"]


def check_java_version(output, expected):
    # JDK 8 reports 1.8.0_422, newer releases put the major first.
    versions = re.findall(rb'(?m)^(?:openjdk|java) version "([^"\r\n]+)"(?=[ \t\r\n]|$)', output)
    require(len(versions) == 1, f"JDK version mismatch: expected {expected}, missing or ambiguous java -version")
    match = re.fullmatch(rb'(1\.8|[1-9]\d*)(?:\.\d+)*(?:_\d+)?(?:[-+][a-zA-Z0-9._+-]+)?', versions[0])
    major = match[1] if match else None
    require((b"8" if major == b"1.8" else major) == expected.encode("ascii"),
            f"JDK version mismatch: expected {expected}, got {versions[0][:64]!r}")


def prepare(item, binding, root):
    base = root/"env"
    cfg, core = read(base/"client.json"), read(base/"server.json")
    require([core[k] for k in ("mc", "server", "id", "build")] ==
            [item[k] for k in ("minecraft", "server", "planId", "build")], "server metadata mismatch")
    require([cfg[k] for k in ("mc", "loader", "client", "build")] ==
            [item[k] for k in ("minecraft", "clientLoader", "client", "clientBuild")], "client metadata mismatch")
    server.BASE, server.SERVER, server.BINDING = base, core, binding
    server.MC, server.V, server.VERSION, server.JAVA = cfg["mc"], cfg["build"], cfg["loader"], cfg["java"]
    server.ID, server.PROTOCOL, server.RELEASE = core["id"], core["protocol"], core["release"]
    server.TRACE, server.DRIVER = base/"CIPlayerTrace.jar", base/"observer.jar"
    server.BUKKIT, server.CLIENT = (base/"mods"/name for name in item["jars"])
    versions = [cfg["java"],core["java"]]
    server.HOME, server.SERVER_HOME = (java_home("j"+str(k)) for k in versions)
    for java, major in set(zip((server.HOME,server.SERVER_HOME),versions)):
        out = subprocess.run([java/"bin/java.exe","-version"], stderr=subprocess.PIPE, stdout=subprocess.PIPE,
                             timeout=20, check=True, creationflags=subprocess.CREATE_NO_WINDOW)
        check_java_version(out.stderr, str(major))
    require([digest(server.BUKKIT), digest(server.CLIENT)] == item["jarHashes"], "product hash mismatch")
    meta = read(base/"observer.json")
    require(meta["driver"] == digest(server.DRIVER) and meta["mc"] == server.MC, "observer hash/version mismatch")
    server.EXPECTED = {*item["jarHashes"][1:], meta["driver"]}
    server.API = None
    if cfg["api"]:
        server.API = base/"api"/cfg["api"]
        require(digest(server.API) == meta["api"], "wrong Fabric API")
        server.EXPECTED.add(meta["api"])
        server.mp.LOCAL_PLAYERS = {role: "CIF"+server.ID+role for role in "AB"}
    elif cfg["loader"]=="Forge":
        with zipfile.ZipFile(server.DRIVER) as z:
            require("pack.mcmeta" in z.namelist(), "observer missing pack.mcmeta")
    server.LEGACY = tuple(map(int,server.MC.split("."))) < (1,20)
    server.ARGS = arguments(base, cfg, item)
    server.RUNS = root/"s"
    server.RUNS.mkdir()
    write(root/"prepared.json", dict(binding=binding, jdk=cfg["java"], classpath=len(cfg["classpath"]),
                                     loader=server.VERSION, version=server.V, protocol=server.PROTOCOL))
    return server


def play(suite, item, server, through, folder, launch_only=False):
    require(server == item["planId"], "wrong server")
    release = suite.CLIENT
    fabric = item["clientLoader"] == "Fabric"
    args = suite.ARGS
    task = dict(runtime_mc=item["minecraft"], loader=item["clientLoader"].lower(), branch=item["clientLoader"],
                loader_version=item["clientBuild"], java=suite.JAVA, api=suite.API, legacy=suite.LEGACY,
                sha256=digest(release), driver_sha256=digest(suite.DRIVER))
    require(task["sha256"] == item["jarHashes"][1], "wrong client artifact")
    session = suite.mp.Session(folder, dict(plan_id=suite.BINDING["itemHash"], session_id=folder.name,
                               task_id=item["id"] + "-" + through, attempt=1), task, through)
    session.session.update(matrix_release=dict(clientProduct=digest(release)), matrix_binding=suite.BINDING)
    session.live = live = suite.PluginServer(server, folder)
    try:
        live.start()
        session.session.update(world=live.world, port=live.port, server_sha256=live.jar,
                               branch=task["branch"], loader_version=task["loader_version"])
        if through == "R01":
            session.session["interception"] = "client"
        session.save()
        session.emit("server", "LOADED", lease_id=session.session["lease_id"], node="local",
                     runtime_mc=task["runtime_mc"], jar_sha256=live.jar)
        session.emit("server", "READY", world=live.world)
        for role in ("A", "B"):
            player = suite.mp.Player(role, session.session, live.port, task, suite.HOME, release,
                                     suite.DRIVER, args, folder)
            session.clients[role] = player
            mods = {f.name: digest(f) for f in (player.game / "mods").glob("*.jar")}
            require(mods.get(release.name) == task["sha256"], "installed client digest mismatch")
            suite.write(folder / (role + ".json"), dict(game=str(player.game), pid=player.proc.pid, mods=mods))
            session.event(role, "JOINED", timeout=180)
            session.event(role, "WELCOME", timeout=35)
        live.channel_users("afterLogin")
        session.login()
        write(Path("launch.json"), dict(binding=suite.BINDING, through=through, port=live.port,
                                       players=session.session["players"], world=live.world))
        if launch_only:
            session.stop()
            return
        for session.step, (session.case, sender, receiver, asset) in enumerate(suite.ne.steps_for(through), 1):
            session.transfer(sender, receiver, asset)
        live.channel_users("afterTransfers")
        stop = session.stop()
    finally:
        try:
            for role, player in session.clients.items():
                player.close()
                trace = folder / "events" / (role + ".jsonl")
                if player.trace.exists() and not trace.exists():
                    shutil.copyfile(player.trace, trace)
                for path in [*player.out.glob("world-*.png"), *player.out.glob("system.jsonl")]:
                    shutil.copyfile(path, folder / (role + "-" + path.name))
        finally:
            try:
                live.finish()
            finally:
                (live.w / "eula.txt").unlink(missing_ok=True)
    session.emit("server", "EXIT", barrier=stop, exit_code=live.result["exit_code"], released=live.result["released"])
    return suite.evidence(folder)


def run_session(suite, item, through):
    folder = suite.RUNS / (time.strftime("%Y%m%d-%H%M%S-") + secrets.token_hex(4))
    folder.mkdir()
    play(suite, item, item["planId"], through, folder)
    attempt = dict(case="K16/" + through, evidence=str(folder), frames=len(list((folder / "frames").rglob("*.png"))))
    write(folder / "result.json", attempt)
    verified = suite.verify(attempt)
    proof = read(folder / "verified.json")
    server, session = read(folder / "server.json"), read(folder / "session.json")
    require(verified["sha256"] == digest(folder / "verified.json") and proof["evidence_complete"] and
            session["through"] == through and session["session_id"] == folder.name and
            session["runtime_mc"] == item["minecraft"] and session["loader_version"] == item["clientBuild"] and
            session["branch"] == item["clientLoader"] and server["build"] == item["build"] and
            server["channel"]["server"] == item["server"] and
            item["jarHashes"] == [server["provider_sha256"], session["jar_sha256"]], "evidence context mismatch")
    transfers = []
    for tx in proof["transmissions"]:
        step = str(tx["step"])
        preview = tx["preview"]
        source = digest(folder / "sources" / tx["sender"] / step / "source.bin")
        cache = digest(folder / "cache" / tx["receiver"] / (step + ".bin"))
        require(source == tx["transfer"]["sha256"] == cache and preview["passed"] and
                all(tx["transfer"][side]["duplicates"] == 0 for side in ("upload", "download")),
                "file, preview or chunk mismatch")
        transfers.append(dict(sender=tx["sender"], receiver=tx["receiver"], asset=tx["asset"],
                              source=source, cache=cache, frames=preview.get("frames", 1),
                              cycles=preview.get("ordered_cycles", 0)))
    handshakes = [sum(e["type"] == "WELCOME" for e in suite.mp.events(folder / f"events/{role}.jsonl"))
                  for role in ("A", "B")]
    details = dict(through=through, world=server["world"], port=server["port"], released=server["released"],
                   exitCode=server["exit_code"], handshakesA=handshakes[0], handshakesB=handshakes[1],
                   ownedChannels=int(server["channel"]["owned"]), transfers=transfers)
    return folder, details


def execute(request):
    root = request.parent.resolve()
    data = read(request)
    item = data["item"]
    require(__debug__ and root == Path.cwd() and item["kind"] == "plugin" and item["case"] == "K16" and
            item["deployment"] == "plugin" and not item["controls"] and
            item["checks"] == ["K16", "N01", "N02", "N03", "N04", "N05", "R01"], "unsupported K16 task")
    suite = prepare(item, data["binding"], root)
    if data.get("probe") is not None:
        if data["probe"]:
            folder = suite.RUNS / (time.strftime("%Y%m%d-%H%M%S-") + secrets.token_hex(4))
            folder.mkdir()
            play(suite, item, item["planId"], "N05", folder, launch_only=True)
            result = read(folder/"server.json")
            require(result["released"] and result["exit_code"] == 0 and not result.get("forced"), "launch cleanup failed")
        return
    first, forward = run_session(suite, item, "N05")
    second, reconnect = run_session(suite, item, "R01")

    def proof(path):
        return dict(file=path.relative_to(root).as_posix(), sha256=digest(path))

    evidence = {key: proof((second if key == "R01" else first) / "verified.json") for key in item["checks"]}
    evidence.update(environment=proof(first / "session.json"), events=proof(first / "events/A.jsonl"),
                    exit=proof(second / "server.json"), frame=proof(first / "frames/B/1/chart.png"))
    evidence["verified-N05"] = proof(first / "verified.json")
    evidence["verified-R01"] = proof(second / "verified.json")
    receipt = dict(binding=data["binding"], status="PASS", jarHashes=item["jarHashes"], checks=item["checks"],
                   controls=[], evidence=evidence, sessions=[forward, reconnect])
    with (root / "receipt.json").open("x", encoding="utf-8") as file:
        json.dump(receipt, file)


if __name__ == "__main__":
    execute(Path(sys.argv[1]))

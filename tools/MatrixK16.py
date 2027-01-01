"""Adapter for locally provisioned ChatImage Fabric and Forge/NeoForge K16 suites.

Registration only reads local files. Execution always starts two fresh sessions
and calls the suite's raw evidence verifier, never its resume or queue frontend.
"""
import argparse
import csv
from functools import lru_cache
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import shutil
import sys
import types


def read(path):
    return json.loads(path.read_bytes())


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def digest(path):
    result = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(chunk)
    return result.hexdigest()


@lru_cache(maxsize=None)
def pin(path):
    return {"path": str(path.resolve(strict=True)), "sha256": digest(path)}


def load_release(manifest):
    release = read(manifest)
    version = release["version"]
    require(release["protocol"] == 2 and re.fullmatch(r"\d+(?:\.\d+)+(?:[.-][a-zA-Z0-9_]+)*", version),
            "unsupported release or protocol")
    products = {}
    for entry in release["targets"].values():
        name = Path(entry["file"]).name
        require(name not in products and name.endswith(".jar"), "ambiguous release filename")
        products[name] = (manifest.parent / version / name, entry["sha256"])

    def product(row):
        name = row["server_jar"]
        path, expected = products[name]
        require(pin(path)["sha256"] == expected, "release digest mismatch")
        return path

    return product


def read_plan(path):
    with path.open(encoding="utf-8-sig", newline="") as file:
        return {r["plan_id"]: r for r in csv.DictReader(file)}


def branches(project, rows, snapshot, index):
    """The old observer build hashes describe the toolchain, not the release under test."""
    requested = {(b["id"], b["client"]) for b in read(index)} if index else None
    for row, server in rows.items():
        if server["kind"] != "plugin" or server["screening"] != "候选":
            continue
        for client in server["client_refs"].split("|"):
            env = rows[client]
            if env["screening"] != "候选" or env["runtime_mc"] != server["runtime_mc"]:
                continue
            local = project / "tests/.local"
            observer = (local / "cluster-fabric-1230/drivers" / client / "observer.jar" if env["server"] == "Fabric"
                        else local / "cluster-forge-1230/build" / client / "driver/observe.jar")
            if requested is None and not observer.is_file():
                continue
            if requested is not None and (row, client) not in requested:
                continue
            origin = snapshot["plan"][client]["server_jar"]
            yield dict(id=row, mc=env["runtime_mc"], server=server["server"], build=server["build"],
                       client=client, loader=env["server"], version=env["build"],
                       sha256=snapshot["jars"][origin]["sha256"])


def registration(project, branch, snapshot, index, snapshot_file, rows, product_for, manifest, plan):
    row, client = branch["id"], branch["client"]
    require(re.fullmatch(r"[LP][0-9]+", row) and re.fullmatch(r"V[0-9]+", client), "invalid branch")
    tests = project / "tests"
    local = tests / ".local"
    old = local / "compat-2125"
    fabric = branch["loader"] == "Fabric"
    suite = local / ("cluster-fabric-1230" if fabric else "cluster-forge-1230")
    pair = old / "neo" / ("plugin-fabric" if fabric else "plugin")
    driver = suite / "drivers" / client if fabric else suite / "build" / client / "driver"
    observer = driver / ("observer.jar" if fabric else "observe.jar")
    meta = read(driver / "manifest.json")
    require(meta["driver"] == pin(observer)["sha256"] and meta["mc"] == branch["mc"] and
            meta["product"] == branch["sha256"], "wrong observer or product")
    files = [suite / "suite.py", suite / ("inputs.py" if fabric else "runtime.py"),
             driver / "manifest.json", observer, old / "net.py", pair / "pair.py", pair / "CIPlayerTrace.jar",
             old / "plugin" / "CIChannelAudit.jar", old / "plugin" / "cache" / (row + ".jar"),
             snapshot_file]
    if fabric:
        files.extend([local / "compat-next-1230" / "frozen.py", old / "native" / "assets.py"])
    else:
        files.append(suite / "build" / client / "runtime.json")
    files.extend(tests / name for name in [
        "multiplayer.py", "network_evidence.py", "frames.py", "fixtures.py", "v2_events.py",
        "mc_eula.py", "mc_env.py", "mc_project.py", "clients/forge.py", "servers/status.py"])
    inputs = {path.name: pin(path) for path in files}
    inputs.update(plan=pin(plan), releaseManifest=pin(manifest))
    if index:
        inputs["branchIndex"] = pin(index)
    for key in (row, client):
        name = snapshot["plan"][key]["server_jar"]
        require(Path(name).name == name, "invalid product filename")
        original = pin(project / "ChatImage-jar" / "2.0.0" / name)
        require(original["sha256"] == snapshot["jars"][name]["sha256"], "observer build input mismatch")
        product = product_for(rows[key])
        if key == row:
            require(original["sha256"] == pin(product)["sha256"], "K15 core requires its pinned Bukkit plugin")
        else:
            inputs["observerBuildProduct"] = original
        inputs[product.name] = pin(product)
    return dict(items=[f"{row}.K16.{client}"], executable=pin(Path(sys.executable)),
                pythonScript=pin(Path(__file__)), inputs=inputs, timeoutSeconds=1800)


def register(argv):
    parser = argparse.ArgumentParser()
    parser.add_argument("--project", required=True, type=Path)
    parser.add_argument("--manifest", type=Path, help="ChatImage release manifest for the test artifacts")
    parser.add_argument("--csv", type=Path, help="compatibility CSV used by the matrix")
    parser.add_argument("--index", type=Path, help="optional local K16 observer index, with id/client pairs")
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--ids", help="optional comma-separated server IDs, e.g. L05,P05")
    parser.add_argument("--with-single", action="store_true", help="also register provisioned Fabric L2 observers")
    parser.add_argument("--with-history", action="store_true", help="build and register available K01 controls")
    parser.add_argument("--single-only", action="store_true", help="register only Fabric L2 observers")
    args = parser.parse_args(argv)
    require(not args.output.exists(), "choose a new registry file")
    require(not (args.single_only and args.with_history), "--single-only cannot include K01")
    project = args.project.resolve(strict=True)
    manifest = (args.manifest or project / "ChatImage-jar/ChatImage-2.0.0-builds.json").resolve(strict=True)
    product = load_release(manifest)
    plan = args.csv or project / "docs/ChatImage-Compatibility-Plan.csv"
    rows = read_plan(plan)
    snapshot_file = project / "outputs/compat-run-20261229-2125/snapshot.json"
    selected = {s.strip() for s in args.ids.split(",")} if args.ids else None
    drivers = []
    snapshot = read(snapshot_file) if not args.single_only and snapshot_file.is_file() else None
    candidates = list(branches(project, rows, snapshot, args.index)) if snapshot else []
    forge = [b for b in candidates if b["loader"] != "Fabric"]
    for branch in candidates:
        if selected is not None and branch["id"] not in selected:
            continue
        try:
            if branch["loader"] != "Fabric":
                require(len(forge) == 28 and len({b["client"] for b in forge}) == 17,
                        "legacy Forge observer requires its complete build index, use --index")
            drivers.append(registration(project, branch, snapshot, args.index, snapshot_file,
                                        rows, product, manifest, plan))
        except (OSError, ValueError, KeyError) as error:
            print(branch["id"], branch["client"], "unavailable:", error, file=sys.stderr)
    if args.with_single or args.single_only:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        from MatrixFabric import registrations
        drivers.extend(registrations(project, pin, selected, rows, product, manifest))
    if args.with_history:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        import MatrixHistory
        drivers.extend(MatrixHistory.registrations(project, pin, selected, rows, product, manifest, args.output))
    require(drivers, "No provisioned branches")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf-8") as file:
        json.dump(dict(version=1, drivers=drivers), file, indent=2, ensure_ascii=False)
    print(f"{len(drivers)} branches registered in {args.output}")


def prepare(item, inputs, root):
    paths = {name: Path(value) for name, value in inputs.items()}
    module_path = paths["suite.py"]
    sys.path.insert(0, str(module_path.parent))
    fabric = item["clientLoader"] == "Fabric"
    helper = "inputs" if fabric else "runtime"
    support = paths[helper + ".py"]
    # These two suite versions have a fixed index filename. Supply the selected
    # plan in memory at that one read site, retaining every existing assertion.
    module = types.ModuleType(helper)
    module.__file__ = str(support)
    module.matrix_index = list(branches(paths["multiplayer.py"].parents[1], read_plan(paths["plan"]),
                                        read(paths["snapshot.json"]), paths.get("branchIndex")))
    source = support.read_text(encoding="utf-8")
    lookup = ("read(LAST/'remaining-clients.json')" if fabric else
              "read(ROOT/'outputs/compat-next-20261230/remaining-clients.json')")
    require(source.count(lookup) == 1, "unsupported legacy K16 provisioning module")
    exec(compile(source.replace(lookup, "matrix_index"), str(support), "exec"), vars(module))
    sys.modules[helper] = module
    spec = importlib.util.spec_from_file_location("matrix_suite", module_path)
    suite = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(suite)
    require(suite.mc_eula.accepted(), "Project does not have local server consent")
    row, client = item["planId"], item["client"]
    branch = suite.rows[row] if fabric else next(
        r for r in suite.BRANCHES if r["id"] == row and r["client"] == client)
    require([branch[k] for k in ("client", "mc", "server", "build", "loader", "version")] ==
            [item[k] for k in ("client", "minecraft", "server", "build", "clientLoader", "clientBuild")]
            and item["jarHashes"] == [digest(paths[name]) for name in item["jars"]] and
            len(item["jarHashes"]) == 2 and item["jarHashes"][0] == digest(suite.BUKKIT) and
            branch["sha256"] == digest(paths["observerBuildProduct"]), "branch or product mismatch")
    if fabric:
        suite.install(row, client)
        shutil.copyfile(suite.TRACE, root / "CIPlayerTrace.jar")
    else:
        suite.ID, suite.CLIENT, suite.BRANCH = row, client, branch
        suite.KEY = row + "-" + client
        suite.c = suite.Client(client)
        # Client points at the pinned installation. Only redirect the suite's
        # per-run game and report locations, before it creates any directories.
        suite.W = suite.OUT = root
        suite.load(suite.c)
        suite.sources(row)
        require(suite.c.args() and digest(suite.c.jar) == read(suite.c.driver / "manifest.json")["driver"],
                "unverified client installation")
    suite.mp.LOCAL = suite.P = suite.PATH = root
    suite.LOG = root / "attempts.jsonl"
    suite.RUNS = root / "sessions"
    suite.RUNS.mkdir()
    # The suite normally stores project-relative paths. The worker data
    # directory may be on a different volume. These paths never leave it.
    suite.rel = lambda path: str(path.resolve())
    suite.BUKKIT = paths[item["jars"][0]]
    release = paths[item["jars"][1]]
    suite.matrix_release = dict(manifest=digest(paths["releaseManifest"]), plan=digest(paths["plan"]),
                                observerBuildProduct=branch["sha256"], clientProduct=digest(release))

    def product_for(key):
        require(key == client, "unexpected client reference")
        return release

    # Provisioning validates the previously built observer. Both the game
    # launcher and the independent replay verifier use the selected release.
    suite.product = product_for
    suite.pair = lambda server, through, folder: play(suite, item, server, through, folder)
    return suite


def play(suite, item, server, through, folder):
    require(server == item["planId"], "wrong server")
    release = suite.product(item["client"])
    fabric = item["clientLoader"] == "Fabric"
    args = suite.args() if fabric else suite.c.args()
    task = dict(runtime_mc=item["minecraft"], loader=item["clientLoader"].lower(), branch=item["clientLoader"],
                loader_version=item["clientBuild"], java=suite.java if fabric else suite.c.jv,
                sha256=digest(release), driver_sha256=digest(suite.DRIVER))
    require(task["sha256"] == item["jarHashes"][1], "wrong client artifact")
    session = suite.mp.Session(folder, dict(plan_id=suite.SNAP["sha256"], session_id=folder.name,
                               task_id=item["id"] + "-" + through, attempt=1), task, through)
    session.session.update(matrix_release=suite.matrix_release, matrix_binding=suite.matrix_binding)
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
            suite.write(folder / (role + ".json"), dict(game=suite.rel(player.game), pid=player.proc.pid, mods=mods))
            session.event(role, "JOINED", timeout=180)
        live.channel_users("afterLogin")
        session.login()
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
            live.finish()
    session.emit("server", "EXIT", barrier=stop, exit_code=live.result["exit_code"], released=live.result["released"])
    return suite.evidence(folder)


def run_session(suite, item, through):
    require(suite.mc_eula.accepted(), "Server consent was revoked")
    attempt = suite.execute(item["planId"], through)
    require(attempt["status"] == "PASS", attempt["summary"])
    folder = Path(attempt["evidence"]).resolve()
    require(folder.parent == suite.RUNS and attempt["case"] == "K16/" + through, "unexpected session")
    verified = suite.review(attempt) if item["clientLoader"] == "Fabric" else suite.verify(attempt)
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
    suite = prepare(item, data["inputs"], root)
    suite.matrix_binding = data["binding"]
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
    if sys.argv[1:2] == ["register"]:
        register(sys.argv[2:])
    elif len(sys.argv) == 2:
        execute(Path(sys.argv[1]))
    else:
        raise SystemExit("Expected register --project DIR --output FILE, or a Runner request path")

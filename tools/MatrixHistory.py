"""K01, Fabric 1.20–1.20.2. Three independent, real integrated clients on one worker."""
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_bytes())


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")


PATCHES = dict(counter=True, counterCheckStyle=False, compactChat=False, time=False,
               chatlog=True, chatlogSaveInterval=0, search=True, searchDrafting=True,
               searchEmptyShowsFullChat=False, caseSensitive=True, regex=False, vanillaClearing=False)
VERSIONS = {"V08": ("1.20", "3.2.2"), "V09": ("1.20.1", "3.6.6"), "V10": ("1.20.2", "3.2.1")}
API = {"V08": "0.83.0+1.20", "V09": "0.92.13+1.20.1", "V10": "0.91.6+1.20.2"}
TARGET = {"V08": "Chat Patches 8.0.1+1.20.1-fabric",
          "V09": "Chat Patches 8.0.1+1.20.1-fabric + Chat Heads 0.15.9", "V10": "Chat Patches 202.6.4"}


def partners(local, row, plan):
    mc, yacl_version = VERSIONS[row]
    records = local / "compat-plan-20261229"
    root = local / "compat-2125"
    refs = [r for r in read(records / "balanced.json")["refs"][row] if "K01" in r[6]]
    expected = ["Chat Patches", "Chat Heads"] if row == "V09" else ["Chat Patches"]
    require([r[1] for r in refs] == expected and
            all(r[2] == mc and r[3] == "Fabric" and r[8] == "候选" for r in refs), "wrong K01 references")
    target = " + ".join(f"{r[1]} {r[4]}" for r in refs)
    require(plan["client_target"] == target == TARGET[row] and plan["runtime_mc"] == mc and
            plan["server"] == "Fabric" and plan["build"] == "0.20.1" and
            plan["conditions"] == f"API {API[row]}。YACL {yacl_version}", "target metadata drift")
    matches = [r for r in read(records / "yacl.json") if r["version_number"] == f"{yacl_version}+{mc}-fabric"]
    require(len(matches) == 1, "YACL release ambiguous")
    dep = next(f for f in matches[0]["files"] if f["primary"])
    files = [(r[11], r[10], r[14]) for r in refs] + [(matches[0]["id"], dep["filename"], dep["hashes"]["sha512"])]
    for version, name, digest in files:
        require(Path(name).name == name and re.fullmatch(r"[A-Za-z0-9]+", version), "invalid add-on path")
        path = next(p / version / name for p in [root / "native/cache/mods", root / "history/cross/partners"]
                    if (p / version / name).is_file())
        require(hashlib.sha512(path.read_bytes()).hexdigest() == digest, "add-on SHA-512 mismatch: " + name)
        yield path


def java_sources(history):
    # Combine the test-only integrated world startup and standalone control.
    # Retain the bound key path only. No replacement ChatScreen, hover helper
    # or static reference to a ChatImage class is present in the resulting mod.
    single = (history / "single/ChatProbe.java").read_text(encoding="utf-8")
    control = (history / "control/ChatProbe.java").read_text(encoding="utf-8")
    fields = control[control.index("    static long last="):control.index("    static long hit,")]
    tick = control[control.index("    static void complete("):control.index("            if(phase==0){\n                if(chat==null")]
    probe = (single[:single.index("    static long last=")] + fields + "    public static void frame(){}\n" + tick)
    probe = "\n".join(line for line in probe.splitlines()
                      if "import io.github.kituin." not in line and "static ScreenProbe chat;" not in line)
    probe = probe.replace("if(mc.player==null||mc.level==null||mc.getOverlay()!=null||mc.player.tickCount<20)return;",
                          "if(!inFreshWorld(mc))return;")
    probe += """
            throw new IllegalArgumentException("Unsupported control");
        } catch(Throwable e) {
            stop=true;
            e.printStackTrace();
            try { Files.writeString(OUT.resolve("error.txt"),e.toString()); } catch(Exception ignored) {}
            mc.stop();
        }
    }
}
"""
    login = (history / "LoginMixin.java").read_text(encoding="utf-8")
    guard = 'if(net.fabricmc.loader.api.FabricLoader.getInstance().isModLoaded("chatimage"))'
    require(guard in login and "ScreenProbe" not in probe and "if(!inFreshWorld(mc))" in probe and
            "KeyMapping.click(key)" in probe and "io.github.kituin" not in probe, "unsupported observer sources")
    return {"ChatProbe.java": probe, "LoginMixin.java": login.replace(guard, ""),
            **{p.name: p.read_text(encoding="utf-8") for p in [
                history / "control/Entry.java", history / "GameMixin.java", history / "HeadMixin.java",
                history / "cross/driver20/ChatImageWire.java"]}}


def build_observer(history, inputs, output):
    gradle = Path.home() / ".gradle/caches"
    loom = gradle / "fabric-loom"
    mapping = loom / "1.20.1/loom.mappings.1_20_1.layered+hash.40359-v2/mappings.tiny"
    named = next((loom / "minecraftMaven/net/minecraft/minecraft-merged").glob(
        "1.20.1-loom.mappings.1_20_1.layered+hash.40359-v2/*.jar"))
    deps = gradle / "modules-2/files-2.1/net.fabricmc"
    cp = [Path(inputs[k]["path"]) for k in sorted(inputs) if k.startswith("cp-")]
    remapper = [next((deps / coord).glob("*/" + coord.replace("/", "-") + ".jar")) for coord in
                ("tiny-remapper/0.11.0", "mapping-io/0.7.1")] + [p for p in cp if p.name.startswith("asm")]
    java = Path(inputs["java.exe"]["path"])
    with tempfile.TemporaryDirectory(prefix="MatrixK01-") as tmp:
        root = Path(tmp)
        classes = root / "classes"
        classes.mkdir()
        for filename, code in java_sources(history).items():
            (root / filename).write_text(code, encoding="utf-8")
        def invoke(*args):
            result = subprocess.run(args, cwd=root, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=90, creationflags=subprocess.CREATE_NO_WINDOW)
            require(result.returncode == 0, result.stdout.decode("utf-8", "replace")[:1000])
        invoke(java.with_name("javac.exe"), "-proc:none", "-encoding", "UTF-8", "-cp",
               os.pathsep.join(map(str, [named, *cp])), "-d", classes, *sorted(root.glob("*.java")))
        write(classes / "fabric.mod.json", dict(schemaVersion=1, id="matrix_chat_observer", version="1.0.0",
              environment="client", entrypoints=dict(client=["chatimage.tests.Entry"]), mixins=["matrix.mixins.json"],
              depends=dict(fabricloader="0.20.1", minecraft=["1.20", "1.20.1", "1.20.2"])))
        write(classes / "matrix.mixins.json", dict(required=True, package="chatimage.tests.mixin",
              compatibilityLevel="JAVA_17", client=["GameMixin", "HeadMixin", "LoginMixin"], injectors=dict(defaultRequire=1)))
        with zipfile.ZipFile(root / "named.jar", "w") as jar:
            for file in classes.rglob("*"):
                if file.is_file():
                    jar.write(file, file.relative_to(classes).as_posix())
        invoke(java, "-Xmx768m", "-XX:ActiveProcessorCount=2", "-cp", os.pathsep.join(map(str, remapper)),
               "net.fabricmc.tinyremapper.Main", "named.jar", "mapped.jar", mapping, "named", "intermediary",
               named, *cp, "--ignoreConflicts")
        jar_path = root / "observer.jar"
        with zipfile.ZipFile(root / "mapped.jar") as raw, zipfile.ZipFile(jar_path, "w") as jar:
            for name in sorted(raw.namelist()):
                if name.endswith((".json", ".class")):
                    body = raw.read(name)
                    require(b"io/github/kituin/" not in body, "standalone observer references the tested product")
                    jar.writestr(zipfile.ZipInfo(name), body)
        with zipfile.ZipFile(jar_path) as jar:
            require("chatimage/tests/ChatProbe.class" in jar.namelist() and "fabric.mod.json" in jar.namelist(),
                    "incomplete observer")
        dest = Path(output).resolve().with_suffix(".history") / (sha(jar_path) + ".jar")
        dest.parent.mkdir(parents=True, exist_ok=True)
        if not dest.exists():
            with dest.open("xb") as stream:
                stream.write(jar_path.read_bytes())
        require(sha(dest) == sha(jar_path), "observer output was modified")
        return dest


def registrations(project, pin, selected, plan, product_for, manifest, output):
    from MatrixFabric import registrations as singles
    local = project / "tests/.local"
    wanted = {r for r in VERSIONS if (selected is None or r in selected) and r in plan and
              plan[r]["screening"] == "候选" and "K01" in plan[r]["cases"].split("|")}
    if not wanted:
        return
    # Build against named 1.20.1 classes only. Use the pinned target class path when launching.
    available = {d["items"][0].split(".")[0]: d for d in
                 singles(project, pin, wanted | {"V09"}, plan, product_for, manifest)}
    try:
        observer = build_observer(local / "compat-2125/history", available["V09"]["inputs"], output)
    except (OSError, KeyError, ValueError, StopIteration, subprocess.SubprocessError) as error:
        print("K01 observer unavailable:", error, file=sys.stderr)
        return
    for row in sorted(wanted & available.keys()):
        try:
            inputs = available[row]["inputs"].copy()
            inputs["probe.jar"] = pin(observer)
            for path in partners(local, row, plan[row]):
                inputs["addon-" + path.name] = pin(path)
            yield dict(items=[f"{row}.K01.{row}"], executable=pin(Path(sys.executable)),
                       pythonScript=pin(Path(__file__)), inputs=inputs, timeoutSeconds=1200)
        except (KeyError, OSError, StopIteration, ValueError) as error:
            print(row, "K01 unavailable:", error, file=sys.stderr)


def verify_chat(group, commands, events, message, repeat, heads):
    require([e["message"] for e in events if e["type"] == "CHAT_SENT"] == [message, repeat, repeat] and
            sum(e["type"] == "JOINED" for e in events) == 1, "unexpected outbound message or world count")
    require([c["input"] for c in commands] == [message, message + "-edit", repeat, repeat, "continue"] and
            commands[0]["binding"] and all(c["binding"] == commands[0]["binding"] and c["chatClass"]
                                          for c in commands), "wrong chat binding, screen or edited text")
    require(sum(m["text"].count(message) for m in commands[1]["messages"]) == 1, "ordinary chat repeated or lost")
    combined = [re.sub(r"§.", "", m["text"]) for m in commands[-1]["messages"] if repeat in m["text"]]
    if group == "G1":
        require(len(combined) == 2, "unexpected duplicate merging without Chat Patches")
    else:
        require(len(combined) == 1 and re.search(r"x\s*2\)", combined[0], re.I), "Chat Patches counter inactive")
        if heads:
            require(any(p["name"] == "MatrixSolo" and p["opacity"] > 0 for c in commands[1:]
                        for p in c["heads"]), "Chat Heads did not render the sender")
    return combined


def check_installation(paths, item, group, game, log, run):
    release = paths[item["jars"][0]]
    required = [paths["probe.jar"], paths["api"]]
    if group != "G2":
        required.append(release)
    if group != "G1":
        required.extend(p for key, p in paths.items() if key.startswith("addon-"))
    actual = {p.name: sha(p) for p in (game / "mods").iterdir() if p.is_file()}
    require(actual == {p.name: sha(p) for p in required}, "installed mod set changed")
    expected = "absent" if group == "G2" else item["jarHashes"][0]
    marker = f"CHATIMAGE_RELEASE {run} {expected} {item['minecraft']} 0.20.1 17"
    require([line for line in log if line.startswith("CHATIMAGE_RELEASE ")] == [marker], "wrong client release")
    loaded = {line.split()[1]: line.split()[2] for line in log if line.startswith("HISTORY_MOD ")}
    require(("chatimage" in loaded) == (group != "G2") and loaded["minecraft"] == item["minecraft"] and
            loaded["fabric-api"] == API[item["planId"]], "wrong runtime")
    row = item["planId"]
    require(("chatpatches" in loaded) == (group != "G1") and
            ("chat_heads" in loaded) == (group != "G1" and row == "V09"), "wrong add-on topology")
    if group != "G1":
        require(loaded["chatpatches"] == ("202.6.4" if row == "V10" else "8.0.1") and
                loaded["yet_another_config_lib_v3"].split("+")[0] == VERSIONS[row][1] and
                (row != "V09" or loaded["chat_heads"] == "0.15.9"), "add-on version mismatch")
        settings = read(game / "config/chatpatches.json")
        require(all(settings[key] == value for key, value in PATCHES.items()), "Chat Patches controls changed")
    return dict(mods=actual, loaded=loaded, product=expected)


def run_group(data, group, root):
    from clients import forge
    from PIL import Image
    item = data["item"]
    paths = {key: Path(value) for key, value in data["inputs"].items()}
    row = item["planId"]
    seed = data["binding"]["challenge"]
    group_root = root / group
    game = group_root / "game"
    for sub in ("mods", "config", "tmp"):
        (game / sub).mkdir(parents=True)
    (game / "options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
        "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\nskipMultiplayerWarning:true\n",
        encoding="ascii")
    sources = [paths["probe.jar"], paths["api"]]
    if group != "G2":
        sources.append(paths[item["jars"][0]])
    if group != "G1":
        sources.extend(p for key, p in paths.items() if key.startswith("addon-"))
        write(game / "config/chatpatches.json", PATCHES)
    for source in sources:
        dest = game / "mods" / source.name
        shutil.copyfile(source, dest)
        require(sha(dest) == sha(source), "mod copy mismatch")
    client = paths["client"]
    jdk = paths["java.exe"].parent.parent
    cp = [str(paths[key]) for key in sorted(paths) if key.startswith("cp-")] + [str(client)]
    index = paths["index"]
    args = ["-XX:ActiveProcessorCount=3", "-Dfile.encoding=UTF-8", "-Dfabric.gameJarPath=" + str(client),
            "-Duser.language=en", "-Duser.country=US", "-cp", os.pathsep.join(cp),
            "net.fabricmc.loader.impl.launch.knot.KnotClient", "--assetsDir", str(index.parent.parent),
            "--assetIndex", index.stem, "--version", item["minecraft"], "--userType", "legacy", "--versionType", "release"]
    run = datetime.datetime.now().strftime("%Y%m%d-%H%M%S-") + hashlib.sha256((seed + group).encode()).hexdigest()[:8]
    out = group_root / run
    (out / "commands").mkdir(parents=True)
    cmd = forge.game_command(jdk, args, game, run, "MatrixSolo")
    env = forge.gradle_env(jdk)
    env.update(CHATIMAGE_ROLE="history-single", HISTORY_ROLE="L2", CHATIMAGE_EVIDENCE=str(out),
               CHATIMAGE_EXPECTED_SHA256="absent" if group == "G2" else item["jarHashes"][0])
    message, repeat = "matrix-" + seed[:12], "count-" + seed[12:24]
    operations = [("send", message), ("type", message + "-edit"), ("send", repeat),
                  ("send", repeat), ("type", "continue"), ("stop", "")]
    replies = []
    with (group_root / "game.log").open("wb") as log:
        proc = subprocess.Popen(cmd, env=env, cwd=game, creationflags=subprocess.CREATE_NO_WINDOW,
                                stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
        try:
            for idx, (op, text) in enumerate(operations, 1):
                command = dict(op=op, text=text)
                temp = out / "commands/next.tmp"
                write(temp, command)
                temp.rename(out / "commands" / f"{idx}.json")
                answer = out / f"{idx}.json"
                deadline = time.monotonic() + (240 if idx == 1 else 45)
                while not answer.is_file():
                    require(proc.poll() is None and not (out / "error.txt").exists(), "game or observer stopped")
                    require(time.monotonic() < deadline, "timeout waiting for " + op)
                    time.sleep(.1)
                reply = read(answer)
                require(reply["cmd"] == command, "out-of-order observer response")
                replies.append(reply)
            require(proc.wait(45) == 0, "abnormal game exit")
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
    world = read(out / "world.json")
    require(world["integrated"] and not world["published"] and world["creative"] and world["seed"] == 73 and
            world["world"] == "CI-World-" + run and world["player"] == "MatrixSolo" and
            (game / "saves" / world["world"] / "level.dat").is_file() and not any((game / "crash-reports").glob("*")),
            "world or shutdown evidence mismatch")
    log = (group_root / "game.log").read_text(encoding="utf-8", errors="replace").splitlines()
    profile = check_installation(paths, item, group, game, log, run)
    raw = (out / "events.jsonl").read_bytes()
    require(raw.endswith(b"\n"), "incomplete event stream")
    events = [json.loads(line) for line in raw.splitlines()]
    merged = verify_chat(group, replies[:-1], events, message, repeat, row == "V09")
    captures = {}
    for name in ["title", "world", "1-input", "2-input", "3-input", "4-input", "5-input"]:
        path = out / (name + ".png")
        with Image.open(path) as image:
            image.verify()
        captures[name] = sha(path)
    write(group_root / "proof.json", dict(group=group, run=run, binding=data["binding"], profile=profile,
          world=world, settings=PATCHES if group != "G1" else {}, captures=captures, commands=replies,
          exitCode=proc.returncode, events=events, duplicates=merged))
    return out


def execute(request):
    data = read(request)
    root = request.parent.resolve()
    item = data["item"]
    row = item["planId"]
    require(Path.cwd() == root and row in VERSIONS and item["client"] == row and item["kind"] == "native" and
            item["minecraft"] == VERSIONS[row][0] and item["clientLoader"] == "Fabric" and
            item["clientTarget"] == TARGET[row] and item["conditions"] == f"API {API[row]}。YACL {VERSIONS[row][1]}" and
            item["clientBuild"] == "0.20.1" and item["case"] == "K01" and item["layer"] == "L2" and
            item["checks"] == ["K01", "boot", "world", "chat"] and item["controls"] == ["G1", "G2", "G3"] and
            item["jarHashes"] == [sha(Path(data["inputs"][item["jars"][0]]))], "wrong K01 task")
    sys.path.insert(0, str(Path(data["inputs"]["fixtures.py"]).parent))
    groups = {group: run_group(data, group, root) for group in item["controls"]}
    require(len({p.name for p in groups.values()}) == 3, "control sessions must be independent")
    target = groups["G3"]
    files = {key: root / key / "proof.json" for key in groups}
    files.update(environment=root / "G3/game.log", events=target / "events.jsonl", exit=target / "6.json",
                 frame=target / "2-input.png", boot=target / "title.png", world=target / "world.json",
                 chat=target / "2.json", K01=root / "G3/proof.json")
    evidence = {key: dict(file=p.relative_to(root).as_posix(), sha256=sha(p)) for key, p in files.items()}
    write(root / "receipt.json", dict(binding=data["binding"], status="PASS", jarHashes=item["jarHashes"],
          checks=item["checks"], controls=item["controls"], evidence=evidence))


if __name__ == "__main__":
    execute(Path(sys.argv[1]))

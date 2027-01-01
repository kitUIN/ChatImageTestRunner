"""Offline V54 preparation. Runs only pinned NeoForge installation processors and javac."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from BuildNativeV16 import pinned
from ImportK16 import check, digest, document, write
from NetworkInputs import require_extended_observer

MC = "1.21.5"
BUILD = "21.5.101"
FORM = "1.21.5-20250325.162830"
LABEL = "neoforge-" + BUILD


def prepare(project, home, root):
    source = project / "tests/.local"
    base = source / "compat-2125"
    cache = Path.home() / ".gradle/caches"
    installed = base / "native/dist/V54/libraries"
    installer = pinned(base / "native/cache/installer/neoforge-21.5.101-installer.jar",
                       "a337d3d6de4b0bc5e0c38bde829078b071ddd55352395b944f4f9020a1b37974")
    meta = document(pinned(cache / "fabric-loom/1.21.5/mojang_minecraft_info.json",
                           "8cc5e5d3ec5824f7ca468728eb35d8fb51043ac1f885ff2814333c9314ad8de8"))
    lock = document(pinned(base / "history/cross/V20/runtime.json",
                           "3e3e77ca78d541fa3276fec82120ebc847b16e26a39fd4081317df84f9f952eb"))
    check(meta["id"] == MC == lock["mc"] and meta["assetIndex"]["sha1"] == lock["index_sha1"],
          "wrong V54 vanilla installation")
    paths = {Path(p).name: Path(p) for p in lock["libs"]}
    root.mkdir(parents=True)
    game = root / "client"
    libs = game / "libraries"
    with zipfile.ZipFile(installer) as z:
        installer_profile = json.loads(z.read("install_profile.json"))
        ver = json.loads(z.read("version.json"))
        check(ver["id"] == LABEL and ver["inheritsFrom"] == MC, "wrong NeoForge version")
        (root / "client.lzma").write_bytes(z.read("data/client.lzma"))
    def copy(f, dest, sha1):
        check(digest(f, "sha1") == sha1, "input digest mismatch: " + f.name)
        dest.parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(f, dest)
        check(digest(dest, "sha1") == sha1, "staged input changed")
        return dest

    tool_libs = {}
    for entry in installer_profile["libraries"]:
        art = entry["downloads"]["artifact"]
        p = installed / art["path"]
        check(digest(p, "sha1") == art["sha1"], "processor input mismatch: " + p.name)
        tool_libs[entry["name"]] = p
    original = copy(cache / "neoformruntime/artifacts/minecraft_1.21.5_client.jar",
                    game / "versions/1.21.5/1.21.5.jar", meta["downloads"]["client"]["sha1"])
    mappings = copy(cache / "neoformruntime/artifacts/minecraft_1.21.5_client_mappings.txt",
                    root / "mappings.txt", meta["downloads"]["client_mappings"]["sha1"])
    write(original.with_suffix(".json"), meta)
    profile = game / ("versions/" + LABEL + "/" + LABEL + ".json")
    profile.parent.mkdir(parents=True)
    write(profile, ver)
    cp = []
    for is_vanilla, versions in ((False, ver), (True, meta)):
        for entry in versions["libraries"]:
            if any(rule.get("os", {}).get("name", "windows") != "windows" for rule in entry.get("rules", [])):
                continue
            art = entry["downloads"]["artifact"]
            dst = libs / art["path"]
            if dst.name.endswith(("-arm64.jar","-x86.jar")):
                continue
            src = paths[dst.name] if is_vanilla else installed / art["path"]
            cp.append(copy(src, dst, art["sha1"]))
    def output(key):
        name = installer_profile["data"][key]["client"].strip("[]")
        group, artifact, version, typ = name.split(":")
        typ, _, suffix = typ.partition("@")
        result = libs / group.replace(".", "/") / artifact / version / f"{artifact}-{version}-{typ}.{suffix or 'jar'}"
        result.parent.mkdir(exist_ok=True, parents=True)
        return result
    fields = {key: output(key) for key in ("MAPPINGS", "MERGED_MAPPINGS", "MC_SLIM", "MC_EXTRA", "MC_SRG", "PATCHED")}
    fields.update(MINECRAFT_JAR=original, MOJMAPS=mappings, BINPATCH=root / "client.lzma")
    for proc in installer_profile["processors"]:
        if "client" not in proc.get("sides", ["client"]) or "DOWNLOAD_MOJMAPS" in proc["args"]:
            continue
        tool = tool_libs[proc["jar"]]
        with zipfile.ZipFile(tool) as z:
            main = re.search(r"(?m)^Main-Class: ([\w.$]+)", z.read("META-INF/MANIFEST.MF").decode()).group(1)
        inputs = [tool, *(tool_libs[k] for k in proc["classpath"])]
        args = [tool_libs[q[1:-1]] if q.startswith("[") else fields[q[1:-1]] if q.startswith("{") else q
                for q in proc["args"]]
        print("Installing", main, proc["args"][:2], flush=True)
        with (root / "install.log").open("ab") as f:
            subprocess.run([home / "bin/java.exe", "-Xmx1250m", "-XX:ActiveProcessorCount=2",
                "-Duser.home=" + str(root), "-cp", os.pathsep.join(map(str, inputs)), main, *args], cwd=root,
                stdout=f, stderr=subprocess.STDOUT, check=True, timeout=180, creationflags=subprocess.CREATE_NO_WINDOW)
    universal = Path(f"net/neoforged/neoforge/{BUILD}/{LABEL}-universal.jar")
    check(tool_libs["net.neoforged:neoforge:21.5.101:universal"] == installed / universal, "wrong universal artifact")
    extra = [fields["PATCHED"], fields["MC_SLIM"], fields["MC_EXTRA"], fields["MC_SRG"], libs / universal]
    (libs / universal).parent.mkdir(exist_ok=True, parents=True)
    shutil.copyfile(installed / universal, libs / universal)
    artifacts = {p.relative_to(game).as_posix():digest(p) for p in [*cp, profile, original, *extra]}
    write(root / "runtime.json", dict(mc=MC,loader="NeoForge",version=BUILD,installer=digest(installer, "sha1"),
        client_digest=digest(original),index_sha1=lock["index_sha1"],artifacts=artifacts))


def capture_callbacks(code):
    # 1.21.5 changed framebuffer capture to an asynchronous callback. Record the
    # original sampling geometry/time and wait for the real write before releasing B.
    start = code.index("            try (NativeImage screen = Screenshot.takeScreenshot")
    end = code.index("        }\n        if (chat == null)",start)
    code = code[:start] + """            int generation = currentGeneration();
            lastWorld = generation;
            pending.incrementAndGet();
            Screenshot.takeScreenshot(mc.getMainRenderTarget(), screen -> {
                try (screen) { screen.writeToFile(OUT.resolve("world-" + generation + ".png")); }
                catch (Exception e) { fail(mc, e); }
                finally { pending.decrementAndGet(); }
            });
""" + code[end:]
    code = code.replace("    private static int lastWorld;", """    private static int lastWorld;
    private static final java.util.concurrent.atomic.AtomicInteger pending = new java.util.concurrent.atomic.AtomicInteger();""")
    code = code.replace("if (chat.phase != Phase.COMPLETE) return;",
                        "if (chat.phase != Phase.COMPLETE || pending.get() != 0) return;")
    code = code.replace('if ("STOP".equals(action)) {', 'if ("STOP".equals(action)) {\n                if (pending.get() != 0) return;')
    code = code.replace('void sample(Minecraft mc) throws IOException {',
                        'void sample(Minecraft mc) throws IOException {\n            if (pending.get() != 0) return;')
    code = code.replace("try (NativeImage screen = Screenshot.takeScreenshot(mc.getMainRenderTarget())) {", """int px = phase == Phase.AWAY ? 0 : x, py = phase == Phase.AWAY ? 0 : y;
            long originalHit = hit;
            double scale = window.getGuiScale();
            pending.incrementAndGet();
            Screenshot.takeScreenshot(mc.getMainRenderTarget(), screen -> {
              try (screen) {""")
    code = code.replace("name, now, hit, sw, sh, window.getGuiScale(),", "name, now, originalHit, sw, sh, scale,")
    code = code.replace("phase == Phase.AWAY ? 0 : x, phase == Phase.AWAY ? 0 : y);", "px, py);")
    code = code.replace("StandardOpenOption.APPEND);\n            }", """StandardOpenOption.APPEND);
              } catch (Exception e) { fail(mc, e); }
              finally { pending.decrementAndGet(); }
            });""")
    check(code.count("pending.incrementAndGet()") == code.count("pending.decrementAndGet()") == 2 and
          code.count("pending.get()") == 3, "unexpected V54 screenshot API")
    return code


def compile_driver(project, home, root):
    folder = project / "tests/.local/cluster-forge-1230/build/V53/driver"
    sources = document(pinned(folder/"manifest.json",
        "4c51155cb73fd0e55fb13d1160284cc159b42fd0b5e724630d287ee8f75818d6"))["sources"]
    driver, game = root / "driver", root / "client"
    files = document(root/"runtime.json")["artifacts"]
    cp = [pinned(game/key,sha) for key, sha in files.items() if key.startswith("libraries/") and key.endswith(".jar")]
    cp.sort(key=lambda f: 0 if f.name.endswith("-client.jar") else 1 if f.name.endswith("-srg.jar") else 2)
    product = pinned(project/"ChatImage-jar/2.0.1/ChatImage-2.0.1+1.21.5+neoforge.jar",
                     "7df6bba9055fcd676f1cb3427aa377327dc3e41fab9c2e1e3a2ff3c448d3dd02")
    src, cls = driver / "src", driver / "classes"
    src.mkdir(parents=True)
    cls.mkdir()
    for name, sha in sources.items():
        body = pinned(folder/"src"/name, sha).read_text(encoding="utf8")
        (src/name).write_text(capture_callbacks(body) if name == "ChatImageNetwork.java" else body, encoding="utf8")
    core = driver/"core.jar"
    with zipfile.ZipFile(product) as z:
        core.write_bytes(z.read("META-INF/jarjar/ChatImageCode-2.0.0.jar"))
    subprocess.run([home/"bin/javac.exe","-J-XX:ActiveProcessorCount=2","-J-Xmx650m","-J-Duser.language=en",
        "--release","21","-proc:none","-encoding","UTF-8","-cp",os.pathsep.join(map(str, [*cp,core,product])),
        "-d",cls,*sorted(src.glob("*.java"))], cwd=driver, check=True, timeout=120, creationflags=subprocess.CREATE_NO_WINDOW)
    with zipfile.ZipFile(driver/"observe.jar","x") as jar:
        jar.writestr(zipfile.ZipInfo("META-INF/neoforge.mods.toml"), '''modLoader="javafml"
loaderVersion="[7,)"
license="MIT"
[[mods]]
modId="ci_neo_test"
version="1.0.0"
displayName="ChatImage V54 client observer"
[[dependencies.ci_neo_test]]
modId="chatimage"
type="required"
versionRange="[2.0.1+1.21.5+neoforge]"
ordering="AFTER"
side="CLIENT"
''')
        for f in sorted(cls.rglob("*.class")):
            jar.writestr(zipfile.ZipInfo(f.relative_to(cls).as_posix()), f.read_bytes(), compress_type=zipfile.ZIP_DEFLATED)
    with zipfile.ZipFile(driver/"observe.jar") as jar:
        require_extended_observer(sys.modules[__name__], jar)
    write(driver/"manifest.json",dict(mc=MC,version=BUILD,loader="NeoForge",driver=digest(driver/"observe.jar"),
        product=digest(product),sources={f.name:digest(f) for f in src.glob("*.java")}))
    print("V54",digest(driver/"observe.jar"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--project", required=True, type=Path)
    parser.add_argument("--jdk", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    check('JAVA_VERSION="21.' in (args.jdk / "release").read_text(), "requires JDK 21")
    prepare(args.project.resolve(), args.jdk.resolve(), args.output.resolve())
    compile_driver(args.project.resolve(), args.jdk.resolve(), args.output.resolve())

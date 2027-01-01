"""Build V16 for the exact native Fabric loader using only local, pinned compile-time inputs."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from ImportK16 import check, digest, document, write
from NetworkInputs import require_extended_observer


def pinned(path, sha):
    check(not path.is_symlink() and digest(path) == sha, "local input changed: " + path.name)
    return path


def build(project, jdk, output):
    source = project / "tests/.local"
    base = source / "compat-2125"
    observer = base / "neo/arc-fabric/driver"
    lock = document(pinned(observer / "manifest.json", "739847cabf2e23e2d29469e0d4797f8247532a93f91a9ebd4916311b894a1216"))
    # Reuse only Java source and the MC 1.21.1 name mapping. No old Loader or old probe JAR.
    mapping = pinned(observer / "combined.tiny", "03060acc64735affae16e97b5536528015bc8a988360af33f1ce952fe23a1ed0")
    named = pinned(base / "neo/dist/libraries/net/minecraft/client/1.21.1-20240808.144430/client-1.21.1-20240808.144430-srg.jar",
                   "a649bd3ce77f122d0f83ae1b37b4b303e662470f928b9bee5fbc76580805ffd4")
    env = document(pinned(base / "history/cross/V16/runtime.json",
                          "ff551626dda179fd3838ea40e4eb255844b5f302e1a42a0e9da1b3c2792dcbad"))
    check(env["mc"] == "1.21.1" and not output.exists(), "expected the V16 runtime and a new output directory")
    check('JAVA_VERSION="21.' in (jdk / "release").read_text(), "requires JDK 21")
    client = pinned(Path(env["client"]), lock["inputs"]["1.21.1.jar"])
    libraries = [pinned(Path(p), env["hashes"][Path(p).name]) for p in env["libs"]
                 if not Path(p).name.startswith("asm-") and not p.endswith(("-arm64.jar", "-x86.jar"))]
    cache = base / "native/cache"
    api = pinned(next((cache / "mods").glob("*/fabric-api-0.116.19+1.21.1.jar")), env["api"])
    libs = cache / "lib"
    loader = pinned(libs / "fabric-loader-0.20.1.jar", "d0c5a082e07410aaff9de7ab196aa6b4236002870f9ba3ad5c1260fcce5110ad")
    mixin = pinned(libs / "sponge-mixin-0.17.5+mixin.0.8.7.jar", "03f0065023bfc3045d71bfb99872451d9ad5a0800a5a0dac34ab8c7d5c134f5d")
    asm = [pinned(libs / ("asm" + suffix + "-9.10.1.jar"), sha) for suffix, sha in {
        "": "ed825d10ab1399c8c0cb669e688cf0c8c82629b4c8399b58352b68e92ca10fcb",
        "-analysis": "dede75a21306b65974ecd8f87114ff6970f09fb794157a4ca09ab25c888c2bfc",
        "-commons": "6d0abefb7cbf972ea16edb37ec14835372505063a45f976ab7ea889ed9497895",
        "-tree": "3dfb0d5b6a106cd40b5b250e39935fbf2f927f4477546a5369a3ac609cf0506b",
        "-util": "1bb99d091fba2597dc6d51193e9bbcf0d8447e7ed96bd8f0198b18152f09655c"
    }.items()]
    m = Path.home() / ".gradle/caches/modules-2/files-2.1/net.fabricmc"
    remapper = [pinned(next(m.glob("tiny-remapper/0.11.0/*/tiny-remapper-0.11.0.jar")),
                       "513b38a5cf6a7f66fab44f16b2b4aec222110cf974ae7437da6b62234e5d6d75"),
                pinned(next(m.glob("mapping-io/0.7.1/*/mapping-io-0.7.1.jar")),
                       "1419e8ee795ca3cf86f707a6a2f10e613257e9c1ce91a1101602c07b7cff7a48"), *asm]
    product = pinned(project / "ChatImage-jar/2.0.1/ChatImage-2.0.1+1.21+fabric.jar",
                     "4c1714ecfdcbac3a1e48ec7b10e6370eb4a9efb39e33f63a5099245c8f750b95")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        def run(exe, *args):
            subprocess.run([jdk / "bin" / (exe + ".exe"), *args], cwd=root, check=True,
                           creationflags=subprocess.CREATE_NO_WINDOW, timeout=120)
        def remap(jar, dest, before, after, cp=()):
            run("java", "-Xmx1G", "-XX:ActiveProcessorCount=2", "-cp", os.pathsep.join(map(str, remapper)),
                "net.fabricmc.tinyremapper.Main", jar, dest, mapping, before, after, *cp, "--ignoreConflicts")
        with zipfile.ZipFile(product) as jar:
            (root / "core.jar").write_bytes(jar.read("META-INF/jars/ChatImageCode-2.0.0.jar"))
        remap(product, root / "named.jar", "intermediary", "named")
        cp = [named, root / "core.jar", root / "named.jar", loader, mixin, *asm, *libraries]
        files = []
        for filename, sha in lock["source"].items():
            body = pinned(observer / "src" / filename, sha).read_text(encoding="utf-8")
            if filename == "ChatImageWire.java":
                check(body.count('String name = "CIHybrid" + other;') == 1, "wrong peer observer")
                body = body.replace('String name = "CIHybrid" + other;', 'String name = System.getenv("CHATIMAGE_PEER");')
            files.append(root / filename)
            files[-1].write_text(body, encoding="utf-8")
        classes = root / "classes"
        classes.mkdir()
        run("javac", "-J-XX:ActiveProcessorCount=2", "-J-Xmx650m", "--release", "21", "-proc:none", "-encoding", "UTF-8",
            "-cp", os.pathsep.join(map(str, cp)), "-d", classes, *files)
        write(classes / "fabric.mod.json", dict(schemaVersion=1, id="chatimage_test", version="2.0.1",
            name="V16 native network observer", environment="client", entrypoints={"client":["chatimage.tests.Entry"]},
            mixins=["ci16.mixins.json"], depends={"fabricloader":"0.20.1", "minecraft":"1.21.1", "chatimage":"*"}))
        write(classes / "ci16.mixins.json", dict(required=True, package="chatimage.tests.mixin", compatibilityLevel="JAVA_21",
              client=["GameMixin","LoginMixin"], injectors={"defaultRequire":1}))
        with zipfile.ZipFile(root / "classes.jar", "w") as jar:
            for f in sorted(classes.rglob("*")):
                if f.is_file():
                    jar.writestr(zipfile.ZipInfo(f.relative_to(classes).as_posix()), f.read_bytes())
        remap(root / "classes.jar", root / "mapped.jar", "named", "intermediary", cp)
        with zipfile.ZipFile(root / "mapped.jar") as jar:
            require_extended_observer(sys.modules[__name__], jar)
            check(all(n.startswith("chatimage/tests/") for n in jar.namelist() if n.endswith(".class")),
                  "unexpected bundled product or dependency")
            output.mkdir(parents=True)
            with zipfile.ZipFile(output / "observer.jar", "x") as target:
                for name in sorted(jar.namelist()):
                    if not name.endswith("/"):
                        target.writestr(zipfile.ZipInfo(name), jar.read(name), compress_type=zipfile.ZIP_DEFLATED)
        write(output / "manifest.json", dict(driver=digest(output / "observer.jar"), product=digest(product),
              loader="0.20.1", java=21, mc="1.21.1", api=digest(api), client=digest(client),
              source={f.name:digest(f) for f in files}, mapping=digest(mapping), loaderSha256=digest(loader)))
        print("V16", digest(output / "observer.jar"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--project", required=True, type=Path)
    parser.add_argument("--jdk", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    build(args.project.resolve(), args.jdk.resolve(), args.output.resolve())

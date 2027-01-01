"""Offline build of the Runner's Fabric 1.21.8 chat plugin observer only. No game boot."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile


PINS = {
    "client-named.jar": "1a047e4e79c2c9ed3d7f38fe271c1b46dd8d02c8bcc2a776c48312205e123a59",
    "ci-named.jar": "7523ca733b3ade1273b50875e5ae0beb23161e5f503227155811177ba2893dcc",
    "core.jar": "24f06a84ccca9c13291879addf013bf04b864bec7c988ae3a96e411c7fc05866",
    "map.tiny": "972aea25dcfa6f7f004a2f259c30be5d59fdb1e7ff1a3ca6060f41ceaa57af6e",
    "asm-9.10.1.jar": "ed825d10ab1399c8c0cb669e688cf0c8c82629b4c8399b58352b68e92ca10fcb",
    "asm-analysis-9.10.1.jar": "dede75a21306b65974ecd8f87114ff6970f09fb794157a4ca09ab25c888c2bfc",
    "asm-commons-9.10.1.jar": "6d0abefb7cbf972ea16edb37ec14835372505063a45f976ab7ea889ed9497895",
    "asm-tree-9.10.1.jar": "3dfb0d5b6a106cd40b5b250e39935fbf2f927f4477546a5369a3ac609cf0506b",
    "asm-util-9.10.1.jar": "1bb99d091fba2597dc6d51193e9bbcf0d8447e7ed96bd8f0198b18152f09655c",
    "sponge-mixin-0.17.5+mixin.0.8.7.jar": "03f0065023bfc3045d71bfb99872451d9ad5a0800a5a0dac34ab8c7d5c134f5d",
    "fabric-loader-0.20.1.jar": "d0c5a082e07410aaff9de7ab196aa6b4236002870f9ba3ad5c1260fcce5110ad",
    "tiny-remapper-0.11.0.jar": "513b38a5cf6a7f66fab44f16b2b4aec222110cf974ae7437da6b62234e5d6d75",
    "mapping-io-0.7.1.jar": "1419e8ee795ca3cf86f707a6a2f10e613257e9c1ce91a1101602c07b7cff7a48",
}


def digest(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()


def build(source, jdk, output):
    dev = source/"compat-next-1230/driver25"
    lib = source/"compat-2125/native/cache/lib"
    libs = json.loads((source/"compat-2125/history/cross/V23/runtime.json").read_bytes())
    assertible = {}
    for name, sha in PINS.items():
        if name.startswith(("mapping-io", "tiny-remapper")):
            module, ver = name[:-4].rsplit("-", 1)
            file = next((Path.home()/".gradle/caches/modules-2/files-2.1/net.fabricmc"/module/ver).glob("*/"+name))
        else:
            file = (lib if name.startswith(("asm-", "sponge-mixin-", "fabric-loader-")) else dev)/name
        if digest(file)!=sha:
            raise ValueError("wrong build dependency "+name)
        assertible[name]=file
    tools=[file for key,file in assertible.items() if key.startswith(("asm-", "tiny-remapper-", "mapping-io-"))]
    cp=[file for key,file in assertible.items() if file not in tools and key.endswith(".jar")]+[f for f in tools if f.name.startswith("asm-")]
    for name in libs["libs"]:
        file=Path(name)
        if digest(file)!=libs["hashes"][file.name]:
            raise ValueError("wrong client library "+file.name)
        cp.append(file)
    source_root=Path(__file__).resolve().parent/"observers/plugin1218"
    inputs=sorted(source_root.glob("*.java"))
    if output.exists():
        raise ValueError("output file exists")
    output.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        root=Path(temp).resolve()
        classes=root/"classes"
        classes.mkdir()
        def run(exe,*args):
            result=subprocess.run([jdk/"bin"/(exe+".exe"),*args],stdin=subprocess.DEVNULL,cwd=root,timeout=150,
                                  creationflags=subprocess.CREATE_NO_WINDOW,stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
            if result.returncode:
                raise RuntimeError(result.stdout.decode("utf8","replace")[:2100])
        run("javac","-proc:none","-encoding","UTF-8","--release","21","-cp",os.pathsep.join(map(str,cp)),"-d",classes,*inputs)
        with zipfile.ZipFile(root/"named.jar","x") as jar:
            for file in classes.rglob("*.class"):
                jar.write(file,file.relative_to(classes).as_posix())
        run("java","-XX:ActiveProcessorCount=2","-Xmx1500m","-cp",os.pathsep.join(map(str,tools)),
            "net.fabricmc.tinyremapper.Main","named.jar","mapped.jar",dev/"map.tiny","named","intermediary",*cp,"--ignoreConflicts")
        metadata={"fabric.mod.json":dict(schemaVersion=1,id="chatimage_partner",version="1.0.0",environment="client",
            entrypoints={"client":["chatimage.tests.Entry"]},mixins=["ci-partner.mixins.json"],
            depends={"fabricloader":"0.20.1","minecraft":"1.21.8","chatimage":"*"}),
            "ci-partner.mixins.json":dict(required=True,package="chatimage.tests.mixin",compatibilityLevel="JAVA_21",
            client=["GameMixin","LoginMixin","PointerMixin"],injectors={"defaultRequire":1})}
        with zipfile.ZipFile(root/"mapped.jar") as mapped,zipfile.ZipFile(output,"x") as jar:
            for name in sorted(mapped.namelist()):
                if name.endswith(".class"):
                    jar.writestr(zipfile.ZipInfo(name),mapped.read(name))
            for key,value in metadata.items():
                jar.writestr(zipfile.ZipInfo(key),json.dumps(value,sort_keys=True))
    return dict(observer=digest(output),sources={f.name:digest(f) for f in inputs})


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--project",type=Path,required=True)
    parser.add_argument("--jdk",type=Path,default=Path.home()/".jdks/azul-21.0.4")
    parser.add_argument("--output",type=Path,required=True)
    args=parser.parse_args()
    print(json.dumps(build(args.project.resolve()/"tests/.local",args.jdk.resolve(),args.output.resolve())))

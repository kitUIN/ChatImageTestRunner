"""Build missing native Fabric transfer observers from locally locked Java inputs. No game boot."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from BuildPartner import digest, PINS

# Each entry identifies a source template only. Compile, remap and bind to the destination's exact inputs.
TEMPLATES = {"V11": "V12", "V13": "V14", "V17": "V18", "V20": "V19",
             "V24": "V25", "V29": "V28", "V30": "V28"}


def check(condition, detail):
    if not condition:
        raise ValueError(detail)


def read(path):
    return json.loads(path.read_bytes())


def verified(path, sha):
    check(digest(path) == sha, "input changed: " + path.name)
    return path


def mapping(mojang, intermediary, target):
    # Combine the two local maps at their shared official namespace.
    lines = mojang.read_text(encoding="utf8").splitlines()
    classes = {a.replace(".", "/"): b[:-1] for a,b in (s.split(" -> ") for s in lines
               if s.endswith(":") and " -> " in s and not s.startswith((" ", "#")))}
    primitive = dict(void="V",boolean="Z",byte="B",char="C",short="S",int="I",long="J",float="F",double="D")
    def desc(name):
        if not name: return ""
        if name.endswith("[]"): return "[" + desc(name[:-2])
        key = name.replace(".", "/")
        return primitive.get(name, "L" + classes.get(key, key) + ";")
    members = {}
    for line in lines:
        if line.startswith("#") or " -> " not in line: continue
        text, obf = line.strip().split(" -> ")
        if not line.startswith(" "):
            owner = obf.rstrip(":")
            continue
        typ, name = re.sub(r"^\d+:\d+:", "", text).split(" ", 1)
        if "(" in name:
            if not name.endswith(")"): continue
            name, args = name[:-1].split("(")
            sig = "(" + "".join(map(desc,args.split(","))) + ")" + desc(typ)
        else:
            sig = desc(typ)
        members[owner, obf, sig] = name
    reverse = {v:k for k,v in classes.items()}
    with zipfile.ZipFile(intermediary) as jar, target.open("w", encoding="utf8") as out:
        raw = jar.read("mappings/mappings.tiny").decode().splitlines()
        check(raw[0] == "v1\tofficial\tintermediary", "unknown intermediary map")
        print("v1\tofficial\tnamed\tintermediary", file=out)
        for line in raw[1:]:
            if not line or line.startswith("#"): continue
            parts = line.split("\t")
            if parts[0] == "CLASS":
                named = reverse.get(parts[1], parts[1])
            else:
                _, owner, sig, obf, _ = parts
                named = members.get((owner, obf, sig), obf)
            parts.insert(-1, named)
            print(*parts, sep="\t", file=out)


def build(args, key, pins, row, release):
    def pin(name):
        return verified(Path(pins[name]["path"]),pins[name]["sha256"])
    local = args.project.resolve()/"tests/.local"
    mc = row["runtime_mc"]
    home = pin("release").parent
    java = int(re.search(r'JAVA_VERSION="(\d+)',(home/"release").read_text()).group(1))
    check(pin("java.exe") == home/"bin/java.exe" and row["server"]=="Fabric" and row["build"]=="0.20.1",
          "unexpected Java or Fabric build")
    runtime = read(pin("runtime.json"))
    client, api = pin("client"), pin("api")
    check(runtime["mc"] == mc and runtime["api"] == digest(api) and
          hashlib.sha1(client.read_bytes()).hexdigest() == runtime["client_sha1"], "wrong source release")
    artifact, = [v for v in release["targets"].values() if v["file"] == "fabric/"+row["server_jar"]]
    product = verified(args.manifest.resolve().parent/release["version"]/row["server_jar"],artifact["sha256"])
    source = local/"cluster-fabric-1230/drivers"/TEMPLATES[key]
    hashes = read(source/"manifest.json")["source"]
    work = args.output.resolve()/key
    work.mkdir(parents=True,exist_ok=True)
    code = work/"source"
    code.mkdir(exist_ok=True)
    for name in ("GameMixin.java","LoginMixin.java","ChatImageNetwork.java","ChatImageWire.java","Entry.java"):
        path = verified(source/"source"/name,hashes[name])
        text = path.read_text(encoding="utf8")
        if key == "V20" and name == "ChatImageNetwork.java":
            # 1.21.5 has asynchronous screenshots but the pre-KeyEvent input methods.
            async_src = source.parent/"V25"
            text = verified(async_src/"source"/name,read(async_src/"manifest.json")["source"][name]).read_text(encoding="utf8")
            text = text.replace('super("", false);','super("");').replace(
                'keyPressed(new net.minecraft.client.input.KeyEvent(com.mojang.blaze3d.platform.InputConstants.KEY_RETURN,0,0))',
                'keyPressed(org.lwjgl.glfw.GLFW.GLFW_KEY_ENTER, 0, 0)').replace(
                'mc.level.disconnect(net.minecraft.network.chat.Component.literal("Done"));',
                'mc.level.disconnect();').replace('mc.disconnect(new TitleScreen(),false);','mc.disconnect();')
        if key in ("V29", "V30") and name == "ChatImageNetwork.java":
            # The extra boolean records the repeat flag. Submit one fresh key press.
            marker = "InputConstants.KEY_RETURN,0,0)"
            check(text.count(marker) == 1, "unrecognized key event")
            text = text.replace(marker,"InputConstants.KEY_RETURN,0,0,false)")
        (code/name).write_text(text,encoding="utf8")
    cp = [pin(k) for k in sorted(pins) if re.fullmatch("cp-[0-9]{3}",k)]
    def invoke(tool, *argv):
        with (work/(tool+".log")).open("ab") as log:
            result = subprocess.run([home/"bin"/(tool+".exe"),*argv],cwd=work,stdin=subprocess.DEVNULL,
                stdout=log,stderr=subprocess.STDOUT,timeout=210,creationflags=subprocess.CREATE_NO_WINDOW)
        check(result.returncode==0, key+" "+tool+" failed")
    with zipfile.ZipFile(product) as jar:
        data = jar.read("META-INF/jars/ChatImageCode-"+release["code_version"]+".jar")
        (work/"core.jar").write_bytes(data)
    libs = [work/"core.jar", *cp]
    mapped = java < 25
    if mapped:
        gradle=Path(os.environ.get("GRADLE_USER_HOME",Path.home()/".gradle"))/"caches"
        info=read(gradle/"fabric-loom"/mc/"mojang_minecraft_info.json")
        official=args.mappings/(mc+".txt")
        check(info["id"]==mc and hashlib.sha1(official.read_bytes()).hexdigest()==info["downloads"]["client_mappings"]["sha1"]
              and info["downloads"]["client"]["sha1"]==runtime["client_sha1"],"wrong MC or mappings")
        tiny=work/"map.tiny"
        mapping(official,next(p for p in cp if p.name=="intermediary-"+mc+".jar"),tiny)
        tools=[]
        for name,sha in PINS.items():
            if name.startswith("asm-"):
                path=next(p for p in cp if p.name==name)
            elif name.startswith(("mapping-io","tiny-remapper")):
                module,version=name[:-4].rsplit("-",1)
                path=next((gradle/"modules-2/files-2.1/net.fabricmc"/module/version).glob("*/"+name))
            else: continue
            tools.append(verified(path,sha))
        def remap(src,dest,fr,to,*libs):
            invoke("java","-Xmx1200m","-XX:ActiveProcessorCount=2","-XX:+UseSerialGC","-cp",
                   os.pathsep.join(map(str,tools)),"net.fabricmc.tinyremapper.Main",
                   src,dest,tiny,fr,to,*libs,"--ignoreConflicts")
        remap(client,work/"game.jar","official","named")
        remap(product,work/"product.jar","intermediary","named")
        libs=[work/"game.jar",work/"product.jar",*libs]
    else:
        libs=[client,product,*libs]
    classes=work/"classes"
    classes.mkdir(exist_ok=False)
    invoke("javac","-J-XX:ActiveProcessorCount=2","-J-Xmx640m","-J-Duser.language=en","-proc:none",
           "-encoding","UTF-8","-cp",os.pathsep.join(map(str,libs)),"-d",classes,*sorted(code.glob("*.java")))
    with zipfile.ZipFile(work/"named.jar","x") as jar:
        for path in sorted(classes.rglob("*.class")):
            jar.writestr(zipfile.ZipInfo(path.relative_to(classes).as_posix()),path.read_bytes())
    if mapped:remap(work/"named.jar",work/"mapped.jar","named","intermediary",*libs)
    with zipfile.ZipFile(work/("mapped.jar" if mapped else "named.jar")) as src, zipfile.ZipFile(work/"observer.jar","x") as jar:
        for name in sorted(src.namelist()):
            if name.endswith(".class"):jar.writestr(zipfile.ZipInfo(name),src.read(name))
        for name,doc in {
            "fabric.mod.json":dict(schemaVersion=1,id="chatimage_test",version="1.0.0",environment="client",
               entrypoints={"client":["chatimage.tests.Entry"]},mixins=["cluster.mixins.json"],
               depends=dict(fabricloader=row["build"],minecraft=mc,chatimage="*")),
            "cluster.mixins.json":dict(required=True,package="chatimage.tests.mixin",compatibilityLevel=f"JAVA_{java}",
               client=["GameMixin","LoginMixin"]+([] if mapped else ["PointerMixin","ObserveMixin"]),injectors={"defaultRequire":1})
        }.items():jar.writestr(zipfile.ZipInfo(name),json.dumps(doc,sort_keys=True))
    meta=dict(driver=digest(work/"observer.jar"),product=digest(product),mc=mc,loader=row["build"],api=digest(api),
              client=digest(client),java=java,source={f.name:digest(f) for f in sorted(code.glob("*.java"))})
    (work/"manifest.json").write_text(json.dumps(meta,indent=2),encoding="utf8")
    print(key,mc,meta["driver"],flush=True)


if __name__=="__main__":
    cli=argparse.ArgumentParser()
    for k in ("project","client-lock","csv","manifest","mappings","output"):
        cli.add_argument("--"+k,type=Path,required=True)
    cli.add_argument("--ids",nargs="+",choices=list(TEMPLATES),default=list(TEMPLATES))
    args=cli.parse_args()
    rows={r["plan_id"]:r for r in csv.DictReader(args.csv.open(encoding="utf-8-sig"))}
    drivers={v["items"][0]:v["inputs"] for v in read(args.client_lock)["drivers"] if len(v["items"])==1}
    release=read(args.manifest)
    for key in args.ids:
        build(args,key,drivers[f"{key}.single.{key}"],rows[key],release)

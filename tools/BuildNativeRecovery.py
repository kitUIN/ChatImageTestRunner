"""Build a new 2.0.1 native R02–R07 bundle from a reviewed Runner network bundle. No games, no signing."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import zipfile

sys.path.insert(0,str(Path(__file__).resolve().parent))
from BuildPartner import PINS

NETTY = "21e9d45194ee99b1415cc85463555417e494baf87c5d285877a7584328122f02"
SOURCE = Path(__file__).resolve().parent/"observers/fault"
CHECKS = ["R02","R03","R04","R05","R06","R07"]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def data(document):
    return json.dumps(document,sort_keys=True,separators=(",",":")).encode()


def verified(path, expected):
    require(re.fullmatch("[0-9a-f]{64}",expected) and path.is_file() and path.resolve()==path.absolute(),
            "invalid local input " + path.name)
    with path.open("rb") as stream:
        h=hashlib.sha256()
        for block in iter(lambda:stream.read(1<<20),b""):
            h.update(block)
    require(h.hexdigest()==expected, "hash mismatch "+path.name)
    return path


def pack(files):
    raw=io.BytesIO()
    with zipfile.ZipFile(raw, "w") as out:
        for name,content in sorted(files.items()):
            out.writestr(zipfile.ZipInfo(name),content,compress_type=zipfile.ZIP_DEFLATED)
    return raw.getvalue()


def select(plan,keys):
    require(plan["version"]==2 and not plan.get("reuseBatch") and plan.get("products") and plan.get("csvSha256") and
            not plan.get("artifacts"),"expected pinned product scope")
    ids=[]
    for item in plan["items"]:
        match=re.fullmatch(r"(V\d\d)\.network-full\.\1",item)
        if not match:
            require(re.fullmatch(r"V\d\d(?:\.mod-server|\.(?:single|single-minimal)\.V\d\d)?",item),
                    "unexpected non-native item")
            continue
        key=match[1]
        deps=[s for s in plan["items"] if s in (key,key+".mod-server")]
        require(len(deps)==1 and key in keys,"missing matching server or client "+key)
        ids.extend([deps[0],*(f"{key}.{check}.{key}" for check in CHECKS)])
    require(len(ids)==7*len(keys)==len(set(ids)),"uncovered profile or repeated recovery item")
    return dict(version=2,name="ChatImage 2.0.1 native recovery R02-R07",items=ids,
                csvSha256=plan["csvSha256"],products=plan["products"])


def build(args):
    bundle=json.loads(verified(args.network,args.network_sha256).read_bytes())
    require(bundle["version"]==1 and not bundle["missing"],"need complete trusted network inputs")
    plan=select(json.loads(verified(args.plan,args.plan_sha256).read_bytes()),bundle["profiles"])
    root=args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    objects=root/"objects"
    objects.mkdir()
    original=args.network.parent/"objects"
    known=set()

    def source(entry):
        sha=entry["sha256"]
        require(re.fullmatch("[a-f0-9]{64}",sha),"bad object id")
        src=original/sha
        if sha not in known:
            verified(src,sha)
            known.add(sha)
        require(entry["size"]==src.stat().st_size, "bad object size")
        return src

    def put(raw, name=None):
        sha=hashlib.sha256(raw).hexdigest()
        if not (objects/sha).exists():
            with (objects/sha).open("xb") as file:
                file.write(raw)
        entry=dict(sha256=sha,size=len(raw))
        if name:
            entry.update(path=name)
        return entry

    dependencies=args.gradle/"caches/modules-2/files-2.1"
    def artifact(group,name,version,sha):
        path,=(dependencies/group/name/version).glob("*/"+name+"-"+version+".jar")
        return verified(path,sha)
    asm=[artifact("org.ow2.asm",name,"9.10.1",PINS[name+"-9.10.1.jar"]) for name in ("asm","asm-tree","asm-analysis")]
    netty=artifact("io.netty","netty-all","4.1.68.Final",NETTY)
    classes=root/"classes"
    classes.mkdir()
    def invoke(tool,*argv):
        subprocess.run([args.jdk/"bin"/(tool+".exe"),*argv],stdin=subprocess.DEVNULL,cwd=root,check=True,timeout=180,
                       creationflags=subprocess.CREATE_NO_WINDOW)
    invoke("javac","-J-XX:ActiveProcessorCount=2","-J-Xmx256m","-proc:none","-encoding","UTF-8","--release","8",
           "-cp",netty,"-d",classes,SOURCE/"Recovery.java",SOURCE/"Expiry.java")
    expiry=put(pack({"META-INF/MANIFEST.MF":b"Manifest-Version: 1.0\r\nPremain-Class: chatimage.expiry.Expiry\r\n\r\n",
                     "chatimage/expiry/Expiry.class":(classes/"chatimage/expiry/Expiry.class").read_bytes()}),"expiry.jar")
    prepared=root/"prepared"
    prepared.mkdir()
    old={}
    for key,client in bundle["profiles"].items():
        content=json.loads(source(client["files"]).read_bytes())
        files={entry["path"]:entry for entry in content}
        require(key==client["clientId"] and len(files)==len(content) and "expiry.jar" not in files, "wrong client profile")
        old[key]=files
    jars={source(files["observer.jar"]) for files in old.values()}
    invoke("java","-XX:ActiveProcessorCount=2","-Xmx320m","-cp",os.pathsep.join(map(str,asm)),
           SOURCE/"ExtendObserver.java",prepared,*sorted(jars))

    report={}
    for key,files in old.items():
        prev=files["observer.jar"]["sha256"]
        with zipfile.ZipFile(original/prev) as jar:
            entries={n:jar.read(n) for n in jar.namelist() if not n.endswith("/")}
            require(not any(name.upper().endswith((".RSA",".SF",".DSA")) for name in entries),"signed test jar")
        for file in (prepared/prev).glob("*.class"):
            name="chatimage/tests/"+file.name
            require(name in entries, "expected mapped observer class")
            entries[name]=file.read_bytes()
        for file in (classes/"chatimage/tests").glob("Recovery*.class"):
            name="chatimage/tests/"+file.name
            require(name not in entries, "already extended")
            entries[name]=file.read_bytes()
        files["observer.jar"]=put(pack(entries),"observer.jar")
        observer=files["observer.jar"]["sha256"]
        cfg=json.loads(source(files["client.json"]).read_bytes())
        require(cfg["client"]==key and "recovery" not in cfg,"client changed")
        cfg["recovery"]=dict(version=1,observer=observer,base=prev,expiry=expiry["sha256"])
        files["client.json"]=put(data(cfg),"client.json")
        if "observer.json" in files:
            meta=json.loads(source(files["observer.json"]).read_bytes())
            require(meta["driver"]==prev, "mismatched observer lock")
            meta.update(driver=observer)
            files["observer.json"]=put(data(meta),"observer.json")
        files["expiry.jar"]=expiry
        report[key]=cfg["recovery"]
        for entry in files.values():
            dest=objects/entry["sha256"]
            if dest.exists():
                continue
            src=source(entry)
            # CAS objects are immutable. The importer verifies each hash again before copying.
            if args.link_objects:
                os.link(src,dest)
            else:
                shutil.copyfile(src,dest)
        bundle["profiles"][key]["files"]=put(data([files[k] for k in sorted(files)]))
    for name,doc in [("network",bundle),("recovery",plan),("observers",report)]:
        body=data(doc)
        (root/(name+".json")).write_bytes(body)
        print(name,len(body),hashlib.sha256(body).hexdigest(),flush=True)
    print("profiles",len(old),"items",len(plan["items"]),"objects",len(known))


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    for name in ("jdk","network","plan","output"):
        cli.add_argument("--"+name,type=lambda v:Path(v).resolve(),required=True)
    for name in ("network","plan"):
        cli.add_argument("--"+name+"-sha256",required=True)
    cli.add_argument("--gradle",type=Path,default=Path(os.environ.get("GRADLE_USER_HOME",Path.home()/".gradle")))
    cli.add_argument("--link-objects",action="store_true",help="Hard-link unchanged immutable objects on the same local volume")
    build(cli.parse_args())

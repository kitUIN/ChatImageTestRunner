"""Offline, pinned replacement of the isolated Fabric 1.16.5 multiplayer test observer."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import zipfile

SOURCE=Path(__file__).resolve().parent/"observers/v01"
BASE="7adbf4cb098b495058d3468063bdfdf94b2924c72673981a252c0065cf7682e1"
FAULT="9dd7dfff235158de8df1a23677353738c0a65df65ae135ac80d825490d4535c9"
RESTART="7cc6b15443e7d1fed8277403be35fe30313bc38e9571296104080694fb5903dc"
PRODUCT="d81e729f0d7499faebda64f4c92a8905ac962e396f29a068c323c718b38e8cde"
GAME="00b5ebbc33e95ea88c1ab80601599c9827e9aa861d93ccc2cfcbbfd996e86263"
TARGETS={"bukkit":{"P01.K16.V01":BASE},"native":{"V01.network-full.V01":BASE},
         "recovery":{f"V01.R0{i}.V01":RESTART if i==5 else FAULT for i in range(2,8)}}
PINS={"asm":"ed825d10ab1399c8c0cb669e688cf0c8c82629b4c8399b58352b68e92ca10fcb",
      "asm-analysis":"dede75a21306b65974ecd8f87114ff6970f09fb794157a4ca09ab25c888c2bfc",
      "asm-tree":"3dfb0d5b6a106cd40b5b250e39935fbf2f927f4477546a5369a3ac609cf0506b"}
# Compile-time declarations only. These are never installed into Minecraft.
SIGNATURES={
    "class_437":"",
    "class_442":"extends class_437",
    "class_642":'public final String target; public class_642(String name,String host,boolean lan){target=host;}',
    "class_412":'extends class_437 { public final String target; public class_412(class_437 p,class_310 m,class_642 s){target=s.target;} }',
    "class_634":"","class_638":"","class_746":"","class_4071":"",
    "class_310":"""public class_638 field_1687; public class_746 field_1724; public class_437 field_1755;
        public class_4071 overlay; public class_634 connection; public boolean integrated;
        public class_634 method_1562(){return connection;}
        public class_4071 method_18506(){return overlay;}
        public boolean method_1496(){return integrated;}
        public void method_1507(class_437 screen){field_1755=screen;}"""
}


def check(test,why):
    if not test:
        raise ValueError(why)


def sha(body):
    return hashlib.sha256(body).hexdigest()


def encode(data):
    return json.dumps(data,ensure_ascii=False,separators=(",",":")).encode("utf8")


def sealed(path,expected):
    check(path.is_file() and path.resolve()==path.absolute(),"nonlocal or missing input")
    payload=path.read_bytes()
    check(sha(payload)==expected,"hash drift "+path.name)
    return payload


def invoke(tool,*args):
    subprocess.run([tool,*args],check=True,stdin=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW,timeout=90)


def compile_tools(jdk,gradle,work):
    src=work/"src"
    out=work/"classes"
    src.mkdir()
    out.mkdir()
    for name,body in SIGNATURES.items():
        if not body.startswith("extends"):
            body="{ "+body+" }"
        elif "{" not in body:
            body+=" {}"
        (src/(name+".java")).write_text("package net.minecraft; public class "+name+" "+body,encoding="utf8")
    asm=[]
    for module,h in PINS.items():
        f,=(gradle/"caches/modules-2/files-2.1/org.ow2.asm"/module/"9.10.1").glob("*/"+module+"-9.10.1.jar")
        sealed(f,h)
        asm.append(str(f))
    cp=os.pathsep.join(asm+[str(out)])
    invoke(jdk/"bin/javac.exe","-J-XX:ActiveProcessorCount=2","-J-Xmx256m","-proc:none","--release","17",
           "-encoding","UTF-8","-cp",cp,"-d",out,*sorted(src.glob("*.java")),*sorted(SOURCE.glob("*.java")))
    return cp


def augment(old,jdk,work,cp):
    previous=sha(old)
    check(previous in (BASE,FAULT,RESTART),"not a locked V01 observer")
    src=work/(previous+".jar")
    dest=work/(previous+".class")
    if not dest.exists():
        src.write_bytes(old)
        invoke(jdk/"bin/java.exe","-XX:ActiveProcessorCount=2","-Xmx192m","-cp",cp,
               "InjectFirstJoin",src,dest)
    with zipfile.ZipFile(io.BytesIO(old)) as z:
        names=z.namelist()
        check(len(set(names))==len(names) and not any(n.startswith("net/minecraft/") or
              n.upper().endswith((".RSA",".DSA",".SF")) for n in names),"unexpected observer contents")
        entries={n:z.read(n) for n in names if not n.endswith("/")}
    cls="chatimage/tests/ChatImageNetwork.class"
    helper="chatimage/tests/FirstJoin.class"
    check(helper not in entries and b"net/minecraft/class_412" in entries[cls],"observer already changed")
    entries[cls]=dest.read_bytes()
    entries[helper]=(work/"classes"/helper).read_bytes()
    binary=io.BytesIO()
    with zipfile.ZipFile(binary,"w") as z:
        for name,body in sorted(entries.items()):
            z.writestr(zipfile.ZipInfo(name),body,compress_type=zipfile.ZIP_DEFLATED)
    return binary.getvalue()


def modify(kind,catalog,inputs,out,old_objects,new_objects,patch):
    """Only the test observer, dependent pins and selected CAS indices may change."""
    target=TARGETS[kind]
    profiles=catalog["profiles"]
    check(catalog["release"]=="2.0.1" and set(profiles)==set(inputs["items"]) and not inputs.get("reuseBatch")
          and set(target)<=set(profiles) and catalog["csv"]==inputs["csvSha256"],"wrong input scope")
    records=[]
    updates={}
    def put(body,old):
        h=sha(body)
        if not (new_objects/h).exists():
            with (new_objects/h).open("xb") as f:f.write(body)
        check(sealed(new_objects/h,h)==body,"new object corrupted")
        return dict(old,sha256=h,size=len(body))
    def raw(row):
        body=sealed(old_objects/row["sha256"],row["sha256"])
        check(len(body)==row["size"],"object size mismatch")
        return body
    for key,expected in target.items():
        previous=profiles[key]["files"]
        old_rows=json.loads(raw(previous))
        files={v["path"]:v for v in old_rows}
        check(len(files)==len(old_rows) and files["observer.jar"]["sha256"]==expected and
              files["game/client.jar"]["sha256"]==GAME and PRODUCT in inputs["products"].values() and
              files["mods/ChatImage-2.0.1+1.16.5+fabric.jar"]["sha256"]==PRODUCT,"unexpected inventory")
        client=json.loads(raw(files["client.json"]))
        check((client["loader"],client["mc"],client["client"],client["java"],client["build"])==
              ("Fabric","1.16.5","V01",17,"0.20.1"),"not the expected V01 installation")
        replaced=patch(raw(files["observer.jar"]))
        observer=sha(replaced)
        updates[expected]=observer
        replacements={"observer.jar":replaced}
        for name,field in (("observer.json","driver"),("network.json","observer")):
            if name not in files:
                check(kind=="bukkit" and name=="network.json","missing observer metadata")
                continue
            body=raw(files[name])
            check(json.loads(body)[field]==expected and body.count(expected.encode())==1,"unbound observer metadata")
            replacements[name]=body.replace(expected.encode(),observer.encode())
        if kind=="recovery":
            check(client["recovery"]["observer"]==expected,"wrong recovery observer")
            body=raw(files["client.json"])
            check(body.count(expected.encode())==1,"ambiguous recovery metadata")
            replacements["client.json"]=body.replace(expected.encode(),observer.encode())
        def register(path,row,body):
            replacement=put(body,row)
            records.append(dict(item=key,path=path,old=row["sha256"],new=replacement["sha256"],bytes=len(body)))
            return replacement
        for path,body in replacements.items():
            files[path]=register(path,files[path],body)
        profiles[key]["files"]=register("profile",previous,encode(list(files.values())))
    return records,updates


def build(args):
    root=args.output
    root.mkdir(parents=True,exist_ok=False)
    cp=compile_tools(args.jdk,args.gradle,root)
    source=args.catalog.parent
    old=source/"objects"
    catalog=json.loads(sealed(args.catalog,args.catalog_sha256))
    plan=json.loads(sealed(args.plan,args.plan_sha256))
    d=root/"catalog"
    new=d/"objects"
    new.mkdir(parents=True)
    records,updates=modify(args.kind,catalog,plan,root,old,new,lambda original:augment(original,args.jdk,root,cp))
    for name,key in [("matrix.csv","csv"),("release.json","manifest")]:
        (d/name).write_bytes(sealed(source/name,catalog[key]))
    product_dir=d/"2.0.1"
    product_dir.mkdir()
    for name,h in plan["products"].items():
        check(Path(name).name==name and name.endswith(".jar"),"unsafe product name")
        file=source/"2.0.1"/name
        sealed(file,h)
        os.link(file,product_dir/name)
    # Unchanged objects are read-only content-addressed inputs. Link by hash. Runner
    # still verifies the actual bytes on every install, as it did with the source.
    for record in catalog["profiles"].values():
        pin=record["files"]
        h=pin["sha256"]
        body=sealed(new/h if (new/h).exists() else old/h,h)
        for entry in [pin,*json.loads(body)]:
            key=entry["sha256"]
            check(len(key)==64 and all(c in "0123456789abcdef" for c in key),"invalid object key")
            if (new/key).exists():continue
            src=old/key
            check(not src.is_symlink() and src.is_file() and src.stat().st_size==entry["size"],"missing source object")
            os.link(src,new/key)
    result=encode(catalog)
    (d/"catalog.json").write_bytes(result)
    shutil.copyfile(args.plan,root/"ready.json")
    summary=dict(kind=args.kind,catalog=sha(result),base=args.catalog_sha256,plan=args.plan_sha256,
                 changed=sorted(TARGETS[args.kind]),unchanged=len(catalog["profiles"])-len(TARGETS[args.kind]),
                 observers=updates,objects=records)
    (root/"delta.json").write_text(json.dumps(summary,indent=2),encoding="utf8")
    (root/"new-objects.txt").write_text("".join(key+"\n" for key in sorted({r["new"] for r in records})),encoding="ascii")
    print(args.kind,len(TARGETS[args.kind]),len(records),sha(result),flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ("jdk","catalog","plan","output"):
        parser.add_argument("--"+name,required=True,type=lambda raw:Path(raw).resolve())
    for key in ("catalog","plan"):
        parser.add_argument("--"+key+"-sha256",required=True)
    parser.add_argument("--kind",choices=tuple(TARGETS),required=True)
    parser.add_argument("--gradle",type=Path,default=Path(os.environ.get("GRADLE_USER_HOME",Path.home()/".gradle")))
    build(parser.parse_args())

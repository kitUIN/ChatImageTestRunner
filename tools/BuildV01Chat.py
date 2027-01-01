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

SOURCE=Path(__file__).resolve().parent/"observers/v01-offline"
BASE="8c860867117e858d651c23cc242f10b73f5c8c87c4bc55eb3bdc72fd79b8827c"
FAULT="5384575bfaf63eb91ab6b11bcd992eb6f1bef6dd373a9b9fa2f8c90593edf134"
RESTART="e2dd712ef8be3db9c11d0997faf99c92c239b8d5eda7099a181ec98ad2e52e15"
PRODUCT="d81e729f0d7499faebda64f4c92a8905ac962e396f29a068c323c718b38e8cde"
GAME="00b5ebbc33e95ea88c1ab80601599c9827e9aa861d93ccc2cfcbbfd996e86263"
TARGETS={"bukkit":{"P01.K16.V01":BASE},"native":{"V01.network-full.V01":BASE},
         "recovery":{f"V01.R0{i}.V01":RESTART if i==5 else FAULT for i in range(2,8)}}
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


PINS={
    "authlib-2.1.28.jar":"bae2283ec6afde9806142cd877b786123143ae50686fdd138ddb281b3de81d59",
    "gson-2.8.0.jar":"c6221763bd79c4f1c3dc7f750b5f29a0bb38b367b81314c4f71896e340c40825",
    "sponge-mixin-0.17.5+mixin.0.8.7.jar":"03f0065023bfc3045d71bfb99872451d9ad5a0800a5a0dac34ab8c7d5c134f5d"
}


def compile_tools(jdk,old,work):
    src=work/"src"
    out=work/"classes"
    src.mkdir()
    out.mkdir()
    signatures={
        "class_2535":"",
        "class_320":"public String method_1676(){return null;} public String method_1674(){return null;}",
        "class_542":"""public class_547 field_3278; public class_546 field_3281;
                       public static class class_547 { public class_320 field_3299; }
                       public static class class_546 { public String field_3294; public int field_3295; }"""
    }
    for cls,body in signatures.items():
        (src/(cls+".java")).write_text("package net.minecraft; public class "+cls+"{ "+body+" }")
    cp=[]
    for name,h in PINS.items():
        path=work/name
        path.write_bytes(sealed(old/h,h))
        cp.append(str(path))
    invoke(jdk/"bin/javac.exe","-J-XX:ActiveProcessorCount=2","-J-Xmx256m","-proc:none","--release","17",
           "-encoding","UTF-8","-cp",os.pathsep.join(cp),"-d",out,*sorted(src.glob("*.java")),*sorted(SOURCE.glob("*.java")))
    return out


def augment(old,classes):
    check(sha(old) in (BASE,FAULT,RESTART),"not a V01 observer with first join")
    with zipfile.ZipFile(io.BytesIO(old)) as z:
        entries={n:z.read(n) for n in z.namelist()}
    check("chatimage/tests/FirstJoin.class" in entries and not any(k.startswith("net/minecraft/") for k in entries),
          "missing first join or unexpected game class")
    mixins=json.loads(entries["cluster.mixins.json"])
    check(mixins["package"]=="chatimage.tests.mixin" and mixins["client"]==["GameMixin","LoginMixin"] and
          mixins["required"] and mixins["injectors"]["defaultRequire"]==1,"unexpected mapping profile")
    mixins["client"].extend(["LocalChatMixin","LocalTransportMixin"])
    entries["cluster.mixins.json"]=encode(mixins)
    for name in ["LocalChat","mixin/LocalChatMixin","mixin/LocalTransportMixin"]:
        key="chatimage/tests/"+name+".class"
        check(key not in entries,"duplicate test class")
        entries[key]=(classes/key).read_bytes()
    binary=io.BytesIO()
    with zipfile.ZipFile(binary,"w") as z:
        for name,content in sorted(entries.items()):
            z.writestr(zipfile.ZipInfo(name),content,compress_type=zipfile.ZIP_DEFLATED)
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
    source=args.catalog.parent
    old=source/"objects"
    classes=compile_tools(args.jdk,old,root)
    catalog=json.loads(sealed(args.catalog,args.catalog_sha256))
    plan=json.loads(sealed(args.plan,args.plan_sha256))
    d=root/"catalog"
    new=d/"objects"
    new.mkdir(parents=True)
    records,updates=modify(args.kind,catalog,plan,root,old,new,lambda original:augment(original,classes))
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
    linked=set()
    for record in catalog["profiles"].values():
        pin=record["files"]
        h=pin["sha256"]
        body=sealed(new/h if (new/h).exists() else old/h,h)
        for entry in [pin,*json.loads(body)]:
            key=entry["sha256"]
            if key in linked:continue
            linked.add(key)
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
    build(parser.parse_args())

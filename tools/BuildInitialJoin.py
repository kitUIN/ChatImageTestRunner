"""Offline, pinned replacement of the isolated Fabric 1.18.2 and 1.19 multiplayer test observer."""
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

SOURCE=Path(__file__).resolve().parent/"observers/initial-join"
BASE={
    "V02":"6e677b1175410a9c72c7e3c18ffbe8f42b5409320fbad5d415888f1b3106e4b6",
    "V03":"57eaad369b7a63d7b307a1793faf0cb96be15f56bd7ae527e37428406fd1fbfd"}
FAULT={
    "V02":"4dfdbbddeb136c767db08830c7043dc2b241d2f48f466fbbb8651b147222bffb",
    "V03":"a94c6e1c7ea3f5d5f1f48cd90a36f243b33e60bf2594b2f33641a9d3bb5f8b75"}
RESTART={
    "V02":"9d5888d837de4b94da9f8b14152490af3c00934d67d32c7ee424259d833f4178",
    "V03":"e7c80e2bc693cb3da0f03956396d3b153a4cacc8bf67fdc23916c8be75d34c60"}
PRODUCT={
    "V02":"2ca489b9fa56f54aba71884e531fa11c56370f26e6ce8a4a48658b726ecb7ac0",
    "V03":"d857f6b3c4c7712e7f2c74de4193eab68feac88e5750327a1d9562e7cd0fc17a"}
GAME={
    "V02":"1d09e3639644b6b2254499469d0765cc005a286d19f3fa595b0ed8fb07971ec7",
    "V03":"ffd4fb3037d4110085b4d3d2dc47b760695528eb14292c3e5f7c758983c6d764"}
MC={"V02":"1.18.2","V03":"1.19"}
TARGETS={"bukkit":{"P04.K16.V02":BASE["V02"],"L05.K16.V03":BASE["V03"],"P05.K16.V03":BASE["V03"]},
         "native":{f"{key}.network-full.{key}":BASE[key] for key in BASE},
         "recovery":{f"{key}.R0{i}.{key}":(RESTART if i==5 else FAULT)[key] for key in BASE for i in range(2,8)}}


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
    "sponge-mixin-0.17.5+mixin.0.8.7.jar":"03f0065023bfc3045d71bfb99872451d9ad5a0800a5a0dac34ab8c7d5c134f5d"
}


def compile_tools(jdk,old,work):
    src=work/"src"
    out=work/"classes"
    src.mkdir()
    out.mkdir()
    signatures={
        "class_437":"",
        "class_4071":"",
        "class_310":"""public class_437 field_1755;
                       public class_4071 overlay;
                       public class_4071 method_18506(){return overlay;}""",
        "class_639":"public String method_2952(){return null;} public int method_2954(){return 0;}"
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
    check(sha(old) in set(BASE.values()) | set(FAULT.values()) | set(RESTART.values()), "wrong observer")
    with zipfile.ZipFile(io.BytesIO(old)) as z:
        entries={n:z.read(n) for n in z.namelist()}
    check("chatimage/tests/ChatImageNetwork.class" in entries and not any(k.startswith("net/minecraft/") for k in entries),
          "missing network driver or unexpected game class")
    mixins=json.loads(entries["cluster.mixins.json"])
    check(mixins["package"]=="chatimage.tests.mixin" and mixins["client"]==["GameMixin","LoginMixin"] and
          mixins["required"] and mixins["injectors"]["defaultRequire"]==1,"unexpected mapping profile")
    mixins["client"].extend(["DeferConnectMixin","ReloadCompleteMixin","ReleaseConnectMixin"])
    entries["cluster.mixins.json"]=encode(mixins)
    for name in ["JoinBarrier","mixin/DeferConnectMixin","mixin/ReloadCompleteMixin","mixin/ReleaseConnectMixin"]:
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
        target_id=key.split(".")[-1]
        mc=MC[target_id]
        previous=profiles[key]["files"]
        old_rows=json.loads(raw(previous))
        files={v["path"]:v for v in old_rows}
        check(len(files)==len(old_rows) and files["observer.jar"]["sha256"]==expected and
              files["game/client.jar"]["sha256"]==GAME[target_id] and PRODUCT[target_id] in inputs["products"].values() and
              files[f"mods/ChatImage-2.0.1+{mc}+fabric.jar"]["sha256"]==PRODUCT[target_id],"unexpected inventory")
        client=json.loads(raw(files["client.json"]))
        check((client["loader"],client["mc"],client["client"],client["java"],client["build"])==
              ("Fabric",mc,target_id,17,"0.20.1"),"not the expected Fabric legacy client installation")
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

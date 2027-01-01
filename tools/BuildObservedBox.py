"""Rebuild only the pinned Fabric 1.19.3/4 test observers and their dependent content indexes."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import zipfile

SOURCE=Path(__file__).resolve().parent/"observers/drawn-box"
PIN=json.loads((SOURCE/"pins.json").read_bytes())
TOOLS={
  "asm-9.10.1.jar":"ed825d10ab1399c8c0cb669e688cf0c8c82629b4c8399b58352b68e92ca10fcb",
  "asm-tree-9.10.1.jar":"3dfb0d5b6a106cd40b5b250e39935fbf2f927f4477546a5369a3ac609cf0506b",
  "sponge-mixin-0.17.5+mixin.0.8.7.jar":"03f0065023bfc3045d71bfb99872451d9ad5a0800a5a0dac34ab8c7d5c134f5d"}
GAME={"V06":"b7228c23dbc8988129561af3918dd469577de842d2eb3c7dabe00316bf9a44d6",
      "V07":"0e79cf7f07c107e9a1fe22ed703e472372b44149e64114944f0811abbd25f3ec"}
MC={"V06":"1.19.3","V07":"1.19.4"}
PRODUCT={"V06":"bc60b0874dc46eab79eeb88ec7a52736ba293a656b8544c8e7b9e685ff65c440",
         "V07":"861078c9ea2950b28d5c600afdb7ff3dc4d2aff5fc5008eaf968bc48b775c2a4"}
EXTRA=("chatimage/tests/CaptureBox.class","chatimage/tests/mixin/MeasurePreviewMixin.class")
RENDER=("chatimage/tests/ChatImageNetwork$Probe.class","chatimage/tests/ChatProbe$Hover.class")


def require(condition,message):
    if not condition: raise ValueError(message)


def sha(body):
    return hashlib.sha256(body).hexdigest()


def data(value):
    return json.dumps(value,ensure_ascii=False,separators=(",",":")).encode("utf8")


def sealed(file,expected):
    require(re.fullmatch("[a-f0-9]{64}",expected) and file.resolve()==file.absolute() and
            file.is_file() and not file.is_symlink(), "Invalid input")
    body=file.read_bytes()
    require(sha(body)==expected,"Digest mismatch "+file.name)
    return body


def inputs(main,extra,kind):
    if kind=="extra": return extra/"native-catalog",extra/"native-execution.json"
    return main/kind/"catalog",main/kind/"ready.json"


def invoke(exe,*args):
    subprocess.run([exe,*args],check=True,stdin=subprocess.DEVNULL,timeout=90,
                   creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))


def compile_tools(jdk,main,work):
    lib=work/"lib"
    classes=work/"classes"
    lib.mkdir()
    classes.mkdir()
    old=main/"native/catalog"
    for name,digest in TOOLS.items():
        (lib/name).write_bytes(sealed(old/"objects"/digest,digest))
    for key,mc in MC.items():
        jar=old/"2.0.1"/f"ChatImage-2.0.1+{mc}+fabric.jar"
        sealed(jar,PRODUCT[key])
        with zipfile.ZipFile(jar) as z:
            screen=z.read("io/github/kituin/chatimage/mixin/ScreenMixin.class")
            require(all(k in screen for k in (b"imageX",b"imageY",b"drawn",b"method_47944")) and
                    all(k not in screen for k in (b"boxLeft",b"boxTop")),"Unknown preview coordinates")
    cp=os.pathsep.join([str(lib/"*"), str(old/"2.0.1"/"ChatImage-2.0.1+1.19.3+fabric.jar")])
    invoke(jdk/"bin/javac.exe","-J-XX:ActiveProcessorCount=2","-J-Xmx256m","-encoding","UTF-8","-proc:none",
           "--release","17","-classpath",cp,"-d",classes,*sorted(SOURCE.glob("*.java")))


def augment(jdk,work,body):
    key=sha(body)
    cache=work/"compiled"/key
    if cache.exists(): return (cache/"observer.jar").read_bytes()
    cache.mkdir(parents=True)
    with zipfile.ZipFile(io.BytesIO(body)) as jar:
        entries={k:jar.read(k) for k in jar.namelist()}
        require(len(entries)==len(jar.namelist()) and not any(k.startswith("net/minecraft/") for k in entries),"Invalid observer")
    profile,=[k for k in entries if k.endswith("mixins.json") and
              json.loads(entries[k])["package"]=="chatimage.tests.mixin"]
    cfg=json.loads(entries[profile])
    require(cfg["client"] in (["GameMixin","LoginMixin"],["GameMixin"]) and cfg["required"] and
            cfg["injectors"]["defaultRequire"]==1,"Unexpected mixin contract")
    cfg["client"].append("MeasurePreviewMixin")
    entries[profile]=data(cfg)
    target,=[k for k in RENDER if k in entries]
    before,after=cache/"before.class",cache/"after.class"
    before.write_bytes(entries[target])
    cp=os.pathsep.join([str(work/"classes"),str(work/"lib"/"*")])
    invoke(jdk/"bin/java.exe","-XX:ActiveProcessorCount=2","-Xmx128m","-Xverify:all","-cp",cp,
           "InstallCapture",before,after)
    entries[target]=after.read_bytes()
    for k in EXTRA:
        require(k not in entries,"Already augmented")
        entries[k]=(work/"classes"/k).read_bytes()
    stream=io.BytesIO()
    with zipfile.ZipFile(stream,"w") as output:
        for name,payload in sorted(entries.items()):
            output.writestr(zipfile.ZipInfo(name),payload,compress_type=zipfile.ZIP_DEFLATED)
    result=stream.getvalue()
    (cache/"observer.jar").write_bytes(result)
    return result


def export(jdk,work,kind,base,raw_plan):
    lock=PIN[kind]
    plan=json.loads(sealed(raw_plan,lock["plan"]))
    catalog=json.loads(sealed(base/"catalog.json",lock["input"]))
    require(catalog["version"]==1 and catalog["release"]=="2.0.1" and
            set(catalog["profiles"])==set(plan["items"]) and not plan.get("reuseBatch") and
            plan["csvSha256"]==catalog["csv"],"Unknown catalog")
    out=work/kind
    folder=out/"catalog"
    root=folder/"objects"
    old=base/"objects"
    root.mkdir(parents=True)
    delta,observers=[],{}
    def read(pin):
        body=sealed(old/pin["sha256"],pin["sha256"])
        require(len(body)==pin["size"],"Input size mismatch")
        return body
    def add(item,role,ref,body):
        digest=sha(body)
        if not (root/digest).exists():
            with (root/digest).open("xb") as f:f.write(body)
        sealed(root/digest,digest)
        delta.append(dict(item=item,path=role,old=ref["sha256"],new=digest,bytes=len(body)))
        return dict(ref,sha256=digest,size=len(body))
    for item,expected in lock["targets"].items():
        branch=item.split(".")[-1]
        key=MC[branch]
        profile=catalog["profiles"][item]
        ref=profile["files"]
        rows=json.loads(read(ref))
        files={row["path"]:row for row in rows}
        require(len(rows)==len(files) and files["observer.jar"]["sha256"]==expected and
                files[f"mods/ChatImage-2.0.1+{key}+fabric.jar"]["sha256"]==PRODUCT[branch] and
                files["game/client.jar"]["sha256"]==GAME[branch] and profile["java"]==17,"Unrecognized runtime")
        client=json.loads(read(files["client.json"]))
        require((client["client"],client["mc"],client["loader"],client["build"],client["java"])==
                (branch,key,"Fabric","0.20.1",17),"Client selection mismatch")
        new=augment(jdk,work,read(files["observer.jar"]))
        observers[expected]=digest=sha(new)
        files["observer.jar"]=add(item,"observer.jar",files["observer.jar"],new)
        names=["client.json"] if "single" in item else ["observer.json"]
        if kind not in ("bukkit","extra") and "single" not in item:names.append("network.json")
        if kind=="recovery":names.append("client.json")
        for name in names:
            body=read(files[name])
            meta=json.loads(body)
            if name=="client.json" and kind=="recovery":meta=meta["recovery"]
            require(meta["driver" if name=="observer.json" else "observer"]==expected and
                    body.count(expected.encode())==1,"Unbound observer")
            files[name]=add(item,name,files[name],body.replace(expected.encode(),digest.encode()))
        profile["files"]=add(item,"profile",ref,data(list(files.values())))
    for name,index in [("matrix.csv","csv"),("release.json","manifest")]:
        (folder/name).write_bytes(sealed(base/name,catalog[index]))
    (folder/"2.0.1").mkdir()
    for name,digest in plan["products"].items():
        require(Path(name).name==name and name.endswith(".jar"),"Invalid product name")
        product=base/"2.0.1"/name
        sealed(product,digest)
        os.link(product,folder/"2.0.1"/name)
    seen={}
    for profile in catalog["profiles"].values():
        pin=profile["files"]
        h=pin["sha256"]
        body=sealed(root/h if (root/h).is_file() else old/h,h)
        for entry in [pin,*json.loads(body)]:
            k=entry["sha256"]
            require(re.fullmatch("[0-9a-f]{64}",k) and seen.setdefault(k,entry["size"])==entry["size"],"Invalid object identity")
            if (root/k).exists():continue
            original=old/k
            require(original.is_file() and not original.is_symlink() and original.stat().st_size==entry["size"],"Missing source object")
            os.link(original,root/k)
    payload=data(catalog)
    (folder/"catalog.json").write_bytes(payload)
    shutil.copyfile(raw_plan,out/"ready.json")
    summary=dict(kind=kind,catalog=sha(payload),base=lock["input"],plan=lock["plan"],changed=sorted(lock["targets"]),
                 unchanged=len(catalog["profiles"])-len(lock["targets"]),observers=observers,objects=delta)
    (out/"delta.json").write_text(json.dumps(summary,indent=2)+"\n",encoding="utf8")
    (out/"new-objects.txt").write_text("".join(k+"\n" for k in sorted({e["new"] for e in delta})),encoding="ascii")
    print(kind,len(lock["targets"]),len(delta),summary["catalog"],flush=True)


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    for name in ("jdk","main","extra","output"):
        cli.add_argument("--"+name,type=lambda name:Path(name).resolve(),required=True)
    args=cli.parse_args()
    args.output.mkdir(parents=True,exist_ok=False)
    compile_tools(args.jdk,args.main,args.output)
    for kind in ("bukkit","native","recovery","extra"):
        export(args.jdk,args.output,kind,*inputs(args.main,args.extra,kind))

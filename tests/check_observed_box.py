"""Read-only failure diagnosis, scope isolation, JVM type checks and geometry controls. No gameplay credit."""
from pathlib import Path
import json,sys,zipfile,hashlib,io,os,subprocess,tempfile
from PIL import Image
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"tools"))
import BuildObservedBox as b
work,main,extra,tr,archive,jdk=map(lambda arg:Path(arg).resolve(),sys.argv[1:])
read=lambda p: json.loads(p.read_bytes())
assert b.sha((tr/"tools/k16/frames.py").read_bytes())=="4a9480599649db4105caea39f4ee2e3110a1b59e135d96ade35579c2e5897a2e"
sys.path.insert(0,str(tr/"tools/k16"))
from frames import captures,verify_media,chart_checks,decode_stamp
result={"gamePass":False,"archive":"8eaa4e206e2fdb70bb7d7f62172eca11393853d377dc0d77838136ab8f3ddeae",
        "original":[],"scope":{},"outputs":{}}
src=b.sealed(archive,result["archive"])
with zipfile.ZipFile(io.BytesIO(src)) as z, tempfile.TemporaryDirectory(dir=work) as d:
    root=Path(d)
    session="s/20261231-140302-225b262f/"
    meta=json.loads(z.read(session+"session.json"))
    assert meta["task_id"]=="L08.K16.V06-N05" and meta["runtime_mc"]=="1.19.3"
    assert meta["matrix_binding"]["challenge"]=="7f6d1469492d4604a95c0e969ba48cff"
    for step in range(1,7):
        role,other=("A","B") if step<=3 else ("B","A")
        prefix=session+f"frames/{other}/{step}/"
        folder=root/str(step);folder.mkdir()
        for file in z.namelist():
            if not file.startswith(prefix):continue
            name=file[len(prefix):]
            assert name and Path(name).name==name
            (folder/name).write_bytes(z.read(file))
        source=session+f"sources/{role}/{step}/"
        raw=z.read(source+"source.bin")
        assert raw==z.read(session+f"cache/{other}/{step}.bin")
        manifest=json.loads(z.read(source+"fixtures.json"))
        asset=("chart.png","loop.gif","chunks.gif")[(step-1)%3]
        original=verify_media(folder,assets=(asset,),manifest=manifest,sources={asset:raw})["assets"][asset]
        rows=captures(folder)
        assert original["passed"]==(asset!="chart.png")
        expected=original["marker"]
        full=[]
        def crop(key,x,y):
            row=rows[key]
            w,h=row["box"][2:4]
            with Image.open(folder/(key+".png")) as img:
                assert img.size==(1088,480)
                return img.crop((2*x,2*y,2*(x+w),2*(y+h))).convert("RGB")
        first,away,back=list(rows)[0],list(rows)[-2],list(rows)[-1]
        row=rows[first]
        x,y,w,h,gw,gh=row["box"]
        assert row["pointer"]==(60,200) and (gw,gh,row["scale"])==(544,240,2)
        # Derived directly from 1.19.3's positioner and the recorded one-pixel padding.
        # The marker is consulted only after the projection is frozen. Never search for a passing crop.
        bw,bh=w+2,h+2
        mx,my=row["pointer"]
        left=(max(4,mx-24-bw) if mx+bw>gw else mx)+1
        top=(gh-bh-3 if my+bh+3>gh else my)+1
        assert (left,top)==(x,y+3)
        for name in (first,back):
            current=crop(name,x,y)
            projected=crop(name,left,top)
            assert decode_stamp(projected)[0]==expected
            if asset=="chart.png":
                assert not chart_checks(current,expected,crop(away,x,y))["identity"]
                assert all(chart_checks(projected,expected,crop(away,left,top)).values())
            full.append(dict(file=name+".png",sha256=b.sha((folder/(name+".png")).read_bytes()),
                   actualStamp=decode_stamp(current),geometryControl=decode_stamp(projected)))
        for name,row in rows.items():
            if name in (first,away,back):continue
            with Image.open(folder/(name+".png")) as img: assert img.size==(w*2,h*2)
        result["original"].append(dict(step=step,source=role,receiver=other,asset=asset,hash=b.sha(raw),
            marker=expected,captured=[x,y,w,h],projected=[left,top,w,h],scale=2,full=full,
            croppedFramesMissingBottomSixPixels=len(rows)-3,passedOriginalMediaOnly=original["passed"],
            originalChecks=original["checks"]))
# Inspect all fifty locked release JARs. Only the 1.19.3/4 Fabric branches bypass boxLeft/boxTop.
original=main/"native/catalog"
for k,profile in read(original/"catalog.json")["profiles"].items():
    if ".single." not in k: continue
    branch=k.split(".")[0]
    entries=json.loads(b.sealed(original/"objects"/profile["files"]["sha256"],profile["files"]["sha256"]))
    entry,=[e for e in entries if e["path"].startswith("mods/")]
    with zipfile.ZipFile(io.BytesIO(b.sealed(original/"objects"/entry["sha256"],entry["sha256"]))) as z:
        paths=[]
        for f in z.namelist():
            if not f.endswith(".class") or f.endswith("/ImagePreview.class"): continue
            code=z.read(f)
            if b"imageX" in code and b"imageY" in code:
                assert b"drawn" in code
                paths.append(dict(file=f.split("/")[-1],clamp=(b"boxTop" in code and b"boxLeft" in code)))
        route,=paths
        assert route["clamp"]==(branch not in b.MC)
        result["scope"][branch]=dict(product=entry["sha256"],**route)
assert len(result["scope"])==50
for kind,lock in b.PIN.items():
    new=work/kind/"catalog"
    prior,plan=b.inputs(main,extra,kind)
    delta=read(work/kind/"delta.json")
    previous=json.loads(b.sealed(prior/"catalog.json",lock["input"]))
    updated=json.loads(b.sealed(new/"catalog.json",delta["catalog"]))
    assert b.sealed(plan,lock["plan"])==b.sealed(work/kind/"ready.json",lock["plan"])
    assert dict(previous,profiles={})==dict(updated,profiles={})
    a,c=previous["profiles"],updated["profiles"]
    assert set(a)==set(c)
    changed={k for k in a if a[k]!=c[k]}
    assert changed==set(lock["targets"])==set(delta["changed"])
    for k in changed:
        assert k.split(".")[-1] in b.MC and dict(a[k],files=None)==dict(c[k],files=None)
        def files(base,pin):
            payload=b.sealed(base/"objects"/pin["sha256"],pin["sha256"])
            assert len(payload)==pin["size"]
            return {x["path"]:x for x in json.loads(payload)}
        av,cv=files(prior,a[k]["files"]),files(new,c[k]["files"])
        assert av.keys()==cv.keys()
        edits={name for name in av if av[name]!=cv[name]}
        allowed={"observer.jar","client.json"} if "single" in k else {"observer.jar","observer.json"}
        if "single" not in k and kind not in ("bukkit","extra"):allowed.add("network.json")
        if kind=="recovery":allowed.add("client.json")
        assert edits==allowed
        old=av["observer.jar"]["sha256"]
        now=cv["observer.jar"]["sha256"]
        assert old==lock["targets"][k] and now==delta["observers"][old]
        for name in edits:
            left=b.sealed(prior/"objects"/av[name]["sha256"],av[name]["sha256"])
            right=b.sealed(new/"objects"/cv[name]["sha256"],cv[name]["sha256"])
            assert len(right)==cv[name]["size"]
            if name!="observer.jar":
                assert left.replace(old.encode(),now.encode())==right
                continue
            with zipfile.ZipFile(io.BytesIO(left)) as z1,zipfile.ZipFile(io.BytesIO(right)) as z2:
                assert set(z2.namelist())==set(z1.namelist())|set(b.EXTRA)
                assert all(z2.read(k)==(work/"classes"/k).read_bytes() for k in b.EXTRA)
                diff={f for f in z1.namelist() if z1.read(f)!=z2.read(f)}
                observer,=diff.intersection(b.RENDER)
                mixin,=diff-{observer}
                before=json.loads(z1.read(mixin));after=json.loads(z2.read(mixin))
                before["client"].append("MeasurePreviewMixin")
                assert before==after
                assert z2.read(observer)==(work/"compiled"/old/"after.class").read_bytes()
                assert b"chatimage/tests/CaptureBox" in z2.read(observer)
        assert not any(name in edits for name in ("game/client.jar","server.json","release.json"))
    changes=set((work/kind/"new-objects.txt").read_text().splitlines())
    assert changes==set(e["new"] for e in delta["objects"])
    result["outputs"][kind]=dict(changed=sorted(changed),retained=len(a)-len(changed),hash=delta["catalog"],newObjects=len(changes))
analysis="dede75a21306b65974ecd8f87114ff6970f09fb794157a4ca09ab25c888c2bfc"
with tempfile.TemporaryDirectory(dir=work) as d:
    out=Path(d)
    (out/"asm-analysis.jar").write_bytes(b.sealed(main/"native/catalog/objects"/analysis,analysis))
    cp=os.pathsep.join(str(p) for p in (work/"classes",work/"lib/*",out/"asm-analysis.jar",out))
    b.invoke(jdk/"bin/javac.exe","-proc:none","-J-XX:ActiveProcessorCount=2","-cp",cp,"-d",out,Path(__file__).with_name("CheckCapture.java"))
    files=sorted((work/"compiled").glob("*/after.class"))
    assert len(files)==12
    b.invoke(jdk/"bin/java.exe","-XX:ActiveProcessorCount=2","-Xmx128m","-Xverify:all","-cp",cp,"CheckCapture",*files)
(work/"audit.json").write_text(json.dumps(result,indent=2)+"\n",encoding="utf8")
print("Scanned 50 release branches, 6 real recorded transfers and all selected profiles. No old evidence changed.")

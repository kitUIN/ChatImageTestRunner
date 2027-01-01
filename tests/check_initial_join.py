"""Offline checks only. No game, service or connection is started by this test."""
from pathlib import Path
import hashlib,json,os,re,subprocess,sys,tempfile,zipfile
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"tools"))
import BuildInitialJoin as builder
out,original,diagnosis,state,jdk=map(Path,sys.argv[1:])
read=lambda f:json.loads(f.read_bytes())
test=Path(tempfile.mkdtemp(dir=out,prefix="timing-test-"))
summary={"cases":{},"catalogs":{},"startedGames":0}
base=out/"bukkit"
builder.invoke(jdk/"bin/javac.exe","-proc:none","-cp",base/"classes","-d",test,Path(__file__).with_name("CheckInitialJoin.java"))
ids=builder.TARGETS["bukkit"]
pkgs={}
for kind in builder.TARGETS:
    root=out/kind
    delta=read(root/"delta.json")
    new=root/"catalog"
    old=original/kind/"catalog"
    assert builder.sha((root/"ready.json").read_bytes())==builder.sha((original/kind/"ready.json").read_bytes())==delta["plan"]
    catalog=json.loads(builder.sealed(new/"catalog.json",delta["catalog"]))
    previous=json.loads(builder.sealed(old/"catalog.json",delta["base"]))
    assert catalog.keys()==previous.keys() and dict(catalog,profiles={})==dict(previous,profiles={})
    assert catalog["profiles"].keys()==previous["profiles"].keys()
    changed=set(k for k in catalog["profiles"] if catalog["profiles"][k]!=previous["profiles"][k])
    assert changed==set(builder.TARGETS[kind]) and not any(".V01" in k for k in changed)
    for entry in delta["objects"]:
        path=entry["path"]
        oldfile=old/"objects"/entry["old"]
        newfile=new/"objects"/entry["new"]
        before=builder.sealed(oldfile,entry["old"])
        after=builder.sealed(newfile,entry["new"])
        assert len(after)==entry["bytes"] and entry["item"] in changed
        if path=="observer.jar":
            with zipfile.ZipFile(oldfile) as a,zipfile.ZipFile(newfile) as b:
                assert set(b.namelist())-set(a.namelist())=={
                    "chatimage/tests/JoinBarrier.class","chatimage/tests/mixin/DeferConnectMixin.class",
                    "chatimage/tests/mixin/ReloadCompleteMixin.class","chatimage/tests/mixin/ReleaseConnectMixin.class"}
                assert [k for k in a.namelist() if a.read(k)!=b.read(k)]==["cluster.mixins.json"]
                assert not any(k.startswith("net/minecraft/") for k in b.namelist())
                assert b.read("chatimage/tests/JoinBarrier.class")==(base/"classes/chatimage/tests/JoinBarrier.class").read_bytes()
                if kind=="bukkit":
                    jar=test/(entry["new"]+".jar")
                    jar.write_bytes(after)
                    pkgs[entry["item"]]=jar
        elif path=="profile":
            same={row["path"]:row for row in json.loads(before)}
            revised={row["path"]:row for row in json.loads(after)}
            assert same.keys()==revised.keys()
            assert set(k for k in same if same[k]!=revised[k])=={e["path"] for e in delta["objects"]
                if e["item"]==entry["item"] and e["path"]!="profile"}
        else:
            h=builder.TARGETS[kind][entry["item"]]
            assert before.replace(h.encode(),delta["observers"][h].encode())==after
    summary["catalogs"][kind]=dict(hash=delta["catalog"],updates=sorted(changed),unchanged=delta["unchanged"],
                                   newObjects=len(set(e["new"] for e in delta["objects"])))
for key in sorted(ids):
    row=read(diagnosis/(key+".json"))["row"]
    archive=state/"matrix-proof"/(row["lease"]["challenge"]+".zip")
    builder.sealed(archive,row["archive"]["sha256"])
    result=[]
    with zipfile.ZipFile(archive) as z:
        member=lambda end:z.read(next(v for v in z.namelist() if v.endswith(end)))
        s=json.loads(member("/session.json"))
        for role in "AB":
            if not any(v.endswith(f"/client-{role}.log") for v in z.namelist()):continue
            log=member(f"/client-{role}.log").decode("utf8",errors="replace")
            events=[json.loads(line)["type"] for line in member(f"/events/{role}.jsonl").splitlines()]
            if "Finished: No" not in log:
                assert "WELCOME" in events
                continue
            assert ("Reload reason: initial" in log and "Description: Unexpected error" in log and
                   "class_761.method_3251" in log and "class_5944.method_34583" in log and
                   "field_20278" in log and events==["LOADED","JOINED"])
            order=[log.index(t) for t in ("Reloading ResourceManager:","Connecting to 127.0.0.1", "CI_V50_OBSERVER", "minecraft:textures/atlas/blocks.png-atlas")]
            assert order==sorted(order)
            env=dict(os.environ,CHATIMAGE_LEASE=s["lease_id"],CHATIMAGE_ROLE="network-"+role,CHATIMAGE_NODE="local",
                     CHATIMAGE_JOIN="127.0.0.1:"+str(s["port"]),CHATIMAGE_EXPECTED_SHA256=s["jar_sha256"])
            cp=os.pathsep.join(map(str,(pkgs[key],base/"classes",test)))
            for mode in ("wait","already-loaded","cancel"):
                p=subprocess.run([jdk/"bin/java.exe","-XX:ActiveProcessorCount=2","-Xmx96m","-Xverify:all",
                    "-Dchatimage.test.run="+s["session_id"],"-cp",cp,"chatimage.tests.CheckInitialJoin",str(s["port"]),mode],
                    env=env,cwd=test,stdin=subprocess.DEVNULL,capture_output=True,timeout=15,creationflags=subprocess.CREATE_NO_WINDOW)
                assert p.returncode==0,(mode,p.stderr[-530:])
                assert p.stdout.count(b"CI_JOIN_WAIT")==1 and p.stdout.count(b"CI_JOIN_READY")==int(mode!="cancel")
            result.append(dict(role=role,events=events,firstLoadComplete=False,joinBeforeBlockAtlas=True,simulations=3))
    assert len(result)==1
    summary["cases"][key]=dict(previous="FAIL",verifiedArchive=row["archive"]["sha256"],evidence=result)
(out/"audit.json").write_text(json.dumps(summary,indent=2))
print("Replayed 3 original failure records. Verified 9 isolated order controls. All previous V01 environments preserved.")

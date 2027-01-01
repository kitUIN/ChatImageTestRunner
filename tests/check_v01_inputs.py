"""Read only the first failure, exact old/new CAS indices, and stable prior item bindings."""
from pathlib import Path
from hashlib import sha256
import json,sys,zipfile
root,orig,network=map(Path,sys.argv[1:])
sys.path.insert(0,str(root/"src/tools"))
import BuildV01Join as join
read=lambda f:json.loads(f.read_bytes())
ticket="9f25b4bbcf9945b5a9eff23f4958c25c"
challenge="5eca2b58038c467ba3db20c9667244a5"
summary=read(orig/"state/reports"/("matrix-"+ticket)/"summary.json")
first=next(v for v in summary["rows"] if v["id"]=="P01.K16.V01")
archive=orig/"state/matrix-proof"/(challenge+".zip")
assert first["status"]=="FAIL" and first["attempts"]==1 and first["lease"]["challenge"]==challenge
assert join.sha(archive.read_bytes())==first["archive"]["sha256"]=="94739bca1490fe0a7ea7a8b4d83883b57795c4f993f3dae9a594c77eef2fa746"
with zipfile.ZipFile(archive) as z:
    member=lambda suffix: z.read(next(n for n in z.namelist() if n.endswith(suffix)))
    events=[json.loads(line) for line in member("/events/A.jsonl").splitlines()]
    client=member("/client-A.log").decode("utf8",errors="replace")
    server=member("/server.log").decode("utf8",errors="replace")
    assert [e["type"] for e in events]==["LOADED"] and events[0]["jar_sha256"]==join.PRODUCT
    assert "Connecting to" not in client and "minecraft:music.menu" in client and "Stopping!" in client
    assert "Done (" in server and not any(token in server for token in ("CI_LINK join","joined the game","logged in with"))
    assert "timeout waiting for A JOINED" in member("stderr.log").decode("utf8")
audit=dict(first=dict(ticket=ticket,status="FAIL",archive=first["archive"],loaded=True,joined=False,
                     sentConnection=False,serverReady=True),scopes={},gamePassesAdded=0)
for name,old in [("bukkit",orig/"bukkit/catalog"),("native",orig/"native-catalog"),("recovery",network/"catalog")]:
    folder=root/name
    new=folder/"catalog"
    delta=read(folder/"delta.json")
    a=json.loads(join.sealed(old/"catalog.json",delta["base"]))
    b=json.loads(join.sealed(new/"catalog.json",delta["catalog"]))
    plan=json.loads(join.sealed(folder/"ready.json",delta["plan"]))
    assert set(plan["items"])==set(a["profiles"])==set(b["profiles"])
    assert dict(a,profiles={})==dict(b,profiles={})
    changed={k for k,v in a["profiles"].items() if v!=b["profiles"][k]}
    assert changed==set(join.TARGETS[name])==set(delta["changed"])
    objects={}
    for record in delta["objects"]:
        join.sealed(old/"objects"/record["old"],record["old"])
        dst=join.sealed(new/"objects"/record["new"],record["new"])
        assert record["item"] in changed and len(dst)==record["bytes"]
        objects[record["new"]]=record["bytes"]
    for task in changed:
        prev=a["profiles"][task]
        curr=b["profiles"][task]
        assert prev["files"]["sha256"]!=curr["files"]["sha256"] and dict(prev,files={})==dict(curr,files={})
        def files(catalog,profile):
            index=profile["files"]
            data=join.sealed(catalog/"objects"/index["sha256"],index["sha256"])
            assert len(data)==index["size"]
            return {record["path"]:record for record in json.loads(data)}
        left,right=files(old,prev),files(new,curr)
        assert set(left)==set(right)
        assert {k for k in left if left[k]!=right[k]}=={v["path"] for v in delta["objects"] if v["item"]==task and v["path"]!="profile"}
        observer=right["observer.jar"]["sha256"]
        assert observer==delta["observers"][left["observer.jar"]["sha256"]]
        for k in ("client.json","observer.json","network.json"):
            if k not in left:continue
            before=read(old/"objects"/left[k]["sha256"])
            after=read(new/"objects"/right[k]["sha256"])
            if k=="client.json" and name=="recovery":
                before["recovery"]["observer"]=observer
            elif k=="observer.json":
                before["driver"]=observer
            elif k=="network.json":
                before["observer"]=observer
            assert after==before
    if name=="bukkit":
        ids=[]
        for row in summary["rows"]:
            if row["status"]!="PASS":continue
            key=row["id"]
            assert key not in changed and not row["unstable"] and row["archive"] and row["stage"]=="GAME_PASSED" and \
                row["lease"]["runtime"]["environmentHash"]==b["profiles"][key]["files"]["sha256"]
            ids.append(key)
        assert len(ids)==39
        audit["unchangedPriorProfiles"]=ids
    audit["scopes"][name]=dict(plan=delta["plan"],catalog=delta["catalog"],updated=sorted(changed),
                               unchanged=len(b["profiles"])-len(changed),objects=objects)
(root/"audit.json").write_text(json.dumps(audit,indent=2))
print("first_failure_verified=True prior_profile_matches=39 updated_profiles=8 game_passes_added=0")

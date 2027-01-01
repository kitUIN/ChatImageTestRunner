"""Read-only audit of the offline-social observer replacement across all three V01 scopes."""
import json,sys,zipfile
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"tools"))
import BuildV01Chat as package
new,old,state=map(Path,sys.argv[1:])
read=lambda p:json.loads(p.read_bytes())
result=dict(previous=[],runs={},new_game_passes=0)
for kind in ("bukkit","native","recovery"):
    src,dst=old/kind,new/kind
    delta=read(dst/"delta.json")
    a=json.loads(package.sealed(src/"catalog/catalog.json",delta["base"]))
    b=json.loads(package.sealed(dst/"catalog/catalog.json",delta["catalog"]))
    assert package.sha((src/"ready.json").read_bytes())==package.sha((dst/"ready.json").read_bytes())==delta["plan"]
    assert dict(a,profiles={})==dict(b,profiles={}) and set(a["profiles"])==set(b["profiles"])
    changed=set(k for k in a["profiles"] if a["profiles"][k]!=b["profiles"][k])
    assert changed==set(package.TARGETS[kind])==set(delta["changed"])
    for r in delta["objects"]:
        assert r["item"] in changed
        first=package.sealed(src/"catalog/objects"/r["old"],r["old"])
        second=package.sealed(dst/"catalog/objects"/r["new"],r["new"])
        assert len(second)==r["bytes"]
        if r["path"]=="profile":
            left={entry["path"]:entry for entry in json.loads(first)}
            right={entry["path"]:entry for entry in json.loads(second)}
            assert left.keys()==right.keys()
            assert set(n for n in left if left[n]!=right[n])==set(
                d["path"] for d in delta["objects"] if d["item"]==r["item"] and d["path"]!="profile")
        elif r["path"]=="observer.jar":
            with zipfile.ZipFile(src/"catalog/objects"/r["old"]) as base,zipfile.ZipFile(dst/"catalog/objects"/r["new"]) as next_jar:
                assert set(next_jar.namelist())-set(base.namelist())=={
                    "chatimage/tests/LocalChat.class","chatimage/tests/mixin/LocalChatMixin.class",
                    "chatimage/tests/mixin/LocalTransportMixin.class"}
                assert [k for k in base.namelist() if base.read(k)!=next_jar.read(k)]==["cluster.mixins.json"]
                assert "chatimage/tests/FirstJoin.class" in next_jar.namelist()
        else:
            old_sha=next(d for d in delta["objects"] if d["path"]=="observer.jar" and d["item"]==r["item"])
            assert first.replace(old_sha["old"].encode(),old_sha["new"].encode())==second
    result["runs"][kind]=dict(catalog=delta["catalog"],changed=sorted(changed),
                              unchanged=len(b["profiles"])-len(changed),new_objects=len(set(r["new"] for r in delta["objects"])))
    if kind!="bukkit":continue
    stable=set()
    for ticket in ["9f25b4bbcf9945b5a9eff23f4958c25c","7280669ebc874a73aec643a65fdf1a57"]:
        rows=read(state/"reports"/("matrix-"+ticket)/"summary.json")["rows"]
        passes=[r for r in rows if r["status"]=="PASS" and not r["unstable"] and r["archive"] and r["stage"]=="GAME_PASSED"]
        for r in passes:
            assert r["lease"]["runtime"]["environmentHash"]==b["profiles"][r["id"]]["files"]["sha256"] and r["id"] not in changed
            stable.add(r["id"])
        result["previous"].append(dict(batch=ticket,stable_profiles=len(passes),unique_total=len(stable)))
(new/"audit.json").write_text(json.dumps(result,indent=2))
print(json.dumps(result))

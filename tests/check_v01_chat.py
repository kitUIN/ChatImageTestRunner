"""Replay the first failed context with the packaged offline service and no game or network."""
from pathlib import Path
from hashlib import md5
from uuid import UUID
import os,subprocess,sys,tempfile,json,zipfile
home=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(home/"tools"))
import BuildV01Chat as b
dest,archive,jdk=map(Path,sys.argv[1:])
stage=Path(tempfile.mkdtemp(dir=dest,prefix="offline-"))
b.sealed(archive,"9b625159327c10cf9e90dc49d9c9eb3227ff72d57103c613689cc992b2108ef0")
with zipfile.ZipFile(archive) as z:
    member=lambda suffix:z.read(next(n for n in z.namelist() if n.endswith(suffix)))
    s=json.loads(member("/session.json"))
    check_players={r:UUID(bytes=md5(("OfflinePlayer:CIFP01"+r).encode(),usedforsecurity=False).digest(),version=3).hex for r in "AB"}
    assert s["players"]==check_players and s["through"]=="N05"
    assert s["matrix_binding"]["id"]=="P01.K16.V01"
    for role,peer in ("AB","BA"):
        records=[json.loads(line) for line in member(f"/events/{role}.jsonl").splitlines()]
        assert sum(r["type"]=="TEXT_RECEIVED" and r["from"]==check_players[peer] for r in records)==1
        log=member(f"/client-{role}.log").decode("utf8",errors="replace")
        assert f"[CHAT] <CIFP01{role}>" in log and f"[CHAT] <CIFP01{peer}>" not in log
    assert [e["type"] for e in records[-2:]]==["CHAT_RECEIVED","PERMITTED"]
    assert not any(e["type"] in ("HOVER","GET") for e in records)
    print("Original archive receives both peers at the wire, HUD logs only self. No HOVER/GET. Remains FAIL.",flush=True)
folder=dest/"bukkit"
meta=json.loads((folder/"delta.json").read_bytes())
jar=stage/"probe.jar"
h=meta["observers"][b.BASE]
jar.write_bytes(b.sealed(folder/"catalog/objects"/h,h))
cp=os.pathsep.join(map(str,[jar,folder/"authlib-2.1.28.jar",folder/"gson-2.8.0.jar",stage]))
b.invoke(jdk/"bin/javac.exe","-proc:none","-cp",cp,"-d",stage,home/"tests/VerifyV01Chat.java")
run=s["session_id"]
session=stage/"s"/run/"session.json"
session.parent.mkdir(parents=True)
session.write_text(json.dumps(s))
(stage/"local-permission").write_text(s["matrix_binding"]["challenge"])
def test(mode,role="A",prefix="CIFP01",**changes):
    game=stage/"client-runs"/run/role/"run"
    game.mkdir(parents=True,exist_ok=True)
    out=stage/"signals"/role/run
    out.mkdir(parents=True,exist_ok=True)
    host="127.0.0.1:"+str(s["port"])
    env=dict(os.environ,CHATIMAGE_ROLE="network-"+role,CHATIMAGE_JOIN=host,CHATIMAGE_WORLD=s["world"],CHATIMAGE_NODE="local",
              CHATIMAGE_PEER=prefix+("B" if role=="A" else "A"),CHATIMAGE_LEASE=s["lease_id"],CHATIMAGE_EVIDENCE=str(out),
              CHATIMAGE_SUITE=s["through"],CHATIMAGE_EXPECTED_SHA256=b.PRODUCT)
    env.update(changes)
    result=subprocess.run([jdk/"bin/java.exe","-Xverify:all","-XX:ActiveProcessorCount=2","-Xmx96m","-Dchatimage.test.run="+run,
        "-Duser.home="+str(game),"-cp",cp,"chatimage.tests.VerifyV01Chat",mode,str(s["port"]),prefix],cwd=game,env=env,
        capture_output=True,timeout=30,stdin=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
    assert result.returncode==0,(mode,result.stderr[:460])
    assert result.stdout.count(b"CI_V01_TEST_SOCIAL")==int(mode=="ok")
for role in "AB":test("ok",role)
for mode in ("name","real","external"):test(mode)
for key,bad in [("CHATIMAGE_PEER","other"),("CHATIMAGE_LEASE","0"*32),("CHATIMAGE_WORLD","bad"),
                ("CHATIMAGE_JOIN","127.0.0.1:50000"),("CHATIMAGE_NODE","other"),("CHATIMAGE_SUITE","R01"),
                ("CHATIMAGE_EXPECTED_SHA256","a"*64)]:
    test("invalid",**{key:bad})
s["matrix_binding"]["id"]="V01.network-full.V01"
s["through"]="N06"
s["world"]="1"*64
session.write_text(json.dumps(s))
for role in "AB":test("ok",role,"ChatImage")
s["authentication"]="online"
session.write_text(json.dumps(s))
test("invalid","A","ChatImage")
print("Packaged offline social helper: 15 contexts verified, rejected other UUIDs, other ports and non-loopback destinations. No connections made.")

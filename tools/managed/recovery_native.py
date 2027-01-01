"""Native-only R02鈥揜07. One tracked loopback server, two isolated clients, one case per lease."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
import re
import shutil
import tempfile
import threading
import time
import zipfile

from driver import java_home
from common import check, digest, read, write
from fixtures import generate
import session as mp

CASES = ("R02", "R03", "R04", "R05", "R06", "R07")


def contract(item,cfg,srv,binding):
    case,key=item["case"],item["planId"]
    recovery=cfg.get("recovery",{})
    check(case in CASES and item["id"]==binding["id"]==f"{key}.{case}.{key}" and re.fullmatch("V[0-9]{2}",key)
          and item["client"]==cfg["client"]==key and item["kind"]=="native" and item["layer"]=="L4"
          and item["deployment"]=="mod" and not item["controls"] and not srv["header"]
          and item["server"]==cfg["loader"]==item["clientLoader"] and cfg["loader"].lower()==srv["loader"]
          and item["minecraft"]==cfg["mc"] and item["build"]==cfg["build"]==item["clientBuild"]==srv["loaderVersion"]
          and item["checks"]==[case] and len(item["jars"])==len(item["jarHashes"])==1
          and item["jars"][0].endswith("+"+srv["loader"]+".jar") and binding["itemHash"]==srv["itemHash"]
          and recovery.get("version")==1 and recovery["observer"]==srv["observer"]!=recovery["base"]
          and all(re.fullmatch("[a-f0-9]{64}",recovery[k]) for k in ("base","observer","expiry"))
          and not any(srv.get(k) for k in ("trace","heads","ncr","style","partners")),
          "wrong native recovery contract, deployment or observer")
    return [("empty" if case=="R04" else "mod",case)]


def check_expiry(path,cfg):
    check(digest(path)==cfg["recovery"]["expiry"],"expiry observer hash mismatch")
    with zipfile.ZipFile(path) as jar:
        check(sorted(jar.namelist())==["META-INF/MANIFEST.MF","chatimage/expiry/Expiry.class"] and
              jar.read("META-INF/MANIFEST.MF")==b"Manifest-Version: 1.0\r\nPremain-Class: chatimage.expiry.Expiry\r\n\r\n",
              "wrong expiry observer packaging")


def check_inputs(env,item,cfg):
    with zipfile.ZipFile(env/"observer.jar") as jar:
        check(all("chatimage/tests/"+c+".class" in jar.namelist() for c in ("Recovery","ChatImageNetwork","ChatImageWire")),
              "missing native fault driver")
        if item["case"]=="R05":
            check(b"discardedCache" in jar.read("chatimage/tests/Recovery.class"),
                  "R05 requires the cache-aware recovery observer")
    if item["case"]=="R06":
        check_expiry(env/"expiry.jar",cfg)
    else:
        check(not (env/"expiry.jar").exists(),"unrequested expiry observer")


def first_frame(case):
    if case in ("R02","R03","R05"):
        return "frames/B/"+("2" if case=="R05" else "1")+"/chunks-000.png"
    return "frames/B/1/chart.png"


def check_index(receipt,run,item):
    case=item["case"]
    files={case:"verified.json","environment":"session.json","events":"events/A.jsonl","exit":"server.json",
           "frame":first_frame(case)}
    check(receipt["status"]=="PASS" and receipt["jarHashes"]==item["jarHashes"] and receipt["checks"]==[case] and
          receipt["controls"]==[] and {k:v["file"] for k,v in receipt["evidence"].items()}==
          {k:f"s/{run}/{name}" for k,name in files.items()},"incomplete or mismatched recovery receipt index")


def source(s,role,n,asset):
    folder=s.folder/"sources"/role/str(n)
    folder.mkdir(parents=True)
    with tempfile.TemporaryDirectory(dir=s.folder) as tmp:
        fixtures=generate(Path(tmp),"sample",seed=s.session["seeds"][role],role=role,case_id=s.session["through"],message=n)
        (Path(tmp)/"fixtures.json").rename(folder/"fixtures.json")
        fixtures[asset].rename(folder/"source.bin")
    return folder/"source.bin"


@contextmanager
def fallback_http(s):
    if s.session["through"]!="R04":
        yield []
        return
    path="/"+s.folder.name[-8:]+"-chart.png"
    body=source(s,"A",1,"chart.png").read_bytes()
    records=[]

    class Handler(BaseHTTPRequestHandler):
        def log_message(self,*args):
            pass

        def do_GET(self):
            if self.client_address[0]!="127.0.0.1" or self.path!=path:
                self.send_error(404)
                return
            records.append(dict(path=path,bytes=len(body),time=time.monotonic_ns()))
            self.send_response(200)
            self.send_header("Content-Type","image/png")
            self.send_header("Content-Length",str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    with HTTPServer(("127.0.0.1",0),Handler) as server:
        thread=threading.Thread(target=server.serve_forever,daemon=True)
        thread.start()
        s.session["http"]=f"http://127.0.0.1:{server.server_port}"+path
        s.save()
        try:
            yield ["-Dchatimage.test.http="+s.session["http"]]
        finally:
            server.shutdown()
            thread.join(5)
            write(s.folder/"http.json",records)


def both(s,action,barrier):
    acks=[client.signal(action,s.step,barrier) for client in s.clients.values()]
    s.wait(action,lambda:all(a.is_file() and a.read_bytes()==b"ok\n" for a in acks))


def move(s,sender,receiver):
    tx=s.event(sender,"CHAT_SENT")
    rx=s.event(receiver,"CHAT_RECEIVED")
    gate=s.barrier("MOVE",**{sender:tx["seq"],receiver:rx["seq"]})
    s.action(sender,"MOVE",gate)
    player=s.clients[sender]
    n=str(s.step)
    path=s.folder/"sources"/sender/n
    check(not any((player.out/"input").glob(n+".*")),"original still present")
    saved=player.out/"moved"/(n+".bin")
    check(digest(saved)==digest(path/"source.bin"), "moved source differs from published fixture")
    saved.rename(path/"moved.bin")
    return s.event(sender,"SOURCE_MOVED")["seq"]


def upload(s,asset):
    n=s.step
    data=source(s,"A",n,asset)
    shutil.copyfile(data,s.clients["A"].out/"input"/(str(n)+Path(asset).suffix))
    s.action("B","ARM")
    s.action("A","SEND",s.barrier("SEND"))
    s.event("B","CHAT_RECEIVED")
    if s.case in ("R06","R07"):
        s.action("B","RECEIVE",s.barrier("RECEIVE"))
    return move(s,"A","B")


def open_after_move(s,sender,receiver,moved,cut=False):
    check(not s.clients[receiver].observed(s.step,"GET"),"GET before the first hover")
    s.action(receiver,"CUT_DOWNLOAD" if cut else "OPEN",s.barrier("OPEN",**{sender:moved}))
    if not cut:
        done=s.event(receiver,"PREVIEW_DONE" if s.case in ("R02","R03","R05") else "PREVIEW")
        s.barrier("DONE",**{receiver:done["seq"]})


def concurrent(s):
    for role,player in s.clients.items():
        shutil.copyfile(source(s,role,1,"chunks.gif"),player.out/"input/1.gif")
    both(s,"DUAL",s.barrier("DUAL"))
    both(s,"UNLOCK",s.barrier("UNLOCK",**{r:s.event(r,"ACCEPT_HELD")["seq"] for r in "AB"}))
    moved={a:move(s,a,b) for a,b in ("AB","BA")}
    for sender,viewer in ("AB","BA"):
        s.action(viewer,"ARM")
        open_after_move(s,sender,viewer,moved[sender])


def raw_only(s):
    s.action("B","RAW_LEAVE",s.barrier("RAW_LEAVE"))
    offline=s.event("B","OFFLINE")
    roster=s.roster("A",player=s.session["players"]["B"])
    s.action("B","REJOIN",s.barrier("REJOIN",B=offline["seq"],server=roster))
    s.event("B","WELCOME")
    s.roster("AB")
    open_after_move(s,"A","B",upload(s,"chunks.gif"))


def restart(s):
    open_after_move(s,"A","B",upload(s,"chunks.gif"),cut=True)
    s.barrier("RESTART",B=s.event("B","DOWNLOAD_CUT")["seq"])
    live=s.live
    # Check a real persisted world marker, not just reuse of the same directory and port.
    objective="ci"+s.folder.name[-8:]
    pos=live.console.stat().st_size
    live.send(f"scoreboard objectives add {objective} dummy")
    live.wait("Created new objective|Added new objective",20,pos)
    pos=live.console.stat().st_size
    live.send(f"scoreboard players set Recovery {objective} 37")
    live.wait("Recovery.*37|37.*Recovery",20,pos)
    live.finalize()
    check(live.result["exit_code"]==0 and live.result["released"] and not live.result.get("forced"), "failed first shutdown")
    old=live.result
    saved=digest(live.w/"world/level.dat")
    check(saved==old["saved"],"level.dat changed before restart")
    for filename in ("server.log","server.json","classes.log"):
        (s.folder/filename).rename(s.folder/("first-"+filename))
    live.proc=None
    live.result={k:old[k] for k in ("id","mode","port","provider","artifacts","installation")}
    live.result.update(rosters=[],reopened=saved,marker=objective)
    live.start()
    pos=live.console.stat().st_size
    live.send(f"scoreboard players get Recovery {objective}")
    live.wait("Recovery has 37|37.*Recovery",20,pos)
    s.emit("server","RESTARTED",world=live.world,reopened=saved,marker=objective)
    gate=s.barrier("REJOIN",**{r:s.event(r,"OFFLINE")["seq"] for r in "AB"},server=s.seq["server"])
    for role in "AB":
        s.action(role,"REJOIN",gate)
        s.event(role,"WELCOME")
    s.event("B","DISCARDED")
    s.roster("AB")
    s.step=2
    open_after_move(s,"A","B",upload(s,"chunks.gif"))


def expire(s):
    refs=[e["ref"] for e in mp.events(s.clients["A"].trace) if e["type"]=="STORED"]
    check(len(refs)==len(set(refs))==2 and all(re.fullmatch(r"ci://[0-9a-f]{32}\.png",r) for r in refs),
          "two published references required")
    live=s.live
    s.barrier("EXPIRE")
    tmp=live.w/"ci-expire.tmp"
    tmp.write_text("\n".join(refs)+"\n",encoding="ascii")
    tmp.rename(live.w/"ci-expire.txt")

    def swept():
        check(not (live.w/"ci-expire.error").exists(),"production expiry observer failed")
        return (live.w/"ci-expired.json").exists()
    s.wait("server sweep",swept,30)
    shutil.copyfile(live.w/"ci-expired.json",s.folder/"expiry.json")
    for action in ("HOT","EXPIRED"):
        s.action("B",action,s.barrier(action))


def storage(s):
    for s.step in range(1,4):
        moved=upload(s,"chart.png")
        if s.case=="R06" and s.step==2:
            expire(s)
        else:
            open_after_move(s,"A","B",moved)
    if s.case=="R07":
        for action in ("HOT","RESTORE"):
            s.action("B",action,s.barrier(action))


def no_channel(s):
    shutil.copyfile(s.folder/"sources/A/1/source.bin",s.clients["A"].out/"input/1.png")
    s.action("B","ARM")
    s.action("A","SEND",s.barrier("SEND"))
    s.event("B","CHAT_RECEIVED")
    s.action("B","RECEIVE",s.barrier("RECEIVE"))
    s.action("B","OPEN",s.barrier("OPEN"))
    s.action("A","LOCAL",s.barrier("LOCAL"))


def login(s,task,release,observer,home,args):
    empty=s.session["through"]=="R04"
    for role in "AB":
        player=mp.Player(role,s.session,s.live.port,task,home,release,observer,args,s.folder)
        s.clients[role]=player
        s.session["players"][role]=s.event(role,"JOINED",timeout=230)["player"]
        if not empty:
            s.event(role,"WELCOME",timeout=45)
    check(len(set(s.session["players"].values()))==2,"same offline identity")
    s.save()
    if empty:
        # JOINED can precede the client's player list. R04 has no WELCOME to
        # synchronize startup, so wait for both existing in-world captures.
        for role in "AB":
            frame=s.clients[role].out/"world-1.png"
            s.wait(f"{role} first world frame",frame.is_file)
    s.roster("AB")
    for role in "AB":
        s.action(role,"TEXT")
    for role in "AB":
        s.event(role,"TEXT_RECEIVED")
    s.barrier("READY",server=s.seq["server"],**{r:mp.events(c.trace)[-1]["seq"] for r,c in s.clients.items()})


def collect(folder,role,player):
    player.close()
    for file in player.out.glob("world-*.png"):
        shutil.copyfile(file,folder/(role+"-"+file.name))
    for name in ("cache","frames","notices"):
        if (player.out/name).exists():
            shutil.copytree(player.out/name,folder/name/role)
    if role=="B" and (player.out/"blocked.bin").exists():
        shutil.copyfile(player.out/"blocked.bin",folder/"blocked.bin")
    mods={p.name:digest(p) for p in (player.game/"mods").glob("*.jar")}
    write(folder/(role+".json"),dict(mods=mods,exitCode=player.proc.returncode))


def run(server_type,folder,group,case,item,cfg,srv,binding,args,launch):
    check((Path.cwd()/"local-permission").read_text()==binding["challenge"],"missing local permission")
    env=Path.cwd()/"env"
    release,observer=env/"mods"/item["jars"][0],env/"observer.jar"
    task=dict(runtime_mc=cfg["mc"],loader=cfg["loader"].lower(),loader_version=cfg["build"],java=cfg["java"],
              api=env/"api"/cfg["api"] if cfg["api"] else None,legacy=tuple(map(int,cfg["mc"].split(".")))<(1,20),
              sha256=digest(release),driver_sha256=digest(observer))
    s=mp.Session(folder,dict(plan_id=binding["itemHash"],task_id=item["id"]+"-"+group+"-"+case,
                            session_id=folder.name,attempt=1),task,case)
    s.live=live=server_type(folder,item,srv,group)
    try:
        live.start()
        s.session.update(world=live.world,port=live.port,server_sha256=live.jar,branch=cfg["loader"],
                         loader_version=cfg["build"],matrix_binding=binding,deployment=group)
        s.save()
        s.emit("server","LOADED",lease_id=s.session["lease_id"],node="local",runtime_mc=cfg["mc"],jar_sha256=live.jar)
        s.emit("server","READY",world=live.world)
        with fallback_http(s) as extra:
            login(s,task,release,observer,java_home("j"+str(cfg["java"])),extra+args)
            live.checkpoint("afterLogin")
            write(Path("launch.json"),dict(binding=binding,world=live.world,group=group))
            if not launch:
                s.step,s.case=1,case
                {"R02":concurrent,"R03":raw_only,"R04":no_channel,"R05":restart,"R06":storage,"R07":storage}[case](s)
            live.checkpoint("afterTransfers")
            stop=s.stop()
    finally:
        try:
            for role,player in s.clients.items():
                collect(folder,role,player)
        finally:
            try:
                live.finalize()
            finally:
                (live.w/"eula.txt").unlink(missing_ok=True)
    check(not live.result.get("forced") and live.result["released"] and live.result["exit_code"]==0,"unclean stop")
    s.emit("server","EXIT",barrier=stop,exit_code=live.result["exit_code"],released=live.result["released"])

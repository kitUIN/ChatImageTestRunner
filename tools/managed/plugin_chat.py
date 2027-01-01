"""Fabric 1.21.8 against locked Paper/EssentialsX Chat and Leaves/SweetChat servers."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from uuid import UUID
import zipfile

sys.path.insert(0,str(Path(__file__).resolve().parent))
import psutil
from PIL import Image
import session as mp
import network_evidence as ne
from common import check, digest, read, write
from driver import arguments, check_java_version, java_home
from fixtures import generate
from frames import verify_media
from server import PluginServer, checkport, getport
from status import query
from v2_events import LOCAL, _one, _transfer

CHAT_AUDIT="ee9f587da5546109aa5b84f7df380b0dd20049d2ea3d1416f39c416560b3ad5e"
PARTNERS={
    "V41A":{"TrChat-2.5.2.jar":"8fe9bbe885fb97c4591f7d28e75f025e0e9eaa35010921c911ef07b19d62844f",
            "PlaceholderAPI-2.12.3.jar":"fde03259f5af6938f3c33eeb4d814000a1adabf1d2304ce14970be81f609a437"},
    "P11":{"EssentialsX-2.20.1.jar":"802ea30bda460ca4597e818925816933c123b08d8126a814fac28d03a61bf542",
           "EssentialsXChat-2.20.1.jar":"40aa5c20241ceb3007ebcb5cfbf19bf2c467b0c090ae50e70653ee87ab775ca6"},
    "L25":{"SweetChat-1.0.8.jar":"fbe42b8fa4efecebba32c33031448d2a204e9b118e44400ba65f4560c8804541"},
    "P25":{"EssentialsX-2.21.2.jar":"0b759026f02f3c547c32886f3666db3c1f94cff73e141ae5648313fd0d0bdfc6",
           "EssentialsXChat-2.21.2.jar":"1ed739325a142d52eac9483eafdd3204b51eaa7556215f03e9063bdfdc0009db"}
}


def controls(item):
    if item["planId"]=="V41A":
        check(item["kind"]=="hybrid" and item["case"]=="K17" and item["deployment"] in ("mod","plugin") and
              item["id"]=="V41A.K17.V41."+item["deployment"] and item["clientBuild"]=="47.3.22" and
              item["checks"]==["K17","N01","N02","N03","N04"] and item["controls"]==["G1","G2","G3"] and
              len(item["jars"])==(1 if item["deployment"]=="mod" else 2),"wrong TrChat provider")
        return [(g,p,False) for g,p in (("G1",False),("G2",False),("G2",True),("G3",False),("G3",True))]
    expected=(("V09","Fabric","0.20.1","1.20.1"),("V41","Forge","47.4.32","1.20.1")) if item["planId"]=="P11" else (
          ("V23","Fabric","0.20.1","1.21.8"),)
    check(item["kind"]=="plugin" and item["planId"] in PARTNERS and
          (item["client"],item["clientLoader"],item["clientBuild"],item["minecraft"]) in expected,
          "wrong plugin task or environment")
    variants=[False,True] if item["planId"]=="L25" else [False]
    if item["case"]=="K13":
        check(item["deployment"]=="none" and item["checks"]==["K13","R04"] and not item["controls"] and
              len(item["jars"])==1,"K13 must omit all providers")
        return [("G2",True,b) for b in variants]
    check(item["case"]=="K17" and item["checks"]==["K17","N01","N02","N03","N04"] and
          item["controls"]==["G1","G2","G3"] and item["deployment"]=="plugin" and len(item["jars"])==2,
          "incomplete K17 controls")
    return [(g,prefix,b) for b in variants for g,prefix in
            [("G1",False),("G2",False),("G2",True),("G3",False),("G3",True)]]


def settings(base,code,prefix,builtin):
    result={"plugins/bStats/config.yml":"enabled: false\n"}
    if code=="V41A" and prefix is not None:
        files=base/"tr"
        normal=(files/"channels/Normal.yml").read_text(encoding="utf-8-sig")
        check(normal.count("&8[&3%player_world%&8]")==1,"unexpected TrChat format")
        result["plugins/TrChat/channels/Normal.yml"]=normal.replace("&8[&3%player_world%&8]","&8[&3CI-Tr&8]" if prefix else "")
        result["plugins/TrChat/settings.yml"]=("Options:\n  Check-Update: false\nChat:\n  Interception:\n"
            "    Anti-Duplicate-Phrase:\n      Max-Repeat: 2\n  Length-Limit: 240\n")
        filt=(files/"filter.yml").read_text(encoding="utf-8-sig")
        check("Cloud-Thesaurus:\n  Enabled: false" in filt,"cloud filters must remain disabled")
        result["plugins/TrChat/filter.yml"]=filt
        functions=(files/"function.yml").read_text(encoding="utf-8-sig")
        for key,after in [("shareUrl","shareQQ"),("glowIP","glowEmail")]:
            a=functions.index("  "+key+":")
            b=functions.index("  "+after+":",a)
            functions=functions[:a]+functions[b:]
        result["plugins/TrChat/function.yml"]=functions
        return result
    if code=="L25":
        result["leaves.yml"]=f"settings:\n  protocol:\n    chat-image-protocol: {str(builtin).lower()}\n"
    if prefix is None:
        return result
    if code=="L25":
        with zipfile.ZipFile(base/"SweetChat-1.0.8.jar") as jar:
            config=jar.read("config.yml").decode()
            check("      - 'global/*'" in config,"unknown SweetChat configuration")
            result["plugins/SweetChat/config.yml"]=config.replace("      - 'global/*'","")
            links,count=re.subn(r"(?ms)^      - regex: 'https\?.*?(?=^      - regex: )","",
                                jar.read("replacements.yml").decode())
            check(count==1,"unexpected SweetChat URL replacement")
            result["plugins/SweetChat/replacements.yml"]=links
        result["plugins/SweetChat/chat/default.yml"]=("permission: none\npriority: 1\nchat-format:\n"+
            ("  - type: plain\n    content: '[K17PREFIX] '\n" if prefix else "")+"  - type: player message\n")
        result["plugins/SweetChat/filter.yml"]=("text-pools: {}\naction-pools:\n  deny:\n    - '[message]K17REJECT'\n"
            "filters:\n  - contains: ['K17DENY']\n    regex: []\n    punishment: 'ACTION deny'\n")
    else:
        with zipfile.ZipFile(base/("EssentialsX-2.20.1.jar" if code=="P11" else "EssentialsX-2.21.2.jar")) as jar:
            config=jar.read("config.yml").decode()
            template="  format: '<{DISPLAYNAME}> {MESSAGE}'"
            check(config.count(template)==1,"unexpected EssentialsX chat template")
            if prefix:
                config=config.replace(template,"  format: '[K17PREFIX] <{DISPLAYNAME}> {MESSAGE}'")
            result["plugins/Essentials/config.yml"]=config.replace("update-check: true","update-check: false")
            result["permissions.yml"]="ci.partner.links:\n  default: true\n  children:\n    essentials.chat.url: true\n"
    return result


def plugins(item,group):
    result={"CIChatAudit.jar":CHAT_AUDIT, "CIChannelAudit.jar":"856433c12b2bf5d931f6264ada33a8b4424a2a2841bf070cfedde4f2ac974e0d"}
    if group!="G1":
        result.update(PARTNERS[item["planId"]])
    if item["kind"]=="hybrid":
        result["HyObserver.jar"]="4701a3d92235f7c917e244fdd83e5c8ec9c17b2fb7b2357551d69e12359d143c"
        result["CIPlayerTrace.jar"]="264660ac66f20cccc2409933586a59973d5fc8a5ca4f3df5b65099f3a2bd203f"
    if group!="G2" and item["deployment"]=="plugin":
        result[item["jars"][0]]=item["jarHashes"][0]
    return result


class ChatServer(PluginServer):
    def send(self,command):
        # Essentials overrides the bare list command with grouped, localized output.
        super().send("minecraft:list" if command=="list" else command)

    def __init__(self,folder,item,srv,group,prefix,builtin):
        env=Path.cwd()/"env"
        self.w=w=folder/"server"
        self.proc=None
        self.console=folder/"server.log"
        self.path=folder/"server.json"
        self.port=getport()
        self.srv,self.group,self.item=srv,group,item
        self.jar=item["jarHashes"][0] if group!="G2" else None
        self.mode=group
        (w/"tmp").mkdir(parents=True)
        (w/"plugins").mkdir()
        for key,sha in srv["files"].items():
            if key in ("CIChannelAudit.jar","HyObserver.jar"):
                continue
            dest=w/key
            check(dest.resolve().is_relative_to(w.resolve()),"invalid server path")
            dest.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(env/"server"/key,dest)
            check(digest(dest)==sha,"server installation differs")
        jars=plugins(item,group)
        for key,sha in jars.items():
            src=env/("server" if key in ("CIChannelAudit.jar","HyObserver.jar") and key in srv["files"] else
                     "" if key=="CIPlayerTrace.jar" else "mods" if key.startswith("ChatImage-") else "partner")/key
            shutil.copyfile(src,w/"plugins"/key)
            check(digest(w/"plugins"/key)==sha,"chat plugin digest differs")
        mods={}
        if item["deployment"]=="mod" and group!="G2":
            (w/"mods").mkdir()
            name=item["jars"][0]
            shutil.copyfile(env/"mods"/name,w/"mods"/name)
            mods[name]=digest(w/"mods"/name)
            check(mods[name]==self.jar,"wrong server mod")
        if group!="G1":
            for key,sha in srv["partners"].items():
                if key.startswith(("libraries/","assets/")):
                    dest=w/key
                    check(dest.resolve().is_relative_to(w.resolve()),"invalid plugin library")
                    dest.parent.mkdir(parents=True,exist_ok=True)
                    if not dest.exists():
                        shutil.copyfile(env/"partner"/key,dest)
                    check(digest(dest)==sha,"plugin library differs")
        config=settings(env/"partner",item["planId"],None if group=="G1" else prefix,builtin)
        config["server.properties"]=(f"server-ip=127.0.0.1\nserver-port={self.port}\nonline-mode=false\n"
            "enable-rcon=false\nenable-query=false\nmanagement-server-enabled=false\nview-distance=3\n"
            "simulation-distance=3\ndifficulty=peaceful\nmax-players=4\nlevel-name=world\nlevel-seed=712504\n"
            "allow-flight=true\ngenerate-structures=false\nspawn-protection=0\n")
        for key,text in config.items():
            dest=w/key
            dest.parent.mkdir(parents=True,exist_ok=True)
            dest.write_text(text,encoding="utf8")
        write(folder/"settings.json",config)
        self.result=dict(group=group,prefix=prefix,builtin=builtin,jars=jars,mods=mods,settings=digest(folder/"settings.json"),
                         rosters=[],provider=self.jar,port=self.port,core=digest(w/"server.jar"))
        self.save()

    def start(self):
        w=self.w
        check(checkport(self.port),"port conflict")
        (w/"eula.txt").write_text("# Temporary local server authorization\neula=true\n",encoding="ascii")
        cmd=[java_home("server-jdk")/"bin/java.exe","-Xmx1536m","-XX:ActiveProcessorCount=3","-Djava.io.tmpdir=tmp",
             "-Duser.home="+str(w),"-Dfile.encoding=UTF-8","-Duser.language=en","-Dterminal.jline=false",
             "-Dterminal.ansi=false","-Djava.net.preferIPv4Stack=true","-DIReallyKnowWhatIAmDoingISwear=true",
             "-jar","server.jar","--nojline","nogui"]
        if self.item["kind"]=="hybrid":
            cmd.remove("--nojline")
            cmd.insert(1,"-Duser.country=US")
        with self.console.open("wb") as out:
            self.proc=subprocess.Popen(cmd,cwd=w,stdin=subprocess.PIPE,stdout=out,stderr=subprocess.STDOUT,
                                       creationflags=subprocess.CREATE_NO_WINDOW)
        self.wait(r"Done \([\d.,]+s\)!",270)
        m=self.result
        m["listeners"]=[[s.laddr.ip,s.laddr.port] for s in psutil.Process(self.proc.pid).net_connections(kind="tcp")
                        if s.status=="LISTEN"]
        check(m["listeners"]==[["127.0.0.1",self.port]],"unexpected listener")
        m["status"]=query(self.port)
        check(m["status"]["protocol"]==self.srv["protocol"] and m["status"]["name"]==self.srv["statusName"],
              "server protocol or version mismatch")
        self.send("ciobserve")
        self.wait("CI_AUDIT_ready",20)
        self.world=self.read_audit("ready")["world"]
        m["world"]=self.world
        self.send("cik17")
        self.wait("CI_CHAT_READY",20)
        if self.item["kind"]=="hybrid":
            self.send("hycheck")
            self.wait("HYEVIDENCE stage=QUERY ",20)
        self.save()

    def read_audit(self,phase):
        audit = {k:v for k,v in (line.split("=",1) for line in
            (self.w/f"plugins/CIChannelAudit/{phase}.properties").read_text(encoding="latin1").splitlines()
            if "=" in line and not line.startswith("#"))}
        self.result[phase]=audit
        return audit

    def finalize(self):
        super().finish()
        if self.proc and self.proc.returncode==0:
            self.read_audit("disabled")
            check({p.name:digest(p) for p in (self.w/"plugins").glob("*.jar")}==self.result["jars"],
                  "server plugin set changed")
            check({p.name:digest(p) for p in (self.w/"mods").glob("*.jar")}==self.result["mods"],
                  "server mod set changed")
            if (self.w/"leaves.yml").exists():
                text=(self.w/"leaves.yml").read_text(encoding="utf8")
                self.result["leaves"]=re.findall(r"(?m)^\s*chat-image-protocol:\s*(true|false)\s*$",text)
            self.save()


def fallback(folder,session):
    a,b=[session.clients[r] for r in "AB"]
    for r in "AB":
        session.session["players"][r]=session.event(r,"JOINED",timeout=220)["player"]
    session.save()
    session.roster("AB")
    for r in "AB":
        session.action(r,"TEXT")
    for r in "AB":
        session.event(r,"TEXT_RECEIVED")
    sources=folder/"http"
    sources.mkdir()
    with tempfile.TemporaryDirectory(dir=a.out) as td:
        chart=generate(Path(td),"ci",seed=folder.name,role="A",case_id="K13")["chart.png"]
        shutil.copyfile(chart,sources/"original.bin")
        shutil.copyfile(chart,a.out/"input/draft.png")
        shutil.copyfile(Path(td)/"fixtures.json",sources/"fixtures.json")
    hits=[]
    class ImageServer(BaseHTTPRequestHandler):
        def do_GET(self):
            hits.append([self.path,time.time_ns()])
            if self.path!="/"+folder.name+".png":
                self.send_error(404)
                return
            body=(sources/"original.bin").read_bytes()
            self.send_response(200)
            self.send_header("Content-Type","image/png")
            self.send_header("Content-Length",str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        def log_message(self,*args):
            pass
    with ThreadingHTTPServer(("127.0.0.1",0),ImageServer) as http:
        threading.Thread(target=http.serve_forever,daemon=True).start()
        try:
            url=f"http://127.0.0.1:{http.server_port}/{folder.name}.png"
            for player in (a,b):
                (player.out/"url.txt").write_text(url,encoding="ascii")
            session.action("B","ARM")
            session.action("A","HTTP")
            session.event("B","CHAT_RECEIVED")
            check(not hits,"HTTP download before hover")
            ack=b.signal("OPEN",1)
            session.wait("B HTTP preview",ack.is_file)
            session.event("B","PREVIEW_DONE")
            session.action("A","DRAFT")
            shutil.copytree(b.out/"frames/1",sources/"frames")
            shutil.copyfile(b.out/"cache/1.bin",sources/"cache.bin")
        finally:
            http.shutdown()
    write(sources/"requests.json",dict(url=url,hits=hits))


def run(folder,item,cfg,srv,binding,options,launch):
    env=Path.cwd()/"env"
    group,prefix,builtin=options
    fallback_only=group=="G2"
    check((Path.cwd()/"local-permission").read_text()==binding["challenge"],"no local server permission")
    live=ChatServer(folder,item,srv,group,prefix,builtin)
    release,observer=env/"mods"/item["jars"][-1],env/"observer.jar"
    through="K13" if fallback_only else "N04"
    task=dict(runtime_mc=cfg["mc"],loader=cfg["loader"].lower(),loader_version=cfg["build"],java=cfg["java"],
              api=env/"api"/cfg["api"] if cfg["api"] else None,legacy=False,sha256=digest(release),driver_sha256=digest(observer))
    session=mp.Session(folder,dict(plan_id=binding["itemHash"],task_id=item["id"]+"-"+group,session_id=folder.name,
                                   attempt=1),task,through)
    session.live=live
    try:
        live.start()
        session.session.update(world=live.world,port=live.port,server_sha256=live.jar,branch=cfg["loader"],
                               loader_version=cfg["build"],matrix_binding=binding,group=group)
        session.save()
        session.emit("server","LOADED",lease_id=session.session["lease_id"],node="local",runtime_mc=cfg["mc"],jar_sha256=live.jar)
        session.emit("server","READY",world=live.world)
        os.environ["PARTNER"]={"L25":"SweetChat","V41A":"TrChat"}.get(item["planId"],"EssentialsChat") if group!="G1" else "none"
        for r in "AB":
            player=mp.Player(r,session.session,live.port,task,java_home("j"+str(cfg["java"])),release,observer,arguments(env,cfg,item),folder)
            session.clients[r]=player
            session.event(r,"JOINED",timeout=240)
        if fallback_only:
            if not launch:
                fallback(folder,session)
            else:
                live.players(list(mp.LOCAL_PLAYERS.values()),40,session.check)
        else:
            session.login()
            if not launch:
                if group=="G3" and item["planId"] in ("L25","V41A"):
                    sender=session.clients["A"]
                    with tempfile.TemporaryDirectory(dir=sender.out) as tmp:
                        src=generate(Path(tmp),"denied",seed=folder.name,role="A",case_id="K17")["chart.png"]
                        shutil.copyfile(src,sender.out/"input/denied.png")
                    session.action("A","DENY")
                    if item["planId"]=="V41A":time.sleep(2.5)
                    shutil.copyfile(sender.out/"denied.bin",folder/"denied.bin")
                    shutil.copyfile(sender.out/"denied.jsonl",folder/"denied.jsonl")
                for session.step,(session.case,sender,receiver,asset) in enumerate(ne.steps_for("N04"),1):
                    session.transfer(sender,receiver,asset)
        live.players(list(mp.LOCAL_PLAYERS.values()),45,session.check)
        write(Path("launch.json"),dict(binding=binding,world=live.world))
        stop=session.stop()
    finally:
        try:
            for r,p in session.clients.items():
                p.close()
                for f in [*p.out.glob("*.png"),*p.out.glob("partner.jsonl"),*p.out.glob("system.jsonl")]:
                    shutil.copyfile(f,folder/(r+"-"+f.name))
                write(folder/(r+".json"),dict(code=p.proc.returncode,mods={m.name:digest(m) for m in (p.game/"mods").glob("*.jar")}))
        finally:
            try:
                live.finalize()
            finally:
                (live.w/"eula.txt").unlink(missing_ok=True)
    session.emit("server","EXIT",barrier=stop,exit_code=live.result["exit_code"],released=live.result["released"])
    check(live.result["exit_code"]==0 and live.result["released"] and not live.result.get("forced"),"unclean server exit")


def verify_plugins(folder,item,cfg,srv,binding,options):
    group,prefix,builtin=options
    m,s=read(folder/"server.json"),read(folder/"session.json")
    raw=(folder/"server.log").read_text(encoding="utf8",errors="replace")
    check(m["group"]==group and m["prefix"]==prefix and m["builtin"]==builtin and m["jars"]==plugins(item,group) and
          m["core"]==srv["files"]["server.jar"] and m["status"]["protocol"]==srv["protocol"] and
          m["status"]["name"]==srv["statusName"] and m["listeners"]==[["127.0.0.1",m["port"]]] and
          m["world"]==s["world"]==m["ready"]["world"] and UUID(m["world"]).int and
          m["port"]==s["port"] and len(set(s["players"].values()))==2 and
          s["matrix_binding"]==binding and s["session_id"]==folder.name and s["group"]==group and
          s["driver_sha256"]==srv["observer"] and s["jar_sha256"]==item["jarHashes"][-1] and
          m["settings"]==digest(folder/"settings.json") and m["exit_code"]==0 and m["released"] and
          not m.get("forced") and "Stopping server" in raw and "Saving worlds" in raw,"wrong plugin environment")
    check(all(sorted(r[1])==sorted(mp.LOCAL_PLAYERS.values()) for r in m["rosters"]) and len(m["rosters"])>=2,
          "two online players required")
    if item["planId"]=="L25":
        check(m["leaves"]==[str(builtin).lower()],"Leaves protocol toggle mismatch")
    provider=group!="G2" and item["deployment"]=="plugin"
    mod=group!="G2" and item["deployment"]=="mod"
    check(m["mods"]==({item["jars"][0]:item["jarHashes"][0]} if mod else {}),"wrong V2 mod installation")
    for phase in ("ready","disabled"):
        rec=m[phase]
        check(rec["server"]==item["server"] and rec["phase"]==phase and rec["present"]==str(provider).lower(),
              "wrong channel provider")
        if provider:
            state="1" if phase=="ready" else "0"
            check(rec["owned"]==rec["receivers"]==rec["senders"]==state and
                  rec["pluginVersion"]==srv["release"] and rec["pluginSource"]==item["jars"][0] and
                  rec["enabled"]==str(phase=="ready").lower(),"plugin ownership mismatch")
    n=int(provider)
    check(f"CI_CHAT_READY receivers={n} senders={n} " in raw,"wrong server channels")
    if item["kind"]=="hybrid":
        active=str(provider).lower()
        status="2.0.0/true" if provider else "missing"
        enabled="missing PlaceholderAPI=missing" if group=="G1" else "2.5.2/true PlaceholderAPI=2.12.3/true"
        query=(f"HYEVIDENCE stage=QUERY plugin={status} mod={str(mod).lower()} ownIn={n} ownOut={active} "
               f"allIn={n} allOut={active} TrChat={enabled}")
        check(srv["header"] in raw and "Forge mod loading, version 47.3.22, for MC 1.20.1" in raw and raw.count(query)==1,
              "TrChat and PlaceholderAPI or hybrid provider inactive")
        if group!="G1":
            check("TrChat v2.5.2 has been enabled" in raw and raw.count("HYCHAT cancelled=")>=3,
                  "missing TrChat plugin events")
    elif group!="G1":
        names=["SweetChat"] if item["planId"]=="L25" else ["Essentials","EssentialsChat"]
        for name in names:
            version="1.0.8" if name=="SweetChat" else "2.20.1" if item["planId"]=="P11" else "2.21.2"
            check(f"CI_PLUGIN {name} {version} enabled=true" in raw,"target chat plugin inactive")
        check(re.search(r"CI_HANDLER \w+ (SweetChat|EssentialsChat) ",raw) and raw.count("CI_CHAT_EVENT ")>=3,
              "missing partner event handling")
        if item["planId"] in ("P25","P11"):
            check("CI_PERMISSION "+mp.LOCAL_PLAYERS["A"]+" essentials.chat.url=true" in raw,"link-preservation permission inactive")
    messages={}
    events={}
    for role in "AB":
        raw_client=(folder/f"client-{role}.log").read_text(encoding="utf8",errors="replace")
        client=read(folder/(role+".json"))
        expected={item["jars"][-1]:s["jar_sha256"],"observer.jar":srv["observer"]}
        if cfg["api"]:expected[cfg["api"]]=cfg["apiHash"]
        check(client["code"]==0 and client["mods"]==expected and
              raw_client.count(f"CHATIMAGE_RELEASE {folder.name} {s['jar_sha256']} {cfg['mc']} {cfg['build']} {cfg['java']}")==1,
              "client installation mismatch")
        events[role]=rows=mp.events(folder/f"events/{role}.jsonl")
        partner=mp.events(folder/(role+"-partner.jsonl"))
        messages[role]=partner
        check(not any(e["event"] in ("LEAK","DENIED_VISIBLE") for e in partner) and partner[-1]["event"]=="STOP"
              and any(e["event"]=="KEY" and e["value"] for e in partner) and
              any(e["event"]=="SCREEN" and e["value"] for e in partner),"real key, privacy or exit evidence missing")
        check(not any(LOCAL.search(e["message"]) for e in rows if e["type"] in ("CHAT_SENT","SUGGEST","TEXT_SENT")),
              "local data emitted")
        with Image.open(folder/f"{role}-world-1.png") as image:
            image.verify()
    received=[e["value"] for e in messages["B"] if e["event"]=="RECEIVED"]
    label="[CI-Tr]" if item["kind"]=="hybrid" else "[K17PREFIX] "
    check(len(received)==(2 if group=="G2" else 4) and all((label in body)==prefix for body in received),
          "partner prefix lost or repeated delivery")
    if group=="G2":
        return verify_fallback(folder,s,events,messages)
    playback=ne.verify_network(folder,expected=dict(plan_id=binding["itemHash"],matrix_binding=binding,
        server_sha256=item["jarHashes"][0],session_id=folder.name,world=s["world"]),through="N04")
    check(playback["evidence_complete"] and len(playback["transmissions"])==3 and
          all(t["transfer"][d]["duplicates"]==0 for t in playback["transmissions"] for d in ("upload","download")),
          "incomplete N01-N04")
    if item["planId"] in ("L25","V41A") and group=="G3":
        denied=mp.events(folder/"denied.jsonl")
        welcome=_one(events["A"],"WELCOME")
        chat=_one(denied,"CHAT_SENT")
        stored=_one(denied,"STORED")
        check(stored["seq"]<chat["seq"] and chat["message"].startswith("K17DENY ") and stored["ref"] in chat["message"]
              and not LOCAL.search(chat["message"]) and all(stored["ref"] not in json.dumps(e) for e in events["B"]) and
              sum(e["event"]=="REJECT" for e in messages["A"])==1 and
              chat["monotonic_ns"]<next(e["monotonic_ns"] for e in events["A"] if e["type"]=="BEGIN"),
              "denied reference leaked or rejection/continuation missing")
        transfer=_transfer([e for e in denied if e["type"] not in ("CHAT_SENT","BEGIN","SUGGEST")],welcome,
                           stored["ref"],(folder/"denied.bin").read_bytes(),True,False)
        check(transfer["duplicates"]==0,"duplicate rejected upload")
    return json.loads(json.dumps(playback))


def verify_fallback(folder,s,events,messages):
    source=folder/"http"
    request=read(source/"requests.json")
    path="/"+folder.name+".png"
    check(s["server_sha256"] is None and re.fullmatch(r"http://127\.0\.0\.1:\d+"+re.escape(path),request["url"]),
          "wrong no-channel context")
    for role in "AB":
        rows=events[role]
        other="B" if role=="A" else "A"
        check(not any(e["type"] not in ("LOADED","JOINED","TEXT_SENT","TEXT_RECEIVED","CHAT_SENT","CHAT_RECEIVED",
              "SUGGEST","PERMITTED","HOVER","CACHE","PREVIEW_DONE","EXIT") for e in rows) and
              messages[role][-1]["value"]=="0" and _one(rows,"JOINED")["player"]==s["players"][role] and
              _one(rows,"TEXT_SENT")["message"]==f"ci-{folder.name}-{role}" and
              _one(rows,"TEXT_RECEIVED")["message"]==f"ci-{folder.name}-{other}" and
              _one(rows,"TEXT_RECEIVED")["from"]==s["players"][other] and _one(rows,"EXIT")["exit_code"]==0,
              "no-channel handshake, identity or chat mismatch")
    sent=_one(events["A"],"CHAT_SENT")
    received=_one(events["B"],"CHAT_RECEIVED")
    check(sent["message"]==received["message"]==f"[[CICode,url={request['url']},name=Probe-1]]" and
          received["from"]==s["players"]["A"] and not any(e["type"]=="CHAT_SENT" for e in events["B"]) and
          [e["value"] for e in messages["A"] if e["event"]=="DRAFT"]==["retained/editable/no_attachment_channel"],
          "draft or HTTP transfer mismatch")
    with Image.open(folder/"A-draft.png") as image:
        image.verify()
    hits=[int(e["value"]) for e in messages["B"] if e["event"]=="HIT"]
    check(len(hits)==2 and len(request["hits"])==1 and request["hits"][0][0]==path and
          hits[0]*1000000<=request["hits"][0][1] and
          digest(source/"original.bin")==digest(source/"cache.bin")==_one(events["B"],"CACHE")["sha256"],
          "unexpected HTTP request or wrong cached bytes")
    manifest=read(source/"fixtures.json")
    check(manifest["seed"]==folder.name and manifest["case_id"]=="K13","wrong HTTP session fixture")
    result=verify_media(source/"frames",assets=("chart.png",),manifest=manifest,
                        sources={"chart.png":(source/"original.bin").read_bytes()})
    check(result["passed"],"missing HTTP preview")
    return result


def context(root,item,binding):
    cfg,srv=read(root/"env/client.json"),read(root/"env/network.json")
    check(cfg["mc"]==item["minecraft"] and cfg["client"]==item["client"] and cfg["build"]==item["clientBuild"] and
          cfg["loader"]==item["clientLoader"] and srv["itemHash"]==binding["itemHash"] and
          item["id"]==binding["id"] and cfg["playerPrefix"]==("ChatImage" if item["planId"] in ("P11","V41A") else "CIHybrid"),
          "wrong plugin profile")
    mp.LOCAL_PLAYERS={r:cfg["playerPrefix"]+r for r in "AB"}
    return cfg,srv,controls(item)


def execute(path):
    root=path.parent.resolve()
    check(root==Path.cwd(),"wrong installation")
    data=read(path)
    binding,item=data["binding"],data["item"]
    cfg,srv,combinations=context(root,item,binding)
    for java,major in [("j"+str(cfg["java"]),cfg["java"]),("server-jdk",srv["javaMajor"])]:
        proc=subprocess.run([java_home(java)/"bin/java.exe","-version"],capture_output=True,timeout=20,
                            check=True,creationflags=subprocess.CREATE_NO_WINDOW)
        check_java_version(proc.stderr,str(major))
    arguments(root/"env",cfg,item)
    check([digest(root/"env/mods"/f) for f in item["jars"]]==item["jarHashes"],"wrong client or plugin")
    for key in (False,True):
        settings(root/"env/partner",item["planId"],key,False)
    write(root/"prepared.json",dict(binding=binding,controls=combinations))
    if data["probe"] is False:
        return
    folders=[]
    worlds=set()
    for options in combinations:
        folder=root/"s"/(time.strftime("%Y%m%d-%H%M%S-")+secrets.token_hex(4))
        folder.mkdir(parents=True)
        run(folder,item,cfg,srv,binding,options,data["probe"])
        if data["probe"]:
            continue
        proof=verify_plugins(folder,item,cfg,srv,binding,options)
        write(folder/"verified.json",proof)
        world=read(folder/"session.json")["world"]
        check(world not in worlds,"same control world reused")
        worlds.add(world)
        folders.append(folder)
    if data["probe"]:
        return
    write(root/"network-proof.json",dict(binding=binding,runs=[p.name for p in folders]))
    folder=folders[-1]
    def proof(p):
        return dict(file=p.relative_to(root).as_posix(),sha256=digest(p))
    evidence={key:proof(folder/"verified.json") for key in item["checks"]}
    evidence.update(environment=proof(folder/"session.json"),events=proof(folder/"events/A.jsonl"),exit=proof(folder/"server.json"),
                    frame=proof(folder/("A-draft.png" if item["case"]=="K13" else "frames/B/1/chart.png")))
    for group in item["controls"]:
        evidence[group]=proof(next(p/"server.json" for p,options in zip(folders,combinations) if options[0]==group))
    evidence[item["case"]]=proof(root/"network-proof.json")
    write(root/"receipt.json",dict(binding=binding,status="PASS",jarHashes=item["jarHashes"],checks=item["checks"],
                                    controls=item["controls"],evidence=evidence))


def replay(file):
    root=Path.cwd()
    item=read(root/"item.json")
    with zipfile.ZipFile(file) as z,tempfile.TemporaryDirectory(dir=root) as tmp:
        receipt=json.loads(z.read("receipt.json"))
        binding=receipt["binding"]
        cfg,srv,groups=context(root,item,binding)
        record=json.loads(z.read("network-proof.json"))
        check(record["binding"]==binding and len(groups)==len(record["runs"])==len(set(record["runs"])),
              "missing independent controls")
        worlds=set()
        for name,options in zip(record["runs"],groups):
            check(re.fullmatch(r"[0-9]{8}-[0-9]{6}-[0-9a-f]{8}",name),"invalid control identity")
            folder=Path(tmp)/name
            prefix="s/"+name+"/"
            for entry in z.infolist():
                if not entry.filename.startswith(prefix):
                    continue
                parts=entry.filename[len(prefix):].split("/")
                check(all(re.fullmatch(r"[a-zA-Z0-9_+-][a-zA-Z0-9_.+-]*",p) and not p.endswith(".") and
                          not re.match(r"(?i)^(con|prn|aux|nul|com\d|lpt\d)(\.|$)",p) for p in parts),"invalid archive name")
                target=folder.joinpath(*parts)
                check(target.resolve().is_relative_to(folder),"bad archive path")
                target.parent.mkdir(parents=True,exist_ok=True)
                with z.open(entry) as src,target.open("xb") as dst:
                    shutil.copyfileobj(src,dst)
            proof=verify_plugins(folder,item,cfg,srv,binding,options)
            world=read(folder/"session.json")["world"]
            check(world not in worlds and proof==read(folder/"verified.json"),"control evidence differs")
            worlds.add(world)


if __name__=="__main__":
    target=Path(sys.argv[1])
    (replay if target.suffix==".zip" else execute)(target)

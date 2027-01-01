"""Check Mod Menu entry, nested return, persistence and a newly captured post-restart preview."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import hashlib
import os
import re
import shutil
import subprocess
import sys
import threading
import time

sys.path.insert(0,str(Path(__file__).resolve().parent))
from PIL import Image
import fabric_client
from common import read, write, check, digest
from driver import arguments, check_java_version, java_home
from frames import verify_media, captures
from fixtures import generate
from renderer import deployment
from session import game_command,events


def contract(item,cfg):
    check(item["id"]==f"V23.{item['case']}.V23" and item["clientTarget"]=="Mod Menu 15.0.2" and
          item["controls"]==["G1","G2","G3"] and cfg["client"]=="V23" and cfg["loader"]=="Fabric" and
          cfg["mc"]=="1.21.8" and cfg["build"]=="0.20.1" and cfg["java"]==21 and
          item["checks"] in (["K01","boot","world","chat"],["K05","settings"]),"unexpected menu selection")


def verify_actions(actions,group):
    if group=="G2":
        check(actions==["mods","search","selected:modmenu","search-again","second:minecraft","title"],
              "mod list control inactive")
    else:
        check(len(actions)==11 and actions[:5]==["mods","search","selected:chatimage","configure","size"] and
              actions[5].startswith("before:Horizontal Length Limit") and actions[6].startswith("after:Horizontal Length Limit")
              and actions[5].split(":",1)[1]!=actions[6].split(":",1)[1] and
              actions[7:]==["back","search-again","second:modmenu","title"],"wrong entry, slider or return order")


def play(root,item,cfg,binding,group,args,launch):
    env=root/"env"
    java=java_home("j21")
    base=root/group
    game=base/"local-game"
    for sub in ["mods","config","tmp"]:(game/sub).mkdir(parents=True)
    for name,sha in deployment(item,cfg,group).items():
        sub="api" if name==cfg["api"] else "addon" if name in cfg["addons"] else "mods" if name in item["jars"] else ""
        shutil.copyfile(env/sub/name,game/"mods"/name)
        check(digest(game/"mods"/name)==sha,"menu mod input changed")
    (game/"options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
        "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\n",encoding="ascii")
    config=game/"config/chatimageconfig.json"
    if group!="G2":
        write(config,dict(cachePath="ChatImageCache",limitWidth=192,limitHeight=136,checkImageUri=True,gifRate=1.0,
                          diskCacheEnabled=True,maxMemoryMB=0,maxTextureMemoryMB=0,maxDiskCacheMB=128))
    runs=[]
    for stage in range(2 if group=="G3" and not launch else 1):
        name=time.strftime("%Y%m%d-%H%M%S-")+hashlib.sha256((binding["challenge"]+group+str(stage)).encode()).hexdigest()[:8]
        out=base/name
        (out/"commands").mkdir(parents=True)
        original=read(config)["limitWidth"] if group!="G2" else None
        envvars=dict(os.environ,JAVA_HOME=str(java),HISTORY_ROLE="L2",CHATIMAGE_ROLE="history-single",
            MATRIX_MENU_GROUP=group,MATRIX_MENU_RESTART=str(stage==1).lower(),CHATIMAGE_EVIDENCE=str(out),
            CHATIMAGE_EXPECTED_SHA256="absent" if group=="G2" else item["jarHashes"][0])
        cmd=game_command(java,args,game,name,"MatrixSolo")
        seq=0
        def step(op,**extra):
            nonlocal seq
            seq+=1
            temp=out/"commands/next.tmp"
            write(temp,dict(op=op,**extra))
            temp.rename(out/f"commands/{seq}.json")
            target=out/f"{seq}.json"
            deadline=time.monotonic()+(240 if seq==1 else 60)
            while not target.exists():
                check(time.monotonic()<deadline and proc.poll() is None and not (out/"error.txt").exists(),
                      "menu or observer stopped")
                time.sleep(.1)
            return read(target)
        requests=[]
        chart=generate(game/"tmp","menu",seed=name,role="solo",case_id=item["id"])["chart.png"]
        shutil.copyfile(game/"tmp/fixtures.json",out/"fixtures.json")
        shutil.copyfile(chart,out/"original.bin")
        class Chart(BaseHTTPRequestHandler):
            def do_GET(self):
                requests.append([self.path,time.time_ns()])
                if self.path!="/"+name+".png":
                    self.send_error(404)
                    return
                body=chart.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type","image/png")
                self.send_header("Content-Length",str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            def log_message(self,*unused):pass

        with ThreadingHTTPServer(("127.0.0.1",0),Chart) as http, (out/"game.log").open("wb") as log:
            threading.Thread(target=http.serve_forever,daemon=True).start()
            url=f"http://127.0.0.1:{http.server_port}/{name}.png"
            try:
                proc=subprocess.Popen(cmd,env=envvars,cwd=game,creationflags=subprocess.CREATE_NO_WINDOW,
                    stdout=log,stderr=subprocess.STDOUT,stdin=subprocess.DEVNULL)
                try:
                    msg="menu-"+binding["challenge"][:10]
                    step("send",text=msg)
                    step("type",text=msg+"-edit")
                    if group!="G2" and not launch:
                        step("send",text=f"[[CICode,url={url},name=Width]]")
                        check(not requests,"unrequested preview")
                        result=step("collect",url=url,asset="chart.png",tag="menu")
                        check(result["visible"] and result["hit"],"menu preview missing")
                        cache=next(f for f in (game/"ChatImageCache/history").glob("*.bin") if digest(f)==digest(chart))
                        shutil.copyfile(cache,out/"cache.bin")
                    step("stop")
                    check(proc.wait(60)==0 and not any((game/"crash-reports").glob("*")),"unexpected game exit")
                finally:
                    if proc.poll() is None:
                        proc.kill()
                        proc.wait(20)
            finally:
                http.shutdown()
        if group!="G1" and stage==0:
            verify_actions(read(out/"menu.json")["actions"],group)
        after=read(config)["limitWidth"] if group!="G2" else None
        runs.append(dict(run=name,before=original,after=after,exit=proc.returncode,url=url,requests=requests,
            mods={m.name:digest(m) for m in (game/"mods").glob("*.jar")},
            level=digest(game/"saves"/("CI-World-"+name)/"level.dat")))
    write(base/"proof.json",dict(binding=binding,group=group,runs=runs))
    return runs


def verify(root,item,cfg,binding):
    contract(item,cfg)
    index=read(root/"client-proof.json")
    check(index["binding"]==binding,"menu lease mismatch")
    seen=set()
    for group in item["controls"]:
        proof=read(root/group/"proof.json")
        runs=proof["runs"]
        check(proof["group"]==group and proof["binding"]==binding and len(runs)==(2 if group=="G3" else 1) and
              runs==index["groups"][group],"missing independent menu control or restart")
        for stage,event in enumerate(runs):
            name=event["run"]
            check(name not in seen and re.fullmatch(r"\d{8}-\d{6}-[0-9a-f]{8}",name) and
                  event["mods"]==deployment(item,cfg,group) and event["exit"]==0 and
                  re.fullmatch("[0-9a-f]{64}",event["level"]),"unexpected launch state")
            seen.add(name)
            out=root/group/name
            lines=(out/"game.log").read_text(encoding="utf8",errors="replace").splitlines()
            product="absent" if group=="G2" else item["jarHashes"][0]
            loaded={line.split()[1]:line.split()[2] for line in lines if line.startswith("HISTORY_MOD ")}
            check([line for line in lines if line.startswith("CHATIMAGE_RELEASE ")]==
                  [f"CHATIMAGE_RELEASE {name} {product} 1.21.8 0.20.1 21"] and
                  loaded["fabric-api"]=="0.136.1+1.21.8" and (("chatimage" in loaded)==(group!="G2")) and
                  (loaded.get("modmenu")==("15.0.2" if group!="G1" else None)),"menu add-ons not active")
            world=read(out/"world.json")
            check(world["world"]=="CI-World-"+name and world["creative"] and not world["published"] and
                  world["integrated"] and world["seed"]==73,"wrong world")
            captures_needed=["title","world","2-input"]
            if group!="G1" and stage==0:
                verify_actions(read(out/"menu.json")["actions"],group)
                captures_needed+=["menu-title","menu-entry","menu-return","menu-other"]
                if group=="G3":captures_needed+=["menu-chatimage","menu-width"]
            for key in captures_needed:
                with Image.open(out/(key+".png")) as frame:frame.verify()
            msg="menu-"+binding["challenge"][:10]
            typed=read(out/"2.json")
            check(typed["binding"] and typed["chatClass"] and typed["input"]==msg+"-edit" and
                  sum(m["text"].count(msg) for m in typed["messages"])==1,"chat binding or message count")
            sent=[e["message"] for e in events(out/"events.jsonl") if e["type"]=="CHAT_SENT"]
            if group=="G2":
                check(sent==[msg] and not event["requests"],"unexpected transfer on partner baseline")
                continue
            limits=event["before"],event["after"]
            check(limits==(192,192) if group=="G1" else (runs[0]["before"]==192 and 80<=runs[0]["after"]<192 and
                  (stage==0 or limits==(runs[0]["after"],runs[0]["after"]))),"saved width did not survive restart")
            action=read(out/"4.json")
            check(sent==[msg,f"[[CICode,url={event['url']},name=Width]]"] and action["hit"] and action["visible"] and
                  len(event["requests"])==1 and event["requests"][0][0]=="/"+name+".png" and
                  event["requests"][0][1]>=action["hitTime"]*1000000,"unrequested image or duplicate chat")
            manifest=read(out/"fixtures.json")
            folder=out/"4-media"
            check(manifest["seed"]==name and manifest["case_id"]==item["id"] and
                  digest(out/"original.bin")==digest(out/"cache.bin") and
                  verify_media(folder,assets=("chart.png",),manifest=manifest,sources={"chart.png":(out/"original.bin").read_bytes()})["passed"]
                  and captures(folder)["chart"]["box"][2]==event["after"],"saved width differs from the actual preview")


def execute(path):
    root=path.parent.resolve()
    check(root==Path.cwd(),"wrong menu workspace")
    data=read(path)
    item,binding,cfg=data["item"],data["binding"],read(root/"env/client.json")
    contract(item,cfg)
    proc=subprocess.run([java_home("j21")/"bin/java.exe","-version"],capture_output=True,timeout=20,check=True,
                        creationflags=subprocess.CREATE_NO_WINDOW)
    check_java_version(proc.stderr,"21")
    args=arguments(root/"env",cfg,item)
    write(root/"prepared.json",dict(binding=binding))
    if data["probe"] is False:return
    groups={g:play(root,item,cfg,binding,g,args,data["probe"]) for g in item["controls"]}
    write(root/"launch.json",dict(groups=groups))
    if data["probe"]:return
    write(root/"client-proof.json",dict(binding=binding,groups=groups))
    verify(root,item,cfg,binding)
    first,last=[root/"G3"/s["run"] for s in groups["G3"]]
    proof={key:root/"client-proof.json" for key in item["checks"]}
    proof.update({g:root/g/"proof.json" for g in item["controls"]})
    proof.update(environment=first/"game.log",events=first/"events.jsonl",exit=last/"5.json",frame=last/"4-media/chart.png")
    evidence={key:dict(file=p.relative_to(root).as_posix(),sha256=digest(p)) for key,p in proof.items()}
    write(root/"receipt.json",dict(binding=binding,status="PASS",jarHashes=item["jarHashes"],checks=item["checks"],
                                   controls=item["controls"],evidence=evidence))


if __name__=="__main__":
    path=Path(sys.argv[1])
    if path.suffix==".zip":
        fabric_client.verify=verify
        fabric_client.replay(path)
    else:
        execute(path)

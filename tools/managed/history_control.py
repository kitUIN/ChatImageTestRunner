"""K08 real search, re-entry, reflow and texture recovery with pinned per-version observers."""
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
from common import check,digest,read,write
from driver import arguments, check_java_version, java_home
from fixtures import generate
from frames import verify_media
from renderer import deployment
from session import game_command,events


def contract(item,cfg):
    check(item["id"]==cfg["client"]+".K08."+cfg["client"] and item["checks"]==["K08","chat","history","layout"] and
          item["controls"]==["G1","G2","G3"] and item["clientBuild"]==cfg["build"]=="0.20.1" and
          item["minecraft"]==cfg["mc"]==cfg["control"]["mc"] and item["clientTarget"]==cfg["control"]["target"] and
          cfg["addons"]=={key:value for key,value in cfg["control"]["addons"].items() if not key.startswith("chat_heads-")} and
          not any("heads" in n for n in cfg["addons"]),"wrong individual Chat Patches installation")


def targeted(rows,tags):
    return [re.sub("§.","",r["text"]) for r in rows if any(t in r["text"] for t in tags)]


def order(rows,tags):
    values=targeted(rows,tags)
    check(len(values)==2 and tags[1] in values[0] and tags[0] in values[1] and
          re.search(r"x\s*2\)",values[1],re.I),"restored messages, search order or counter differs")


def messages(origin,tags):
    return [f"{tag} history [[CICode,url={origin}/{tag}.png,name={name}]] test"
            for tag,name in zip(tags,("Ruby","Ocean"))]


def play(root,item,cfg,binding,group,args,launch):
    base=root/group
    env=root/"env"
    game=base/"local-game"
    java=java_home("j"+str(cfg["java"]))
    for sub in ("mods","tmp","config"):
        (game/sub).mkdir(parents=True)
    for name,sha in deployment(item,cfg,group).items():
        sub="api" if name==cfg["api"] else "addon" if name in cfg["addons"] else "mods" if name in item["jars"] else ""
        shutil.copyfile(env/sub/name,game/"mods"/name)
        check(digest(game/"mods"/name)==sha,"wrong single-player source")
    (game/"options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
        "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\n",encoding="ascii")
    if group!="G2":
        write(game/"config/chatimageconfig.json",dict(cachePath="ChatImageCache",limitWidth=160,limitHeight=135,
              checkImageUri=True,gifRate=1.0,diskCacheEnabled=True,maxMemoryMB=0,maxTextureMemoryMB=0,maxDiskCacheMB=128))
    if group!="G1":
        write(game/"config/chatpatches.json",fabric_client.PATCHES)
    tags=["ci"+c+binding["challenge"][:8] for c in "AB"]
    bodies={}
    for i,tag in enumerate(tags):
        directory=game/"tmp"/tag
        directory.mkdir()
        path=generate(directory,tag,seed=binding["challenge"],case_id=item["id"],role="solo",message=i+1)["chart.png"]
        shutil.copyfile(path,base/(tag+".bin"))
        shutil.copyfile(directory/"fixtures.json",base/(tag+".json"))
        bodies["/"+tag+".png"]=path.read_bytes()
    hits=[]
    class Media(BaseHTTPRequestHandler):
        def do_GET(self):
            hits.append([self.path,time.time_ns()])
            if self.path not in bodies:
                self.send_error(404)
                return
            body=bodies[self.path]
            self.send_response(200)
            self.send_header("Content-Type","image/png")
            self.send_header("Content-Length",str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        def log_message(self,*unused):pass

    runs=[]
    with ThreadingHTTPServer(("127.0.0.1",0),Media) as http:
        threading.Thread(target=http.serve_forever,daemon=True).start()
        try:
            origin=f"http://127.0.0.1:{http.server_port}"
            text=messages(origin,tags)
            for stage in range(1 if group=="G1" or launch else 2):
                seed=binding["challenge"]+group+str(stage)
                run=time.strftime("%Y%m%d-%H%M%S-")+hashlib.sha256(seed.encode()).hexdigest()[:8]
                out=base/run
                (out/"commands").mkdir(parents=True)
                cmd=game_command(java,args,game,run,"MatrixSolo")
                cmd[cmd.index("--width")+1]="854"
                environment=dict(os.environ,JAVA_HOME=str(java),HISTORY_ROLE="L2",CHATIMAGE_ROLE="history-single",
                    CHATIMAGE_EVIDENCE=str(out),CHATIMAGE_EXPECTED_SHA256="absent" if group=="G2" else item["jarHashes"][0])
                seq=0
                def step(op,**parameters):
                    nonlocal seq
                    seq+=1
                    command=dict(op=op,**parameters)
                    temp=out/"commands/next.tmp"
                    write(temp,command)
                    temp.rename(out/f"commands/{seq}.json")
                    deadline=time.monotonic()+(245 if seq==1 else 50)
                    reply=out/f"{seq}.json"
                    while not reply.is_file():
                        check(proc.poll() is None and not (out/"error.txt").exists() and time.monotonic()<deadline,
                              "history observer stopped at "+op)
                        time.sleep(.1)
                    result=read(reply)
                    check(command==result["cmd"],"unexpected history command")
                    return result
                with (out/"game.log").open("wb") as log:
                    proc=subprocess.Popen(cmd,cwd=game,env=environment,stdin=subprocess.DEVNULL,stdout=log,
                                          stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
                    try:
                        if stage==0:
                            for msg in (text[0],text[0],text[1]):
                                step("send",text=msg)
                            step("look")
                            if group!="G1" and not launch:
                                step("search",text=tags[1])
                                step("clear",text=tags[1])
                        else:
                            step("look")
                            step("narrow",ratio=.52)
                            for n in range(18):
                                step("send",text="filler-"+str(n))
                            step("look")
                            step("scroll",amount=5)
                        check(not hits,"history or reflow downloaded an image before hover")
                        if not launch and (group=="G1" or group=="G3" and stage==1):
                            for tag,mark in zip([tags[0],tags[1],tags[0]],["first","second","restore"]):
                                result=step("collect",asset="chart.png",url=origin+"/"+tag+".png",mark=mark)
                                check(result["hit"] and result["visible"],"wrong historical hover")
                                cache=next(f for f in (game/"ChatImageCache/history").glob("*.bin")
                                           if digest(f)==digest(base/(tag+".bin")))
                                shutil.copyfile(cache,out/f"{seq}-cache.bin")
                        step("stop")
                        check(proc.wait(60)==0 and not any((game/"crash-reports").glob("*")),"history exit")
                    finally:
                        if proc.poll() is None:
                            proc.kill()
                            proc.wait(20)
                runs.append(dict(run=run,code=proc.returncode,commands=seq,level=digest(game/"saves"/("CI-World-"+run)/"level.dat")))
                check({f.name:digest(f) for f in (game/"mods").glob("*.jar")}==deployment(item,cfg,group),"mods changed")
        finally:
            http.shutdown()
    write(base/"proof.json",dict(group=group,binding=binding,tags=tags,origin=origin,runs=runs,requests=hits,
         settings=read(game/"config/chatpatches.json") if group!="G1" else {},mods=deployment(item,cfg,group)))
    return runs


def verify(root,item,cfg,binding):
    contract(item,cfg)
    record=read(root/"client-proof.json")
    check(record["binding"]==binding,"wrong history lease")
    seen=set()
    for group in item["controls"]:
        base=root/group
        p=read(base/"proof.json")
        tags=p["tags"]
        check(tags==["ci"+c+binding["challenge"][:8] for c in "AB"] and p["binding"]==binding and p["group"]==group and
              p["mods"]==deployment(item,cfg,group) and len(p["runs"])==(1 if group=="G1" else 2) and
              record["groups"][group]==p["runs"] and re.fullmatch(r"http://127\.0\.0\.1:\d+",p["origin"]),
              "wrong history control")
        check(len(p["requests"])==(0 if group=="G2" else 2),"wrong download total")
        text=messages(p["origin"],tags)
        if group!="G1":
            check(all(p["settings"][k]==v for k,v in fabric_client.PATCHES.items()),"chat history controls changed")
        for stage,run in enumerate(p["runs"]):
            name=run["run"]
            check(re.fullmatch(r"\d{8}-\d{6}-[a-f0-9]{8}",name) and name not in seen and run["code"]==0 and
                  re.fullmatch("[0-9a-f]{64}",run["level"]),"not an independent restart")
            seen.add(name)
            out=base/name
            rows=[read(out/f"{i}.json") for i in range(1,run["commands"]+1)]
            check(all(row["cmd"]==read(out/f"commands/{i}.json") for i,row in enumerate(rows,1)) and
                  rows[-1]["cmd"]["op"]=="stop","command and reply differ")
            world=read(out/"world.json")
            check(world["world"]=="CI-World-"+name and world["integrated"] and world["creative"] and not world["published"]
                  and world["seed"]==73 and world["player"]=="MatrixSolo","wrong integrated world")
            raw=(out/"game.log").read_text(encoding="utf8",errors="replace").splitlines()
            product="absent" if group=="G2" else item["jarHashes"][0]
            mods={line.split()[1]:line.split()[2] for line in raw if line.startswith("HISTORY_MOD ")}
            check([s for s in raw if s.startswith("CHATIMAGE_RELEASE ")]==
                [f"CHATIMAGE_RELEASE {name} {product} {cfg['mc']} 0.20.1 {cfg['java']}"] and
                mods["fabric-api"]==cfg["control"]["api"] and "chat_heads" not in mods and
                ("chatimage" in mods)==(group!="G2") and ("chatpatches" in mods)==(group!="G1") and
                (group=="G1" or all(mods.get(k)==v for k,v in cfg["control"]["mods"].items() if k!="chat_heads")),
                "wrong loaded control")
            trace=events(out/"events.jsonl")
            sent=[text[0],text[0],text[1]] if stage==0 else [f"filler-{i}" for i in range(18)]
            check([e["message"] for e in trace if e["type"]=="CHAT_SENT"]==sent and
                  sum(e["type"]=="JOINED" for e in trace)==1 and all(r["binding"] and r["chatClass"] for r in rows
                          if r["cmd"]["op"]=="send"),"wrong key path or extra sends")
            if stage==0 and group!="G1":
                order(rows[3]["messages"],tags)
                search,clear=rows[4:6]
                lines="".join(r["text"] for r in reversed(search["lines"]))
                exact=(len(search["results"])==1 and tags[1] in search["results"][0]) if "results" in search else (
                    search.get("searchEvidence")=="rendered-lines" and lines.count(tags[1])==1)
                check(search["cmd"]==dict(op="search",text=tags[1]) and exact and
                      tags[1] in lines and tags[0] not in lines and
                      clear["cmd"]==dict(op="clear",text=tags[1]) and clear["clearedValue"]=="","incorrect search or reset")
                order(clear["messages"],tags)
                for image in ("5-search","6-cleared"):
                    with Image.open(out/(image+".png")) as frame:frame.verify()
            if stage:
                order(rows[0]["messages"],tags)
                check(rows[1]["chatWidth"]<rows[0]["chatWidth"] and rows[21]["scrolled"] and
                      rows[21]["cmd"]["op"]=="scroll","reflow/scroll proof missing")
            if group=="G1" or group=="G3" and stage:
                first=None
                photos=[(i,m) for i,m in enumerate(rows,1) if m["cmd"]["op"]=="collect"]
                check(len(photos)==3,"missing A/B/A preview sequence")
                for pos,(i,row) in enumerate(photos):
                    tag=tags[pos%2]
                    source=(base/(tag+".bin")).read_bytes()
                    url=p["origin"]+"/"+tag+".png"
                    check(row["hit"] and row["visible"] and row["registered"] and row["texture"] and
                          row["cmd"]["url"]==url and row["hits"][url] and (out/f"{i}-cache.bin").read_bytes()==source,
                          "wrong history image, texture or cache")
                    manifest=read(base/(tag+".json"))
                    check(manifest["seed"]==binding["challenge"] and manifest["message"]==pos%2+1 and
                          verify_media(out/f"{i}-media",assets=("chart.png",),manifest=manifest,
                                       sources={"chart.png":source})["passed"],"incorrect restored preview")
                    if pos<2:
                        path,stamp=p["requests"][pos]
                        check(path=="/"+tag+".png" and stamp>=row["hitTime"]*1000000,"early or wrong HTTP request")
                    if pos==0:
                        first=row["texture"]
                    else:
                        check(row["firstReleased"] and row["replacement"] and first!=row["texture"],
                              "texture not evicted or replaced")


def execute(path):
    root=path.parent.resolve()
    check(root==Path.cwd(),"wrong history attempt")
    data=read(path)
    cfg,item,binding=read(root/"env/client.json"),data["item"],data["binding"]
    contract(item,cfg)
    result=subprocess.run([java_home("j"+str(cfg["java"]))/"bin/java.exe","-version"],capture_output=True,timeout=20,
                           creationflags=subprocess.CREATE_NO_WINDOW,check=True)
    check_java_version(result.stderr,str(cfg["java"]))
    args=arguments(root/"env",cfg,item)
    write(root/"prepared.json",dict(binding=binding))
    if data["probe"] is False:return
    groups={g:play(root,item,cfg,binding,g,args,data["probe"]) for g in item["controls"]}
    write(root/"launch.json",dict(groups=groups))
    if data["probe"]:return
    write(root/"client-proof.json",dict(groups=groups,binding=binding))
    verify(root,item,cfg,binding)
    first,last=[root/"G3"/q["run"] for q in groups["G3"]]
    index={g:root/g/"proof.json" for g in item["controls"]}
    index.update(environment=first/"game.log",events=first/"events.jsonl",exit=last/"26.json",
                 frame=last/"25-media/chart.png",K08=root/"client-proof.json",history=last/"1.json",
                 layout=last/"22.json",chat=first/"5.json")
    evidence={key:dict(file=p.relative_to(root).as_posix(),sha256=digest(p)) for key,p in index.items()}
    write(root/"receipt.json",dict(binding=binding,status="PASS",jarHashes=item["jarHashes"],checks=item["checks"],
                                   controls=item["controls"],evidence=evidence))


if __name__=="__main__":
    path=Path(sys.argv[1])
    if path.suffix==".zip":
        fabric_client.verify=verify
        fabric_client.replay(path)
    else:
        execute(path)

"""Managed Sodium and Iris controls. All partner and image signals must come from the same world."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import hashlib
import json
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
from common import check, digest, read, write
from driver import arguments, check_java_version, java_home
from fixtures import generate, MEDIA
from frames import verify_media, captures
from session import game_command

PACK="8b7e4c4a66d3e841d8a6ab1e1c815bdd1c6b68112682050e73f27582b6d39220"


def contract(item,cfg):
    iris=item["planId"]=="V25"
    check(item["planId"]==cfg["client"]==item["client"] and item["planId"] in ("V24","V25") and
          item["clientBuild"]==cfg["build"]=="0.20.1" and cfg["loader"]=="Fabric" and cfg["java"]==21 and
          item["minecraft"]==cfg["mc"]==("1.21.10" if iris else "1.21.9") and
          item["controls"]==["G1","G2","G3"] and len(item["jars"])==1 and len(cfg["addons"])==1+int(iris)
          and (not iris or cfg["shader"]==PACK),"wrong renderer profile")
    checks={"K01":["boot","world","chat"],"K10":["media","gif","history"],"K11":["media","gif","layout"]}
    check(item["checks"]==[item["case"],*checks[item["case"]]] and (item["case"]!="K11" or iris),
          "wrong renderer case")


def deployment(item,cfg,g):
    files={cfg["api"]:cfg["apiHash"]}
    if g=="G2":
        files["observer.jar"]=cfg["observer"]
    else:
        files["visual.jar"]=cfg["visual"]
        files[item["jars"][0]]=item["jarHashes"][0]
    if g!="G1":
        files.update(cfg["addons"])
    return files


def scenario(item,group):
    iris=item["planId"]=="V25" and group!="G1"
    phases=["off","on","off"] if iris else ["backend"]
    for index,phase in enumerate(phases):
        yield "backend",phase,index
        if group=="G2" or item["case"]=="K01" or (iris and index==2):
            continue
        if item["case"]=="K10" and iris and index==0:
            continue
        for asset in MEDIA:
            yield "media",asset,index
        if item["case"]=="K10":
            yield "restore","chart.png",index


def backend(signal,phase,group,row):
    active=group!="G1"
    iris=active and row=="V25"
    check(signal["sodium"]==active and signal["iris"]==iris and signal["renderer"] and signal["scale"]==2 and
          signal["worldSeed"]==73,"wrong GUI, world, GPU or renderer")
    if active:
        check(signal["backend"]=="net.caffeinemc.mods.sodium.client.render.SodiumWorldRenderer","Sodium renderer inactive")
    if iris:
        check(signal["active"]==(phase=="on") and not signal["error"] and not signal["fallback"] and
              (phase!="on" or signal["pack"]=="NeutralV25.zip"),"Iris pack not active or failed to switch")


def play(root,item,cfg,binding,group,args,probe):
    base=root/group
    env=root/"env"
    game=base/"local-game"
    run=time.strftime("%Y%m%d-%H%M%S-")+hashlib.sha256((binding["challenge"]+group).encode()).hexdigest()[:8]
    out=base/run
    (out/"commands").mkdir(parents=True)
    for name in ("mods","config","tmp","shaderpacks"):
        (game/name).mkdir(parents=True)
    for name,sha in deployment(item,cfg,group).items():
        sub="api" if name==cfg["api"] else "addon" if name in cfg["addons"] else "mods" if name in item["jars"] else ""
        dest=game/"mods"/name
        shutil.copyfile(env/sub/name,dest)
        check(digest(dest)==sha,"wrong game mod")
    pack=None
    if item["planId"]=="V25" and group!="G1":
        shutil.copyfile(env/"NeutralV25.zip",game/"shaderpacks/NeutralV25.zip")
        pack=digest(game/"shaderpacks/NeutralV25.zip")
        check(pack==PACK,"wrong shader source")
        (game/"config/iris.properties").write_text("enableShaders=false\nshaderPack=NeutralV25.zip\ndisableUpdateMessage=true\n",encoding="ascii")
    (game/"options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
        "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\n",encoding="ascii")
    write(game/"config/chatimageconfig.json",dict(cachePath="ChatImageCache",limitWidth=160,limitHeight=135,
        checkImageUri=True,gifRate=1.0,diskCacheEnabled=True,maxMemoryMB=0,maxTextureMemoryMB=0,maxDiskCacheMB=128))
    java=java_home("j21")
    command=game_command(java,args,game,run,"MatrixSolo")
    environment=dict(os.environ,JAVA_HOME=str(java),HISTORY_ROLE="L2",CHATIMAGE_ROLE="history-single",
        CHATIMAGE_EVIDENCE=str(out),CHATIMAGE_EXPECTED_SHA256="absent" if group=="G2" else item["jarHashes"][0])
    seq=0
    def step(op,**values):
        nonlocal seq
        seq+=1
        temp=out/"commands/next.tmp"
        write(temp,dict(op=op,**values))
        temp.rename(out/f"commands/{seq}.json")
        deadline=time.monotonic()+(240 if seq==1 else 90)
        result=out/f"{seq}.json"
        while not result.exists():
            check(proc.poll() is None and not (out/"error.txt").exists() and time.monotonic()<deadline,"renderer observer timeout")
            time.sleep(.1)
        return read(result)

    requests=[]
    bodies={}
    class Media(BaseHTTPRequestHandler):
        def do_GET(self):
            requests.append([self.path,time.time_ns()])
            if self.path not in bodies:
                self.send_error(404)
                return
            data=bodies[self.path]
            self.send_response(200)
            self.send_header("Content-Type","image/"+self.path.split(".")[-1])
            self.send_header("Content-Length",str(len(data)))
            self.end_headers()
            self.wfile.write(data)
        def log_message(self,*unused):
            pass
    samples=generate(game/"tmp","render",seed=binding["challenge"],role="solo",case_id=item["id"])
    shutil.copyfile(game/"tmp/fixtures.json",base/"fixtures.json")
    with ThreadingHTTPServer(("127.0.0.1",0),Media) as web,(base/"game.log").open("wb") as log:
        origin=f"http://127.0.0.1:{web.server_port}"
        threading.Thread(target=web.serve_forever,daemon=True).start()
        try:
            proc=subprocess.Popen(command,cwd=game,env=environment,creationflags=subprocess.CREATE_NO_WINDOW,
                stdin=subprocess.DEVNULL,stdout=log,stderr=subprocess.STDOUT)
            try:
                message="renderer-"+binding["challenge"][:10]
                step("send",text=message)
                step("type",text=message+"-edit")
                for op,value,index in scenario(item,group):
                    if op=="backend":
                        backend(step(value),value,group,item["planId"])
                        if probe:break
                        continue
                    path=f"/{index}-{value}"
                    url=origin+path
                    if op=="media":
                        bodies[path]=samples[value].read_bytes()
                        step("send",text=f"[[CICode,url={url},name=Renderer]]")
                        check(not any(x[0]==path for x in requests),"early image fetch")
                    tag="restore" if op=="restore" else "first" if value=="chart.png" else "other"
                    result=step("collect",asset=value,url=url,tag=tag)
                    check(result["hit"] and result["visible"],"renderer missed chat")
                    body=bodies[path]
                    original=base/f"{seq}-source.bin"
                    original.write_bytes(body)
                    cache=next(f for f in (game/"ChatImageCache/history").glob("*.bin") if digest(f)==digest(original))
                    shutil.copyfile(cache,base/f"{seq}-cache.bin")
                step("stop")
                check(proc.wait(60)==0 and not any((game/"crash-reports").glob("*")),"renderer exit")
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(timeout=20)
        finally:
            web.shutdown()
    mods={f.name:digest(f) for f in (game/"mods").glob("*.jar")}
    write(base/"proof.json",dict(binding=binding,group=group,run=run,origin=origin,requests=requests,pack=pack,code=proc.returncode,
         mods=mods,world=digest(game/"saves"/("CI-World-"+run)/"level.dat")))
    return run


def verify(root,item,cfg,binding):
    contract(item,cfg)
    record=read(root/"client-proof.json")
    check(record["binding"]==binding and len(set(record["groups"].values()))==3,"renderer controls must use independent worlds")
    gpu=set()
    for group in item["controls"]:
        base=root/group
        p=read(base/"proof.json")
        run=p["run"]
        check(p["binding"]==binding and p["group"]==group and record["groups"][group]==run and
              re.fullmatch(r"\d{8}-\d{6}-[a-f0-9]{8}",run) and p["code"]==0 and p["mods"]==deployment(item,cfg,group) and
              p["pack"]==(PACK if item["planId"]=="V25" and group!="G1" else None) and
              re.fullmatch("[a-f0-9]{64}",p["world"]),"renderer profile, world or exit differs")
        out=base/run
        world=read(out/"world.json")
        check(world["integrated"] and not world["published"] and world["creative"] and world["player"]=="MatrixSolo" and
              world["seed"]==73 and world["world"]=="CI-World-"+run,"wrong integrated world")
        lines=(base/"game.log").read_text(encoding="utf8",errors="replace").splitlines()
        product="absent" if group=="G2" else item["jarHashes"][0]
        check([s for s in lines if s.startswith("CHATIMAGE_RELEASE ")]==
              [f"CHATIMAGE_RELEASE {run} {product} {cfg['mc']} 0.20.1 21"],"wrong client release")
        events=[json.loads(s) for s in (out/"events.jsonl").read_bytes().splitlines()]
        check(sum(e["type"]=="JOINED" for e in events)==1,"unexpected world count")
        message="renderer-"+binding["challenge"][:10]
        typed=read(out/"2.json")
        check(typed["binding"] and typed["chatClass"] and typed["input"]==message+"-edit" and
              sum(m["text"].count(message) for m in typed["messages"])==1,"chat editing, binding or count")
        for name in ("title","world","1-input","2-input"):
            with Image.open(out/(name+".png")) as png:png.verify()
        requests=p["requests"]
        expected=[message]
        seq=2
        original=None
        manifest=read(base/"fixtures.json")
        check(manifest["seed"]==binding["challenge"] and manifest["case_id"]==item["id"],"wrong renderer fixture seed")
        for op,value,index in scenario(item,group):
            seq+=1
            if op=="backend":
                signal=read(out/f"{seq}.json")
                check(signal["cmd"]==dict(op=value),"wrong control order")
                backend(signal,value,group,item["planId"])
                gpu.add(signal["renderer"])
                with Image.open(out/f"{seq}-backend.png") as png:png.verify()
                continue
            path=f"/{index}-{value}"
            url=p["origin"]+path
            if op=="media":
                expected.append(f"[[CICode,url={url},name=Renderer]]")
                seq+=1
            msg=read(out/f"{seq}.json")
            hits=[ts for key,ts in requests if key==path]
            check(msg["cmd"]["op"]=="collect" and msg["hit"] and msg["visible"] and msg["url"]==url and msg["binding"] and
                  msg["chatClass"] and msg["resource"] and len(hits)==1,"wrong hit, texture or request count")
            if op=="restore":
                check(msg["released"] and msg["sameHistory"] and original and msg["resource"]!=original,
                      "old texture not released or restored from the wrong message")
            else:
                check(hits[0]>=msg["hitTime"]*1000000,"early HTTP request")
                if value=="chart.png":original=msg["resource"]
            source=(base/f"{seq}-source.bin").read_bytes()
            check(source==(base/f"{seq}-cache.bin").read_bytes(),"disk cache differs")
            folder=out/f"{seq}-media"
            check(verify_media(folder,assets=(value,),manifest=manifest,sources={value:source})["passed"] and
                  all(row["scale"]==2 for row in captures(folder).values()),"renderer frame, layout or ordered playback mismatch")
        check(read(out/f"{seq+1}.json")["cmd"]["op"]=="stop" and len(requests)==len(expected)-1 and
              [e["message"] for e in events if e["type"]=="CHAT_SENT"]==expected,"duplicate chat or fetch")
    check(len(gpu)==1,"rendering controls used different GPUs")


def execute(path):
    root=path.parent.resolve()
    check(root==Path.cwd(),"wrong attempt")
    data=read(path)
    item,binding,cfg=data["item"],data["binding"],read(root/"env/client.json")
    contract(item,cfg)
    version=subprocess.run([java_home("j21")/"bin/java.exe","-version"],capture_output=True,timeout=20,check=True,
                           creationflags=subprocess.CREATE_NO_WINDOW)
    check_java_version(version.stderr,"21")
    args=arguments(root/"env",cfg,item)
    write(root/"prepared.json",dict(binding=binding))
    if data["probe"] is False:return
    sessions={g:play(root,item,cfg,binding,g,args,data["probe"]) for g in item["controls"]}
    write(root/"launch.json",dict(groups=sessions))
    if data["probe"]:return
    write(root/"client-proof.json",dict(binding=binding,groups=sessions))
    verify(root,item,cfg,binding)
    base=root/"G3"
    out=base/sessions["G3"]
    files={k:root/"client-proof.json" for k in item["checks"]}
    files.update({g:root/g/"proof.json" for g in item["controls"]})
    files.update(environment=base/"game.log",events=out/"events.jsonl",exit=base/"proof.json",
                 frame=out/("2-input.png" if item["case"]=="K01" else "5-media/chart.png" if item["planId"]=="V24"
                     or item["case"]=="K11" else "6-media/chart.png"))
    evidence={k:dict(file=v.relative_to(root).as_posix(),sha256=digest(v)) for k,v in files.items()}
    write(root/"receipt.json",dict(binding=binding,status="PASS",jarHashes=item["jarHashes"],checks=item["checks"],
                                    controls=item["controls"],evidence=evidence))


if __name__=="__main__":
    path=Path(sys.argv[1])
    if path.suffix==".zip":
        fabric_client.verify=verify
        fabric_client.replay(path)
    else:
        execute(path)

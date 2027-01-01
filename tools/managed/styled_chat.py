"""Dedicated K04 UI checks. Both the intact and split tags are submitted through the actual target."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import threading
import time
from PIL import Image
from driver import java_home
from common import check,digest,read,write
from fixtures import generate
from frames import verify_media
import session as mp
from v2_events import LOCAL

LINK="http://127.0.0.1:1/info"


def style_config(row,mode):
    text="<aqua>[CI]</aqua> <$"+"{player}> $"+"{message}"
    if mode!="styled":
        text+=f" <yellow><suggest_command:'/me check'>[Reply]</suggest_command></yellow> <open_url:'{LINK}'>[Link]</open_url>"
    if row in ("V02","V03"):
        return dict(CONFIG_VERSION_DONT_TOUCH_THIS=2,defaultStyle=dict(chat=text),parseLinksInChat=False,
                    defaultEnabledFormatting=dict(gold=True,aqua=True,blue=True))
    return dict(CONFIG_VERSION_DONT_TOUCH_THIS=3,default=dict(message_formats=dict(chat=text),
                formatting=dict(gold=True,aqua=True,blue=True)),text_formatting=dict(parse_links=False))


def verify_style_server(item,srv,server,raw,mode):
    from mod_network import expected_mods
    config=style_config(item["planId"],mode)
    def chat(data):
        return data["defaultStyle"]["chat"] if "defaultStyle" in config else data["default"]["message_formats"]["chat"]
    check(server["styleInput"]==config and chat(server["styleConfig"])==chat(config) and
          "- styledchat " in raw and re.search(r"Reloaded config|Config reloaded",raw,re.I) and
          "with Fabric Loader "+srv["loaderVersion"] in raw and server["artifacts"]==expected_mods(item,srv,mode),
          "missing Styled Chat feature, reload or exact configuration")


class Display:
    def __init__(self,folder,item,cfg,live,role,mode,args):
        self.root=folder/role
        self.out=self.root/folder.name
        self.number=0
        env=Path.cwd()/"env"
        game=self.root/"local-game"
        self.game=game
        (self.out/"commands").mkdir(parents=True)
        for d in ("tmp","config","mods"):(game/d).mkdir(parents=True)
        release="absent" if mode=="style-alone" else item["jarHashes"][0]
        driver=env/("style-control.jar" if mode=="style-alone" else "style-visual.jar")
        for file in [driver,env/"api"/cfg["api"]]:
            shutil.copyfile(file,game/"mods"/file.name)
        if mode!="style-alone":
            jar=item["jars"][0]
            shutil.copyfile(env/"mods"/jar,game/"mods"/jar)
            write(game/"config/chatimageconfig.json",dict(cachePath="ChatImageCache",limitWidth=160,limitHeight=135,
                checkImageUri=True,gifRate=1.0,diskCacheEnabled=True,maxMemoryMB=0,maxTextureMemoryMB=0,maxDiskCacheMB=128))
        (game/"options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
            "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\nskipMultiplayerWarning:true\n"
            "chatLinks:true\nchatLinksPrompt:true\n",encoding="ascii")
        home=java_home("j"+str(cfg["java"]))
        cmd=mp.game_command(home,args,game,folder.name,mp.LOCAL_PLAYERS[role])
        if tuple(map(int,cfg["mc"].split(".")))<(1,20):
            cmd+=["--server","127.0.0.1","--port",str(live.port)]
        else:
            cmd+=["--quickPlayMultiplayer",f"127.0.0.1:{live.port}"]
        envvars=dict(os.environ,JAVA_HOME=str(home),HISTORY_ROLE="Style",CHATIMAGE_ROLE="style",
                     CHATIMAGE_EVIDENCE=str(self.out),CHATIMAGE_EXPECTED_SHA256=release,CHATIMAGE_WORLD=live.world)
        with (self.root/"game.log").open("wb") as log:
            self.proc=subprocess.Popen(cmd,cwd=game,env=envvars,stdin=subprocess.DEVNULL,stdout=log,
                                       stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)

    def step(self,op,**params):
        self.number+=1
        temp=self.out/"commands/next.tmp"
        write(temp,dict(op=op,**params))
        temp.rename(self.out/f"commands/{self.number}.json")
        reply=self.out/f"{self.number}.json"
        deadline=time.monotonic()+(230 if self.number==1 else 55)
        while not reply.exists():
            check(self.proc.poll() is None and not (self.out/"error.txt").exists() and time.monotonic()<deadline,
                  "Styled Chat observer stopped on "+op)
            time.sleep(.1)
        return read(reply)

    def close(self):
        if self.proc.poll() is None:
            (self.out/"stop").touch()
            try:self.proc.wait(20)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(15)


def body(index,kind,urls):
    tag=f"trial-{index}-{kind}"
    if kind=="double":
        return tag+" [[CICode,url="+urls[0]+",name=Ruby]] gap [[CICode,url="+urls[1]+",name=Ocean]] end"
    return tag+" [[CICode,url="+urls[0]+",name=<gold>Split</gold>]] end"


def interact(folder,mode,item,cfg,srv,binding,args,launch):
    from mod_network import RealServer
    check((Path.cwd()/"local-permission").read_text()==binding["challenge"],"missing local permission")
    live=RealServer(folder,item,srv,mode)
    clients=[]
    requests=[]
    bodies={}
    class Media(BaseHTTPRequestHandler):
        def do_GET(self):
            requests.append([self.path,time.time_ns()])
            if self.path not in bodies:
                self.send_error(404);return
            data=bodies[self.path]
            self.send_response(200)
            self.send_header("Content-Type","image/png")
            self.send_header("Content-Length",str(len(data)))
            self.end_headers()
            self.wfile.write(data)
        def log_message(self,*unused):pass
    with ThreadingHTTPServer(("127.0.0.1",0),Media) as http:
        threading.Thread(target=http.serve_forever,daemon=True).start()
        try:
            live.start()
            for role in "AB":
                player=Display(folder,item,cfg,live,role,mode,args)
                clients.append(player)
                player.step("look")
            live.players(list(mp.LOCAL_PLAYERS.values()),45,live.check)
            write(Path("launch.json"),dict(binding=binding,world=live.world))
            a,b=clients
            trials=[]
            origin=f"http://127.0.0.1:{http.server_port}"
            if not launch:
                for index in (0,1):
                    if mode=="style-images":
                        b.step("mode",enabled=bool(index))
                    for kind in ("double","split"):
                        urls=[]
                        for i in range(2 if kind=="double" else 1):
                            tag=f"{index}-{kind}-{i}"
                            url=origin+"/"+tag+".png"
                            src=folder/tag
                            src.mkdir()
                            with tempfile.TemporaryDirectory(dir=a.game/"tmp") as tmp:
                                media=generate(Path(tmp),tag,seed=folder.name+tag,role="A",case_id=item["id"])["chart.png"]
                                shutil.copyfile(media,src/"source.bin")
                                shutil.copyfile(Path(tmp)/"fixtures.json",src/"fixtures.json")
                            bodies["/"+tag+".png"]=(src/"source.bin").read_bytes()
                            urls.append(url)
                        before=len(requests)
                        a.step("send",text=body(index,kind,urls))
                        b.step("look")
                        check(len(requests)==before,"GET before styled chat hover")
                        trial=dict(index=index,kind=kind,urls=urls,sent=a.number,look=b.number,photos=[])
                        if mode=="style-images" and (kind=="double" or index==1):
                            for url in urls:
                                result=b.step("collect",url=url,asset="chart.png",tag="style")
                                check(result["hit"] and result["visible"],"missing target preview")
                                original=bodies[url[len(origin):]]
                                cache=next(f for f in (b.game/"ChatImageCache/history").glob("*.bin") if f.read_bytes()==original)
                                shutil.copyfile(cache,b.out/f"{b.number}-cache.bin")
                                trial["photos"].append(b.number)
                        trials.append(trial)
                b.step("click",link="/me check")
                reply=b.number
                b.step("click",link=LINK)
                write(folder/"style.json",dict(binding=binding,mode=mode,origin=origin,trials=trials,reply=reply,link=b.number))
            for player in clients:
                player.step("stop")
                check(player.proc.wait(45)==0 and not any((player.game/"crash-reports").glob("*")),"unclean style exit")
                write(player.root/"status.json",dict(code=player.proc.returncode,
                    mods={p.name:digest(p) for p in (player.game/"mods").glob("*.jar")}))
        finally:
            try:
                for player in clients:player.close()
            finally:
                try:live.finalize()
                finally:
                    (live.w/"eula.txt").unlink(missing_ok=True)
                    http.shutdown()
    write(folder/"http.json",dict(requests=requests))


def check_spans(row,kind,urls,expect_split):
    spans=json.loads(row["parts"])
    check(any("[CI]" in p["text"] and p["color"]==0x55ffff for p in spans) and
          any("[Reply]" in p["text"] and p["color"]==0xffff55 and p["action"]=="SUGGEST_COMMAND" and
              p["click"]=="/me check" for p in spans) and
          any(p["action"]=="OPEN_URL" and p["click"]==LINK for p in spans),"missing style or click semantics")
    if kind=="split" and expect_split:
        check(any(p["text"]=="Split" and p["color"]==0xffaa00 for p in spans) and
              ("[[CICode,url="+urls[0]+",name=Split]]") in row["text"] and
              not any("name=Split]]" in p["text"] for p in spans),"target did not produce split components")


def controls(folder,mode,item,cfg,srv,binding):
    server=read(folder/"server.json")
    raw=(folder/"server.log").read_text(encoding="utf8",errors="replace")
    verify_style_server(item,srv,server,raw,mode)
    image=mode=="style-images"
    check(server["exit_code"]==0 and server["released"] and not server.get("forced") and
          server["status"]["name"]==srv["statusName"] and server["status"]["protocol"]==srv["protocol"] and
          server["listeners"]==[["127.0.0.1",server["port"]]] and server["installation"]==srv["installation"] and
          sorted(server["rosters"][0][1])==sorted(mp.LOCAL_PLAYERS.values()),"wrong style server or roster")
    origins=(folder/"classes.log").read_text(encoding="utf8")
    if image:
        from mod_network import class_origins
        class_origins(origins,server["modSource"],False)
    else:
        check("] java.lang.Object source:" in origins and "] io.github.kituin.chatimage." not in origins,
              "unexpected product in standalone control")
    info=read(folder/"style.json")
    check(info["mode"]==mode and info["binding"]==binding and re.fullmatch(r"http://127\.0\.0\.1:\d+",info["origin"]),
          "wrong style control scope")
    players=set()
    for role in "AB":
        root=folder/role
        out=root/folder.name
        world=read(out/"world.json")
        check(world["remote"] and world["world"]==server["world"] and world["ticks"]>=35,"wrong remote world")
        players.add(world["player"])
        with Image.open(out/"world.png") as png:png.verify()
        release=item["jarHashes"][0] if image else "absent"
        mods={cfg["api"]:cfg["apiHash"],("style-visual.jar" if image else "style-control.jar"):
              srv["style"]["visual" if image else "control"]}
        if image:mods[item["jars"][0]]=release
        log=(root/"game.log").read_text(encoding="utf8",errors="replace")
        check(read(root/"status.json")==dict(code=0,mods=mods) and
              log.count(f"CHATIMAGE_RELEASE {folder.name} {release} {cfg['mc']} {cfg['build']} {cfg['java']}")==1,
              "incorrect client release for Styled Chat")
    check(len(players)==2,"non-independent style players")
    a,b=[folder/role/folder.name for role in "AB"]
    sent=[e["message"] for e in mp.events(a/"events.jsonl") if e["type"]=="CHAT_SENT"]
    check(len(sent)==4 and not any(LOCAL.search(msg) for msg in sent),"wrong styled message count or local data")
    requests=read(folder/"http.json")["requests"]
    check(len(requests)==(5 if image else 0) and len(info["trials"])==4,"wrong number of preview requests")
    for k,trial in enumerate(info["trials"]):
        index,kind=k//2,"double" if k%2==0 else "split"
        urls=[info["origin"]+f"/{index}-{kind}-{i}.png" for i in range(2 if kind=="double" else 1)]
        marker=f"trial-{index}-{kind}"
        send=read(a/f"{trial['sent']}.json")
        check(send["binding"] and send["chatClass"] and send["input"]==sent[k]==body(index,kind,urls) and
              trial["urls"]==urls,"sender did not use real chat binding")
        got=read(b/f"{trial['look']}.json")
        rows=[r for r in got["messages"] if marker in r["text"]]
        check(len(rows)==1 and got["chatClass"] and "[CI]" in rows[0]["text"] and "[Reply]" in rows[0]["text"],
              "lost or duplicated target formatting")
        check_spans(rows[0],kind,urls,not image or index==0)
        active=image and (kind=="double" or index==1)
        check(len(trial["photos"])==(len(urls) if active else 0) and all((u in got["hits"])==active for u in urls),
              "incorrect cross-component behavior")
        if image and kind=="double":
            mode_result=read(b/f"{trial['look']-1}.json")
            check(mode_result["enabled"]==bool(index),"component switch inactive")
        points=set()
        for i,(url,number) in enumerate(zip(urls,trial["photos"])):
            tag=f"{index}-{kind}-{i}"
            point=got["hits"][url]
            check(point[2]==("Split" if kind=="split" else ("Ruby","Ocean")[i]),"wrong image name")
            points.add(tuple(point[:2]))
            result=read(b/f"{number}.json")
            stamps=[ts for path,ts in requests if path=="/"+tag+".png"]
            check(result["hit"] and result["visible"] and result["url"]==url and len(stamps)==1 and
                  stamps[0]>=result["hitTime"]*1000000,"wrong linked image request")
            source=(folder/tag/"source.bin").read_bytes()
            manifest=read(folder/tag/"fixtures.json")
            check(source==(b/f"{number}-cache.bin").read_bytes() and manifest["seed"]==folder.name+tag and
                  verify_media(b/f"{number}-media",assets=("chart.png",),manifest=manifest,sources={"chart.png":source})["passed"],
                  "wrong frame or recovered image")
        check(len(points)==len(trial["photos"]),"two links share a hit point")
    reply=read(b/f"{info['reply']}.json")
    link=read(b/f"{info['link']}.json")
    check(reply["clicked"] and reply["input"]=="/me check" and link["clicked"] and link["confirm"],
          "ordinary link or suggest-command did not activate")
    return dict(group=mode,world=server["world"],players=sorted(players),requests=len(requests),trials=4)

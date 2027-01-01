"""Real settings restart, delayed acceptance and integrated-world transition checks."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import re
import threading
import time
from common import check,digest,read,write
import fabric_client
import solo_input

CASES={"single-settings":["settings"],"single-life":["cancel","rejoin"]}


def operations(item,origin,run,restart):
    steps=[]
    def add(label,case,op,**args):
        steps.append((label,case,dict(op=op,**args)))
    def url(key): return origin+"/"+run[-8:]+"-"+key+".png"
    def show(key,case,target=None,mode="image",gated=False,send=False):
        uri=url(target or key)
        raw="[[CICode,url="+uri+",name=Chart"+(",nsfw=true" if gated else "")+"]]"
        if send: add(key+"-send",case,"send",text=raw)
        add(key,case,"view",url=uri,mode=mode,**({} if send else {"display":raw}))
    if item["case"]=="single-settings":
        if restart:
            show("restart","settings")
        else:
            show("original","settings")
            add("change","settings","settings",edit=True)
            show("saved","settings")
    else:
        show("accept","rejoin","gate","gateAccept",True)
        show("approved","rejoin","gate","image",True)
        for mode in ("cancelEscape","cancelClose","cancelLeave"):
            add(mode,"cancel","edit",mode=mode)
        for world in ("same","new"):
            add(world,"rejoin","world",reopen=world=="same",url=url("gate"))
            add(world+"-binding","rejoin","settings",edit=False)
            show(world+"-gate","rejoin","gate","gate",True)
            show(world+"-fresh","rejoin",send=True)
        add("newUpload","cancel","edit",mode="newUpload")
    return steps


def driver(body):
    def drive(item,base,out,game,run,step):
        life=item["case"]=="single-life"
        restart=base.name=="restart"
        if life:
            check(not restart,"Unexpected restart")
            sources=base/"sources"
            sources.mkdir()
            for i in range(1,5):
                data,_=solo_input.fixture(run,item,i)
                (sources/f"{i}.bin").write_bytes(data)
                (game/"tmp"/f"图 {i},样本.png").write_bytes(data)
        config=game/"config/chatimageconfig.json"
        write(base/"initial.json",read(config))
        blobs={}
        requests=[]
        class Fixture(BaseHTTPRequestHandler):
            def do_GET(self):
                requests.append([self.path,time.time_ns()])
                if self.path not in blobs:
                    self.send_error(404)
                    return
                data=blobs[self.path]
                self.send_response(200)
                self.send_header("Content-Type","image/png")
                self.send_header("Content-Length",str(len(data)))
                self.end_headers()
                self.wfile.write(data)
            def log_message(self,*args): pass
        with ThreadingHTTPServer(("127.0.0.1",0),Fixture) as http:
            origin=f"http://127.0.0.1:{http.server_port}"
            program=operations(item,origin,run,restart)
            for _,_,cmd in program:
                if cmd["op"]!="view": continue
                path=cmd["url"][len(origin):]
                data,_,_=body(run,item,path)
                blobs[path]=data
                (base/(path[1:]+".bin")).write_bytes(data)
            threading.Thread(target=http.serve_forever,daemon=True).start()
            try:
                for n,(label,case,cmd) in enumerate(program,2):
                    step(**cmd)
                    write(base/(case+".json"),dict(run=run,last=n,reply=digest(out/f"{n}.json")))
                write(base/"final.json",read(config))
            finally:
                http.shutdown()
                write(base/"requests.json",requests)
        return requests,origin
    return drive


def verify_cancel(base,out,item,run,answers,events):
    raw=(out/"wire.jsonl").read_bytes()
    check(raw.endswith(b"\n"),"Truncated observations")
    rows=[json.loads(line) for line in raw.splitlines()]
    joins=[e["n"] for e in rows if e["type"]=="OBSERVING"]
    check(len(joins)==3 and joins[0]==1 and all(row["n"]==i+1 and row["type"]!="UNSAFE" and
          (not i or row["time"]>=rows[i-1]["time"]) for i,row in enumerate(rows)), "Invalid world or wire order")
    check([r["text"] for r in rows if r["type"]=="SEND"]==
          [e["message"] for e in events if e["type"]=="CHAT_SENT"]==
          [answers[k]["cmd"]["text"] for k in ("same-fresh-send","new-fresh-send")]+[answers["newUpload"]["sent"]],
          "Deferred chat escaped or fresh chat failed")
    check(len(solo_input.frames(rows,0x10))==len(solo_input.frames(rows,0x12))==4 and
          sum(e["type"]=="DELIVER" for e in rows)==3, "Unexpected upload or delayed response")
    for i,mode in enumerate(("cancelEscape","cancelClose","cancelLeave","newUpload"),1):
        original,_=solo_input.fixture(run,item,i)
        check((base/f"sources/{i}.bin").read_bytes()==original,"Incorrect cancellation asset")
        records=[e for e in rows if e.get("mode")==mode]
        start=solo_input.one(records,"BEGIN")["n"]
        end=solo_input.one(records,"END")["n"]
        group=rows[start:end-1]
        check(len(group)>0,"Empty operation")
        r=answers[mode]
        if i==4:
            check(start>joins[2],"Fresh upload before world switch")
            solo_input.upload(group,[original],r)
            continue
        confirmed,=solo_input.frames(group,0x12)
        delivered,=[e for e in rows if e["type"]=="DELIVER" and e["id"]==confirmed["id"]]
        check(confirmed["held"] and confirmed["sha"]==hashlib.sha256(original).hexdigest() and
              solo_input.one(group,"SUBMIT")["n"]<confirmed["n"]<solo_input.one(group,"ESCAPE" if i==1 else "CLOSE")["n"]<
              delivered["n"] and end<joins[1] and r["held"]==(i==3) and r["closed"]==(i!=1),
              "Cancellation did not precede acceptance")
        check((delivered["n"]<end if i!=3 else joins[1]<delivered["n"]<joins[2]), "Incorrect delivery session")
        if i==1:
            check(r["edited"]==r["after"]==r["input"]+"!", "Escape lost edited draft")
    for idx,label in ((2,"same"),(3,"new")):
        r=answers[label]
        check(r["priorDraftGone"] and r["priorApprovalGone"] and r["priorImageGone"] and
              r["pendingHeld"]==(idx==2) and r["session"]==idx and r["fresh"]==f"fresh-{idx}" and
              r["left"]=="CI-World-"+run and r["world"]==r["left"]+("" if idx==2 else "-2"),
              "Prior session state survived disconnect")


def verify(root,item,cfg,binding,body,png,verify_static):
    primary=root/"solo"
    settings=item["case"]=="single-settings"
    sessions=read(root/"client-proof.json")
    check(sessions["binding"]==binding and set(sessions["groups"])==({"solo","restart"} if settings else {"solo"}),
          "Missing lifecycle group")
    first=None
    for restart in ([False,True] if settings else [False]):
        base=primary/"restart" if restart else primary
        proof=read(base/"proof.json")
        run=proof["run"]
        origin=proof["origin"]
        suffix=hashlib.sha256((binding["challenge"]+"solo"+("-restart" if restart else "")).encode()).hexdigest()[:8]
        check(re.fullmatch(r"\d{8}-\d{6}-"+suffix,run) and
              re.fullmatch(r"http://127\.0\.0\.1:\d{1,5}",origin) and
              sessions["groups"]["restart" if restart else "solo"]==run and
              proof["binding"]==binding and proof["mods"]==fabric_client.installed(item,cfg,"solo") and
              proof["code"]==0 and proof["pid"]>0 and re.fullmatch("[a-f0-9]{64}",proof["game"]) and
              proof["savedLevel"]==proof["worlds"]["world"],"Wrong release, process, or world")
        if restart:
            check(first["game"]==proof["game"] and first["pid"]!=proof["pid"] and first["run"]!=run and
                  read(primary/"final.json")==read(base/"initial.json"),"Settings require a real same-profile restart")
        first=proof
        marker=f'CHATIMAGE_RELEASE {run} {cfg["product"]} {cfg["mc"]} {cfg["build"]} {cfg["java"]}'
        log=(base/"game.log").read_text(encoding="utf8",errors="replace")
        check([line for line in log.splitlines() if line.startswith("CHATIMAGE_RELEASE ")]==[marker],"Wrong release origin")
        out=base/run
        png(out/"title.png")
        raw=(out/"events.jsonl").read_bytes()
        check(raw.endswith(b"\n"),"Incomplete client events")
        events=[json.loads(line) for line in raw.splitlines()]
        check(sum(e["type"]=="JOINED" for e in events)==(1 if settings else 3),"Missing joins")
        worlds=["world"] if settings else ["world","world2","world3"]
        check(set(proof["worlds"])==set(worlds),"Missing world records")
        for name in worlds:
            w=read(out/(name+".json"))
            check(w["integrated"] and w["creative"] and not w["published"] and w["seed"]==73 and
                  w["world"]=="CI-World-"+run+("-2" if name=="world3" else "") and
                  re.fullmatch("[a-f0-9]{64}",proof["worlds"][name]),"Wrong integrated world")
            png(out/(name+".png"))
        steps=[("open","start",dict(op="look")),*operations(item,origin,run,restart),("stop","end",dict(op="stop"))]
        answers={}
        indices={}
        requests=[]
        windows={}
        check(len(list((out/"commands").glob("*.json")))==len(steps) and
              len(list(out.glob("[0-9]*.json")))==len(steps),"Lifecycle trace length changed")
        for n,(label,case,cmd) in enumerate(steps,1):
            r=read(out/f"{n}.json")
            check(r["cmd"]==cmd==read(out/"commands"/f"{n}.json"),"Lifecycle sequence changed")
            answers[label]=r
            if case in item["checks"]:
                indices[case]=dict(run=run,last=n,reply=digest(out/f"{n}.json"))
            if cmd["op"]=="settings":
                png(out/f"{n}-config.png")
                check(r["key"] and r["opened"]==1,"Wrong settings shortcut count")
                if cmd["edit"]:
                    png(out/f"{n}-saved.png")
                    for count,want in enumerate((1,r["gui"][0],96),103):
                        check(r["setting"+str(count)]==[want,want,want],"Slider persistence mismatch")
            if cmd["op"]=="edit":
                png(out/f"{n}-before.png")
                png(out/f"{n}-after.png")
            if cmd["op"]=="world": png(out/f"{n}-fresh.png")
            if cmd["op"]=="send":
                png(out/f"{n}-input.png")
                check(r["binding"] and r["input"]==cmd["text"], "Wrong chat binding or input")
            if cmd["op"]!="view": continue
            key=cmd["url"][len(origin):]
            data,_,stamp=body(run,item,key)
            check(r["resolved"]==cmd["url"] and (base/(key[1:]+".bin")).read_bytes()==data,"Fixture or hover differs")
            if cmd["mode"].startswith("gate"):
                png(out/f"{n}-blocked.png")
                check(r["blocked"] and not r["direct"],"Prior gate was still open")
                if cmd["mode"]=="gateAccept":
                    check(r["decision"],"Missing approval")
                    for stage in ("prompt","returned"): png(out/f"{n}-{stage}.png")
                    windows[key]=r["decisionTime"]
                continue
            verify_static(out,n,r,stamp)
            requests.append((key,windows.get(key,r["hitTime"]),r["wallEnd"]))
        check(set(indices)==set(item["checks"]) and all(read(base/(key+".json"))==entry for key,entry in indices.items()),
              "Unbound case event")
        hits=proof["requests"]
        check(read(base/"requests.json")==hits and len(hits)==len(requests) and
              all(path==key and start*1_000_000<=ts<(end+1)*1_000_000 for (path,ts),(key,start,end) in zip(hits,requests)),
              "Unexpected or premature HTTP load")
        if settings:
            check(read(base/"initial.json")["limitWidth"]==(96 if restart else 160) and
                  read(base/"final.json")["limitWidth"]==96 and
                  (answers["restart"]["limit"]==96 if restart else
                   answers["original"]["limit"]==160 and answers["saved"]["limit"]==96),
                  "Settings width or post-restart preview differs")
        else:
            verify_cancel(base,out,item,run,answers,events)

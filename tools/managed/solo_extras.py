"""Minimum-install L2 controls. Replay derives every input and expected marker from the lease."""
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import math
from pathlib import Path
import re
import shutil
import subprocess
import sys
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from PIL import Image
from common import check, digest, read, write
from driver import arguments, check_java_version, java_home
import fabric_client
import solo_input
import solo_lifecycle
from fixtures import make_chart, fixture_marker
from frames import preview, chart_checks, decode_stamp

VIEW = ["commands", "parse", "confirm", "layout", "history", "reload", "recovery"]


VIEW_WITHOUT_RELOAD = "single-view-no-reload"
VIEW_CASES = ("single-view", VIEW_WITHOUT_RELOAD)
SPLIT_TARGETS = {"V24": "1.21.9", "V25": "1.21.10"}


def checks(item):
    if item["case"] == VIEW_WITHOUT_RELOAD:
        check(item["planId"] in SPLIT_TARGETS, "Unsupported split view target")
        return [c for c in VIEW if c != "reload"]
    if item["case"] == "single-view":
        return [c for c in VIEW if item["planId"] != "V31" or c not in ("commands","reload")]
    if item["case"] in solo_lifecycle.CASES: return solo_lifecycle.CASES[item["case"]]
    return solo_input.checks(item)


def contract(item, cfg):
    branch = item["planId"]
    if item["case"] == VIEW_WITHOUT_RELOAD:
        check(branch in SPLIT_TARGETS and cfg["mc"] == SPLIT_TARGETS[branch] and
              cfg["loader"] == "Fabric" and cfg["build"] == "0.20.1" and cfg["java"] == 21,
              "Wrong split view runtime")
    check(item["layer"] == "L2" and item["kind"] == "native" and item["deployment"] == "client" and
          item["client"] == branch == cfg["client"] and item["id"] == f'{branch}.{item["case"]}.{branch}' and
          item["clientLoader"] == item["server"] == cfg["loader"] and cfg["loader"] in ("Fabric","Forge","NeoForge") and
          item["clientBuild"] == item["build"] == cfg["build"] and item["minecraft"] == cfg["mc"] and
          not cfg.get("api") and not cfg.get("apiHash") and not cfg["addons"] and not item["controls"] and
          len(item["jarHashes"]) == len(item["jars"]) == 1 and item["jars"][0].startswith("ChatImage-2.0.1+") and
          item["jarHashes"][0] == cfg["product"] and cfg["soloExtra"] == (1 if item["case"] in VIEW_CASES else 2) and
          re.fullmatch("[0-9a-f]{64}", cfg["observer"]) and item["checks"] == checks(item),
          "Wrong native solo contract")


def urls(origin, run):
    keys = ("named", "default", "bare", "cq", "first", "second", "gate", "unrelated",
            "edge", "a", "b", "reload", "broken", "missing", "fresh")
    return {k: f"{origin}/{run[-8:]}-{k}.png" + ("?x=1&y=2" if k == "bare" else "") for k in keys}


def tag(url, name="Chart", gated=False):
    return f"[[CICode,url={url},name={name}" + (",nsfw=true" if gated else "") + "]]"


def program(item, u):
    result = []
    def act(label, case, op, **fields):
        result.append((label, case, dict(op=op, **fields)))
    def show(label, case, key, mode="image", **fields):
        act(label, case, "view", mode=mode, url=u.get(key, key), **fields)
    if "commands" in checks(item):
        act("help","commands","send",text="/chatimage help")
        act("named-send","commands","send",text="/chatimage send Demo "+u["named"])
        show("named","commands","named")
        act("url-send","commands","send",text="/chatimage url "+u["default"])
        show("default","commands","default")
    for key, text in (("bare",u["bare"]),("cq",f'[CQ:image,url={u["cq"]}]')):
        act(key+"-disable","parse","flags",uri=key!="bare",cq=key!="cq")
        show(key+"-off","parse",key,"off",display=text)
        act(key+"-enable","parse","flags",uri=True,cq=True)
        show(key,"parse",key,display=text)
    show("first","parse","first",display="mix",pair=tag(u["first"],"First")+" "+tag(u["second"],"Second"))
    show("second","parse","second")
    show("cancel","confirm","gate","gateCancel",display=tag(u["gate"],"Gate",True))
    show("accept","confirm","gate","gateAccept")
    show("approved","confirm","gate")
    show("unrelated","confirm","unrelated","gate",display=tag(u["unrelated"],"Gate",True))
    for scale in (2,1):
        act(f"scale-{scale}","layout","resize",scale=scale)
        show(f"edge-{scale}","layout","edge",display=tag(u["edge"]))
        show(f"plain-{scale}","layout","plain","plain",display="plain")
    act("restore-scale","layout","resize",scale=2)
    for key, mode in (("a","historyFirst"),("b","historySecond")):
        act(key+"-send","history","send",text=tag(u[key], "History-"+key))
        show(key,"history",key,mode)
    show("restore","history","a","historyRestore")
    if "reload" in checks(item):
        show("before","reload","reload",display=tag(u["reload"]))
        act("reload","reload","send",text="/chatimage reload")
        show("after","reload","reload")
    for key in ("broken","missing"):
        show(key,"recovery",key,"bad",display=tag(u[key]))
    show("fresh","recovery","fresh",display=tag(u["fresh"]))
    return result


def body(run, item, key):
    if key == "broken":
        return b"intentionally invalid PNG", 200, None
    if key == "missing":
        return b"", 404, None
    marker = fixture_marker(run, "solo", item["id"], key, "chart.png")
    image = io.BytesIO()
    image.name = "chart.png"
    make_chart(image,marker)
    return image.getvalue(), 200, marker


def drive(item, base, out, game, run, step):
    raw = base / "sources"
    raw.mkdir()
    requests = []
    routes = {}

    class Fixture(BaseHTTPRequestHandler):
        def do_GET(self):
            data,status = routes.get(self.path,(b"",404))
            requests.append([self.path,time.time_ns(),status])
            self.send_response(status)
            self.send_header("Content-Type","image/png")
            self.send_header("Content-Length",str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, *args):
            pass

    with ThreadingHTTPServer(("127.0.0.1",0),Fixture) as http:
        origin = f"http://127.0.0.1:{http.server_port}"
        u = urls(origin,run)
        for key,url in u.items():
            data,status,_ = body(run,item,key)
            routes[url[len(origin):]] = (data,status)
            if data:
                (raw/(key+".bin")).write_bytes(data)
        threading.Thread(target=http.serve_forever,daemon=True).start()
        try:
            cfg = game/"config/chatimageconfig.json"
            write(base/"initial.json",read(cfg))
            for n,(label,case,command) in enumerate(program(item,u),2):
                if label == "reload":
                    before = read(cfg)
                    check(before["limitWidth"]==160, "Unexpected limit before reload")
                    write(cfg,dict(before,limitWidth=96))
                    write(base/"edited.json",read(cfg))
                reply = step(**command)
                if label in ("a","b","restore"):
                    key = "a" if label=="restore" else label
                    expected = digest(raw/(key+".bin"))
                    cached = [p for p in (game/"ChatImageCache/history").glob("*.bin") if digest(p)==expected]
                    check(len(cached)==1,"Missing unique persisted "+label)
                    shutil.copyfile(cached[0],base/(label+"-cache.bin"))
                # Keep a scoped index; verification recreates the same queue from the original item.
                write(base/(case+".json"),dict(last=n,run=run,reply=digest(out/f"{n}.json")))
                if command["op"] == "view":
                    check(reply["matched"] == (command["mode"] not in ("off","plain")), "Wrong target on "+label)
            write(base/"final.json",read(cfg))
        finally:
            http.shutdown()
            write(base/"requests.json", requests)
    return requests,origin


def png(path):
    with Image.open(path) as img:
        check(img.format=="PNG" and 1<=img.width<=4096 and 1<=img.height<=2160 and
              getattr(img,"n_frames",1)==1, "Invalid game frame")
        img.load()
        return img.size


def verify_static(out, n, reply, marker):
    w,h = [int(x) for x in reply["gui"]]
    x,y,iw,ih = reply["box"]
    px,py = reply["pointer"]
    check(0 < px < w and 0 < py < h and x >= 0 and y >= 0 and x+iw <= w and y+ih <= h and
          iw==reply["limit"] and iw==ih*2 and reply["canPreview"] and reply["texture"] and
          0 < reply["hitTime"] <= reply["returnTime"] <= reply["wallEnd"], "Invalid hover or bounds")
    scale = reply["scale"]
    window = png(out/f"{n}-shown.png")
    check(0<scale<=64 and [math.ceil(e/scale) for e in window]==[w,h], "Invalid GUI scale")
    box = dict(box=(x,y,iw,ih,w,h),window=window)
    shown,away,again = [preview(out,f"{n}-{stage}",box,False) for stage in ("shown","away","again")]
    check(all(chart_checks(shown,marker,away).values()) and all(chart_checks(again,marker,away).values()) and
          decode_stamp(away)==(None,None) and not chart_checks(away,marker)["quadrants"], "Wrong preview or stale image")


def verify_steps(base, out, item, run, origin, requests, events):
    u = urls(origin,run)
    fixtures = {}
    for key,url in u.items():
        content,status,marker = body(run,item,key)
        if content:
            check((base/"sources"/(key+".bin")).read_bytes()==content, "Fixture bytes changed")
        fixtures[url] = (marker,status)
    initial,final = read(base/"initial.json"),read(base/"final.json")
    check(initial["maxMemoryMB"]==initial["maxTextureMemoryMB"]==0 and initial["diskCacheEnabled"] and
          initial["limitWidth"]==160 and not initial.get("nsfw"), "Wrong cache profile")
    commands = [("open","boot",dict(op="look")),*program(item,u),("stop","exit",dict(op="stop"))]
    by_label,counts,index = {},{},{}
    earliest = {}
    expected,observed = [],[e["message"] for e in events if e["type"]=="CHAT_SENT"]
    previous = 0
    for n,(label,case,command) in enumerate(commands,1):
        path = out/f"{n}.json"
        r = read(path)
        check(read(out/"commands"/f"{n}.json")==command==r["cmd"] and r["wallEnd"]>=previous,
              f"Out-of-order command {n} {label}")
        previous = r["wallEnd"]
        if case in item["checks"]:
            index[case] = dict(last=n,run=run,reply=digest(path))
        by_label[label] = r
        op = command["op"]
        if op=="send":
            png(out/f"{n}-input.png")
            check(r["input"]==command["text"] and r["binding"], "Input changed")
            if label in ("named-send","url-send"):
                expected.append("[[CICode," + ("name=Demo,url="+u["named"] if label=="named-send" else
                                               "url="+u["default"]) + "]]")
            elif label in ("a-send","b-send"):
                expected.append(command["text"])
            continue
        if op=="flags":
            check(r["uri"]==command["uri"] and r["cq"]==command["cq"],"Recognition flag mismatch")
        if op!="view": continue
        url,mode = command["url"],command["mode"]
        if mode in ("off","plain"):
            png(out/f"{n}-{mode}.png")
            check(not r["matched"] and r["plain"]==(mode=="plain"), "Ordinary text or link replaced")
            if mode=="off":
                check(any(command["display"] in m["text"] for m in r["messages"]) and
                      not r["uri" if label=="bare-off" else "cq"],"Missing original text when disabled")
            else:
                check(r["pointer"] != [0,0] and any("Ordinary link" in m["text"] for m in r["messages"]),
                      "Ordinary hover was not hit")
            continue
        check(r["matched"] and r["resolved"]==url and r["pointer"]!=[0,0] and not r["direct"],"Wrong resolved target")
        if mode.startswith("gate"):
            png(out/f"{n}-blocked.png")
            check(r["blocked"],"Missing confirmation gate")
            if mode!="gate":
                png(out/f"{n}-prompt.png")
                png(out/f"{n}-returned.png")
                check(r["decision"]==(mode=="gateAccept") and r["hitTime"]<=r["decisionTime"]<=r["wallEnd"],
                      "Incorrect confirmation order")
                if r["decision"]: earliest[url] = r["decisionTime"]
            continue
        earliest.setdefault(url,r["hitTime"])
        counts.setdefault(url,r["wallEnd"])
        if mode=="bad":
            png(out/f"{n}-bad.png")
            check(r["failure"] and not r["failure"].startswith("LOADING"), "No terminal bad-media state")
        else:
            verify_static(out,n,r,fixtures[url][0])
    check(len(list((out/"commands").glob("*.json")))==len(commands) and
          len(list(out.glob("[0-9]*.json")))==len(commands),"Unexpected commands")
    check([m for m in observed if m not in ("/chatimage help","/chatimage reload")]==expected, "Missing or duplicate send")
    check(len(requests)==len(counts) and requests==read(base/"requests.json"), "Duplicate or unexpected HTTP request")
    for (path,ts,status),(url,end) in zip(requests,counts.items()):
        check(origin+path==url and status==fixtures[url][1] and earliest[url]*1_000_000<=ts<(end+1)*1_000_000,
              "Request outside allowed hover window")
    check(by_label["first"]["red"] and by_label["first"]["blue"] and by_label["second"]["blue"] and
          by_label["first"]["pointer"]!=by_label["second"]["pointer"] and
          by_label["first"]["name"]=="First" and by_label["second"]["name"]=="Second", "Two-image style or hit mismatch")
    for label in ("bare","cq"):
        check(by_label[label]["uri"] and by_label[label]["cq"],"Recognition was not enabled")
    for scale in (1,2):
        edge = by_label[f"edge-{scale}"]
        check(edge["scale"]==scale and by_label[f"plain-{scale}"]["scale"]==scale and
              edge["pointer"][1] >= edge["gui"][1]-70, "Wrong layout control")
    check(by_label["b"]["released"] and by_label["b"]["replaced"] and by_label["restore"]["released"] and
          by_label["restore"]["sameHover"] and by_label["restore"]["replaced"] and
          by_label["a"]["texture"]!=by_label["restore"]["texture"], "History texture retained or message replaced")
    for name,key in (("a","a"),("b","b"),("restore","a")):
        check(digest(base/(name+"-cache.bin"))==digest(base/"sources"/(key+".bin")), "Incorrect restored bytes")
    if "commands" in item["checks"]:
        help_text = "\n".join(m["text"] for m in by_label["help"]["messages"])
        check(all("/chatimage "+name in help_text for name in ("help","send <name> <url>","url <url>","reload")) and
              by_label["named"]["name"]=="Demo" and by_label["default"]["name"]=="codename.chatimage.default",
              "Missing usage or incorrect command name")
    if "reload" in item["checks"]:
        check(any("Reload Config Success" in m["text"] for m in by_label["reload"]["messages"]) and
              by_label["before"]["limit"]==160 and by_label["after"]["limit"]==96 and
              read(base/"edited.json")["limitWidth"]==final["limitWidth"]==96, "Reload did not resize the image")
    if item["case"] == VIEW_WITHOUT_RELOAD:
        check(final["limitWidth"] == initial["limitWidth"] == 160 and not (base/"edited.json").exists() and
              not (base/"reload.json").exists() and "/chatimage reload" not in observed,
              "Unexpected reload in separate view run")
    check(set(index)==set(item["checks"]) and all(read(base/(case+".json"))==result for case,result in index.items()),
          "Case indexes do not match their last raw step")


def verify(root,item,cfg,binding):
    contract(item,cfg)
    if item["case"] in solo_lifecycle.CASES:
        return solo_lifecycle.verify(root,item,cfg,binding,body,png,verify_static)
    base = root/"solo"
    proof = read(base/"proof.json")
    run = proof["run"]
    suffix = hashlib.sha256((binding["challenge"]+"solo").encode()).hexdigest()[:8]
    check(re.fullmatch(r"\d{8}-\d{6}-"+suffix,run) and read(root/"client-proof.json")==
          dict(binding=binding,groups=dict(solo=run)) and proof["binding"]==binding and proof["code"]==0 and
          proof["mods"]==fabric_client.installed(item,cfg,"solo") and re.fullmatch("[a-f0-9]{64}",proof["savedLevel"]),
          "Wrong isolated run, mods or exit")
    out = base/run
    marker = f'CHATIMAGE_RELEASE {run} {cfg["product"]} {cfg["mc"]} {cfg["build"]} {cfg["java"]}'
    log = (base/"game.log").read_text(encoding="utf8",errors="replace")
    check([line for line in log.splitlines() if line.startswith("CHATIMAGE_RELEASE ")]==[marker], "Wrong release marker")
    world = read(out/"world.json")
    check(world["integrated"] and world["creative"] and not world["published"] and world["seed"]==73 and
          world["world"]=="CI-World-"+run, "Wrong world")
    for name in ("title","world"): png(out/(name+".png"))
    raw = (out/"events.jsonl").read_bytes()
    is_view = item["case"] in VIEW_CASES
    check(raw.endswith(b"\n") and (re.fullmatch(r"http://127\.0\.0\.1:\d{1,5}",proof["origin"]) if is_view else
          proof["origin"]=="" and not proof["requests"]),
          "Incomplete event stream or invalid origin")
    events = [json.loads(line) for line in raw.splitlines()]
    check(sum(e["type"]=="JOINED" for e in events)==1,"Wrong world entry count")
    if is_view:
        verify_steps(base,out,item,run,proof["origin"],proof["requests"],events)
    else:
        solo_input.verify(base,out,item,run,events,png,verify_static)


def execute(request):
    root = request.parent.resolve()
    check(root==Path.cwd(),"Wrong execution root")
    data = read(request)
    item,cfg = data["item"],read(root/"env/client.json")
    contract(item,cfg)
    java = java_home("j"+str(cfg["java"]))
    version = subprocess.run([java/"bin/java.exe","-version"],capture_output=True,check=True,
                             timeout=20,creationflags=subprocess.CREATE_NO_WINDOW)
    check_java_version(version.stderr,str(cfg["java"]))
    args = arguments(root/"env",cfg,item)
    check((root/"env/assets/indexes"/(cfg["index"]+".json")).is_file(),"Missing asset index")
    check(digest(root/"env/observer.jar")==cfg["observer"],"Observer changed")
    write(root/"prepared.json",dict(binding=data["binding"],java=cfg["java"]))
    if data["probe"] is False: return
    extra = drive if item["case"] in VIEW_CASES else solo_input.drive
    if item["case"] in solo_lifecycle.CASES: extra = solo_lifecycle.driver(body)
    run = fabric_client.play(root,data,cfg,args,java,"solo",data["probe"],extra=extra)
    sessions = dict(solo=run)
    if not data["probe"] and item["case"]=="single-settings":
        sessions["restart"]=fabric_client.play(root,data,cfg,args,java,"solo",data["probe"],extra=extra,restart=True)
    write(root/"launch.json",dict(groups=sessions))
    if data["probe"]: return
    write(root/"client-proof.json",dict(binding=data["binding"],groups=sessions))
    verify(root,item,cfg,data["binding"])
    base = root/"solo"
    files = dict(environment=base/"game.log",events=base/run/"events.jsonl",exit=base/"proof.json",
                 frame=base/run/"world.png")
    files.update({case:base/(case+".json") for case in item["checks"]})
    evidence = {k:dict(file=p.relative_to(root).as_posix(),sha256=digest(p)) for k,p in files.items()}
    write(root/"receipt.json",dict(binding=data["binding"],status="PASS",jarHashes=item["jarHashes"],
          checks=item["checks"],controls=[],evidence=evidence))


if __name__=="__main__":
    path = Path(sys.argv[1])
    if path.suffix==".zip": fabric_client.replay(path,verify)
    else: execute(path)

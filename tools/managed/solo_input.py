"""Unattended integrated-world input and attachment traces. No direct game packets or host input."""
import hashlib
import io
import json
from pathlib import Path
import re
import shutil
from PIL import Image, PngImagePlugin
from common import check,digest,read,write
from fixtures import fixture_marker,make_chart

PROGRAMS = {
    "single-input": {
        "drop": ("cursor","selection"), "paste-text": ("text",), "paste-image": ("files","bitmap"),
        "draft": ("draft",), "multi": ("pair","failed")
    },
    "single-attachment": {"attachment": ("attachment","uploaded","clear","restored")},
    "single-preview": {"preview": ("control","path","opaque")}
}
TOKEN = r"ci-draft://[0-9a-f]{26}\.png"
REF = r"ci://[0-9a-f]{32}\.png"


def checks(item):
    if item["case"]=="single-preview":
        check(item["planId"] in ("V03","V04","V05","V35","V37") and
              item["minecraft"] in ("1.19","1.19.1","1.19.2"),"Preview unavailable on this release")
    return list(PROGRAMS[item["case"]])


def fixture(run,item,index):
    marker = fixture_marker(run,"solo",item["id"],index,"chart.png")
    buffer = io.BytesIO()
    buffer.name = "chart.png"
    make_chart(buffer,marker)
    if index==7:
        # Ancillary bytes keep the visible chart intact while forcing > 2 DATA frames in both directions.
        info = PngImagePlugin.PngInfo()
        info.add_text("case-payload",hashlib.shake_256(marker.encode()).hexdigest(40000))
        chart = Image.open(io.BytesIO(buffer.getvalue()))
        buffer = io.BytesIO()
        chart.save(buffer, format="PNG",pnginfo=info)
    return buffer.getvalue(),marker


def file_ids(item):
    return {"single-input":range(1,7),"single-attachment":(7,),"single-preview":(1,)}[item["case"]]


def command(mode,ref):
    if mode in ("uploaded","restored"):
        check(ref and re.fullmatch(REF,ref),"No complete attachment target")
        return dict(op="view",mode="historyFirst" if mode=="uploaded" else "historyRestore",url=ref)
    return dict(op="edit",mode=mode)


def drive(item, base, out, game, run, step):
    sources = base/"sources"
    sources.mkdir()
    (game/"tmp/skip.txt").write_text("non-image",encoding="ascii")
    for i in file_ids(item):
        data,_ = fixture(run,item,i)
        (sources/f"{i}.bin").write_bytes(data)
        (game/"tmp"/f"图 {i},样本.png").write_bytes(data)
    n,ref=1,None
    for case,operations in PROGRAMS[item["case"]].items():
        for mode in operations:
            n += 1
            reply = step(**command(mode,ref))
            if mode=="attachment": ref=reply["ref"]
            if mode=="restored":
                expected = digest(sources/"7.bin")
                cached = [f for f in (game/"ChatImageCache/history").glob("*.bin") if digest(f)==expected]
                check(len(cached)==1,"Missing exactly one attachment in restored cache")
                shutil.copyfile(cached[0],base/"download.bin")
            if mode=="failed":
                check(not (game/"tmp/图 6,样本.png").exists(),"Failure fixture was not removed")
            if mode=="clear":
                check(not (game/"tmp/图 7,样本.png").exists(),"Original file still available")
        write(base/(case+".json"),dict(last=n,run=run,reply=digest(out/f"{n}.json")))
    return [],""


def groups(out,expected):
    raw = (out/"wire.jsonl").read_bytes()
    check(raw.endswith(b"\n"),"Incomplete wire log")
    trace = [json.loads(line) for line in raw.splitlines()]
    check(trace and trace[0]["type"]=="OBSERVING" and sum(e["type"]=="OBSERVING" for e in trace)==1 and
          all(e["n"]==i+1 and e["type"]!="UNSAFE" and (i==0 or e["time"]>=trace[i-1]["time"])
              for i,e in enumerate(trace)), "Unsafe, truncated or unsorted wire log")
    timeline = {}
    current = None
    for e in trace[1:]:
        kind = e["type"]
        if kind=="BEGIN":
            check(current is None and e["mode"] not in timeline,"Repeated operation")
            current=e["mode"]
            timeline[current]=[]
        elif kind=="END":
            check(current==e["mode"],"Incomplete operation")
            current=None
        else:
            if kind in ("SEND","SUGGEST","COMMAND","PREVIEW"):
                msg=e["text"].lower()
                check("file:" not in msg and "ci-draft:" not in msg and "\\" not in msg, "Draft left the client")
            if current is None:
                check(kind=="V2" and e["kind"] in (1,2,0x21,0x22,0x24) or
                      kind=="V2" and e["kind"] in (0x13,0x14,0x20) and "clear" in timeline,
                      "Unexpected out-of-operation packets")
            else:
                timeline[current].append(e)
    check(current is None and list(timeline)==expected,"Missing wire operation")
    return trace,timeline


def frames(events,kind):
    return [e for e in events if e["type"]=="V2" and e["kind"]==kind]


def one(events,kind):
    matches = [e for e in events if e["type"]==kind]
    check(len(matches)==1,"Expected one "+kind)
    return matches[0]


def transfer(events,source,upload):
    init,config,terminal=(0x10,0x11,0x12) if upload else (0x13,0x14,0x24)
    check(all(len(frames(events,k))==1 for k in (init,config,terminal,0x22)), "Missing transfer boundary")
    begin,parameters,end,finish=[frames(events,k)[0] for k in (init,config,terminal,0x22)]
    check(begin["out"] and not parameters["out"] and end["out"] != upload and finish["out"]==upload and
          begin["n"]<parameters["n"]<finish["n"]<end["n"], "Wrong transfer direction or order")
    sha=hashlib.sha256(source).hexdigest()
    check(all(x["size"]==len(source) and x["sha"]==sha for x in ((begin,end) if upload else (parameters,))),
          "Wrong payload size or digest")
    size=parameters["chunk"]
    parts=frames(events,0x20)
    check(4096<=size<=24576 and len(parts)==(len(source)+size-1)//size and
          not any(frames(events,f) for f in (0x23,0x30,0x31)), "Incomplete or failed transfer")
    for index,e in enumerate(parts):
        chunk=source[index*size:(index+1)*size]
        check(parameters["n"]<e["n"]<finish["n"] and e["index"]==index and e["out"]==upload and
              e["len"]==len(chunk) and e["raw"]==hashlib.sha256(chunk).hexdigest(), "Wrong DATA fragment")
    return len(parts)


def upload(events,sources,reply):
    submit=one(events,"SUBMIT")
    sent=one(events,"SEND")
    check(sent["text"]==reply["sent"],"Send proof mismatch")
    puts=frames(events,0x10)
    stored=frames(events,0x12)
    check(len(puts)==len(stored)==len(sources) and all(submit["n"]<p["n"]<sent["n"] for p in puts+stored),
          "Wrong upload sequence")
    refs = []
    for source in sources:
        sha=hashlib.sha256(source).hexdigest()
        targets=[e for e in puts if e["sha"]==sha]
        check(len(targets)==1,"Unexpected upload identity")
        target=targets[0]
        stream=[e for e in events if e.get("type")=="V2" and e["id"]==target["id"]]
        transfer(stream,source,True)
        ref=frames(stream,0x12)[0]["ref"]
        check(re.fullmatch(REF,ref),"Incomplete reference")
        refs.append(ref)
    actual = re.findall(REF,sent["text"])
    check(refs==actual and len(set(refs))==len(refs),"Attachment order or identity changed")
    replay=reply["input"]
    for ref in refs: replay=re.sub(TOKEN,ref,replay,count=1)
    check(replay==sent["text"],"Partial message or modified surrounding text")
    return refs


def input_cases(base,out,run,reply,events):
    tag=run[-8:]
    cursor,selection=reply["cursor"],reply["selection"]
    for key,r,indexes in (("cursor",cursor,[1,0,2]),("selection",selection,[2,0,1])):
        a,b=r["tokens"]
        check(re.fullmatch(TOKEN,a) and re.fullmatch(TOKEN,b) and a!=b and one(events[key],"DROP")["files"]==indexes,
              "Missing or repeated selection")
        inserting = (" "+a+" "+b+" ") if key=="cursor" else f"[[CICode,url={a}]][[CICode,url={b}]]"
        check(r["before"]==("leftright" if key=="cursor" else "leftSLOTright") and
              r["selection"]==("" if key=="cursor" else "SLOT") and r["input"]=="left"+inserting+"right" and
              r["cursor"]==4+len(inserting), "Incorrect selection or cursor")
    text=reply["text"]
    check(text["plain"]==[1,1,"text-"+tag] and text["unsupported"]==[1,1,""] and
          text["outside"]==[1,0,"outside-"+tag] and text["input"]=="prefix-text-"+tag+"!",
          "Unexpected clipboard behavior")
    with Image.open(out/"encoded.png") as encoded,Image.open(base/"sources/2.bin") as source:
        check(encoded.format=="PNG" and encoded.size==source.size and
              encoded.convert("RGBA").tobytes()==source.convert("RGBA").tobytes(),"Bitmap encoding mismatch")
    file_bytes=(base/"sources/1.bin").read_bytes()
    bitmap_bytes=(out/"encoded.png").read_bytes()
    for mode,source in (("files",file_bytes),("bitmap",bitmap_bytes)):
        r=reply[mode]
        check(r["paste"][:2]==[1,1] and re.fullmatch((r"\[\[CICode,url="+TOKEN+r"\]\]") if mode=="files" else TOKEN,
              r["paste"][2]) and r["input"]==mode+" "+r["paste"][2]+("!" if mode=="files" else " !"),
              "Missing image paste or editable draft")
        upload(events[mode],[source],r)
    d=reply["draft"]
    check(d["uriSet"] and d["rejected"] and len(d["boundary"])==d["boundaryLength"]==256 and
          re.fullmatch("x+"+r"\[\[CICode,url="+TOKEN+r"\]\]",d["boundary"]) and
          d["overflow"]=="x"*(257-len(d["draft"])) and d["deleteBefore"].startswith("draft-"+tag+"[[") and
          d["input"]==d["sent"]==one(events["draft"],"SEND")["text"]=="draft-"+tag and
          any(e["type"]=="SUGGEST" and e["text"]=="/ci_control_"+tag for e in events["draft"]),
          "Missing completion control, length boundary or delete evidence")
    success=reply["pair"]
    upload(events["pair"],[(base/f"sources/{i}.bin").read_bytes() for i in (3,4)],success)
    held=[e for e in frames(events["pair"],0x12) if e["held"]]
    delivery=one(events["pair"],"DELIVER")
    check(len(held)==1 and delivery["id"]==held[0]["id"] and
          held[0]["n"]<delivery["n"]<one(events["pair"],"SEND")["n"] and
          success["after"]==success["pending"]==success["input"]+"!", "Pending edit overwritten")
    failed=reply["failed"]
    check(failed["absent"] and failed["after"]==failed["input"] and len(re.findall(TOKEN,failed["input"]))==2,
          "Failed upload lost the user's draft")
    for mode in ("cursor","selection","text","draft","failed"):
        if mode!="failed":
            check(not frames(events[mode],0x10),"Unexpected premature upload")
        if mode!="draft":
            check(not any(e["type"] in ("SEND","COMMAND") for e in events[mode]),"Unexpected submission")


def attachment_case(base,out,run,item,results,trace,events,verify_static):
    source,marker=fixture(run,item,7)
    ref, = upload(events["attachment"],[source],results["attachment"])
    check(ref==results["attachment"]["ref"] and results["clear"]["absent"] and
          results["clear"]["uncached"] and results["clear"]["moved"]==hashlib.sha256(source).hexdigest() and
          source==(out/"moved.bin").read_bytes()==(base/"download.bin").read_bytes(), "Isolation or recovered bytes differ")
    puts,gets=frames(trace,0x10),frames(trace,0x13)
    check(len(puts)==len(gets)==1 and puts[0]["id"]!=gets[0]["id"] and
          gets[0]["ref"]==ref and gets[0]["n"]>next(e["n"] for e in trace if e["type"]=="END" and e["mode"]=="clear"),
          "Unexpected download, upload or reuse")
    for opening,is_upload in ((puts[0],True),(gets[0],False)):
        stream=[e for e in trace if e["type"]=="V2" and e["id"]==opening["id"]]
        check(transfer(stream,source,is_upload)>=2, "Multipart transfer was not observed")
    for n,mode in ((3,"uploaded"),(5,"restored")):
        check(results[mode]["resolved"]==ref,"Wrong attachment hover")
        verify_static(out,n,results[mode],marker)
    replay=results["restored"]
    check(replay["released"] and replay["sameHover"] and replay["replaced"],"Old texture or replacement entry")


def verify(base,out,item,run,events,png,verify_static):
    for index in file_ids(item):
        check((base/f"sources/{index}.bin").read_bytes()==fixture(run,item,index)[0],"Wrong local input")
    n,ref,answers,edits=1,None,{},[]
    expected=[dict(op="look")]
    for case,modes in PROGRAMS[item["case"]].items():
        for mode in modes:
            n+=1
            expected.append(command(mode,ref))
            record=read(out/f"{n}.json")
            answers[mode]=record
            if mode=="attachment": ref=record["ref"]
            if expected[-1]["op"]=="edit":
                edits.append(mode)
                if mode not in ("clear","path"): png(out/f"{n}-before.png")
                png(out/f"{n}-after.png")
        check(read(base/(case+".json"))==dict(last=n,run=run,reply=digest(out/f"{n}.json")),"Case index mismatch")
    expected.append(dict(op="stop"))
    check(len(list((out/"commands").glob("*.json")))==len(expected) and
          len(list(out.glob("[0-9]*.json")))==len(expected),"Additional observer commands")
    for n,cmd in enumerate(expected,1):
        check(read(out/f"{n}.json")["cmd"]==cmd==read(out/"commands"/f"{n}.json"),"Input protocol changed")
    trace,by_mode=groups(out,edits)
    check([e["message"] for e in events if e["type"]=="CHAT_SENT"]==[e["text"] for e in trace if e["type"]=="SEND"],
          "Outbound chat stream differs")
    if item["case"]=="single-input":
        input_cases(base,out,run,answers,by_mode)
    elif item["case"]=="single-attachment":
        attachment_case(base,out,run,item,answers,trace,by_mode,verify_static)
    elif item["case"]=="single-preview":
        check(all(answers[m]["entered"] for m in edits) and
              any(e["type"]=="PREVIEW" and e["text"]=="preview-"+run[-8:] for e in by_mode["control"]),
              "No positive live-preview control")
        for m in ("path","opaque"):
            check(not any(e["type"] in ("PREVIEW","SEND","COMMAND") for e in by_mode[m]) and
                  not frames(by_mode[m],0x10),"Unsubmitted draft was sent")
    else:
        raise ValueError("Unknown input case")

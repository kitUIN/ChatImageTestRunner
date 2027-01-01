"""Independent verification of sender identity, wrapped lines, avatar and real mouse hit regions."""
from pathlib import Path
from PIL import Image
from common import check,read
from session import events


def score(image,face,entry):
    x,y,scale=entry["faceLeft"],entry["faceTop"],entry["guiScale"]
    check(int(scale)==scale and 1<=scale<=8 and len(face["base"])==len(face["overlay"])==64,
          "missing calibrated head samples")
    scale=int(scale)
    count=0
    for i in range(64):
        pixel=image.getpixel(((x+i%8)*scale+scale//2,(y+i//8)*scale+scale//2))
        for layer in ("base","overlay"):
            value=face[layer][i]&0xffffffff
            if layer=="overlay" and value>>24<=240:continue
            if max(abs(((value>>(8*k))&255)-pixel[k]) for k in range(3))<10:
                count+=1
                break
    return count


def verify_heads(folder,s,group,cfg,srv,item,binding):
    control=group=="avatar-alone"
    check(s["matrix_binding"]==binding and s["deployment"]==group and s["session_id"]==folder.name and
          s["connection"]=="loopback" and len(set(s["players"].values()))==2 and
          s["driver_sha256"]==srv["heads"]["heads-control.jar" if control else "heads-visual.jar"],
          "wrong avatar control")
    if control:
        classes=(folder/"classes.log").read_text(encoding="utf8")
        check("] java.lang.Object source:" in classes and "] io.github.kituin.chatimage." not in classes and
              s["jar_sha256"] is None and s["server_sha256"] is None,"product present on target-only control")
    for role in "AB":
        raw=(folder/f"client-{role}.log").read_text(encoding="utf8",errors="replace")
        marker="CI_CHAT_HEADS "+srv["heads"]["chat_heads.jar"]+" B"
        check(raw.count(marker)==int(role=="B"),"wrong installed head target")
        rows=events(folder/f"events/{role}.jsonl")
        check(sum(e["type"]=="JOINED" and e["player"]==s["players"][role] for e in rows)==1,
              "wrong player identity")
        if control:
            mods={"standalone.jar":srv["heads"]["heads-control.jar"]}
            if role=="B":mods["chat_heads.jar"]=srv["heads"]["chat_heads.jar"]
            check(read(folder/(role+".json"))==dict(exitCode=0,mods=mods) and
                  raw.count(f"CHATIMAGE_RELEASE {folder.name} absent {cfg['mc']} {cfg['build']} {cfg['java']}")==1 and
                  sum(r["type"]=="TEXT_SENT" for r in rows)==sum(r["type"]=="TEXT_RECEIVED" for r in rows)==1 and
                  not any(r["type"] in ("GET","HELLO","WELCOME","PUT") for r in rows),"unexpected G2 player installation")
            with Image.open(folder/(role+"-world-1.png")) as image:image.verify()
    hud=folder/"hud/B"
    entries=events(hud/"heads.jsonl")
    records={e["action"]:e for e in entries}
    check(len(records)==len(entries),"duplicate avatar checkpoints")
    before,echo,after=[records["plain-"+k] for k in ("before","echo","continue")]
    check(before["binding"]==after["binding"] and before["binding"] and before["input"]=="ci-"+folder.name+"-B" and
          echo["occurrences"]==1 and after["input"]=="continue-B" and not after["single"] and
          any(m.get("owner")=="ChatImageA" and m.get("uuid")==s["players"]["A"] for m in after["messages"]),
          "wrong plain chat sender or re-editing failure")
    faces=read(hud/"face.json")
    results=[]
    for step in range(1,2 if control else 4):
        prefix="head-"+str(step)+"-"
        stages=["wide","narrow","avatar","adjacent","scrolled","avatar-scroll","restored"]
        wide,narrow,avatar,adjacent,scrolled,moved,restored=[records[prefix+k] for k in stages]
        check(narrow["width"]<wide["width"] and narrow["matchedHeader"]>wide["matchedHeader"]>=0 and
              narrow["matchingMessages"]==1,"missing wrapped long message")
        for stage in stages:
            entry=records[prefix+stage]
            check(entry["requests"]==0 and not entry["overImage"],"off-target request")
            with Image.open(hud/(prefix+stage+".png")) as frame:
                if stage in ("narrow","avatar","scrolled","avatar-scroll","restored"):
                    line=next(x for x in entry["lines"] if x["line"]==entry["senderLine"])
                    check(line.get("owner")=="ChatImageA" and line["uuid"]==entry["sender"]==s["players"]["A"] and
                          entry["senderLine"]==entry["matchedHeader"] and
                          score(frame.convert("RGB"),faces,entry)==entry["faceScore"]>=32,"avatar or line does not match")
        check(scrolled["scroll"]>0 and scrolled["faceTop"]-narrow["faceTop"]==9*scrolled["scroll"] and
              restored["scroll"]==0 and restored["faceTop"]==narrow["faceTop"] and
              narrow["faceLeft"]==scrolled["faceLeft"]==restored["faceLeft"],"avatar scroll offset")
        for point in (avatar,moved):
            check(point["faceLeft"]<=point["x"]<point["faceLeft"]+8 and
                  point["faceTop"]<=point["y"]<point["faceTop"]+8,"avatar pointer did not land")
        check(adjacent["x"]>adjacent["faceLeft"]+8 and adjacent["pointerStyle"]!="none","nearby text missed")
        if not control:
            trace=[r for r in rows if r["step"]==step]
            hover=[r for r in trace if r["type"]=="HOVER"]
            requests=[r for r in trace if r["type"]=="GET"]
            check(len(requests)==1 and len(hover)==2 and records[prefix+"verified"]["requests"]==1 and
                  restored["time"]<hover[0]["monotonic_ns"]<requests[0]["monotonic_ns"]<hover[1]["monotonic_ns"],
                  "avatar triggered a premature request or the image was requested twice")
        results.append(dict(step=step,score=avatar["faceScore"],row=avatar["senderLine"]))
    return dict(group=group,world=s["world"],verified=results)

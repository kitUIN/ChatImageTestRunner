"""Controller replay of native R02鈥揜07 from archived observations, independent of the worker verdict."""
from collections import Counter
from hashlib import md5, sha256
from pathlib import Path
from uuid import UUID
import json
import re

from PIL import Image
from common import check, digest, read
from frames import captures, verify_media
from network_evidence import one
from v2_events import REF, verify_piece
import session as mp
from recovery_native import contract


def sha(body):
    return sha256(body).hexdigest()


def offline_id(name):
    return UUID(bytes=md5(("OfflinePlayer:"+name).encode(),usedforsecurity=False).digest(),version=3).hex


def unique(pairs):
    result={}
    for k,v in pairs:
        check(k not in result,"duplicate JSON key")
        result[k]=v
    return result


def picture(path,expected=None):
    check(path.stat().st_size<=8*1024*1024 and (expected is None or digest(path)==expected),"invalid screenshot size or SHA")
    with Image.open(path) as shot:
        check(shot.format=="PNG" and shot.width>=320 and shot.height>=180 and shot.width*shot.height<=4096*2160 and
              shot.n_frames==1 and any(hi-lo>24 for lo,hi in shot.convert("RGB").getextrema()),"blank or invalid game frame")
        shot.load()


def timeline(folder,s,role,steps):
    raw=(folder/"events"/(role+".jsonl")).read_bytes()
    check(0<len(raw)<8*1024*1024 and raw.endswith(b"\n"),"missing or incomplete trace")
    rows=[json.loads(line,object_pairs_hook=unique) for line in raw.splitlines()]
    clock=step=-1
    generation=1
    for i,e in enumerate(rows,1):
        n,now=e["step"],e["monotonic_ns"]
        check(type(n) is int and step<=n<=steps+1 and type(now) is int and now>=clock and
              type(e["seq"]) is int and e["seq"]==i and e["endpoint"]==role and e["session_id"]==folder.name and
              e["case_id"]==("N01" if n==0 else "exit" if n==steps+1 else s["through"]),
              "wrong endpoint, case, event order or session")
        if role in ("A","B"):
            if n and e["type"]=="JOINED":
                generation+=1
            check(e["generation"]==generation,"wrong play connection generation")
        step,clock=n,now
    return rows


class Cursor:
    def __init__(self,rows):
        self.rows=list(rows)

    @property
    def next(self):
        return self.rows[0]["type"] if self.rows else None

    def take(self,kind,**fields):
        check(self.next==kind,f"expected {kind}, observed {self.next}")
        e=self.rows.pop(0)
        check(all(e.get(k)==value for k,value in fields.items()),f"{kind} does not match {','.join(fields)}")
        return e

    def finish(self):
        check(not self.rows,f"unexpected remaining event {self.next}")


def limits(cursor,raw=False):
    offer=cursor.take("HELLO")
    selected=cursor.take("WELCOME")
    check(0<=offer["features"]<=255 and not selected["features"]&~23 and not selected["features"]&~offer["features"]
          and (not raw or not offer["features"]&3) and 4096<=selected["max_chunk"]<=offer["max_chunk"]<=24576
          and 0<offer["max_file"]<=16<<20 and 0<selected["max_file"]<=16<<20
          and (selected["features"]&16 or selected["max_file"]<=offer["max_file"]),"invalid negotiated limits")
    return dict(selected,download=offer["max_file"] if selected["features"]&16 else selected["max_file"])


def transport(cur,nego,body,ids,*,ref=None,multi=False,cut=False):
    upload=ref is None
    first=cur.take("PUT" if upload else "GET")
    transfer=first["transfer_id"]
    check(re.fullmatch("[0-9a-f]{32}",transfer) and int(transfer,16) and transfer not in ids,"reused transfer")
    ids.add(transfer)
    meta=cur.take("ACCEPT" if upload else "META",transfer_id=transfer,start=0)
    file=first if upload else meta
    chunk=meta["chunk_size"]
    check(type(chunk) is int and 4096<=chunk<=nego["max_chunk"] and file["size"]==len(body)
          and 0<len(body)<=nego["max_file" if upload else "download"] and file["sha256"]==sha(body)
          and (upload or first["ref"]==meta["ref"]==ref),"invalid source, metadata or negotiated slice")
    count=(len(body)+chunk-1)//chunk
    check(not multi or count>1,"expected a chunked file")
    seen=set()
    ack=-1
    finished=None
    while cur.next in ("ACK","DATA","FIN","NACK"):
        frame=cur.take(cur.next,transfer_id=transfer)
        if frame["type"]=="ACK":
            nxt=frame["next"]
            check(type(nxt) is int and max(0,ack)<=nxt<=count and (upload or ack>=0 or nxt==0)
                  and set(range(nxt))<=seen,"early or invalid ACK")
            ack=nxt
        elif frame["type"]=="DATA":
            index=frame["index"]
            check(finished is None and index not in seen and (upload or ack>=0) and (not cut or index==0),
                  "duplicate, early or out-of-bounds DATA")
            verify_piece(frame,nego,body,chunk)
            seen.add(index)
        elif frame["type"]=="FIN":
            check(not cut and finished is None and len(seen)==count,"missing data before FIN or premature FIN")
            finished=frame["monotonic_ns"]
        else:
            missing=frame["missing"]
            check(1<=len(missing)<=32 and missing==sorted(set(missing)) and
                  all(type(idx) is int and max(0,ack)<=idx<count for idx in missing),"invalid NACK")
    if cut:
        stop=cur.take("DOWNLOAD_CUT",transfer_id=transfer,index=1)
        if ack==0:
            ack=cur.take("ACK",transfer_id=transfer,next=1)["next"]
        check(not upload and seen=={0} and count>=2 and ack==1 and finished is None,
              "download did not stop after the first acknowledged DATA")
    else:
        check(finished is not None,"missing FIN")
        stop=cur.take("STORED" if upload else "RECEIVED",transfer_id=transfer)
        if upload:
            check(REF.fullmatch(stop["ref"]) and stop["size"]==len(body) and stop["sha256"]==sha(body)
                  and stop["ttl_seconds"]==86400,"invalid publication")
    return stop,dict(transfer=transfer,chunks=len(seen),expected=count,duplicates=0,terminal=stop["type"],
                     terminalSeq=stop["seq"],finished=finished)


def discarded(cursor,ref):
    e=cursor.take("DISCARDED",ref=ref,samples=0,disk_delta=0)
    check(e.get("visible") is False and e.get("entry") is False and e.get("in_flight") is False and
          e.get("error") in ("NONE","NO_ATTACHMENT_CHANNEL","ATTACHMENT_UNAVAILABLE") and
          type(e["samples"]) is int and type(e["disk_delta"]) is int,
          "interrupted image, active request, unknown error or missing cache evidence")
    return e["error"]


def expiry(doc,run,refs,hashes):
    before,after=doc["before"],doc["after"]
    check(doc["run"]==run and doc["ttl"]==86400 and 0<=before<2**63-86400001 and after==before+86400001
          and len(doc["entries"])==len(set(refs))==len(set(hashes))==2,"wrong production TTL or sweep clock")
    for e,ref,body in zip(doc["entries"],refs,hashes):
        check(0<=e["created"]<=before and before-e["created"]<86400000<=after-e["created"] and
              e["absent"] is True and e["ref"]==ref and e["sha256"]==body,"wrong or unexpired attachment")


def replay_frames(folder,asset,manifest,body,first,back,completed,finished=None):
    report=verify_media(folder,assets=(asset,),manifest=manifest,sources={asset:body})
    rows=list(captures(folder).values())
    preview=report["assets"][asset]
    check(report["passed"] and preview["passed"] and rows[0]["hit_ns"]==first["monotonic_ns"] and
          rows[-1]["hit_ns"]==back["monotonic_ns"] and rows[-1]["time_ns"]<=completed["monotonic_ns"]
          and (finished is None or rows[0]["time_ns"]>=finished),"preview mismatch or outside transfer interval")
    if asset=="chunks.gif":
        check(preview["ordered_cycles"]>=2 and not preview["sampling_gaps"] and not preview["possible_stall"]
              and preview["longest_hold_ms"]<=1200,"incomplete GIF playback")
    return preview


def server(folder,group,case,item,cfg,srv,s,expected_mods,class_origins):
    raw=[]
    names=mp.LOCAL_PLAYERS
    both=sorted(names.values())
    old=None
    for part in (["first-",""] if case=="R05" else [""]):
        m=read(folder/(part+"server.json"))
        log=(folder/(part+"server.log")).read_text(encoding="utf8",errors="replace")
        raw.append(log)
        banner=("with Fabric Loader "+cfg["build"] if cfg["loader"]=="Fabric" else
                f"{cfg['loader']} mod loading, version {cfg['build']}, for MC {cfg['mc']}")
        check(m["id"]==item["id"] and m["mode"]==group and m["artifacts"]==expected_mods(item,srv,group)
              and m["provider"]==s["server_sha256"] and m["installation"]==srv["installation"]
              and m["listeners"]==[["127.0.0.1",m["port"]]] and m["port"]==s["port"] and 0<m["port"]<=65535
              and m["status"]["protocol"]==srv["protocol"] and m["status"]["name"]==srv["statusName"]
              and m["exit_code"]==0 and m["released"] is True and not m.get("forced") and
              all(re.fullmatch("[a-f0-9]{64}",m[k]) for k in ("saved","world"))
              and banner in log and "Stopping server" in log and "Saving worlds" in log and
              not any(text in log for text in ("Encountered an unexpected exception","/FATAL]","force exiting")),
              "wrong server, installation, listener or exit")
        classes=(folder/(part+"classes.log")).read_text(encoding="utf8")
        if case=="R04":
            check(not m["artifacts"] and m["provider"] is None and "io.github.kituin.chatimage." not in classes and
                  ("] java.lang.Object source:" in classes or srv["javaMajor"]==8 and "[Loaded java.lang.Object " in log),
                  "server was not empty")
        else:
            check(m["modSource"].replace("\\","/").endswith(f"/{folder.name}/server/mods/"+item["jars"][0]),
                  "wrong mod source")
            class_origins(classes,m["modSource"],srv["javaMajor"]==8)
        if case=="R06":
            check(m["expiry"]==cfg["recovery"]["expiry"],"unbound expiry observer")
        expected=([both,both,[names["A"]],both,both] if case=="R03" else
                  [both,both] if case=="R05" else [both,both,both])
        check([sorted(r[1]) for r in m["rosters"]]==expected,"wrong server roster transitions")
        lists=[]
        for line in log.splitlines():
            match=re.search(r"(?:There are |: )(\d+)(?: of a max of |/)\d+ players online: ?(.*)$",line)
            if match:
                players=sorted(match[2].strip().split(", ")) if match[2].strip() else []
                if len(players)==int(match[1]):
                    lists.append(players)
        observed=iter(lists)
        check(all(group in observed for group in expected),"no corresponding server list records")
        if old is None:
            check(m["world"]==s["world"],"initial world mismatch")
            old=m
        else:
            marker="ci"+folder.name[-8:]
            check(m["reopened"]==old["saved"] and m["marker"]==marker and
                  any(marker in line and "Recovery" in line and "37" in line for line in raw[0].splitlines()) and
                  any(marker in line and "Recovery" in line and "37" in line for line in log.splitlines()),
                  "server did not reopen the saved world")
    return m,"\n".join(raw)


def clients(folder,item,cfg,srv,s,case):
    mods={item["jars"][0]:item["jarHashes"][0],"observer.jar":srv["observer"]}
    if cfg["api"]:
        mods[cfg["api"]]=cfg["apiHash"]
    for role in "AB":
        client=read(folder/(role+".json"))
        log=(folder/f"client-{role}.log").read_text(encoding="utf8",errors="replace")
        check(client==dict(exitCode=0,mods=mods) and
              log.count(f"CHATIMAGE_RELEASE {folder.name} {s['jar_sha256']} {cfg['mc']} {cfg['build']} {cfg['java']}")==1,
              "client release, version or exit mismatch")
        n=2 if case=="R05" or case=="R03" and role=="B" else 1
        frames=list(folder.glob(role+"-world-*.png"))
        check({path.name for path in frames}=={f"{role}-world-{i}.png" for i in range(1,n+1)},
              "missing per-generation world framebuffer")
        for path in frames:
            picture(path)
        if role=="A" and case=="R04":
            check(sum("This server does not support ChatImage V2. Images were not sent." in line and
                      "[CHAT]" in line for line in log.splitlines())==1,"no unique unsupported-channel notification")


class Review:
    def __init__(self,folder,case,s,m):
        self.root,self.case,self.s,self.m=folder,case,s,m
        self.run=folder.name
        self.players=s["players"]
        self.steps={"R02":1,"R03":1,"R04":1,"R05":2,"R06":3,"R07":3}[case]
        self.events={r:timeline(folder,s,r,self.steps) for r in ("A","B","server","coordinator")}
        self.ids=set()
        self.refs=[]
        self.hashes=[]
        self.msg=[]
        self.limits={}
        self.textures=[]
        self.transfers=[]
        self.frames=[]
        self.control=Cursor(self.events["coordinator"])
        self.server=Cursor(self.events["server"])
        self.n=0
        self.asset="chunks.gif" if case in ("R02","R03","R05") else "chart.png"

    def block(self,role):
        return [e for e in self.events[role] if e["step"]==self.n]

    def gate(self,kind,**observed):
        return self.control.take(kind,step=self.n,observed=observed)["seq"]

    def roster(self,online,world):
        names=[self.players[r] for r in online]
        return self.server.take("ONLINE" if len(names)==2 else "OFFLINE",step=self.n,players=names,world=world)["seq"]

    def login(self):
        world=self.s["world"]
        self.server.take("LOADED",step=0,runtime_mc=self.s["runtime_mc"],jar_sha256=self.s["server_sha256"],
                         lease_id=self.s["lease_id"],node="local")
        self.server.take("READY",step=0,world=world)
        online=self.roster("AB",world)
        lengths={}
        for role,peer in ("AB","BA"):
            rows=self.block(role)
            lengths[role]=len(rows)
            c=Cursor(rows)
            c.take("LOADED",node="local",lease_id=self.s["lease_id"],jar_sha256=self.s["jar_sha256"],
                   runtime_mc=self.s["runtime_mc"])
            c.take("JOINED",world=world,player=self.players[role])
            if self.case!="R04":
                self.limits[role]=limits(c)
            sent=f"ci-{self.run}-{role}"
            incoming=f"ci-{self.run}-{peer}"
            self.msg.append((mp.LOCAL_PLAYERS[role],sent))
            for kind in (("TEXT_SENT","TEXT_RECEIVED") if c.next=="TEXT_SENT" else ("TEXT_RECEIVED","TEXT_SENT")):
                if kind=="TEXT_SENT":
                    c.take(kind,message=sent)
                else:
                    c.take(kind,message=incoming,**{"from":self.players[peer]})
            c.finish()
        self.gate("READY",server=online,**lengths)

    def join(self,role,c,barrier,raw=False):
        c.take("JOINED",barrier=barrier,player=self.players[role],world=self.s["world"],generation=2)
        self.limits[role]=limits(c,raw=raw)

    def raw(self,down):
        check(all(self.limits[r]["features"]&3 for r in "AB"),"missing compression baseline")
        down.take("RAW_LEAVE",barrier=self.gate("RAW_LEAVE"))
        left=down.take("OFFLINE")["seq"]
        offline=self.server.take("OFFLINE",step=1,players=[self.players["A"]],player=self.players["B"],world=self.s["world"])
        gate=self.gate("REJOIN",B=left,server=offline["seq"])
        down.take("RAW_ONLY",barrier=gate)
        self.join("B",down,gate,raw=True)
        self.roster("AB",self.s["world"])

    def source(self,role,index):
        folder=self.root/"sources"/role/str(index)
        doc=read(folder/"fixtures.json")
        body=(folder/"source.bin").read_bytes()
        spec=doc["files"][self.asset]
        check(doc["seed"]==self.s["seeds"][role] and doc["role"]==role and doc["case_id"]==self.case and
              doc["message"]==index and spec["size"]==len(body) and spec["sha256"]==sha(body),
              "source, release or fixture seed mismatch")
        return doc,body

    def publish(self,role,up,down,gate):
        receiver="B" if role=="A" else "A"
        _,body=self.source(role,self.n)
        digest=sha(body)
        check(digest not in self.hashes,"source reused")
        self.hashes.append(digest)
        up.take("BEGIN",barrier=gate)
        if self.case=="R04":
            ref=self.s["http"]
            check(re.fullmatch(r"http://127\.0\.0\.1:[1-9][0-9]{0,4}/"+self.run[-8:]+r"-chart\.png",ref) and
                  int(ref.split(":")[2].split("/")[0])<65536,"non-loopback fallback")
            http,=read(self.root/"http.json")
            check(http["path"]=="/"+self.run[-8:]+"-chart.png" and http["bytes"]==len(body),"wrong HTTP source")
            tx=dict(transport="http")
        else:
            stored,upload=transport(up,self.limits[role],body,self.ids,multi=self.asset=="chunks.gif")
            ref=stored["ref"]
            check(ref.endswith(Path(self.asset).suffix),"wrong extension")
            tx=dict(upload=upload)
        check(ref not in self.refs,"published reference reused")
        self.refs.append(ref)
        value=f"[[CICode,url={ref},name=Probe-{self.n}]]"
        self.msg.append((mp.LOCAL_PLAYERS[role],value))
        while up.next=="SUGGEST":
            up.take("SUGGEST",message=value)
        sent=up.take("CHAT_SENT",message=value)
        received=down.take("CHAT_RECEIVED",message=value,**{"from":self.players[role]})
        if self.case in ("R04","R06","R07"):
            self.gate("RECEIVE")
            down.take("COLD",ref=ref)
        moved={}
        if self.case!="R04":
            unlock=self.gate("MOVE",**{role:sent["seq"],receiver:received["seq"]})
            relocation=up.take("SOURCE_MOVED",barrier=unlock,original_missing=True,sha256=digest)
            moved[role]=relocation["seq"]
            check((self.root/"sources"/role/str(self.n)/"moved.bin").read_bytes()==body,"sender source not moved")
        tx.update(sender=role,receiver=receiver,step=self.n,asset=self.asset,ref=ref,sha256=digest,size=len(body))
        self.transfers.append(tx)
        return moved,tx

    def duplex(self):
        start=self.gate("DUAL")
        waiting={}
        for role in "AB":
            rows=self.block(role)
            begin=one(rows,"DUPLEX_BEGIN")
            hold=one(rows,"ACCEPT_HELD")
            release=one(rows,"UNLOCKED")
            check(begin["barrier"]==start and begin["file_name"]=="1.gif" and
                  one(rows,"BEGIN")["seq"]<begin["seq"]<release["seq"] and
                  one(rows,"ACCEPT")["seq"]<hold["seq"]<release["seq"]<min(e["seq"] for e in rows if e["type"]=="DATA") and
                  hold["transfer_id"]==release["transfer_id"]==one(rows,"PUT")["transfer_id"],
                  "duplex uploads did not coexist")
            waiting[role]=hold["seq"]
        gate=self.gate("UNLOCK",**waiting)
        uploads,downloads={},{}
        for role in "AB":
            rows=self.block(role)
            check(one(rows,"UNLOCKED")["barrier"]==gate,"incorrect ACCEPT release barrier")
            begin=one(rows,"PERMITTED")["seq"]
            incoming=one(rows,"CHAT_RECEIVED")
            check(incoming["seq"]<begin,"hover before chat")
            uploads[role]=Cursor(e for e in rows if e["seq"]<begin and e["type"] not in
                                 ("DUPLEX_BEGIN","ACCEPT_HELD","UNLOCKED","CHAT_RECEIVED"))
            downloads[role]=Cursor([incoming,*[e for e in rows if e["seq"]>=begin]])
        published=[]
        for sender,receiver in ("AB","BA"):
            published.append(self.publish(sender,uploads[sender],downloads[receiver],start))
            uploads[sender].finish()
        for moved,tx in published:
            self.preview(downloads[tx["receiver"]],"OPEN",self.n,tx,moved)
            downloads[tx["receiver"]].finish()

    def cache(self,down,ref,role,index,body):
        if self.case=="R07" and index==1:
            marker=(self.root/"blocked.bin").read_bytes()
            check(marker==self.run.encode() and not (self.root/"cache/B/1.bin").exists(),"invalid write fault")
            down.take("WRITE_RESTORED",marker=sha(marker),original=False)
            return
        if self.case=="R07" and index==3:
            down.take("EVICTED",ref=self.refs[1],retained=self.refs[0])
        extra=dict(files=2 if index==3 else 1) if self.case in ("R04","R06","R07") else {}
        down.take("CACHE",ref=ref,sha256=sha(body),**extra)
        check((self.root/"cache"/role/(str(index)+".bin")).read_bytes()==body,"downloaded cache does not match source")

    def preview(self,down,action,index,tx,observed):
        ref,receiver=tx["ref"],tx["receiver"]
        doc,body=self.source(tx["sender"],index)
        extra=dict(operation=action,ref=ref) if self.case in ("R04","R06","R07") else {}
        down.take("PERMITTED",barrier=self.gate(action,**observed),**extra)
        first=down.take("HOVER",ref=ref)
        if action=="EXPIRED":
            query=down.take("GET",ref=ref)["transfer_id"]
            check(re.fullmatch("[a-f0-9]{32}",query) and int(query,16) and query not in self.ids,"invalid expired request")
            self.ids.add(query)
            down.take("UNEXPECTED",transfer_id=query,frame=0x31,code=5)
            picture(self.root/"notices/B/expired.png",down.take("UNAVAILABLE",ref=ref)["sha256"])
            return
        finish=None
        if action=="OPEN" and self.case!="R04":
            cut=self.case=="R05" and self.n==1
            terminal,tx["download"]=transport(down,self.limits[receiver],body,self.ids,ref=ref,multi=self.asset=="chunks.gif",cut=cut)
            if cut:
                self.gate("RESTART",B=terminal["seq"])
                return
            finish=tx["download"]["finished"]
        back=down.take("HOVER",ref=ref)
        if action=="OPEN":
            self.cache(down,ref,receiver,index,body)
        if self.case in ("R02","R03","R05"):
            done=down.take("PREVIEW_DONE",ref=ref)
        else:
            done=down.take("PREVIEW",ref=ref)
            texture=done["texture"]
            check(isinstance(texture,str) and texture and
                  (texture==self.textures[0] if action=="HOT" else texture not in self.textures),
                  "unexpected texture binding")
            self.textures.append(texture)
        path=self.root/"frames"/receiver/(str(index) if action=="OPEN" else f"{action}-{index}")
        proof=replay_frames(path,self.asset,doc,body,first,back,done,finish)
        self.frames.append(dict(action=action,receiver=receiver,step=index,preview=proof))
        if action=="OPEN" and self.case!="R04":
            self.gate("DONE",**{receiver:done["seq"]})

    def restart(self,up,down):
        restored=self.server.take("RESTARTED",world=self.m["world"],marker=self.m["marker"],reopened=self.m["reopened"])
        gate=self.gate("REJOIN",A=up.take("OFFLINE")["seq"],B=down.take("OFFLINE")["seq"],server=restored["seq"])
        self.join("A",up,gate)
        self.join("B",down,gate)
        self.transfers[0]["interruptedCacheError"]=discarded(down,self.refs[0])
        check(not (self.root/"cache/B/1.bin").exists() and not list((self.root/"frames/B/1").glob("*")),
              "partial download rendered or cached")
        self.roster("AB",self.m["world"])

    def transfer(self):
        up,down=Cursor(self.block("A")),Cursor(self.block("B"))
        if self.case=="R03":
            self.raw(down)
        if self.case=="R07" and self.n==1:
            fault=down.take("WRITE_BLOCKED",memory=0,texture=0,marker=sha(self.run.encode()))
            check(fault["disk"]>0,"disk cache not enabled")
        observed,tx=self.publish("A",up,down,self.gate("SEND"))
        if self.case=="R06" and self.n==2:
            self.gate("EXPIRE")
            expiry(read(self.root/"expiry.json"),self.run,self.refs,self.hashes)
            self.preview(down,"HOT",1,self.transfers[0],{})
            self.preview(down,"EXPIRED",2,tx,{})
        else:
            self.preview(down,"OPEN",self.n,tx,observed)
        if self.case=="R05" and self.n==1:
            self.restart(up,down)
        if self.case=="R04":
            self.gate("LOCAL")
            local=up.take("LOCAL_SUBMIT",sha256=self.hashes[0],bytes=tx["size"])
            check(local["length"]>0,"empty draft")
            notice=up.take("LOCAL_REFUSED",length=local["length"]+1)
            picture(self.root/"notices/A/notice.png",notice["sha256"])
        if self.case=="R07" and self.n==3:
            self.preview(down,"HOT",1,self.transfers[0],{})
            self.preview(down,"RESTORE",2,self.transfers[1],{})
        up.finish()
        down.finish()

    def review(self,raw):
        self.login()
        for self.n in range(1,self.steps+1):
            if self.case=="R02":
                self.duplex()
            else:
                self.transfer()
        self.n+=1
        stop=self.gate("STOP_CLIENTS")
        exits={}
        for role in "AB":
            c=Cursor(self.block(role))
            exits[role]=c.take("EXIT",exit_code=0,released=True,barrier=stop)["seq"]
            c.finish()
        self.server.take("EXIT",step=self.n,exit_code=0,released=True,barrier=self.gate("STOP_SERVER",**exits))
        self.control.finish()
        self.server.finish()
        observed=[]
        for line in raw.splitlines():
            match=re.search(r"<([A-Za-z0-9_]+)> (.+)$",line)
            if match and match[1] in mp.LOCAL_PLAYERS.values():
                observed.append((match[1],match[2]))
        check(Counter(observed)==Counter(self.msg),"server did not see the exact synthetic chat set")
        return dict(case=self.case,session=self.run,transfers=self.transfers,frames=self.frames,
                    roster=self.m["rosters"],replayed=True)


def verify(folder,group,case,item,cfg,srv,binding,expected_mods,class_origins):
    check(contract(item,cfg,srv,binding)==[(group,case)],"wrong session topology")
    s=read(folder/"session.json")
    expected=dict(plan_id=binding["itemHash"],task_id=item["id"]+"-"+group+"-"+case,session_id=folder.name,
                  matrix_binding=binding,attempt=1,placement="local",connection="loopback",authentication="offline",
                  roles=dict.fromkeys(("A","B","server"),"local"),deployment=group,through=case,branch=cfg["loader"],
                  loader_version=cfg["build"],runtime_mc=cfg["mc"],driver_sha256=srv["observer"],
                  jar_sha256=item["jarHashes"][0],server_sha256=None if case=="R04" else item["jarHashes"][0],
                  players={r:offline_id(name) for r,name in mp.LOCAL_PLAYERS.items()})
    check(all(s.get(k)==v for k,v in expected.items()) and set(s["seeds"])=={"A","B"} and
          all(re.fullmatch("[a-f0-9]{32}",v) for v in [s["lease_id"],*s["seeds"].values()]) and
          len(set(s["seeds"].values()))==2,"wrong client or lease binding")
    m,raw=server(folder,group,case,item,cfg,srv,s,expected_mods,class_origins)
    clients(folder,item,cfg,srv,s,case)
    report=Review(folder,case,s,m).review(raw)
    return json.loads(json.dumps(report)),dict(through=case,world=s["world"],port=m["port"],exitCode=0,
                                               released=True,transfers=report["transfers"])

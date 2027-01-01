"""Scoped launcher and replay for fresh 26.3+ loopback test servers with a two-player whitelist."""
from pathlib import Path
from uuid import UUID
import hashlib
import json
import re
import sys
import zipfile

sys.path.insert(0,str(Path(__file__).resolve().parent))
from common import check,read
import session as mp

CLIENTS={"V28":("26.3","Fabric","0.20.1"),"V58":("26.3","NeoForge","26.3.0.119"),
         "V29":("26.4","Fabric","0.20.1"),"V30":("26.4.1","Fabric","0.20.1")}
NETWORK=("network","network-full","R02","R03","R04","R05","R06","R07")
SESSION=r"[0-9]{8}-[0-9]{6}-[a-f0-9]{8}"
# Only a console response with exactly these two entries may establish server-side loading.
LIST=r"There are 2 whitelisted player(?:\(s\)|s): ([A-Za-z0-9_]{1,16}), ([A-Za-z0-9_]{1,16})[ \t\r]*$"


def players(item):
    client=item["client"]
    check(item["layer"]=="L4" and not item["controls"] and client in CLIENTS and
          (item["minecraft"],item["clientLoader"],item["clientBuild"])==CLIENTS[client] and
          item["id"]==f"{item['planId']}.{item['case']}.{client}","invalid scoped client")
    if item["kind"]=="plugin":
        check(item["case"]=="K16" and item["deployment"]=="plugin" and item["planId"]=="P30" and
              item["minecraft"]=="26.3" and (item["server"],item["build"])==("Paper","#278"),
              "unsupported whitelist plugin target")
        prefix="CIFP30" if client=="V28" else "ChatImage"
    else:
        check(item["kind"]=="native" and item["case"] in NETWORK and item["deployment"]=="mod" and
              item["planId"]==client and item["server"]==item["clientLoader"] and item["build"]==item["clientBuild"],
              "unsupported whitelist native target")
        prefix="ChatImage"
    return {role:prefix+role for role in "AB"}


def offline_uuid(name):
    # Java UUID.nameUUIDFromBytes, as used by Minecraft's offline player identity.
    raw=hashlib.md5(("OfflinePlayer:"+name).encode("utf8"),usedforsecurity=False).digest()
    return UUID(bytes=raw,version=3)


def roster(names):
    return [dict(uuid=str(offline_uuid(name)),name=name) for name in names.values()]


def check_scope(root,folder,binding,names):
    check(root==Path.cwd() and root.resolve()==root and folder.parent==root/"s" and
          folder.is_dir() and folder.resolve()==folder and re.fullmatch(SESSION,folder.name) and
          re.fullmatch("[a-f0-9]{32}",binding["challenge"]) and
          (root/"local-permission").read_text(encoding="ascii")==binding["challenge"] and
          mp.LOCAL_PLAYERS==names,"invalid or unauthorised isolated test session")


def check_file(path):
    check(path.is_file() and not path.is_symlink() and path.resolve()==path and path.stat().st_size<=65536,
          "unexpected server test file")


def check_properties(directory,port,initial=False):
    path=directory/"server.properties"
    check_file(path)
    fields={}
    for raw in path.read_text(encoding="latin1").splitlines():
        if not raw.strip() or raw.lstrip().startswith(("#","!")):
            continue
        key,sep,value=raw.partition("=")
        if key not in ("server-ip","server-port","online-mode","enable-query","enable-rcon","white-list"):
            continue
        check(sep and key not in fields,"ambiguous loopback server configuration")
        fields[key]=value
    expected={"server-ip":"127.0.0.1","server-port":str(port),"online-mode":"false","enable-query":"false",
              "enable-rcon":"false"}
    if not initial:
        expected["white-list"]="true"
    check(type(port) is int and 1<=port<=65535 and fields==expected,"not the fresh loopback-only server")


def initialize(directory,port,names):
    check_properties(directory,port,initial=True)
    # Never merge with, replace or disable an existing whitelist. The caller has
    # checked that this directory did not exist before the server was staged.
    path=directory/"whitelist.json"
    with path.open("x",encoding="ascii") as stream:
        json.dump(roster(names),stream,ensure_ascii=True,sort_keys=True)
    with (directory/"server.properties").open("ab") as stream:
        stream.write(b"\nwhite-list=true\n")


def verify_disk(directory,port,names):
    check_properties(directory,port)
    path=directory/"whitelist.json"
    check_file(path)
    observed=read(path)
    check(isinstance(observed,list) and len(observed)==2 and
          sorted(observed,key=lambda e:e["name"])==roster(names),"wrong test whitelist on disk")


def validate_response(result,names):
    check(sorted(result)==sorted(names.values()),"dedicated server loaded an unexpected whitelist")


def server_factory(base,plugin,root,item,binding):
    names=players(item)

    class PairServer(base):
        def __init__(self,*args):
            folder=args[1] if plugin else args[0]
            check_scope(root,folder,binding,names)
            directory=folder/"server"
            check(not directory.exists() and not directory.is_symlink(),"refusing to reuse a server directory")
            super().__init__(*args)
            check(self.w==directory and self.w.resolve()==directory,"wrong test instance")
            initialize(self.w,self.port,names)

        def start(self):
            check_scope(root,self.w.parent,binding,names)
            verify_disk(self.w,self.port,names)
            super().start()
            verify_disk(self.w,self.port,names)
            # The K16 launcher records psutil pairs as tuples. Native stores lists.
            check([list(pair) for pair in self.result["listeners"]]==[["127.0.0.1",self.port]],
                  "unexpected server listener")
            offset=self.console.stat().st_size
            self.send("whitelist list")
            response=self.wait(LIST,20,offset)
            validate_response(response.groups(),names)
            self.result["testWhitelist"]=dict(entries=roster(names),run=self.w.parent.name,
                challenge=binding["challenge"],listed=sorted(response.groups()),enabled=True)
            self.save()

    return PairServer


def verify_proof(item,binding,session,server,raw,run):
    names=players(item)
    check(re.fullmatch(SESSION,run) and session["session_id"]==run and session["matrix_binding"]==binding and
          session["authentication"]=="offline" and session["placement"]=="local" and
          session["connection"]=="loopback" and session["players"]=={r:offline_uuid(n).hex for r,n in names.items()}
          and server["listeners"]==[["127.0.0.1",session["port"]]] and server["port"]==session["port"] and
          server["testWhitelist"]==dict(entries=roster(names),run=run,challenge=binding["challenge"],
              listed=sorted(names.values()),enabled=True),"wrong session, identities or whitelist proof")
    matches=re.findall(LIST,raw,flags=re.MULTILINE)
    check(len(matches)==1,"expected one independent whitelist response per server boot")
    validate_response(matches[0],names)


def verify_sessions(item,binding,runs,load):
    count=2 if item["case"] in ("K16","network-full") else 1
    check(len(set(runs))==len(runs)==count and binding["id"]==item["id"],"missing or repeated session")
    for run in runs:
        check(re.fullmatch(SESSION,run),"invalid whitelist evidence path")
        prefix=f"s/{run}/"
        session=json.loads(load(prefix+"session.json"))
        for part in (("first-","") if item["case"]=="R05" else ("",)):
            server=json.loads(load(prefix+part+"server.json"))
            raw=load(prefix+part+"server.log").decode("utf8",errors="replace")
            verify_proof(item,binding,session,server,raw,run)


def session_ids(receipt,item):
    ids=[]
    for name in (("verified-N05","verified-R01") if item["case"]=="K16" else
                 ("verified-N06","verified-R01") if item["case"]=="network-full" else (item["checks"][0],)):
        path=receipt["evidence"][name]["file"]
        check(re.fullmatch("s/"+SESSION+r"/verified\.json",path),"wrong session proof index")
        ids.append(path.split("/")[1])
    return ids


def replay(archive):
    item=read(Path.cwd()/"item.json")
    players(item)
    # Always run the unchanged full raw transfer and framebuffer replay first.
    if item["kind"]=="plugin":
        from replay import replay as original
    else:
        from mod_network import replay as original
    original(archive)
    with zipfile.ZipFile(archive) as z:
        receipt=json.loads(z.read("receipt.json"))
        verify_sessions(item,receipt["binding"],session_ids(receipt,item),z.read)


def execute(path):
    root=Path.cwd()
    check(path.resolve()==root/"request.json" and root.resolve()==root,"wrong roster request location")
    request=read(path)
    item,binding=request["item"],request["binding"]
    players(item)
    check(binding["id"]==item["id"],"wrong item binding")
    plugin=item["kind"]=="plugin"
    # A new interpreter owns each lease. Substitute only the server factory and
    # keep every existing startup, payload, frame, exit and receipt assertion.
    if plugin:
        import driver as original
        module,key=original.server,"PluginServer"
    else:
        import mod_network as original
        module,key=original,"RealServer"
    cls=getattr(module,key)
    setattr(module,key,server_factory(cls,plugin,root,item,binding))
    try:
        original.execute(path)
    finally:
        setattr(module,key,cls)
    if request["probe"] is None:
        receipt=read(root/"receipt.json")
        verify_sessions(item,binding,session_ids(receipt,item),lambda p:(root/p).read_bytes())


if __name__=="__main__":
    target=Path(sys.argv[1])
    (replay if target.suffix==".zip" else execute)(target)

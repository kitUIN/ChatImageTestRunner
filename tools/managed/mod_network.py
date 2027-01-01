"""Managed real-client native and hybrid sessions, with independent controller replay."""
from collections import Counter
from pathlib import Path
import json
import io
import os
import re
import secrets
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
from urllib.parse import unquote
from uuid import UUID
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from PIL import Image
import psutil
from common import check, digest, read, write
from driver import arguments, check_java_version, java_home
import network_evidence as ne
import session as mp
import recovery_native as recovery
from server import PluginServer, getport, checkport
from status import query, number, varint

WARNING = "ChatImage mod is already loaded. Disabling the Bukkit plugin"
TYPES = ("io.github.kituin.chatimage.ChatImage", "io.github.kituin.chatimage.network.ChatImagePacket")
HY = "4701a3d92235f7c917e244fdd83e5c8ec9c17b2fb7b2357551d69e12359d143c"
TRACE = "264660ac66f20cccc2409933586a59973d5fc8a5ca4f3df5b65099f3a2bd203f"


def contract(item, cfg, srv, binding):
    check(srv["itemHash"] == binding["itemHash"] and item["id"] == binding["id"] and item["layer"] == "L4" and
          item["client"] == cfg["client"] and item["clientLoader"] == cfg["loader"] and
          item["clientBuild"] == cfg["build"] and item["minecraft"] == cfg["mc"] and
          cfg["loader"].lower() == srv["loader"] and cfg["build"] == srv["loaderVersion"],
          "network client, lease or embedded server loader mismatch")
    hybrid = item["kind"] == "hybrid"
    check(item["kind"] in ("native", "hybrid") and len(item["jars"]) == len(item["jarHashes"]) and
          (not hybrid or (srv["files"]["HyObserver.jar"] == HY and srv["trace"] == TRACE and srv["header"])),
          "invalid network installation")
    cases = ["N01", "N02", "N03", "N04", "N05"]
    if item["case"]=="K02":
        check(not hybrid and item["clientTarget"]=="Chat Heads 0.15.9" and item["controls"]==["G1","G2","G3"]
              and item["checks"]==["K02",*cases[:4]] and len(srv["heads"])==3,"wrong head controls")
        return [("mod","N04"),("avatar-alone","N01"),("avatar","N04")]
    if item["case"]=="K04":
        style=srv["style"]
        check(not hybrid and item["controls"]==["G1","G2","G3"] and item["checks"]==["K04",*cases[:4]]
            and item["deployment"]=="mod-addon" and style["target"]==item["serverTarget"] and style["mc"]==cfg["mc"],
            "wrong Styled Chat controls")
        return [("mod","N04"),("style-alone","style"),("styled","N04"),("style-images","style")]
    if item["case"]=="K03":
        ncr=srv["ncr"]
        check(not hybrid and item["controls"]==["G1","G2","G3"] and item["checks"]==["K03",*cases,"R01"]
              and ncr["target"]==item["serverTarget"] and ncr["mc"]==cfg["mc"] and
              ncr["loader"]==cfg["loader"] and ncr["build"]==cfg["build"] and item["deployment"]=="mod-addon",
              "wrong No Chat Reports topology")
        return [("mod","N05"),("mod","R01"),("standalone","N01"),("combined","N05"),("combined","R01")]
    if item["case"] == "network":
        check(not item["controls"] and item["deployment"] == "mod" and item["checks"] == cases and
              len(item["jars"]) == 1, "wrong native or hybrid baseline contract")
        return [("mod", "N05")]
    if item["case"] in recovery.CASES:
        return recovery.contract(item,cfg,srv,binding)
    if item["case"] == "network-full":
        check(not hybrid and not srv["header"] and not item["controls"] and item["deployment"] == "mod" and
              item["planId"] == item["client"] and item["id"] == f"{item['planId']}.network-full.{item['client']}" and
              item["server"] == cfg["loader"] and item["build"] == cfg["build"] and
              item["checks"] == [*cases, "N06", "R01"] and len(item["jars"]) == 1 and
              item["jars"][0].endswith("+" + srv["loader"] + ".jar"), "wrong extended native contract")
        return [("mod", "N06"), ("mod", "R01")]
    check(hybrid and len(item["jars"]) == 2, "missing exact hybrid products")
    if item["case"] == "K16":
        check(not item["controls"] and item["deployment"] == "plugin" and
              item["checks"] == ["K16", *cases, "R01"] and item["jars"][0].endswith("+bukkit.jar"),
              "wrong plugin-only transfer contract")
        return [("plugin", "N05"), ("plugin", "R01")]
    check(item["case"] == "K18" and item["controls"] == ["mod", "dual"] and item["deployment"] == "dual"
          and item["checks"] == ["K18", "S01", *cases[:4]] and item["jars"][1].endswith("+bukkit.jar"),
          "wrong arbitration controls")
    return [("mod", "N04"), ("dual", "N04")]


def expected_mods(item, srv, mode):
    products = dict(zip(item["jars"], item["jarHashes"]))
    files = {}
    if mode in ("mod", "dual", "combined", "styled", "style-images","avatar"):
        files["mods/" + item["jars"][0]] = item["jarHashes"][0]
        if "fabric-api.jar" in srv["files"]:
            files["mods/fabric-api.jar"] = srv["files"]["fabric-api.jar"]
    if mode in ("plugin", "dual"):
        name, sha = next((k, v) for k, v in products.items() if k.endswith("+bukkit.jar"))
        files["plugins/" + name] = sha
    if item["kind"] == "hybrid":
        files["plugins/HyObserver.jar"] = HY
        files["plugins/CIPlayerTrace.jar"] = TRACE
    if mode in ("standalone","combined"):
        files["mods/"+srv["ncr"]["file"]]=srv["ncr"]["addon"]
    if mode in ("styled","style-images","style-alone"):
        files["mods/"+srv["style"]["file"]]=srv["style"]["addon"]
        files["mods/fabric-api.jar"]=srv["files"]["fabric-api.jar"]
    return files


def check_provider(raw, srv, mode):
    check(srv["header"] in raw, "wrong hybrid core banner")
    check(raw.count(WARNING) == int(mode == "dual"), "missing or duplicate automatic deactivation")
    events = []
    for line in raw.splitlines():
        if "HYEVIDENCE stage=" in line:
            check("[HyObserver]" in line or "[HyObserver/]" in line, "wrong channel observer")
            events.append(line.split("HYEVIDENCE stage=", 1)[1].strip())
    query_events = [e for e in events if e.startswith("QUERY ")]
    stops = [e for e in events if e.startswith("OBSERVER_STOP ")]
    check(len(query_events) == 2 and len(stops) == 1 and events[-1] == stops[0], "missing hybrid channel checkpoints")
    state = "missing" if mode == "mod" else srv["release"] + "/false"

    def expected(stage, enabled):
        values = (srv["release"] + "/true", "1", "true") if enabled else (state, "0", "false")
        return (f"{stage} plugin={values[0]} mod={'false' if mode == 'plugin' else 'true'} "
                f"ownIn={values[1]} ownOut={values[2]} allIn={values[1]} allOut={values[2]} "
                "TrChat=missing PlaceholderAPI=missing")

    check(query_events == [expected("QUERY", mode == "plugin")] * 2 and
          stops == [expected("OBSERVER_STOP", False)], "provider or channel registration leaked")
    if mode == "plugin":
        check(events == [expected("OBSERVER_START", False), expected("PLUGIN_ENABLE", True),
                         *query_events, expected("PLUGIN_PRE_DISABLE", True), *stops],
              "wrong registration or unregistration lifecycle")
    else:
        check(not any(" ownIn=1 " in e or " ownOut=true " in e or " allOut=true " in e for e in events),
              "Bukkit provider active in mod mode")


def class_origins(raw, expected, legacy):
    observed = set()
    for name in TYPES:
        if legacy:
            check(f"[Loaded {name} from modjar://chatimage]" in raw, "wrong legacy Forge class owner")
        else:
            sources = [line.split(" source: ", 1)[1] for line in raw.splitlines() if "] " + name + " source: " in line]
            check(sources, "missing mod or packet registration class")
            for source in sources:
                path = re.sub(r"^(union|file):/+", "", unquote(source).replace("\\", "/"))
                path = re.sub(r"#\d+!/$", "", path)
                check(path.lower() == str(expected).replace("\\", "/").lstrip("/").lower(), "wrong mod class owner")
        observed.add(name)
    return sorted(observed)


def server_args(srv, mc):
    if srv["header"]:
        return ["-jar", "server.jar", "nogui"]
    files, loader, version = srv["files"], srv["loader"], srv["loaderVersion"]
    if loader == "fabric":
        if "fabric-server-launch.jar" in files:
            return ["-jar", "fabric-server-launch.jar", "nogui"]
        check("libraries/fabric-loader-" + version + ".jar" in files, "missing Fabric loader")
        return ["-cp", "libraries/*;server.jar", "net.fabricmc.loader.impl.launch.knot.KnotServer", "nogui"]
    if srv["javaMajor"] == 8:
        return ["-jar", f"forge-{mc}-{version}.jar", "nogui"]
    path = (f"libraries/net/minecraftforge/forge/{mc}-{version}/win_args.txt" if loader == "forge"
            else f"libraries/net/neoforged/neoforge/{version}/win_args.txt")
    check(path in files, "missing bootstrap arguments")
    return ["@" + path, "nogui"]


class RealServer(PluginServer):
    """Only console, ownership and roster methods are shared with the Bukkit controller."""
    def __init__(self, folder, item, srv, mode):
        self.item, self.srv, self.mode = item, srv, mode
        self.w = w = folder / "server"
        self.console, self.path, self.proc = folder / "server.log", folder / "server.json", None
        self.port = getport()
        self.jar = None if mode in ("standalone","style-alone","avatar-alone","empty") else item["jarHashes"][0]
        base = Path.cwd() / "env"
        for name in ["mods", "tmp", "plugins/bStats"]:
            (w / name).mkdir(exist_ok=True, parents=True)
        self.mods = expected_mods(item, srv, mode)
        for name, sha in srv["files"].items():
            if name in ("HyObserver.jar", "fabric-api.jar"):
                continue
            dest = w / name
            check(dest.resolve().is_relative_to(w.resolve()), "invalid server file")
            dest.parent.mkdir(exist_ok=True, parents=True)
            shutil.copyfile(base / "server" / name, dest)
            check(digest(dest) == sha, "server runtime changed")
        for name, sha in self.mods.items():
            short = Path(name).name
            addon=srv.get("ncr") or srv.get("style")
            source = (base / "addon" / short if addon and short==addon["file"] else
                      base / "server" / short if short in ("HyObserver.jar", "fabric-api.jar") else
                      base / short if short == "CIPlayerTrace.jar" else base / "mods" / short)
            shutil.copyfile(source, w / name)
            check(digest(w / name) == sha, "wrong server deployment")
        (w / "plugins/bStats/config.yml").write_text("enabled: false\n", encoding="ascii")
        (w / "bukkit.yml").write_text("settings:\n  connection-throttle: -1\n", encoding="ascii")
        (w / "server.properties").write_text(
            f"server-ip=127.0.0.1\nserver-port={self.port}\nonline-mode=false\nenable-rcon=false\nenable-query=false\n"
            "enable-jmx-monitoring=false\nmanagement-server-enabled=false\nview-distance=3\nsimulation-distance=3\n"
            "max-players=4\ndifficulty=peaceful\nallow-flight=true\nlevel-name=world\nlevel-seed=712504\n"
            "generate-structures=false\nspawn-protection=0\n", encoding="ascii")
        self.result = dict(id=item["id"], mode=mode, port=self.port, provider=self.jar, artifacts=self.mods,
                           installation=srv["installation"], rosters=[])
        if mode in ("styled","style-images","style-alone"):
            from styled_chat import style_config
            config=style_config(item["planId"],mode)
            (w/"config").mkdir()
            write(w/"config/styled-chat.json",config)
            self.result["styleInput"]=config
        if mode in ("standalone","combined"):
            self.ncr_config=w/"config"/("NoChatReports.json" if item["planId"]=="V35" else "NoChatReports/NCR-Common.json")
            self.ncr_config.parent.mkdir(parents=True,exist_ok=True)
            check(item["planId"] not in ("V04","V37"),"NCR requires the client component in this original profile")
            config=dict(convertToGameMessage=True)
            if item["planId"]=="V35":
                config.update(enableMod=True)
            else:
                config.update(addQueryData=True)
            write(self.ncr_config,config)
            self.result["ncrInput"]=config
        self.save()

    def start(self):
        w, srv, m = self.w, self.srv, self.result
        check(checkport(self.port) and (Path.cwd() / "local-permission").is_file(), "port or permission unavailable")
        (w / "eula.txt").write_text("# Temporary local server authorization\neula=true\n", encoding="ascii")
        cmd = [java_home("server-jdk") / "bin/java.exe", "-Xmx1536m", "-XX:ActiveProcessorCount=3",
               "-Djava.io.tmpdir=tmp", "-Duser.home=" + str(w), "-Dfile.encoding=UTF-8", "-Duser.language=en",
               "-Dlog4j2.formatMsgNoLookups=true", "-Dterminal.ansi=false", "-Dterminal.jline=false",
               "-Djava.net.preferIPv4Stack=true", "-Djava.awt.headless=true"]
        if self.item["kind"] == "native":
            cmd.append("-verbose:class" if srv["javaMajor"] == 8 else "-Xlog:class+load=info:file=classes.log")
        if self.item["case"]=="R06":
            expiry = Path.cwd()/"env/expiry.jar"
            recovery.check_expiry(expiry, read(Path.cwd()/"env/client.json"))
            run = w.parent.name
            with (w/"ci-expiry-enabled").open("x",encoding="ascii") as marker:
                marker.write(run)
            cmd.append("-javaagent:"+str(expiry)+"="+run)
            m["expiry"] = digest(expiry)
        cmd.extend(server_args(srv, self.item["minecraft"]))
        with self.console.open("wb") as output:
            self.proc = subprocess.Popen(cmd, cwd=w, stdin=subprocess.PIPE, stdout=output, stderr=subprocess.STDOUT,
                                         creationflags=subprocess.CREATE_NO_WINDOW)
        self.wait(r"Done \([\d.,]+s\)!", 300)
        m["listeners"] = [[s.laddr.ip, s.laddr.port] for s in psutil.Process(self.proc.pid).net_connections(kind="tcp")
                          if s.status == "LISTEN"]
        check(m["listeners"] == [["127.0.0.1", self.port]], "wrong dedicated server listener")
        self.send("list")
        self.wait("There are 0 of a max of ", 30)
        m["status"] = query(self.port)
        if self.mode in ("styled","style-images","style-alone"):
            pos=self.console.stat().st_size
            self.send("styledchat reload")
            self.wait("Reloaded config|Config reloaded",30,pos)
        if self.srv.get("ncr"):
            m["preventsChatReports"]=query_reports(self.port,srv["protocol"])
        check(m["status"] == dict(name=srv["statusName"], protocol=srv["protocol"]) or
              (m["status"]["name"], m["status"]["protocol"]) == (srv["statusName"], srv["protocol"]),
              "wrong server version")
        pos = self.console.stat().st_size
        self.send("save-all flush")
        self.wait("Saved the game|Saved the world", 45, pos)
        if srv["header"]:
            self.world = str(UUID(bytes=(w / "world/uid.dat").read_bytes()))
        else:
            self.world = digest(w / "world/level.dat")
        m["world"] = self.world
        self.save()

    def checkpoint(self, phase):
        if self.srv["header"]:
            pos = self.console.stat().st_size
            self.send("hycheck")
            self.wait("HYEVIDENCE stage=QUERY ", 20, pos)
            self.channel_users(phase)
        else:
            self.players(list(mp.LOCAL_PLAYERS.values()), 30, self.check)

    def finalize(self):
        super().finish()
        if not self.proc or self.proc.returncode != 0:
            return
        actual = {f.relative_to(self.w).as_posix(): digest(f) for sub in ("plugins", "mods")
                  for f in (self.w / sub).glob("*.jar")}
        check(actual == self.mods, "server deployment changed")
        if not self.srv["header"]:
            old = self.srv["javaMajor"] == 8
            lines = (self.console if old else self.w / "classes.log").read_text(encoding="utf8", errors="replace")
            relevant = "\n".join(line for line in lines.splitlines() if any(name in line for name in TYPES)
                or "nochatreports" in line.lower() or "] java.lang.Object source:" in line)
            (self.path.parent / "classes.log").write_text(relevant, encoding="utf8")
            if self.mode not in ("standalone","style-alone","avatar-alone","empty"):
                self.result["modSource"] = str(self.w / "mods" / self.item["jars"][0])
                class_origins(relevant, self.result["modSource"], old)
            if self.mode in ("standalone","combined"):
                self.result["ncrConfig"]=read(self.ncr_config)
            if self.mode in ("styled","style-images","style-alone"):
                self.result["styleConfig"]=read(self.w/"config/styled-chat.json")
        self.result["saved"] = digest(self.w / "world/level.dat")
        self.save()


def query_reports(port,protocol):
    host=b"127.0.0.1"
    hello=b"\0"+varint(protocol)+varint(len(host))+host+struct.pack(">HB",port,1)
    with socket.create_connection(("127.0.0.1",port),timeout=8) as sock:
        sock.sendall(varint(len(hello))+hello+b"\1\0")
        with sock.makefile("rb") as stream:
            size=number(stream)
            check(1<size<=1048576,"invalid status length")
            packet=io.BytesIO(stream.read(size))
            check(number(packet)==0,"wrong status packet")
            length=number(packet)
            body=packet.read()
            check(len(body)==length and packet.tell()==size,"incomplete status")
            result=json.loads(body)
            check(result["version"]["protocol"]==protocol,"wrong report status version")
            value=result.get("preventsChatReports")
            return value if type(value) is bool else None


class Standalone(mp.Player):
    def __init__(self,role,session,port,task,home,driver,args,evidence):
        self.role=role
        self.seq=0
        identity=session["session_id"]
        self.out=Path.cwd()/"signals"/role/identity
        (self.out/"commands").mkdir(parents=True)
        self.trace=self.out/"events.jsonl"
        self.game=Path.cwd()/"client-runs"/identity/role/"run"
        (self.game/"tmp").mkdir(parents=True)
        (self.game/"mods").mkdir()
        shutil.copyfile(driver,self.game/"mods/standalone.jar")
        if task.get("api"):
            shutil.copyfile(task["api"],self.game/"mods"/task["api"].name)
        (self.game/"options.txt").write_text("onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\n"
            "simulationDistance:5\nguiScale:2\nmaxFps:40\nsoundCategory_master:0.0\nskipMultiplayerWarning:true\n",encoding="ascii")
        address=f"127.0.0.1:{port}"
        cmd=mp.game_command(home,args,self.game,identity,mp.LOCAL_PLAYERS[role])
        cmd.extend(["--server","127.0.0.1","--port",str(port)] if task["legacy"] else ["--quickPlayMultiplayer",address])
        environment=dict(os.environ,JAVA_HOME=str(home),CHATIMAGE_ROLE="network-"+role,CHATIMAGE_EVIDENCE=str(self.out),
            CHATIMAGE_WORLD=session["world"],CHATIMAGE_JOIN=address,CHATIMAGE_NODE="local",
            CHATIMAGE_LEASE=session["lease_id"],CHATIMAGE_SUITE="N01",CHATIMAGE_EXPECTED_SHA256="absent")
        self.log=evidence/f"client-{role}.log"
        with self.log.open("wb") as output:
            self.proc=subprocess.Popen(cmd,cwd=self.game,env=environment,stdin=subprocess.DEVNULL,stdout=output,
                stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)


def run(folder, group, through, item, cfg, srv, binding, args, launch):
    if through in recovery.CASES:
        return recovery.run(RealServer,folder,group,through,item,cfg,srv,binding,args,launch)
    if through=="style":
        from styled_chat import interact
        return interact(folder,group,item,cfg,srv,binding,args,launch)
    env = Path.cwd() / "env"
    release, observer = env / "mods" / item["jars"][-1 if group == "plugin" else 0], env / "observer.jar"
    if group=="avatar":observer=env/"heads-visual.jar"
    check((Path.cwd() / "local-permission").read_text() == binding["challenge"], "missing local permission")
    task = dict(runtime_mc=cfg["mc"], loader=cfg["loader"].lower(), loader_version=cfg["build"], java=cfg["java"],
                api=env / "api" / cfg["api"] if cfg["api"] else None, legacy=tuple(map(int, cfg["mc"].split("."))) < (1, 20),
                sha256=digest(release), driver_sha256=digest(observer))
    live = RealServer(folder, item, srv, group)
    if group=="standalone":
        task.update(sha256=None,driver_sha256=srv["ncr"]["sha256"])
    if group=="avatar-alone":task.update(sha256=None,driver_sha256=srv["heads"]["heads-control.jar"])
    plain=group in ("standalone","avatar-alone")
    session = mp.Session(folder, dict(plan_id=binding["itemHash"], task_id=item["id"] + "-" + group + "-" + through,
                                     session_id=folder.name, attempt=1), task, through)
    session.live = live
    try:
        live.start()
        session.session.update(world=live.world, port=live.port, server_sha256=live.jar, branch=cfg["loader"],
                               loader_version=cfg["build"], matrix_binding=binding, deployment=group)
        if through == "R01":
            session.session["interception"] = "client"
        session.save()
        session.emit("server", "LOADED", lease_id=session.session["lease_id"], node="local",
                     runtime_mc=cfg["mc"], jar_sha256=live.jar)
        session.emit("server", "READY", world=live.world)
        for role in "AB":
            home=java_home("j"+str(cfg["java"]))
            if role=="B" and group.startswith("avatar"): task["api"]=env/"chat_heads.jar"
            standalone=env/("heads-control.jar" if group=="avatar-alone" else "standalone.jar")
            player=(Standalone(role,session.session,live.port,task,home,standalone,args,folder)
                    if plain else mp.Player(role,session.session,live.port,task,home,release,observer,args,folder))
            session.clients[role] = player
            session.event(role, "JOINED", timeout=230)
            if not plain:
                session.event(role, "WELCOME", timeout=35)
        if plain:
            for role in "AB":
                session.session["players"][role]=session.event(role,"JOINED")["player"]
            session.save()
            session.roster("AB")
            for role in "AB":session.action(role,"TEXT")
            for role in "AB":session.event(role,"TEXT_RECEIVED")
        else:
            session.login()
        live.checkpoint("afterLogin")
        write(Path("launch.json"), dict(binding=binding, world=live.world, group=group))
        if not launch:
            if group.startswith("avatar"):
                for i in range(12):live.send("say Scroll calibration "+str(i+1))
                time.sleep(1.5)
                if group=="avatar-alone":
                    session.action("A","LONG")
                    session.event("B","CHAT_RECEIVED")
                    session.action("B","CHECK")
            for session.step, (session.case, sender, receiver, asset) in enumerate(ne.steps_for(through), 1):
                session.transfer(sender, receiver, asset)
        # Step seven already moved A's source and disconnected A before B's first GET.
        # Do not silently reconnect A to satisfy the ordinary two-player checkpoint.
        if through == "N06" and not launch:
            live.players([mp.LOCAL_PLAYERS["B"]], 30, live.check)
        else:
            live.checkpoint("afterTransfers")
        stop = session.stop()
    finally:
        try:
            for role, player in session.clients.items():
                player.close()
                for f in [*player.out.glob("world-*.png"), *player.out.glob("system.jsonl")]:
                    shutil.copyfile(f, folder / (role + "-" + f.name))
                if group.startswith("avatar"):
                    hud=folder/"hud"/role
                    hud.mkdir(parents=True)
                    for glob in ("head-*.png","plain-*.png","heads.jsonl","face.json"):
                        for f in player.out.glob(glob):shutil.copyfile(f,hud/f.name)
                mods = {p.name: digest(p) for p in (player.game / "mods").glob("*.jar")}
                write(folder / (role+".json"), dict(mods=mods, exitCode=player.proc.returncode))
        finally:
            try:
                live.finalize()
            finally:
                (live.w / "eula.txt").unlink(missing_ok=True)
    session.emit("server", "EXIT", barrier=stop, exit_code=live.result["exit_code"], released=live.result["released"])
    check(not live.result.get("forced") and live.result["released"] and live.result["exit_code"] == 0, "unclean stop")


def verify_ncr(folder, group, cfg, srv, session, m, binding):
    target=group!="mod"
    check(session["matrix_binding"]==binding and session["session_id"]==folder.name and
          session["deployment"]==group and session["branch"]==cfg["loader"] and
          session["loader_version"]==cfg["build"] and len(set(session["players"].values()))==2 and
          session["connection"]=="loopback" and session["placement"]=="local" and
          any(sorted(r[1])==["ChatImageA","ChatImageB"] for r in m["rosters"]),"invalid NCR session or roster")
    classes=(folder/"classes.log").read_text(encoding="utf8")
    check(("nochatreports" in classes.lower())==target,"NCR class presence differs")
    if target:
        check(m["ncrConfig"]["convertToGameMessage"] is True and m["ncrInput"]["convertToGameMessage"] is True and
              m["ncrConfig"].get("demandOnClient",False) is False,"message conversion configuration not active")
    else:
        check(m["preventsChatReports"] is not True,"NCR unexpectedly active in G1")
    if group=="standalone":
        check("] java.lang.Object source:" in classes and "] io.github.kituin.chatimage." not in classes and
              session["driver_sha256"]==srv["ncr"]["sha256"] and session["jar_sha256"] is None and
              session["server_sha256"] is None,"unexpected product in G2")
    for role in "AB":
        rows=mp.events(folder/"events"/(role+".jsonl"))
        received=[r for r in rows if r["type"] in ("CHAT_RECEIVED","TEXT_RECEIVED")]
        converted=mp.events(folder/(role+"-system.jsonl"))
        check(received and len(converted)==(len(received) if target else 0),"wrong number of system/player messages")
        for observed,event in zip(converted,received):
            check(observed["type"]=="system" and observed["player"]==event["from"] and
                  observed["text"].endswith("<"+observed["name"]+"> "+event["message"]),
                  "wrong actual converted message")
        if group=="standalone":
            player=read(folder/(role+".json"))
            log=(folder/("client-"+role+".log")).read_text(encoding="utf8",errors="replace")
            check(player==dict(exitCode=0,mods={"standalone.jar":srv["ncr"]["sha256"]}) and
                  log.count(f"CHATIMAGE_RELEASE {folder.name} absent {cfg['mc']} {cfg['build']} {cfg['java']}")==1,
                  "standalone client release mismatch")
            counts=Counter(e["type"] for e in rows)
            check(counts==dict.fromkeys(["LOADED","JOINED","KEY","INPUT","TEXT_SENT","TEXT_RECEIVED","EXIT"],1)
                  and all(e["session_id"]==folder.name and e["endpoint"]==role for e in rows) and
                  ne.one(rows,"JOINED")["player"]==session["players"][role] and ne.one(rows,"KEY")["binding"] and
                  ne.one(rows,"INPUT")["screen"] and ne.one(rows,"INPUT")["text"]==ne.one(rows,"TEXT_SENT")["message"]
                  == f"ci-{folder.name}-{role}" and ne.one(rows,"EXIT")["exit_code"]==0 and
                  received[0]["from"]==session["players"]["B" if role=="A" else "A"],"invalid text-only control")
            with Image.open(folder/(role+"-world-1.png")) as image:image.verify()


def verify_native_rosters(through, rosters, raw, names):
    # In addition to the event barriers verify the actual list responses emitted by the server.
    both, receiver = sorted(names.values()), [names["B"]]
    expected = [both, both, receiver, receiver] if through == "N06" else [
        both, both, receiver, both, receiver, both, both]
    check(through in ("N06", "R01") and [sorted(r[1]) for r in rosters] == expected,
          "incorrect native server roster transitions")
    found = []
    for line in raw.splitlines():
        match = re.search(r"(?:There are |: )(\d+)(?: of a max of |/)\d+ players online: ?(.*)$", line)
        if match:
            players = sorted(match[2].strip().split(", ")) if match[2].strip() else []
            if int(match[1]) == len(players) and players:
                found.append(players)
    observed = iter(found)
    check(all(players in observed for players in expected), "missing native server list responses")


def verify_session(folder, group, through, item, cfg, srv, binding):
    if through in recovery.CASES:
        from recovery_replay import verify
        return verify(folder,group,through,item,cfg,srv,binding,expected_mods,class_origins)
    if through=="style":
        from styled_chat import controls
        proof=controls(folder,group,item,cfg,srv,binding)
        return proof,dict(through="style",world=proof["world"])
    m, session = read(folder / "server.json"), read(folder / "session.json")
    raw = (folder / "server.log").read_text(encoding="utf8", errors="replace")
    check(m["id"] == item["id"] and m["mode"] == group and m["artifacts"] == expected_mods(item, srv, group) and
          m["provider"] == (None if group in ("standalone","avatar-alone") else item["jarHashes"][0]) and m["installation"] == srv["installation"] and
          m["listeners"] == [["127.0.0.1", m["port"]]] and m["port"] == session["port"] and
          m["status"]["protocol"] == srv["protocol"] and m["status"]["name"] == srv["statusName"] and
          m["world"] == session["world"] and m["exit_code"] == 0 and m["released"] and not m.get("forced") and
          re.fullmatch("[a-f0-9]{64}", m["saved"]) and "Stopping server" in raw and "Saving worlds" in raw and
          not any(message in raw for message in ["Encountered an unexpected exception", "/FATAL]", "force exiting",
          "Error occurred while enabling ChatImage", "Error occurred while disabling ChatImage"]), "server or exit mismatch")
    banner = ("with Fabric Loader " + cfg["build"] if cfg["loader"] == "Fabric" else
              f"{cfg['loader']} mod loading, version {cfg['build']}, for MC {cfg['mc']}")
    check(banner in raw, "wrong server loader")
    if srv["header"]:
        check_provider(raw, srv, group)
        for phase in ("afterLogin", "afterTransfers"):
            users = m[phase]
            check(len(users) == 2 and {x[0] for x in users} == set(mp.LOCAL_PLAYERS.values()) and
                  all(x[1].replace("-", "") == session["players"][x[0][-1]] and (group != "plugin" or x[2] == "true")
                      for x in users), "channel player list mismatch")
    elif group not in ("standalone","avatar-alone"):
        check(m["modSource"].replace("\\", "/").endswith(f"/{folder.name}/server/mods/" + item["jars"][0]),
              "wrong recorded mod source")
        class_origins((folder / "classes.log").read_text(encoding="utf8"), m["modSource"], srv["javaMajor"] == 8)
    if srv.get("ncr"):
        verify_ncr(folder,group,cfg,srv,session,m,binding)
        if group=="standalone":
            return dict(standalone=True,players=session["players"],converted=True),dict(through="N01",world=m["world"])
    if group=="styled":
        from styled_chat import verify_style_server
        verify_style_server(item,srv,m,raw,group)
    if group.startswith("avatar"):
        from heads import verify_heads
        heads=verify_heads(folder,session,group,cfg,srv,item,binding)
        if group=="avatar-alone":return heads,dict(through="N01",world=m["world"])
    client_index = -1 if group == "plugin" else 0
    client_sha = item["jarHashes"][client_index]
    observer_name="heads-visual.jar" if group=="avatar" else "observer.jar"
    observer_hash=srv["heads"][observer_name] if group=="avatar" else srv["observer"]
    expected = {item["jars"][client_index]: client_sha, observer_name:observer_hash}
    if cfg["api"]:
        expected[cfg["api"]] = cfg["apiHash"]
    extra = {}
    if item["case"] == "network-full":
        verify_native_rosters(through, m["rosters"], raw, mp.LOCAL_PLAYERS)
        extra = dict(through=through, placement="local", connection="loopback", authentication="offline",
                     task_id=item["id"]+"-"+group+"-"+through, roles=dict.fromkeys(ne.ROLES, "local"))
        if through == "R01":
            extra["interception"] = "client"
        else:
            check(not session.get("interception"), "unexpected breakpoint in sender-offline session")
    report = ne.verify_network(folder, expected=dict(runtime_mc=cfg["mc"], branch=cfg["loader"], loader_version=cfg["build"],
        deployment=group, plan_id=binding["itemHash"], matrix_binding=binding, driver_sha256=observer_hash,
        jar_sha256=client_sha, server_sha256=item["jarHashes"][0], world=m["world"], session_id=folder.name, **extra),
        through=through, reconnect=through=="R01")
    transfers = []
    for tx in report["transmissions"]:
        preview, data = tx["preview"], tx["transfer"]
        check(preview["passed"] and all(data[d]["duplicates"] == 0 for d in ("upload", "download")), "duplicate transfer")
        transfers.append(dict(sender=tx["sender"], receiver=tx["receiver"], asset=tx["asset"], source=data["sha256"],
                              cache=data["sha256"], frames=preview.get("frames",1), cycles=preview.get("ordered_cycles",0)))
    check(report["evidence_complete"] and len(transfers) == len(ne.steps_for(through)), "partial transfer proof")
    counts = {}
    for role in "AB":
        if role=="B" and group=="avatar":expected["chat_heads.jar"]=srv["heads"]["chat_heads.jar"]
        client = read(folder / (role+".json"))
        log = (folder / f"client-{role}.log").read_text(encoding="utf8",errors="replace")
        check(client["exitCode"]==0 and client["mods"]==expected and
              log.count(f"CHATIMAGE_RELEASE {folder.name} {client_sha} {cfg['mc']} {cfg['build']} {cfg['java']}")==1,
              "client installation or exit mismatch")
        totals = Counter(e["type"] for e in mp.events(folder / "events" / (role+".jsonl")))
        n = 3 if role=="A" and through=="R01" else 1
        check(totals["JOINED"] == totals["HELLO"] == totals["WELCOME"] == n and
              totals["TEXT_RECEIVED"] == totals["TEXT_SENT"] == totals["EXIT"] == 1 and
              totals["CHAT_SENT"] == sum(t["sender"]==role for t in transfers) and
              totals["CHAT_RECEIVED"] == sum(t["receiver"]==role for t in transfers) and
              totals["DRAINED"] == totals["DISCONNECTED"] == n-1, "duplicate chat or handshake")
        if srv["header"]:
            for event in ("join","quit"):
                check(raw.count(f"CI_LINK {event} {mp.LOCAL_PLAYERS[role]} ") == n, "player lifecycle mismatch")
        images=list(folder.glob(role+"-world-*.png"))
        check(len(images)==n,"missing in-game world frames")
        if item["case"] == "network-full":
            check({p.name for p in images} == {f"{role}-world-{i}.png" for i in range(1,n+1)},
                  "missing native world frame for a connection generation")
        for path in images:
            with Image.open(path) as image:
                image.verify()
        counts[role]=n
    record = dict(through=through,world=m["world"],port=m["port"],released=m["released"],exitCode=m["exit_code"],
                  handshakesA=counts["A"],handshakesB=counts["B"],ownedChannels=1 if group=="plugin" else 0,transfers=transfers)
    return json.loads(json.dumps(report)), record


def context(root,item,binding):
    cfg,srv = (read(root / "env" / key) for key in ("client.json","network.json"))
    groups=contract(item,cfg,srv,binding)
    mp.LOCAL_PLAYERS={r:cfg["playerPrefix"]+r for r in "AB"}
    return cfg,srv,groups


def execute(path):
    data=read(path)
    item,binding=data["item"],data["binding"]
    root=path.parent.resolve()
    check(root==Path.cwd(), "wrong network attempt")
    cfg,srv,groups=context(root,item,binding)
    env=root / "env"
    check(digest(env / "observer.jar")==srv["observer"] and
          [digest(env / "mods" / jar) for jar in item["jars"]]==item["jarHashes"],"wrong products")
    for key,major in [("server-jdk",srv["javaMajor"]),("j"+str(cfg["java"]),cfg["java"])]:
        proc=subprocess.run([java_home(key) / "bin/java.exe","-version"],capture_output=True,timeout=20,check=True,
                            creationflags=subprocess.CREATE_NO_WINDOW)
        check_java_version(proc.stderr,str(major))
    args=arguments(env,cfg,item)
    server_args(srv,cfg["mc"])
    if item["case"] in recovery.CASES:
        recovery.check_inputs(env,item,cfg)
    write(root / "prepared.json",dict(binding=binding, groups=groups))
    if data["probe"] is False:
        return
    sessions,paths=[],[]
    for mode,through in groups:
        folder=root / "s" / (time.strftime("%Y%m%d-%H%M%S-")+secrets.token_hex(4))
        folder.mkdir(parents=True)
        run(folder,mode,through,item,cfg,srv,binding,args,data["probe"])
        if data["probe"]:
            continue
        report,details=verify_session(folder,mode,through,item,cfg,srv,binding)
        write(folder / "verified.json",report)
        sessions.append(details)
        paths.append(folder)
    if data["probe"]:
        return
    check(len({s["world"] for s in sessions})==len(groups),"reused network world")
    write(root / "network-proof.json",dict(binding=binding,runs=[p.name for p in paths],sessions=sessions))
    def proof(p):
        return dict(file=p.relative_to(root).as_posix(),sha256=digest(p))
    evidence={key:proof((paths[-1] if key=="R01" else paths[0]) / "verified.json") for key in item["checks"]}
    frame = recovery.first_frame(item["case"]) if item["case"] in recovery.CASES else "frames/B/1/chart.png"
    evidence.update(environment=proof(paths[0]/"session.json"),events=proof(paths[0]/"events/A.jsonl"),
                    exit=proof(paths[-1]/"server.json"),frame=proof(paths[0]/frame))
    receipt=dict(binding=binding,status="PASS",jarHashes=item["jarHashes"],checks=item["checks"],
                 controls=item["controls"],evidence=evidence)
    if item["case"] in ("K16", "network-full"):
        receipt["sessions"]=sessions
        for p,s in zip(paths,sessions):
            evidence["verified-"+s["through"]]=proof(p / "verified.json")
    if item["case"]=="K18":
        evidence.update(mod=proof(paths[0]/"server.json"),dual=proof(paths[1]/"server.json"),
                        K18=proof(root/"network-proof.json"))
    if item["case"]=="K04":
        evidence.update(G1=proof(paths[0]/"verified.json"),G2=proof(paths[1]/"verified.json"),
                        G3=proof(paths[3]/"verified.json"),K04=proof(root/"network-proof.json"))
    if item["case"]=="K02":
        evidence.update(G1=proof(paths[0]/"verified.json"),G2=proof(paths[1]/"verified.json"),
                        G3=proof(paths[2]/"verified.json"),K02=proof(paths[2]/"hud/B/heads.jsonl"))
    if item["case"]=="K03":
        evidence.update(G1=proof(paths[0]/"server.json"),G2=proof(paths[2]/"server.json"),
                        G3=proof(paths[3]/"server.json"),K03=proof(root/"network-proof.json"))
        if any(read(p/"server.json")["preventsChatReports"] is not True for p in paths[2:]):
            receipt["status"]="PARTIAL"
            receipt["checks"]=[k for k in item["checks"] if k!="K03"]
            del evidence["K03"]
    write(root/"receipt.json",receipt)


def replay(archive):
    root=Path.cwd()
    item=read(root/"item.json")
    with zipfile.ZipFile(archive) as z,tempfile.TemporaryDirectory(dir=root) as tmp:
        header=json.loads(z.read("network-proof.json"))
        receipt=json.loads(z.read("receipt.json"))
        binding=receipt["binding"]
        cfg,srv,groups=context(root,item,binding)
        check(header["binding"]==binding and len(groups)==len(header["runs"])==len(header["sessions"]) and
              len(set(header["runs"]))==len(groups) and len({s["world"] for s in header["sessions"]})==len(groups) and
              (item["case"] not in ("K16","network-full") or header["sessions"]==receipt["sessions"]),"missing network sessions")
        statuses=[]
        for name,(mode,through),details in zip(header["runs"],groups,header["sessions"]):
            check(re.fullmatch("[0-9]{8}-[0-9]{6}-[0-9a-f]{8}",name),"wrong run identity")
            if item["case"] in recovery.CASES:
                recovery.check_index(receipt,name,item)
            if item["case"] == "network-full":
                check(receipt["evidence"]["verified-"+through]["file"] == "s/"+name+"/verified.json",
                      "wrong extended native session index")
            folder=Path(tmp)/name
            prefix="s/"+name+"/"
            for entry in z.infolist():
                if not entry.filename.startswith(prefix):
                    continue
                parts=entry.filename[len(prefix):].split("/")
                check(all(re.fullmatch(r"[a-zA-Z0-9_+-][a-zA-Z0-9_.+-]*",p) and not p.endswith(".") and
                          not re.match(r"(?i)^(con|prn|aux|nul|com\d|lpt\d)(\.|$)",p) for p in parts),"invalid evidence name")
                output=folder.joinpath(*parts)
                check(output.resolve().is_relative_to(folder),"invalid evidence path")
                output.parent.mkdir(parents=True,exist_ok=True)
                with z.open(entry) as src,output.open("xb") as dest:
                    shutil.copyfileobj(src,dest)
            report,replayed=verify_session(folder,mode,through,item,cfg,srv,binding)
            check(report==read(folder / "verified.json") and details==replayed,"network replay differs")
            if item["case"]=="K03" and mode!="mod":
                statuses.append(read(folder/"server.json")["preventsChatReports"] is True)
        if item["case"]=="K03":
            check(len(statuses)==3 and receipt["status"]==("PASS" if all(statuses) else "PARTIAL"),
                  "unverified status cannot establish report protection")


if __name__=="__main__":
    target=Path(sys.argv[1])
    (replay if target.suffix==".zip" else execute)(target)

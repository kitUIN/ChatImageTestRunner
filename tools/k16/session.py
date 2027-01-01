"""Drive two isolated Forge clients against a fresh loopback-only offline distribution."""
import json
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import tempfile
import time
from uuid import uuid4

import os
from hashlib import sha256
from network_evidence import CLIENTS, ROLES, require

LOCAL = Path.cwd()
LOCAL_PLAYERS = {"A": "ChatImageA", "B": "ChatImageB"}


def write_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf8")


def game_directory(task, jar, driver, run):
    require(run.resolve() == run and not run.exists(), "Expected a fresh client instance")
    game = run / "run"
    mods = game / "mods"
    mods.mkdir(parents=True, exist_ok=False)
    (game / "tmp").mkdir()
    (game / "config").mkdir()
    for source, key in ((jar, "sha256"), (driver, "driver_sha256")):
        dest = mods / source.name
        shutil.copyfile(source, dest)
        require(sha256(dest.read_bytes()).hexdigest() == task[key], f"Installed {source.name} digest mismatch")
    if task["api"]:
        api = task["api"]
        shutil.copyfile(api, mods / api.name)
    (game / "options.txt").write_text(
        "onboardAccessibility:false\npauseOnLostFocus:false\nrenderDistance:3\nsimulationDistance:5\n"
        "guiScale:2\nmaxFps:40\nsoundCategory_master:0.0\nskipMultiplayerWarning:true\n", encoding="ascii")
    return game


def game_command(home, arguments, game, run_id, name):
    # Local test identities only. No launcher session is read or passed into the JVM.
    return [home / "bin" / "java.exe", "-Xmx2048m", "-Duser.home=" + str(game), "-Djava.io.tmpdir=" + str(game / "tmp"),
            "-Dforge.logging.console.level=debug", "-Dchatimage.test.run=" + run_id, *arguments,
            "--gameDir", str(game), "--username", name, "--accessToken", "0",
            "--width", "1088", "--height", "480"]


def events(path):
    if not path.is_file():
        return []
    # The JVM appends whole lines. Ignore the unfinished tail during live polling only.
    lines = path.read_bytes().split(b"\n")
    return [json.loads(line) for line in lines[:-1]]


class Player:
    def __init__(self, role, session, port, task, home, jar, driver, arguments, evidence):
        self.role = role
        self.seq = 0
        name = LOCAL_PLAYERS[role]
        run_id = session["session_id"]
        address = f"127.0.0.1:{port}"
        self.out = LOCAL / "signals" / role / run_id
        require(self.out.resolve() == self.out, "Unexpected signal directory link")
        (self.out / "commands").mkdir(parents=True)
        (self.out / "input").mkdir()
        run = LOCAL / "client-runs" / run_id / role
        self.game = game_directory(task, jar, driver, run)
        self.log = evidence / f"client-{role}.log"
        self.trace = self.out / "events.jsonl"
        write_json(self.game / "config/chatimageconfig.json", dict(cachePath="ChatImageCache",
                   limitWidth=125, limitHeight=125, diskCacheEnabled=True, maxMemoryMB=0,
                   maxDiskCacheMB=64, gifRate=1.0))
        cmd = game_command(home, arguments, self.game, run_id, name)
        if task["legacy"]:
            if task["java"] != 8:
                cmd.extend(["--server", "127.0.0.1", "--port", str(port)])
        else:
            cmd.extend(["--quickPlayMultiplayer", address])
        env = dict(os.environ, JAVA_HOME=str(home), CHATIMAGE_PEER=LOCAL_PLAYERS["B" if role == "A" else "A"])
        env.update(CHATIMAGE_ROLE=f"network-{role}", CHATIMAGE_EVIDENCE=str(self.out),
                   CHATIMAGE_WORLD=session["world"], CHATIMAGE_JOIN=address, CHATIMAGE_MEDIA="",
                   CHATIMAGE_NODE="local", CHATIMAGE_LEASE=session["lease_id"],
                   CHATIMAGE_SUITE=session["through"], CHATIMAGE_EXPECTED_SHA256=task["sha256"],
                   CHATIMAGE_RECONNECT=str(int(session["through"] == "R01")))
        with self.log.open("wb") as out:
            self.proc = subprocess.Popen(cmd, cwd=self.game, env=env, stdin=subprocess.DEVNULL,
                                         stdout=out, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)

    def check(self):
        error = self.out / "error.txt"
        if error.exists():
            raise ValueError(f"{self.role} driver: {error.read_text(encoding='utf8', errors='replace')[:300]}")
        require(self.proc.poll() is None, f"{self.role} exited early ({self.proc.returncode})")

    def signal(self, action, step, barrier=0):
        self.check()
        self.seq += 1
        target = self.out / "commands" / f"{self.seq}.txt"
        tmp = target.with_suffix(".tmp")
        tmp.write_text(f"{action} {step} {barrier}\n", encoding="ascii")
        tmp.rename(target)
        return self.out / "acks" / target.name

    def observed(self, step, kind):
        matches = [e for e in events(self.trace) if e["step"] == step and e["type"] == kind]
        require(len(matches) <= 1, f"Duplicate {self.role} {kind} at step {step}")
        return matches[0] if matches else None

    def close(self):
        if self.proc.poll() is None:
            (self.out / "stop").touch()
            try:
                self.proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=15)


class Session:
    def __init__(self, folder, identity, task, through):
        self.folder = folder
        self.step, self.case = 0, "N01"
        self.clients = {}
        self.live = None
        self.session = {k: identity[k] for k in ("plan_id", "task_id", "session_id", "attempt")}
        self.session.update(lease_id=uuid4().hex, runtime_mc=task["runtime_mc"], jar_sha256=task["sha256"],
                            driver_sha256=task["driver_sha256"], through=through, authentication="offline",
                            roles=dict.fromkeys(ROLES, "local"), connection="loopback", placement="local",
                            players={}, seeds={role: secrets.token_hex(16) for role in CLIENTS})
        (folder / "events").mkdir(parents=True)
        self.seq = dict.fromkeys(ROLES + ("coordinator",), 0)
        self.save()

    def save(self):
        write_json(self.folder / "session.json", self.session)

    def emit(self, endpoint, kind, **fields):
        self.seq[endpoint] += 1
        row = dict(endpoint=endpoint, seq=self.seq[endpoint], session_id=self.session["session_id"],
                   case_id=self.case, step=self.step, type=kind, monotonic_ns=time.monotonic_ns(), **fields)
        if endpoint in CLIENTS:
            previous = events(self.clients[endpoint].trace)[-1]
            row.update(generation=previous["generation"], seq=previous["seq"] + 1,
                       monotonic_ns=max(row["monotonic_ns"], previous["monotonic_ns"]))
        with (self.folder / "events" / f"{endpoint}.jsonl").open("a", encoding="utf8") as stream:
            stream.write(json.dumps(row) + "\n")
        return row["seq"]

    def barrier(self, action, **observed):
        return self.emit("coordinator", action, observed=observed)

    def check(self):
        self.live.check()
        for player in self.clients.values():
            player.check()
        if self.live.result.get("login_disconnect"):
            raise ValueError("A player disconnected during Forge login")

    def wait(self, operation, predicate, timeout=90):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            self.check()
            result = predicate()
            if result:
                return result
            time.sleep(.05)
        raise ValueError(f"{self.case} step {self.step}: timeout waiting for {operation}")

    def action(self, role, kind, barrier=0):
        ack = self.clients[role].signal(kind, self.step, barrier)
        self.wait(f"{role} {kind}", ack.is_file)

    def event(self, role, kind, timeout=60):
        return self.wait(f"{role} {kind}", lambda: self.clients[role].observed(self.step, kind), timeout)

    def roster(self, roles, **fields):
        names = [LOCAL_PLAYERS[role] for role in roles]
        observed = self.live.players(names, timeout=45, check=self.check)
        require(sorted(names) == sorted(observed), "Player list mismatch")
        ids = self.session["players"]
        players = [ids[r] for r in roles]
        return self.emit("server", "ONLINE" if len(roles) == 2 else "OFFLINE", players=players,
                         world=self.live.world, **fields)

    def login(self):
        for role in CLIENTS:
            joined = self.event(role, "JOINED", timeout=220)
            self.session["players"][role] = joined["player"]
        require(len(set(self.session["players"].values())) == 2, "Same player identity")
        self.save()
        self.roster(CLIENTS)
        for role in CLIENTS:
            self.event(role, "WELCOME", timeout=35)
        for role in CLIENTS:
            self.action(role, "TEXT")
        for role in CLIENTS:
            self.event(role, "TEXT_RECEIVED")
        last = {role: events(player.trace)[-1]["seq"] for role, player in self.clients.items()}
        self.barrier("READY", server=self.seq["server"], **last)
        print("N01: both players online, two handshakes and bidirectional chat", flush=True)

    def interrupt(self, src):
        from fixtures import fixture_marker, make_gif
        player = self.clients["A"]
        tag = str(self.step)
        path = player.out / "input" / (tag + "-cut.gif")
        make_gif(path, True, fixture_marker(self.session["seeds"]["A"], "A", "R01-cut", self.step, "chunks.gif"))
        barrier = self.barrier("INTERRUPT")
        self.action("A", "INTERRUPT", barrier)
        left = self.event("A", "DISCONNECTED")
        path.rename(src / "interrupted.bin")
        (player.out / f"break-{tag}.json").rename(src / "breakpoint.json")
        offline = self.roster(["B"], player=self.session["players"]["A"], barrier=barrier)
        resume = self.barrier("RESUME", A=left["seq"], server=offline)
        self.action("A", "RESUME", resume)
        drained = self.event("A", "DRAINED")
        online = self.roster(CLIENTS, barrier=resume)
        require(drained["draft_unchanged"] and not player.observed(self.step, "CHAT_SENT"),
                "Old upload submitted chat or changed a draft")
        return {"A": drained["seq"], "server": online}

    def transfer(self, sender, receiver, asset):
        from fixtures import generate
        source, viewer = self.clients[sender], self.clients[receiver]
        step = str(self.step)
        print(f"{self.case} step {step}: {sender} -> {receiver} {asset}", flush=True)
        src = self.folder / "sources" / sender / step
        src.mkdir(parents=True)
        with tempfile.TemporaryDirectory(dir=source.out) as tmp:
            media = generate(Path(tmp), "sample", seed=self.session["seeds"][sender],
                             role=sender, case_id=self.case, message=self.step)
            path = media[asset]
            original = source.out / "input" / (step + path.suffix)
            path.rename(original)
            (Path(tmp) / "fixtures.json").rename(src / "fixtures.json")
        ready = self.interrupt(src) if self.case == "R01" else {}
        self.action(receiver, "ARM")
        self.action(sender, "SEND", self.barrier("SEND", **ready))
        sent = self.event(sender, "CHAT_SENT")
        received = self.event(receiver, "CHAT_RECEIVED")
        move = self.barrier("MOVE", **{sender: sent["seq"], receiver: received["seq"]})
        self.action(sender, "MOVE", move)
        moved = self.event(sender, "SOURCE_MOVED")
        require(not original.exists(), "Upload source still present")
        (source.out / "moved" / (step + ".bin")).rename(src / "source.bin")
        observed = {sender: moved["seq"]}
        if self.case == "N06":
            self.event(sender, "LEFT")
            observed["server"] = self.roster(["B"], player=self.session["players"]["A"], barrier=move)
        require(not viewer.observed(self.step, "GET"), "GET before first permitted hover")
        self.action(receiver, "OPEN", self.barrier("OPEN", **observed))
        done = self.event(receiver, "PREVIEW_DONE")
        self.barrier("DONE", **{receiver: done["seq"]})
        for name, file in (("cache", step + ".bin"), ("frames", step)):
            target = self.folder / name / receiver / file
            target.parent.mkdir(exist_ok=True, parents=True)
            (viewer.out / name / file).rename(target)

    def stop(self):
        self.step += 1
        self.case = "exit"
        self.check()
        barrier = self.barrier("STOP_CLIENTS")
        acks = {role: c.signal("STOP", self.step, barrier) for role, c in self.clients.items()}
        exits = {}
        for role, c in self.clients.items():
            code = c.proc.wait(timeout=60)
            require(code == 0 and acks[role].is_file() and not any((c.game / "crash-reports").glob("*")),
                    f"{role} unclean exit")
            dest = self.folder / "events" / (role + ".jsonl")
            shutil.copyfile(c.trace, dest)
            exits[role] = self.emit(role, "EXIT", barrier=barrier, exit_code=code, released=True)
        return self.barrier("STOP_SERVER", **exits)

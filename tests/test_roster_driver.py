"""Isolation and evidence checks. Standalone controls never start Minecraft or contact a server."""
from pathlib import Path
from copy import deepcopy
import os
import sys
import tempfile
import json
import re
import unittest
from unittest.mock import patch

TOOLS=Path(__file__).resolve().parents[1]/"tools"
sys.path[:0]=[str(TOOLS/"roster"),str(TOOLS/"managed"),str(TOOLS/"k16")]
import roster_driver as roster
import session as mp


def task(client="V28",case="K16"):
    mc,loader,version=roster.CLIENTS[client]
    plugin=case=="K16"
    plan="P30" if plugin else client
    return dict(id=f"{plan}.{case}.{client}",planId=plan,client=client,clientLoader=loader,clientBuild=version,
        kind="plugin" if plugin else "native",case=case,minecraft=mc,layer="L4",server="Paper" if plugin else loader,
        build="#278" if plugin else version,deployment="plugin" if plugin else "mod",controls=[],checks=[case])


class StubServer:
    def __init__(self,*args):
        self.w=(args[0] if isinstance(args[0],Path) else args[1])/"server"
        self.w.mkdir()
        self.port=43000
        props="server-ip=127.0.0.1\nserver-port=43000\nonline-mode=false\nenable-query=false\nenable-rcon=false\n"
        (self.w/"server.properties").write_text(props,encoding="ascii")
        self.console=self.w.parent/"server.log"
        self.result={"listeners":[["127.0.0.1",self.port]]}

    def start(self):
        self.console.write_text("server test control\n",encoding="ascii")

    def send(self,value):
        if value!="whitelist list":
            raise AssertionError("unexpected permission command")
        with self.console.open("a",encoding="ascii") as f:
            f.write("There are 2 whitelisted player(s): "+", ".join(reversed(list(mp.LOCAL_PLAYERS.values())))+"\n")

    def wait(self,pattern,timeout,offset):
        return re.search(pattern,self.console.read_text(encoding="ascii"),re.MULTILINE)

    def save(self):
        pass


class TestRoster(unittest.TestCase):
    def setUp(self):
        old=Path.cwd()
        tmp=tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.addCleanup(os.chdir,old)
        self.root=Path(tmp.name).resolve()
        os.chdir(self.root)
        self.folder=self.root/"s"/"20261231-145115-0fb5b356"
        self.folder.mkdir(parents=True)
        self.item=task()
        self.names=roster.players(self.item)
        self.binding=dict(id=self.item["id"],challenge="a"*32)
        (self.root/"local-permission").write_text(self.binding["challenge"])
        active=patch.object(mp,"LOCAL_PLAYERS",self.names.copy())
        active.start()
        self.addCleanup(active.stop)

    def make(self):
        cls=roster.server_factory(StubServer,self.item["kind"]=="plugin",self.root,self.item,self.binding)
        return cls("P30",self.folder) if self.item["kind"]=="plugin" else cls(self.folder,self.item,{},"mod")

    def test_only_the_exact_two_offline_profiles(self):
        self.assertEqual(roster.roster(self.names),[
            dict(name="CIFP30A",uuid="20d91dca-cca0-3da2-8a41-a1b7f20d619f"),
            dict(name="CIFP30B",uuid="b8b04f41-cc55-3829-ae63-c4de8d40982e")])
        for client in roster.CLIENTS:
            for check in roster.NETWORK:
                expected=roster.players(task(client,check))
                self.assertEqual(expected,{"A":"ChatImageA","B":"ChatImageB"})
        self.assertEqual(roster.players(task("V58")),{"A":"ChatImageA","B":"ChatImageB"})

    def test_paper_and_role_isolation(self):
        for change in (dict(layer="L3"),dict(layer="L2"),dict(minecraft="26.2"),dict(build="#279"),
                       dict(server="Leaves"),dict(client="V27"),dict(controls=["G1"]),dict(kind="hybrid"),
                       dict(deployment="dual"),dict(id="P11.K16.V28"),dict(clientBuild="0.20.2")):
            with self.assertRaises(ValueError):
                roster.players(dict(self.item,**change))
        with self.assertRaises(ValueError):
            roster.players(task("V29"))
        mp.LOCAL_PLAYERS["A"]="somebody"
        with self.assertRaises(ValueError):
            self.make()
        self.assertFalse((self.folder/"server").exists())

    def test_never_overwrites_an_existing_server(self):
        directory=self.folder/"server"
        directory.mkdir()
        (directory/"whitelist.json").write_text("existing")
        with self.assertRaises(ValueError):
            self.make()
        self.assertEqual((directory/"whitelist.json").read_text(),"existing")
        self.assertFalse((directory/"server.properties").exists())

    def test_rejects_invalid_permission_or_moved_session(self):
        (self.root/"local-permission").write_text("b"*32)
        with self.assertRaises(ValueError):
            self.make()
        (self.root/"local-permission").write_text("a"*32)
        self.folder=self.root/"outside"
        self.folder.mkdir()
        with self.assertRaises(ValueError):
            self.make()
        self.assertFalse((self.folder/"server").exists())

    def test_does_not_merge_a_manual_whitelist(self):
        live=StubServer("P30",self.folder)
        path=live.w/"whitelist.json"
        path.write_text("user-data")
        props=(live.w/"server.properties").read_bytes()
        with self.assertRaises(FileExistsError):
            roster.initialize(live.w,live.port,self.names)
        self.assertEqual(path.read_text(),"user-data")
        self.assertEqual(props,(live.w/"server.properties").read_bytes())

    def test_rejects_open_server_before_registering_anyone(self):
        live=StubServer("P30",self.folder)
        path=live.w/"server.properties"
        props=path.read_text()
        for wrong in (props.replace("127.0.0.1","0.0.0.0"),props.replace("online-mode=false","online-mode=true"),
                      props.replace("43000","43001"),props+"white-list=false\n",props+"server-port=43001\n",
                      props.replace("enable-rcon=false","enable-rcon=true")):
            path.write_text(wrong)
            with self.assertRaises(ValueError):
                roster.initialize(live.w,live.port,self.names)
            self.assertFalse((live.w/"whitelist.json").exists())

    def test_settings_unchanged_and_exact_list_verified_on_both_boots(self):
        live=self.make()
        whitelist=live.w/"whitelist.json"
        original=whitelist.read_bytes()
        self.assertEqual(json.loads(original),roster.roster(self.names))
        self.assertIn("white-list=true",(live.w/"server.properties").read_text())
        for _ in range(2):
            live.start()
            self.assertEqual(original,whitelist.read_bytes())
            self.assertEqual(live.result["testWhitelist"]["entries"],roster.roster(self.names))
        whitelist.write_text(json.dumps(roster.roster(self.names)+[dict(name="extra",uuid="x")]))
        with self.assertRaises(ValueError):
            live.start()
        self.assertIn("extra",whitelist.read_text())

    def test_replay_rejects_changed_whitelist_bindings_or_unrelated_players(self):
        live=self.make()
        live.start()
        raw=live.console.read_text()
        p={r:roster.offline_uuid(n).hex for r,n in self.names.items()}
        session=dict(session_id=self.folder.name,matrix_binding=self.binding,authentication="offline",
                     placement="local",connection="loopback",players=p,port=live.port)
        def verify(m,log=raw):
            roster.verify_proof(self.item,self.binding,session,m,log,self.folder.name)
        result=deepcopy(live.result)
        result["port"]=live.port
        verify(result)
        for k,v in (("listed",["CIFP30A","other"]),("challenge","b"*32),("enabled",False),
                    ("entries",[]),("run","another")):
            changed=deepcopy(result)
            changed["testWhitelist"][k]=v
            with self.assertRaises(ValueError):
                verify(changed)
        for text in (raw.replace("CIFP30B","Other"),raw+raw,"",raw.replace("2 whitelisted","3 whitelisted")):
            with self.assertRaises(ValueError):
                verify(result,text)
        session["players"]["A"]="1"*32
        with self.assertRaises(ValueError):
            verify(result)

    def test_restart_must_verify_both_original_logs(self):
        self.item=task("V58","R05")
        self.binding["id"]=self.item["id"]
        self.names=roster.players(self.item)
        mp.LOCAL_PLAYERS=self.names.copy()
        server=self.make()
        server.start()
        state=server.result|dict(port=server.port)
        session=dict(session_id=self.folder.name,matrix_binding=self.binding,authentication="offline",placement="local",
            connection="loopback",players={r:roster.offline_uuid(n).hex for r,n in self.names.items()},port=server.port)
        prefix="s/"+self.folder.name+"/"
        files={prefix+"session.json":json.dumps(session).encode()}
        for part in ("first-",""):
            files[prefix+part+"server.log"]=server.console.read_bytes()
            files[prefix+part+"server.json"]=json.dumps(state).encode()
        roster.verify_sessions(self.item,self.binding,[self.folder.name],files.__getitem__)
        for part in ("first-",""):
            with self.assertRaises(ValueError):
                roster.verify_sessions(self.item,self.binding,[self.folder.name],
                    (files|{prefix+part+"server.log":b"no list\n"}).__getitem__)

    def test_k16_live_socket_pairs_and_native_json_lists(self):
        live=self.make()
        for pair in (("127.0.0.1",live.port),["127.0.0.1",live.port]):
            live.result["listeners"]=[pair]
            live.start()
            self.assertTrue(live.result["testWhitelist"]["enabled"])
        for listeners in ([("0.0.0.0",live.port)],[("127.0.0.1",live.port+1)],
                          [("127.0.0.1",live.port),("127.0.0.1",live.port+1)],[]):
            live.result["listeners"]=listeners
            with self.assertRaisesRegex(ValueError,"unexpected server listener"):
                live.start()

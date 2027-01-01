"""Offline coverage for client restarts, world switches and delayed confirmations."""
import hashlib
import sys
import tempfile
from pathlib import Path
import unittest
from unittest.mock import Mock, patch
TOOLS=Path(__file__).resolve().parents[1]/"tools"
sys.path[:0]=[str(TOOLS),str(TOOLS/"managed"),str(TOOLS/"k16")]
import BuildNativeSolo
import BuildSoloExtras
import SoloLife
import fabric_client
from common import digest, read, write
import solo_lifecycle
import solo_extras
from test_native_solo import context


class LifecycleTests(unittest.TestCase):
    def test_reopen_confirmation_scope(self):
        for branch, spec in BuildNativeSolo.LOCKS.items():
            with self.subTest(branch=branch):
                source = "\n".join(BuildSoloExtras.forge_sources(branch, spec, True).values())
                self.assertEqual("REOPEN_CONFIRM" in source, branch == "V38")
                if branch == "V38":
                    for token in ("REOPEN_BEGIN", "REOPEN_RETURN", "REOPEN_SCREEN", "session != 2",
                                  "selectWorld.backupQuestion.experimental", "CommonComponents.GUI_PROCEED",
                                  "CommonComponents.GUI_CANCEL", "previousWire.waiting()", "reopen-confirm",
                                  "WORLD.equals(result.get(\"left\"))", "mc.screen.mouseClicked"):
                        self.assertIn(token, source)
                    self.assertNotIn("setConfirmedExperimentalWarning", source)
                    self.assertNotIn("REOPEN_CONFIRM", "\n".join(
                        BuildSoloExtras.forge_sources(branch, spec).values()))

    def test_only_fabric_1193_looks_inside_the_settings_grid(self):
        lifecycle = (BuildSoloExtras.ROOT / "Lifecycle.inc").read_text(encoding="utf8")
        self.assertEqual(lifecycle.count("@SETTINGS_CHILDREN@"), 2)
        for version in (5, 6, 7):
            with self.subTest(version=version):
                tokens = {"SCREEN": "mc.currentScreen"}
                source = "if(!started||mc.player==null)return;ended=true;mc.world.disconnect();mc.stop();return;"
                _, code = SoloLife.attach(version, source, lifecycle, tokens)
                if version == 6:
                    self.assertEqual(tokens["SETTINGS_CHILDREN"], "settingsGrid(mc.currentScreen).children()")
                    self.assertIn("Missing settings grid", code)
                    self.assertIn("Multiple settings grids", code)
                else:
                    self.assertEqual(tokens["SETTINGS_CHILDREN"], "mc.currentScreen.children()")
                    self.assertNotIn("settingsGrid(", code)
                self.assertIn('equals("Image size setting")', code)
                self.assertIn('contains("Horizontal Length Limit")', code)
                self.assertIn("mc.currentScreen.mouseReleased", tokens["SLIDECONTROL"])

    def offline_play(self, root, case, pid, restart=False, bad_world=False, probe=False):
        item, cfg = context("V41")
        item["case"] = case
        data = dict(item=item, binding=dict(challenge="f"*32))
        env = root / "env"
        (env / "mods").mkdir(parents=True, exist_ok=True)
        product = env / "mods" / item["jars"][0]
        for path in (env / "observer.jar", product):
            path.write_bytes(path.name.encode())
        cfg["observer"] = digest(env / "observer.jar")
        cfg["product"] = item["jarHashes"][0] = digest(product)

        def start(cmd, *, cwd, env, **unused):
            out = Path(env["CHATIMAGE_EVIDENCE"])
            name = "CI-World-" + out.name
            write(out / "world.json", dict(world=name, integrated=True, published=False))
            if case == "single-life" and not probe:
                write(out / "world2.json", dict(world="other" if bad_world else name))
                write(out / "world3.json", dict(world=name+"-2"))
            for suffix in ("", "-2"):
                save = cwd / "saves" / (name + suffix)
                save.mkdir(parents=True)
                (save / "level.dat").write_bytes(save.name.encode())
            for index, op in enumerate(("look", "stop"), 1):
                write(out / f"{index}.json", dict(cmd=dict(op=op)))
            return Mock(pid=pid, returncode=0, **{"wait.return_value": 0, "poll.return_value": 0})

        with patch.object(fabric_client.subprocess, "Popen", side_effect=start), \
             patch.object(fabric_client.subprocess, "CREATE_NO_WINDOW", 0, create=True):
            fabric_client.play(root, data, cfg, [], env, "solo", probe,
                               extra=lambda *args: ([], ""), restart=restart)
        return read(root / "solo" / ("restart" if restart else "") / "proof.json")

    def test_settings_records_both_processes_and_same_game(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            first = self.offline_play(root, "single-settings", 101)
            second = self.offline_play(root, "single-settings", 202, restart=True)
            self.assertEqual((first["pid"], second["pid"]), (101, 202))
            self.assertNotEqual(first["run"], second["run"])
            for proof in (first, second):
                game = root / "solo/local-game"
                self.assertEqual(proof["game"], hashlib.sha256(str(game).encode()).hexdigest())
                level = digest(game / "saves" / ("CI-World-" + proof["run"]) / "level.dat")
                self.assertEqual(proof["savedLevel"], level)
                self.assertEqual(proof["worlds"], {"world": level})

    def test_life_records_same_save_and_new_save(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            proof = self.offline_play(root, "single-life", 303)
            saves = root / "solo/local-game/saves"
            name = "CI-World-" + proof["run"]
            expected = digest(saves / name / "level.dat")
            self.assertEqual(proof["worlds"], dict(world=expected, world2=expected,
                             world3=digest(saves / (name+"-2") / "level.dat")))
            self.assertEqual(proof["pid"], 303)

    def test_life_rejects_unexpected_reopened_save(self):
        with tempfile.TemporaryDirectory() as temp, self.assertRaisesRegex(ValueError, "Unexpected lifecycle world"):
            self.offline_play(Path(temp).resolve(), "single-life", 404, bad_world=True)

    def test_probes_and_other_cases_keep_existing_proof(self):
        for case, probe in (("single-life", True), ("single-view", False)):
            with tempfile.TemporaryDirectory() as temp:
                proof = self.offline_play(Path(temp).resolve(), case, 505, probe=probe)
                self.assertTrue({"worlds", "game", "pid"}.isdisjoint(proof))

    def test_world_and_slider_paths(self):
        for key,info in BuildNativeSolo.LOCKS.items():
            sources=BuildSoloExtras.forge_sources(key,info,True)
            code="\n".join(sources.values())
            for token in ("worldProof()", "transition(mc)", "fresh-", "priorDraftGone", "priorApprovalGone",
                          "previousWire.deliver()", "settingsStep", "getWidth()-8", "mouseReleased", "cancelEscape"):
                self.assertIn(token,code)
            self.assertNotRegex(code,r"@[A-Z_]+@")
            self.assertNotIn("Robot(",code)
            self.assertNotIn("setClipboard(",code)

    def test_restart_uses_new_input(self):
        item,cfg=context("V41")
        item.update(case="single-settings",id="V41.single-settings.V41",checks=["settings"])
        cfg.update(soloExtra=2)
        solo_extras.contract(item,cfg)
        base="http://127.0.0.1:14433"
        one=solo_lifecycle.operations(item,base,"20261231-120000-1234ab00",False)
        two=solo_lifecycle.operations(item,base,"20261231-120100-1234ab01",True)
        self.assertEqual(["original","change","saved"],[s[0] for s in one])
        self.assertEqual(["restart"],[s[0] for s in two])
        self.assertNotEqual(one[0][2]["url"],two[0][2]["url"])
        self.assertTrue(one[1][2]["edit"])
        with self.assertRaises(ValueError): solo_extras.contract(dict(item,checks=["boot"]),cfg)

    def test_cancel_before_reconnect_and_distinct_world(self):
        item,cfg=context("V31")
        item.update(case="single-life",id="V31.single-life.V31",checks=["cancel","rejoin"])
        cfg.update(soloExtra=2)
        solo_extras.contract(item,cfg)
        ops=solo_lifecycle.operations(item,"http://127.0.0.1:31234","20261231-120001-3311ccdd",False)
        labels=[step[0] for step in ops]
        self.assertEqual(["cancelEscape","cancelClose","cancelLeave"],labels[2:5])
        self.assertEqual([True,False],[cmd["reopen"] for _,_,cmd in ops if cmd["op"]=="world"])
        self.assertEqual("newUpload",labels[-1])
        self.assertEqual(2,sum(cmd.get("mode")=="gate" for _,_,cmd in ops))
        self.assertEqual(2,sum(cmd.get("op")=="settings" and not cmd["edit"] for _,_,cmd in ops))
        self.assertNotIn("preview",item["checks"])


if __name__=="__main__": unittest.main()

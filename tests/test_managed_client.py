"""Offline negative controls for the embedded Fabric observer. No client launches."""
import copy
import sys
from pathlib import Path
import unittest

TOOLS = Path(__file__).resolve().parents[1] / "tools"
sys.path[:0] = [str(TOOLS / "managed"), str(TOOLS / "k16")]
import fabric_client as driver


class FabricClientTests(unittest.TestCase):
    def setUp(self):
        self.cfg = dict(loader="Fabric", build="0.20.1", client="V09", mc="1.20.1", java=17,
                        api="api.jar", apiHash="a"*64, observer="b"*64,
                        addons={k+".jar": k*64 for k in "cde"})
        self.item = dict(planId="V09", client="V09", minecraft="1.20.1", layer="L2",
                         kind="native", clientLoader="Fabric", clientBuild="0.20.1",
                         case="K01", checks=["K01", "boot", "world", "chat"],
                         controls=["G1", "G2", "G3"], jars=["release.jar"], jarHashes=["f"*64],
                         clientTarget=driver.PARTNERS["V09"][-1], conditions="API 0.92.13+1.20.1。YACL 3.6.6")
        self.seed = "123456789abcdef0"*2
        msg, again = "matrix-"+self.seed[:12], "count-"+self.seed[12:24]
        self.events = [dict(type="JOINED")]+[dict(type="CHAT_SENT", message=s) for s in [msg, again, again]]
        self.commands = [dict(input=s, binding="key.keyboard.t", chatClass="chat", heads=[],
                              messages=[dict(text="<A> "+msg)]) for s in [msg, msg+"-edit", again, again, "continue"]]
        self.commands[-1].update(heads=[dict(name="MatrixSolo", opacity=1)], messages=[dict(text=again+" (x2)")])
        self.logs = ["HISTORY_MOD "+line for line in ["minecraft 1.20.1", "fabric-api 0.92.13+1.20.1",
                     "chatpatches 8.0.1", "chat_heads 0.15.9", "yet_another_config_lib_v3 3.6.6+1.20.1-fabric",
                     "chatimage 2.0.0"]]

    def test_topology_and_exact_target(self):
        self.assertEqual(driver.contract(self.item, self.cfg), ["G1", "G2", "G3"])
        for group, expected in [("G1", {"api.jar", "observer.jar", "release.jar"}),
                                ("G2", {"api.jar", "observer.jar", *self.cfg["addons"]}),
                                ("G3", {"api.jar", "observer.jar", "release.jar", *self.cfg["addons"]})]:
            self.assertEqual(set(driver.installed(self.item, self.cfg, group)), expected)
        for change in [dict(clientTarget="Chat Heads"), dict(case="K08"), dict(controls=["G3"]),
                       dict(clientBuild="0.16.0"), dict(client="V10")]:
            with self.assertRaises(ValueError):
                driver.contract(dict(self.item, **change), self.cfg)

    def test_real_binding_and_partner_signals_are_required(self):
        def verify(log, commands, events, group="G3"):
            driver.check_partner("V09", group, log, driver.PATCHES, commands, events, self.seed)
        verify(self.logs, self.commands, self.events)
        verify(self.logs[:-1], self.commands, self.events, "G2")
        for key, value in [("heads", []), ("binding", ""), ("messages", [])]:
            tampered = copy.deepcopy(self.commands)
            tampered[-1][key] = value
            with self.assertRaises(ValueError):
                verify(self.logs, tampered, self.events)
        with self.assertRaises(ValueError):
            verify(self.logs, self.commands, self.events, "G2")
        with self.assertRaises(ValueError):
            verify(self.logs, self.commands, self.events + self.events[:1])

    def test_solo_cannot_install_extra_mods(self):
        solo = dict(self.item, case="single", checks=["boot", "world", "chat", "media", "gif"], controls=[])
        self.assertEqual(driver.contract(solo, dict(self.cfg, addons={})), ["solo"])
        with self.assertRaises(ValueError):
            driver.contract(solo, self.cfg)

    def test_gif_sampling_gap_and_stall_are_disqualifying(self):
        from frames import analyze_playback
        ordered = [(i*300_000_000, i % 16) for i in range(38)]
        self.assertTrue(analyze_playback(ordered, 16)["cycle_evidence"])
        self.assertFalse(analyze_playback(ordered[:-1] + [(ordered[-1][0] + 1, 5)], 16)["cycle_evidence"])
        self.assertFalse(analyze_playback(ordered + [(i*300_000_000, 5) for i in range(38, 46)], 16)["cycle_evidence"])


if __name__ == "__main__":
    unittest.main()

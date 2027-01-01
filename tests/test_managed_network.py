"""Offline tests only. No discovery, launches, controller leases, consent or signing."""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest

TOOLS=Path(__file__).resolve().parents[1]/"tools"
sys.path[:0]=[str(TOOLS),str(TOOLS/"managed"),str(TOOLS/"k16")]
import ImportK16
import NetworkInputs
import mod_network as network
import plugin_chat as chat
import renderer
import history_control


class NetworkTests(unittest.TestCase):
    def setUp(self):
        self.binding=dict(id="V41A.K18.V41",itemHash="a"*64)
        self.item=dict(id=self.binding["id"],kind="hybrid",case="K18",layer="L4",client="V41",
                       clientBuild="47.3.22",clientLoader="Forge",minecraft="1.20.1",
                       jars=["ChatImage-2.0.0+1.20.1+forge.jar","ChatImage-2.0.0+1.16.5+bukkit.jar"],
                       jarHashes=["b"*64,"c"*64],deployment="dual",controls=["mod","dual"],
                       checks=["K18","S01","N01","N02","N03","N04"])
        self.cfg=dict(loader="Forge",mc="1.20.1",build="47.3.22",client="V41")
        self.srv=dict(itemHash=self.binding["itemHash"],loader="forge",loaderVersion="47.3.22",header="Trials",
                      files={"HyObserver.jar":network.HY},trace=network.TRACE,release="2.0.0")

    def test_k18_separate_complete_controls_and_exact_embedded_loader(self):
        self.assertEqual([("mod","N04"),("dual","N04")],network.contract(self.item,self.cfg,self.srv,self.binding))
        self.assertNotIn(self.item["jarHashes"][1],network.expected_mods(self.item,self.srv,"mod").values())
        self.assertIn(self.item["jarHashes"][1],network.expected_mods(self.item,self.srv,"dual").values())
        for bad in (dict(controls=["dual"]),dict(clientBuild="47.4.32"),dict(deployment="plugin"),dict(jars=[])):
            with self.assertRaises(ValueError):
                network.contract(dict(self.item,**bad),self.cfg,self.srv,self.binding)

    def test_hybrid_k16_has_reconnect_and_no_server_mod(self):
        item=dict(self.item,case="K16",checks=["K16","N01","N02","N03","N04","N05","R01"],controls=[],
                  deployment="plugin",jars=self.item["jars"][::-1],jarHashes=self.item["jarHashes"][::-1])
        self.assertEqual([("plugin","N05"),("plugin","R01")],network.contract(item,self.cfg,self.srv,self.binding))
        self.assertEqual(3,len(network.expected_mods(item,self.srv,"plugin")))
        self.assertNotIn(item["jarHashes"][1],network.expected_mods(item,self.srv,"plugin").values())

    def test_duplicate_channels_and_missing_disable_warn_are_rejected(self):
        state="plugin=2.0.0/false mod=true ownIn=0 ownOut=false allIn=0 allOut=false TrChat=missing PlaceholderAPI=missing"
        lines=["Trials",network.WARNING,*["[HyObserver]: HYEVIDENCE stage="+k+" "+state
                                      for k in ("QUERY","QUERY","OBSERVER_STOP")]]
        raw="\n".join(lines)
        network.check_provider(raw,self.srv,"dual")
        for changed in [raw.replace(network.WARNING,""),raw.replace("ownOut=false","ownOut=true",1),
                        raw.replace("allIn=0","allIn=1",1),raw+"\n"+lines[-1],raw.replace("HyObserver","other")]:
            with self.assertRaises(ValueError):
                network.check_provider(changed,self.srv,"dual")

    def test_native_requires_both_classes_from_selected_mod(self):
        path="D:/test/mods/ChatImage.jar"
        text="\n".join(f"[class,load] {name} source: union:/{path}#1!/" for name in network.TYPES)
        self.assertEqual(2,len(network.class_origins(text,path,False)))
        with self.assertRaises(ValueError):
            network.class_origins(text.replace("mods/", "other/",1),path,False)
        with self.assertRaises(ValueError):
            network.class_origins(text.splitlines()[0],path,False)

    def test_chat_plugin_controls_are_not_cross_counted(self):
        k13=dict(self.item,kind="plugin",case="K13",planId="L25",client="V23",clientLoader="Fabric",
                 clientBuild="0.20.1",minecraft="1.21.8",deployment="none",checks=["K13","R04"],controls=[],jars=["client.jar"])
        self.assertEqual([("G2",True,False),("G2",True,True)],chat.controls(k13))
        with self.assertRaises(ValueError):
            chat.controls(dict(k13,jars=["plugin.jar","client.jar"]))
        k17=dict(k13,case="K17",deployment="plugin",jars=["plugin.jar","client.jar"],controls=["G1","G2","G3"],
                 checks=["K17","N01","N02","N03","N04"])
        self.assertEqual(10,len(chat.controls(k17)))
        self.assertEqual(5,len(chat.controls(dict(k17,planId="P25"))))
        with self.assertRaises(ValueError):
            chat.controls(dict(k17,client="V09"))
        for deployment in ("mod","plugin"):
            target=dict(self.item,case="K17",checks=["K17","N01","N02","N03","N04"],planId="V41A",
                        id="V41A.K17.V41."+deployment,deployment=deployment,controls=["G1","G2","G3"],
                        jars=["mod.jar"] if deployment=="mod" else ["plugin.jar","mod.jar"])
            self.assertEqual(5,len(chat.controls(target)))
            self.assertNotIn(target["jars"][0],chat.plugins(target,"G2"))
            self.assertEqual(deployment=="plugin",target["jars"][0] in chat.plugins(target,"G3"))

    def test_ncr_controls_do_not_conflate_g2_and_g3(self):
        item=dict(self.item,kind="native",case="K03",checks=["K03","N01","N02","N03","N04","N05","R01"],
            serverTarget="No Chat Reports 2.0.3",deployment="mod-addon",controls=["G1","G2","G3"])
        server=dict(self.srv,header=None,ncr=dict(target=item["serverTarget"],file="target.jar",addon="a"*64,
                    loader="Forge",build=self.cfg["build"],mc=self.cfg["mc"]))
        groups=network.contract(item,self.cfg,server,self.binding)
        self.assertEqual(groups,[("mod","N05"),("mod","R01"),("standalone","N01"),("combined","N05"),("combined","R01")])
        self.assertEqual({"mods/target.jar":"a"*64},network.expected_mods(item,server,"standalone"))
        self.assertNotIn("mods/target.jar",network.expected_mods(item,server,"mod"))
        self.assertIn("mods/target.jar",network.expected_mods(item,server,"combined"))

    def test_shader_switch_requires_active_backend_correct_pack_and_no_fallback(self):
        state=dict(renderer="GPU",scale=2,worldSeed=73,sodium=True,iris=True,
            backend="net.caffeinemc.mods.sodium.client.render.SodiumWorldRenderer",active=True,pack="NeutralV25.zip",
            error=False,fallback=False)
        renderer.backend(state,"on","G3","V25")
        for bad in (dict(active=False),dict(pack="other"),dict(fallback=True),dict(error=True),dict(scale=3)):
            with self.assertRaises(ValueError):
                renderer.backend(dict(state,**bad),"on","G3","V25")
        self.assertEqual([s[1] for s in renderer.scenario(dict(case="K11",planId="V25"),"G3") if s[0]=="backend"],
                         ["off","on","off"])

    def test_search_cannot_ignore_a_missing_duplicate_or_reversed_history(self):
        history_control.order([dict(text="B"),dict(text="A (x2)")],["A","B"])
        for bad in (["A (x2)","B"],["B","A"],["B","A","A"]):
            with self.assertRaises(ValueError):
                history_control.order([dict(text=v) for v in bad],["A","B"])

    @unittest.skipUnless(os.getenv("RUNNER_TEST_HISTORY"),"local historical fixture not selected")
    def test_published_fixes_read_only_against_the_original_build_reports(self):
        project=Path(os.environ["RUNNER_TEST_HISTORY"])
        source=project/"tests/.local"
        args=argparse.Namespace(project=project,manifest=source/"compat-fix-1230/distribution/ChatImage-2.0.0-builds.json",
            reports_root=source/"reports",csv=None,patch=[],artifacts=None,read_only=True,
            adopt_fixes=project/"outputs/k16-dual-20261230/final-546d554b/summary.json",output=TOOLS)
        found=ImportK16.select_release(args)
        self.assertEqual(found["mode"],"READ_ONLY")
        self.assertEqual(found["products"],45)
        self.assertEqual(set(found["pins"]),{"Bukkit","V31","V33","V34","V35","V37","V44","V46"})
        self.assertEqual(len(found["changes"]),6)
        self.assertEqual(found["pins"]["V33"],found["pins"]["V34"])

    @unittest.skipUnless(os.getenv("RUNNER_TEST_HISTORY"),"local historical fixture not selected")
    def test_real_partner_inputs_compile_lock_and_select_preserved_link_controls(self):
        source=Path(os.environ["RUNNER_TEST_HISTORY"])/"tests/.local"
        class Inspect:
            def add(self,name,file,expected):
                self_case.assertEqual(ImportK16.digest(file),expected,name)
                return expected
        self_case=self
        for case in ("P11","P25","L25"):
            class Existing(Inspect):
                def __getitem__(self,k):
                    return {"sha256":"test"}
            NetworkInputs.partner_inputs(ImportK16,Existing(),source,case)
            folder=source/"compat-2125/plugin/chat-plugins"
            direct=chat.settings(folder,case,False,False)
            prefixed=chat.settings(folder,case,True,False)
            self.assertNotIn("K17PREFIX",json.dumps(direct))
            self.assertIn("K17PREFIX",json.dumps(prefixed))
            self.assertTrue(all("eula" not in file for file in prefixed))
            self.assertEqual("K17DENY" in json.dumps(prefixed),case=="L25")

    @unittest.skipUnless(os.getenv("RUNNER_TEST_HISTORY"),"local historical fixture not selected")
    def test_trchat_and_legacy_inputs_are_only_read_for_pinned_hashes(self):
        source=Path(os.environ["RUNNER_TEST_HISTORY"])/"tests/.local"
        lock=TOOLS.parent/".local/matrix-pack/matrix-drivers.json"
        owner=self
        class Inspect:
            def add(self,name,file,expected=None):
                if expected:
                    owner.assertEqual(ImportK16.digest(file),expected,name)
                else:owner.assertTrue(file.is_file())
            def tree(self,*unused):pass
            def jdk(self,*unused):pass
            def data(self,*unused):pass
            def assets(self,file,sha):
                owner.assertEqual(ImportK16.digest(file,"sha1"),sha)
                return file.stem
        NetworkInputs.trchat_inputs(ImportK16,Inspect(),source)
        for loader,build in [("Forge","47.3.22"),("Forge","47.4.32"),("Fabric","0.20.1")]:
            with self.subTest(loader=loader,build=build):
                cfg=NetworkInputs.legacy_inputs(ImportK16,Inspect(),source,loader,build,{},lock)
                self.assertGreater(len(cfg["classpath"]),20)
        NetworkInputs.arc_fabric(ImportK16,Inspect(),source,"1.21.1","0.16.14",{})
        for key,version in [("V50","21.1.269"),("V50A","21.1.192")]:
            with self.subTest(key=key):
                NetworkInputs.neo_1211(ImportK16,Inspect(),source,key,"1.21.1",version,{})


if __name__=="__main__":
    unittest.main()

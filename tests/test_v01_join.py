"""Offline first-join tests against the packaged observer with only compile signatures, never Minecraft."""
import argparse
from hashlib import sha256
from pathlib import Path
import io
import json
import os
import subprocess
import sys
import unittest
import zipfile

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/"tools"))
import BuildV01Join as b

@unittest.skipUnless(os.getenv("CI_V01_TEST_ROOT"),"requires prepared local 1.16.5 test inputs")
class V01Test(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.output=Path(os.environ["CI_V01_TEST_ROOT"])
        cls.folder=cls.output/"bukkit"
        cls.java=Path(os.environ["CI_V01_TEST_JDK"])/"bin"
        cls.index=json.loads((cls.folder/"delta.json").read_bytes())
        h=cls.index["observers"][b.BASE]
        body=b.sealed(cls.folder/"catalog/objects"/h,h)
        cls.jar=cls.folder/"compiled-observer.jar"
        if cls.jar.exists():
            b.sealed(cls.jar,h)
        else:
            cls.jar.write_bytes(body)
        cls.cp=os.pathsep.join(map(str,[cls.jar,cls.folder/"classes"]))
        b.invoke(cls.java/"javac.exe","-proc:none","-encoding","UTF-8","-cp",cls.cp,"-d",cls.folder/"classes",
                 ROOT/"tests/VerifyV01Join.java")

    def check_transition(self,scenario,**change):
        run="20261231-124417-f47064ee"
        env=dict(os.environ,CHATIMAGE_JOIN="127.0.0.1:65001",CHATIMAGE_ROLE="network-A",CHATIMAGE_NODE="local",
                 CHATIMAGE_EVIDENCE=str(self.output/"isolated"/run),CHATIMAGE_EXPECTED_SHA256=b.PRODUCT,
                 CHATIMAGE_LEASE="450b3cfd0ef34193b785eb3b73a4d76b")
        env.update(change)
        result=subprocess.run([self.java/"java.exe","-Xverify:all","-XX:ActiveProcessorCount=2","-Xmx96m",
                               "-Dchatimage.test.run="+run,"-cp",self.cp,"chatimage.tests.VerifyV01Join",scenario],
            stdin=subprocess.DEVNULL,capture_output=True,env=env,timeout=20,creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertEqual(result.returncode,0,result.stderr[-380:])
        self.assertEqual(result.stdout.count(b"CI_V01_LOCAL_JOIN"),1 if scenario=="title" else 0)

    def test_title_waits_for_overlay_and_connects_once(self):
        self.check_transition("title")
        self.check_transition("title",CHATIMAGE_ROLE="network-B")

    def test_active_auto_join_and_recovery_are_untouched(self):
        for key in ("vanilla","joined","online","left","recovery","integrated"):
            with self.subTest(key=key):
                self.check_transition(key)

    def test_rejects_nonlocal_target_wrong_lease_and_non_network_role(self):
        for key,value in [("CHATIMAGE_JOIN","192.0.2.1:25565"),("CHATIMAGE_JOIN","127.0.0.1:65536"),
                          ("CHATIMAGE_JOIN","127.0.0.1:0"),("CHATIMAGE_NODE","remote"),("CHATIMAGE_ROLE","solo"),
                          ("CHATIMAGE_LEASE","wrong"),("CHATIMAGE_EVIDENCE","bad"),("CHATIMAGE_EXPECTED_SHA256","bad")]:
            with self.subTest(key=key,value=value):
                self.check_transition("invalid",**{key:value})

    def test_jar_changes_only_observer_and_helper(self):
        for name in ("bukkit","native","recovery"):
            folder=self.output/name
            meta=json.loads((folder/"delta.json").read_bytes())
            for src,dst in meta["observers"].items():
                with zipfile.ZipFile(folder/(src+".jar")) as before,zipfile.ZipFile(folder/"catalog/objects"/dst) as after:
                    self.assertEqual(set(after.namelist())-{n for n in before.namelist() if not n.endswith("/")},
                                     {"chatimage/tests/FirstJoin.class"})
                    self.assertEqual([n for n in before.namelist() if not n.endswith("/") and before.read(n)!=after.read(n)],
                                     ["chatimage/tests/ChatImageNetwork.class"])
                    self.assertTrue(b"chatimage/tests/FirstJoin" in after.read("chatimage/tests/ChatImageNetwork.class"))
                    self.assertFalse(any(n.startswith("net/minecraft/") for n in after.namelist()))
                    if src==b.RESTART:
                        self.assertIn(b"discardedCache",after.read("chatimage/tests/Recovery.class"))

if __name__=="__main__":
    unittest.main()

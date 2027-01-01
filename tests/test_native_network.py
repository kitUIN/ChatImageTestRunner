"""Offline controls for native network sessions. No JVM, game or network access."""
import copy
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

TOOLS = Path(__file__).resolve().parents[1]/"tools"
sys.path[:0] = [str(TOOLS), str(TOOLS/"managed"), str(TOOLS/"k16")]
import ImportK16 as api
import NetworkInputs as inputs
import mod_network as network


class ExtendedNativeTests(unittest.TestCase):
    def setUp(self):
        self.item = dict(id="V41.network-full.V41", planId="V41", kind="native", case="network-full",
            layer="L4", server="Forge", build="47.4.32", client="V41", clientBuild="47.4.32",
            clientLoader="Forge", minecraft="1.20.1", jars=["ChatImage-2.0.1+1.20.1+forge.jar"],
            jarHashes=["a"*64], deployment="mod", controls=[],
            checks=["N01","N02","N03","N04","N05","N06","R01"])
        self.cfg = dict(client="V41", loader="Forge", build="47.4.32", mc="1.20.1")
        self.srv = dict(loader="forge", loaderVersion="47.4.32", itemHash="b"*64, header=None)
        self.binding = dict(id=self.item["id"], itemHash="b"*64)

    def test_full_requires_both_sessions_and_exact_client(self):
        self.assertEqual([("mod","N06"), ("mod","R01")],
                         network.contract(self.item, self.cfg, self.srv, self.binding))
        for change in (dict(checks=self.item["checks"][:5]), dict(checks=self.item["checks"][:-1]),
                       dict(planId="V33"), dict(deployment="mod-addon"), dict(controls=["G1"]),
                       dict(server="Fabric"), dict(build="47.3.22")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                network.contract(dict(self.item, **change), self.cfg, self.srv, self.binding)
        old = dict(self.item, id="V41.network.V41", case="network", checks=self.item["checks"][:5])
        self.assertEqual([("mod","N05")],network.contract(old,self.cfg,self.srv,dict(self.binding,id=old["id"])))

    def test_confirmed_sender_absence_is_required_through_first_download(self):
        names = {"A":"ChatImageA","B":"ChatImageB"}
        both, alone = list(names.values()), [names["B"]]
        for through, states in [("N06",[both,both,alone,alone]), ("R01",[both,both,alone,both,alone,both,both])]:
            with self.subTest(through=through):
                rosters = [[i,v] for i,v in enumerate(states)]
                log = "\n".join(f"Server: There are {len(v)} of a max of 4 players online: {', '.join(v)}" for v in states)
                network.verify_native_rosters(through,rosters,log,names)
                with self.assertRaises(ValueError):
                    network.verify_native_rosters(through,rosters,log.replace("1 of a max","2 of a max"),names)
                with self.assertRaises(ValueError):
                    network.verify_native_rosters(through,rosters[:-1],log,names)
                with self.assertRaises(ValueError):
                    network.verify_native_rosters(through,rosters,log.replace("online: ChatImageB","online: ChatImageA"),names)

    def test_obsolete_observer_is_blocked(self):
        data = io.BytesIO()
        with zipfile.ZipFile(data, "w") as target:
            target.writestr("Probe.class", b"CHATIMAGE_RELEASE CHATIMAGE_SUITE N05 world-")
        with zipfile.ZipFile(data) as jar, self.assertRaisesRegex(ValueError, "N06"):
            inputs.require_extended_observer(api, jar)

    def test_neo_observer_is_rebound_only_in_new_content_store_entry(self):
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            f = directory/"ChatImage-2.0.1+1.21.0+neoforge.jar"
            descriptor = "META-INF/neoforge.mods.toml"
            with zipfile.ZipFile(f, "w") as z:
                z.writestr(descriptor, 'modId="chatimage"\nversion="2.0.1+1.21.0+neoforge" # mandatory')
            original = directory/"legacy.jar"
            with zipfile.ZipFile(original, "w") as z:
                z.writestr(descriptor, '[[dependencies.ci_neo_test]]\nmodId="chatimage"\ntype="required"\nversionRange="[2.0.0,2.0.1)"\n')
                z.writestr("Probe.class", b"preserve")
            row = dict(plan_id="V50",server_jar=f.name,kind="native",server="NeoForge",runtime_mc="1.21.1",build="21.1.269")
            store = api.Store(directory/"output")
            profile = api.Profile(store)
            old = profile.add("observer.jar",original,api.digest(original))
            meta = profile.data("observer.json",dict(driver=old,mc="1.21.1",neo="21.1.269"))
            with self.assertRaises(ValueError):
                inputs.bind_observer(api,profile,"V50",dict(row,build="21.1.192"),{f.name:f})
            inputs.bind_observer(api,profile,"V50",row,{f.name:f})
            target = profile["observer.jar"]["sha256"]
            self.assertNotEqual(old,target)
            self.assertEqual(old,api.digest(original))
            self.assertEqual(old,api.digest(store.objects/old))
            self.assertNotEqual(meta,profile["observer.json"]["sha256"])
            self.assertEqual(target,api.read(store.objects/profile["observer.json"]["sha256"])["driver"])
            with zipfile.ZipFile(store.objects/target) as z:
                self.assertEqual(b"preserve",z.read("Probe.class"))
                self.assertIn(b'versionRange="[2.0.1+1.21.0+neoforge]"',z.read(descriptor))

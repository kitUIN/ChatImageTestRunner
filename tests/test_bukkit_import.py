"""Offline tests for versioned, content-addressed K15/K16 installation imports."""
import csv
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import ImportK16 as imp


class BukkitImportTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.store = imp.Store(self.root/"store")
        (self.root/"version.txt").write_text("2.0.1\n")
        self.manifest = self.root/"ChatImage-jar/ChatImage-2.0.1-builds.json"
        self.manifest.parent.mkdir()
        self.plugin = "ChatImage-2.0.1+1.16.5+bukkit.jar"
        self.client = "ChatImage-2.0.1+1.20.1+forge.jar"
        self.matrix = self.root/"matrix.csv"
        self.server = dict(plan_id="P11",kind="plugin",runtime_mc="1.20.1",server="Paper",build="#196",
                           screening="候选",server_jar=self.plugin,client_refs="V41")
        self.branch = dict(plan_id="V41",kind="native",runtime_mc="1.20.1",server="Forge",build="47.4.32",
                           screening="候选",server_jar=self.client,client_refs="V41")
        release = dict(version="2.0.1",protocol=2,targets={})
        self.plan = dict(version=2,items=["P11.K16.V41"],products={})
        for key,file in [("bukkit-1.16.5",self.plugin),("forge-1.20",self.client)]:
            jar = self.manifest.parent/"2.0.1"/file
            jar.parent.mkdir(exist_ok=True)
            jar.write_bytes(file.encode())
            self.plan["products"][file] = imp.digest(jar)
            release["targets"][key] = dict(file=key.split("-")[0]+"/"+file,sha256=imp.digest(jar),
                                           minecraft=file.split("+")[1])
        imp.write(self.manifest,release)
        self.write_rows()

    def write_rows(self):
        with self.matrix.open("w", encoding="utf8", newline="") as f:
            writer=csv.DictWriter(f,fieldnames=list(self.server))
            writer.writeheader()
            writer.writerows([self.server,self.branch])
        self.plan["csvSha256"]=imp.digest(self.matrix)

    def test_current_project_and_exact_product_pins(self):
        self.assertEqual(self.manifest,imp.release_manifest(self.root,None))
        rows,_=imp.plugin_rows(self.matrix,self.plan)
        _,paths,_=imp.resolve_products(self.plan,rows,self.manifest,[],None)
        self.assertEqual(set(paths),{self.client,self.plugin})
        self.plan["products"][self.client]="a"*64
        with self.assertRaisesRegex(ValueError,"needs SHA-256"):
            imp.resolve_products(self.plan,rows,self.manifest,[],None)
        del self.plan["products"][self.plugin]
        with self.assertRaisesRegex(ValueError,"product set"):
            imp.resolve_products(self.plan,rows,self.manifest,[],None)
        (self.root/"version.txt").write_text("../old")
        with self.assertRaisesRegex(ValueError,"project version"):
            imp.release_manifest(self.root,None)

    def test_screening_and_csv_identity_before_copy(self):
        with self.assertRaisesRegex(ValueError,"CSV hash"):
            imp.plugin_rows(self.matrix,dict(self.plan,csvSha256="0"*64))
        for field,value in [("runtime_mc","1.20"),("kind","hybrid"),("screening","阻塞")]:
            with self.subTest(field=field),patch.dict(self.branch,{field:value}):
                self.write_rows()
                with self.assertRaisesRegex(ValueError,"K16 branch"):
                    imp.plugin_rows(self.matrix,self.plan)
        self.server["screening"]="阻塞"
        self.write_rows()
        with self.assertRaisesRegex(ValueError,"K15"):
            imp.plugin_rows(self.matrix,self.plan)

    def test_older_installation_needs_matching_manifest_and_restart_evidence(self):
        runtime=self.root/"runs/P11/001/server"
        (runtime/"plugins").mkdir(parents=True)
        (runtime/"server.jar").write_bytes(b"server")
        old=runtime/"plugins"/self.plugin.replace("2.0.1","2.0.0")
        old.write_bytes(b"old-plugin")
        release=self.root/"old.json"
        imp.write(release,dict(version="2.0.0",protocol=2,targets={"bukkit-1.16.5":dict(
            minecraft="1.16.5",file="bukkit/"+old.name,sha256=imp.digest(old))}))
        boot=dict(exit=0,closed=True,rebind=True,ready=dict(enabled="true",world="w1",pluginVersion="2.0.0"))
        original=dict(id="P11",server="Paper",build="#196",mc="1.20.1",plugin=old.name,
                      pluginSha256=imp.digest(old),manifestSha256=imp.digest(release),
                      boots=[dict(boot,postWorld={"uid":"a"}),dict(boot,preWorld={"uid":"a"})])
        evidence=runtime.parent/"evidence.json"
        imp.write(evidence,original)
        args=(self.root,"P11",self.server,self.plan["products"][self.plugin])
        with self.assertRaisesRegex(ValueError,"previous-manifest"):
            imp.server_record(*args,None)
        previous=imp.prior_bukkit(release)
        self.assertEqual((runtime,original),imp.server_record(*args,previous))
        original["boots"][1]["preWorld"]={"uid":"different"}
        imp.write(evidence,original)
        with self.assertRaisesRegex(ValueError,"K15 installation evidence"):
            imp.server_record(*args,previous)
        old.write_bytes(b"unexpected")
        with self.assertRaisesRegex(ValueError,"pinned Bukkit"):
            imp.server_record(*args,previous)

    def test_network_profile_and_exact_legacy_loader(self):
        src=imp.Profile(self.store)
        lib="game/libraries/cpw/mods/bootstraplauncher/1.0.0.jar"
        for path in [lib,"observer.jar","j17/bin/java.exe","py/python.exe"]:
            src.add(path,path.encode())
        cfg=dict(mc="1.20.1",client="V41",loader="Forge",build="47.4.32",java=17,classpath=[lib],api=None)
        src.data("client.json",cfg)
        lock=dict(clientId="V41",minecraft="1.20.1",loader="Forge",build="47.4.32",java=17,files=src.seal())
        manifest=self.root/"network.json"
        imp.write(manifest,dict(version=1,profiles={"V41":lock}))
        with self.assertRaisesRegex(ValueError,"bundle SHA-256"):
            imp.network_bundle(manifest,"a"*64)
        target=imp.Profile(imp.Store(self.root/"destination"))
        bundle=({"V41":lock},self.store.objects)
        with self.assertRaisesRegex(ValueError,"identity"):
            imp.network_client(target,bundle,"V41",dict(self.branch,build="47.3.22"))
        self.assertEqual(cfg,imp.network_client(target,bundle,"V41",self.branch))
        self.assertIn("observer.json",target)
        src.add("game/mods/unexpected.jar",b"extra")
        lock["files"]=src.seal()
        with self.assertRaisesRegex(ValueError,"unexpected native network file"):
            imp.network_client(target,bundle,"V41",self.branch)

    def test_incremental_network_bundles_are_disjoint_and_pinned(self):
        a,b = self.root/"a.json",self.root/"b.json"
        imp.write(a,dict(version=1,profiles={"V41":{}}))
        imp.write(b,dict(version=1,profiles={"V42":{}}))
        pins=[imp.digest(a),imp.digest(b)]
        self.assertEqual(set(imp.network_bundles([a,b],pins)),{"V41","V42"})
        with self.assertRaisesRegex(ValueError,"each network bundle"):
            imp.network_bundles([a,b],pins[:1])
        with self.assertRaisesRegex(ValueError,"bundle SHA-256"):
            imp.network_bundles([a,b],pins[::-1])
        with self.assertRaisesRegex(ValueError,"duplicate client"):
            imp.network_bundles([a,a],[pins[0]]*2)

    def test_forge_1202_observer_has_an_independent_format_18_copy(self):
        source=self.root/"observe.jar"
        with zipfile.ZipFile(source,"w") as z:
            z.writestr("observer.class",b"test")
        sha=imp.digest(source)
        imp.write(self.root/"manifest.json",dict(mc="1.20.2",loader="Forge",version="48.1.0",driver=sha))
        profile=imp.Profile(self.store)
        meta=imp.observer(profile,self.root,"1.20.2","Forge","48.1.0")
        self.assertNotEqual(sha,meta["driver"])
        self.assertEqual(sha,imp.digest(source))
        with zipfile.ZipFile(self.store.objects/meta["driver"]) as z:
            self.assertEqual(json.loads(z.read("pack.mcmeta"))["pack"]["pack_format"],18)

    def test_peer_binding_is_per_server_and_preserves_verified_original(self):
        src=imp.Profile(self.store)
        data=io.BytesIO()
        with zipfile.ZipFile(data,"w") as z:
            z.writestr("chatimage/tests/ChatImageWire.class",b"prefix\x01\x00\x09CICompat\x01suffix")
            z.writestr("other.class",b"no change")
        old=src.add("observer.jar",data.getvalue())
        src.data("observer.json",dict(driver=old))
        pins=[]
        for key in ("P11","L11"):
            profile=imp.Profile(self.store)
            profile.update(src)
            with patch.dict(imp.PEERS,{old:b"CICompat"}):
                imp.bind_bukkit_peer(profile,key)
            meta=imp.document(self.store.objects/profile["observer.json"]["sha256"])
            self.assertEqual(meta["originalDriver"],old)
            pins.append(meta["driver"])
            with zipfile.ZipFile(self.store.objects/meta["driver"]) as z:
                self.assertEqual(z.read("other.class"),b"no change")
                self.assertEqual(z.read("chatimage/tests/ChatImageWire.class"),
                                 b"prefix\x01\x00\x07CIF"+key.encode()+b"\x01suffix")
        self.assertNotEqual(*pins)
        self.assertEqual(data.getvalue(),(self.store.objects/old).read_bytes())

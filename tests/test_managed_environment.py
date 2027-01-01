"""No games or installed launchers. Exercise the trusted import boundary."""
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import ImportK16 as importer
import ResourceReview as review
from k16.driver import check_java_version, java_home


class JavaVersionTests(unittest.TestCase):
    def test_private_java_homes_require_explicit_host_mapping(self):
        from unittest.mock import patch
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp).resolve()
            with patch.dict("os.environ", {"JAVA_HOME": str(home)}, clear=True):
                with self.assertRaises(KeyError):
                    java_home("j17")
            homes = {"j17": str(home), "server-jdk": str(home), "j21": "relative"}
            with patch.dict("os.environ", {"CIT_JAVA_HOMES": json.dumps(homes)}):
                self.assertEqual(home, java_home("j17"))
                self.assertEqual(home, java_home("server-jdk"))
                with self.assertRaises(ValueError):
                    java_home("j21")
                with self.assertRaises(KeyError):
                    java_home("j8")

    def test_legacy_and_modern_jdk_headers(self):
        for major, response in [
            ("8", b'openjdk version "1.8.0_422"\r\nOpenJDK Runtime Environment (Zulu 8.80.0.17-CA-win64)'),
            ("8", b'java version "1.8.0_432"\n'),
            ("8", b'openjdk version "8"'),
            ("16", b'openjdk version "16.0.2" 2021-07-20\r\n'),
            ("17", b'Picked up JAVA_TOOL_OPTIONS: -Xmx128m\nopenjdk version "17.0.12" 2024-07-16'),
            ("21", b'java version "21.0.4" 2024-07-16 LTS'),
            ("25", b'openjdk version "25.0.5.1" 2026-10-20 LTS'),
        ]:
            with self.subTest(response=response):
                check_java_version(response, major)

    def test_wrong_major_nonliteral_separator_and_ambiguous_headers_are_rejected(self):
        for major, response in [
            ("8", b'openjdk version "16.0.2"'),
            ("16", b'openjdk version "1.8.0_422"'),
            ("8", b'openjdk version "1.80.0"'),
            ("8", b'openjdk version "1x8.0_422"'),
            ("8", rb'openjdk version "1\.8.0_422"'),
            ("17", b'openjdk version "1.17.0_422"'),
            ("17", b'openjdk version "170.0.2"'),
            ("17", b'openjdk version "17.abc"'),
            ("17", b'openjdk version "8"\nopenjdk version "17"'),
            ("17", b'not a JDK version "17"'),
            ("17", b''),
        ]:
            with self.subTest(response=response), self.assertRaisesRegex(ValueError, "JDK version mismatch"):
                check_java_version(response, major)


class EnvironmentTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.store = importer.Store(self.root/"inventory")
        self.profile = importer.Profile(self.store)

    def test_dynamic_fml_libraries_are_not_selected_from_classpath_only(self):
        game = self.root/"client"
        for lib in ("fmlloader", "fmlcore", "javafmllanguage"):
            jar = game/"libraries"/lib/"version"/(lib+".jar")
            jar.parent.mkdir(parents=True)
            jar.write_bytes(lib.encode())
        (game/"libraries/eula.json").write_text("{}")
        self.profile.tree("game/libraries", game/"libraries", lambda p: p.suffix==".jar")
        self.assertEqual(3,len(self.profile))
        self.assertIn("game/libraries/fmlcore/version/fmlcore.jar",self.profile)

    def test_legacy_observer_repair_is_reproducible_and_leaves_original_untouched(self):
        path = self.root/"observe.jar"
        with zipfile.ZipFile(path,"w") as archive:
            archive.writestr("test/Trace.class", b"example")
        old = importer.digest(path)
        (self.root/"manifest.json").write_text(json.dumps(dict(mc="1.19.2",loader="Forge",version="43.5.0",driver=old)))
        for _ in range(2):
            meta = importer.observer(self.profile,self.root,"1.19.2","Forge","43.5.0")
            self.assertEqual(old, importer.digest(path))
            self.assertNotEqual(old,meta["driver"])
            with zipfile.ZipFile(self.store.objects/meta["driver"]) as archive:
                self.assertEqual(9,json.loads(archive.read("pack.mcmeta"))["pack"]["pack_format"])
        path.write_bytes(b"wrong input")
        with self.assertRaisesRegex(ValueError,"observer"):
            importer.observer(self.profile,self.root,"1.19.2","Forge","43.5.0")

    def test_reimport_repairs_bad_content_and_review_detects_manifest_tampering(self):
        data=b"resource"
        sha=self.profile.add("game/a.jar",data)
        self.profile.add("other/a.jar",data)
        self.assertEqual(1,len(list(self.store.objects.iterdir())))
        (self.store.objects/sha).write_bytes(b"bad")
        importer.Store(self.store.objects.parent).put(data)
        self.assertEqual(data,(self.store.objects/sha).read_bytes())
        lock=self.profile.seal()
        catalog=self.store.objects.parent/"catalog.json"
        catalog.write_text(json.dumps(dict(version=1,profiles=dict(P01=dict(files=lock)))))
        self.assertEqual(["game/a.jar","other/a.jar"],review.resources(catalog)[sha]["names"])
        (self.store.objects/lock["sha256"]).write_text("[]")
        with self.assertRaisesRegex(ValueError,"manifest"):
            review.resources(catalog)

    def test_asset_digest_is_verified_before_it_enters_inventory(self):
        sha = hashlib.sha1(b"expected").hexdigest()
        source=self.root/"objects"/sha[:2]/sha
        source.parent.mkdir(parents=True)
        source.write_bytes(b"wrong")
        index=self.root/"indexes/1.19.json"
        index.parent.mkdir()
        index.write_text(json.dumps({"objects":{"x.png":{"hash":sha}}}))
        with self.assertRaisesRegex(ValueError,"asset mismatch"):
            self.profile.assets(index,importer.digest(index,"sha1"))
        with self.assertRaisesRegex(ValueError,"unsafe"):
            self.profile.add("../outside",b"x")


class WorkspaceProductsTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        self.reports = root/"reports"
        self.build = self.reports/"successful"
        (self.build/"jars").mkdir(parents=True)
        self.name = "ChatImage-2.0.0+1.18.2+forge.jar"
        self.key = "forge-1.18.2"
        self.file = self.build/"jars"/self.name
        self.file.write_bytes(b"pinned workspace build")
        self.hash = importer.digest(self.file)
        self.artifact = dict(file=self.name, release="2.0.0+1.18.2+forge", target=self.key, build_mc="1.18.2",
                             mod_version="2.0.0", code_version="2.0.0", commit="1"*40, input_sha256="2"*64,
                             size=self.file.stat().st_size, sha256=self.hash, core_sha256="3"*64)
        self.manifest = root/"release.json"
        self.base = dict(version="2.0.0", code_version="2.0.0", protocol=2, core_sha256="3"*64,
                         targets={self.key: dict(file="forge/"+self.name, minecraft="1.18.2",
                                                sha256="4"*64, input_sha256="5"*64)})
        self.manifest.write_text(json.dumps(self.base))
        self.plan = dict(items=["P03.K16.V33", "P04.K16.V34"],
                         artifacts=dict(V33=self.hash, V34=self.hash))
        self.rows = {i: dict(server_jar=self.name) for i in ("P03", "P04", "V33", "V34")}
        self.save()

    def save(self, **changes):
        targets = {self.key: self.artifact}
        fingerprint = hashlib.sha256(json.dumps(targets, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
        (self.build/"artifacts.json").write_text(json.dumps(dict(format=1, targets=targets, sha256=fingerprint)))
        report = dict(ok=True, stage="build", instance="build", source="worktree", target=self.key,
                      artifact=self.artifact, base_commit="1"*40, minecraft_version="1.18.2",
                      input_sha256=self.artifact["input_sha256"], mod_version="2.0.0", code_version="2.0.0")
        report.update(changes)
        (self.build/"report.json").write_text(json.dumps({self.key: report}))

    def resolve(self, patches=()):
        return importer.resolve_products(self.plan, self.rows, self.manifest, patches, self.reports)

    def test_exact_workspace_pins_use_the_selected_report_without_mutating_the_release(self):
        (self.reports/"unrelated").mkdir()
        (self.reports/"unrelated/artifacts.json").write_text("{")
        release, files, reports = self.resolve()
        self.assertEqual("2"*64, release["targets"][self.key]["input_sha256"])
        self.assertEqual(self.hash, release["targets"][self.key]["sha256"])
        self.assertEqual({self.name: self.file}, files)
        self.assertEqual({self.key: self.build.name}, reports)
        self.assertEqual(self.base, json.loads(self.manifest.read_text()))
        self.assertEqual(b"pinned workspace build", self.file.read_bytes())

    def test_conflicting_shared_hashes_unknown_pins_and_unavailable_builds_are_diagnostic(self):
        self.plan["artifacts"]["V34"] = "a"*64
        with self.assertRaisesRegex(ValueError, "conflicting"):
            self.resolve()
        self.plan["artifacts"] = dict(V33="a"*64, V34="a"*64)
        with self.assertRaisesRegex(ValueError, r"V33,V34.*forge-1.18.2.*SHA-256 a{64}"):
            self.resolve()
        self.plan["artifacts"]["V37"] = "a"*64
        with self.assertRaisesRegex(ValueError, "out-of-scope"):
            self.resolve()

    def test_workspace_must_have_a_matching_successful_build_and_valid_metadata(self):
        for change in (dict(ok=False), dict(stage="prepare"), dict(instance="client"),
                       dict(source="release"), dict(base_commit="6"*40), dict(input_sha256="7"*64),
                       dict(minecraft_version="1.18.1"), dict(artifact={})):
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, "report.json"):
                self.save(**change)
                self.resolve()
        for field, bad in (("core_sha256", "8"*64), ("target", "forge-1.19"), ("file", "../"+self.name),
                           ("size", 1), ("mod_version", "1.0"), ("code_version", "1.0"), ("input_sha256", "bad")):
            old = self.artifact[field]
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "successful"):
                self.artifact[field] = bad
                self.save()
                self.resolve()
            self.artifact[field] = old

    def test_invalid_fingerprint_or_mutated_jar_never_falls_back_to_unpinned_bytes(self):
        path = self.build/"artifacts.json"
        doc = json.loads(path.read_text())
        doc["sha256"] = "9"*64
        path.write_text(json.dumps(doc))
        with self.assertRaisesRegex(ValueError, "fingerprint"):
            self.resolve()
        self.save()
        self.file.write_bytes(b"X"*self.artifact["size"])
        with self.assertRaisesRegex(ValueError, "size or SHA-256"):
            self.resolve()

    def test_existing_patch_still_works_without_reports_and_requires_the_same_core(self):
        patch = self.reports/"patch.json"
        self.base["targets"][self.key]["sha256"] = self.hash
        patch.write_text(json.dumps(self.base))
        (self.reports/"2.0.0").mkdir()
        jar = self.reports/"2.0.0"/self.name
        jar.write_bytes(self.file.read_bytes())
        _, files, reports = importer.resolve_products(self.plan, self.rows, self.manifest, [patch], None)
        self.assertEqual(jar, files[self.name])
        self.assertFalse(reports)
        self.base["code_version"] = "2.0.1"
        patch.write_text(json.dumps(self.base))
        with self.assertRaisesRegex(ValueError, "incompatible patch"):
            self.resolve([patch])


if __name__=="__main__":
    unittest.main()

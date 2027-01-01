"""Offline coverage of exact native client locks and the integrated-world adapter."""
from pathlib import Path
import json
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

TOOLS = Path(__file__).resolve().parents[1]/"tools"
sys.path[:0] = [str(TOOLS), str(TOOLS/"managed"), str(TOOLS/"k16")]
import BuildNativeSolo as build
import fabric_client as driver


def context(branch):
    lock = build.LOCKS[branch]
    cfg = dict(loader=lock["loader"], java=lock["java"], build=lock["build"], mc=lock["mc"],
               observer="a"*64, client=branch, product="b"*64, api=None, addons={})
    item = dict(kind="native", case="single", layer="L2", deployment="client", id=f"{branch}.single.{branch}",
                planId=branch, client=branch, minecraft=lock["mc"], server=cfg["loader"], clientLoader=cfg["loader"],
                build=lock["build"], clientBuild=lock["build"], controls=[], jarHashes=[cfg["product"]],
                jars=[lock["product"]], checks=["boot", "world", "chat", "media", "gif"])
    return item, cfg


class NativeSolo(unittest.TestCase):
    def test_v44_pack_metadata_for_normal_and_input_observers(self):
        for branch in ("V44", "V46"):
            for input_mode in (False, True):
                with self.subTest(branch=branch, input_mode=input_mode), tempfile.TemporaryDirectory() as tmp:
                    work = Path(tmp)
                    release = work / "release.jar"
                    with zipfile.ZipFile(release, "w"):
                        pass
                    with patch.object(build, "execute"), patch.object(build, "jdk", return_value=work):
                        jar = build.compile_observer(branch, {}, dict(java=17, classpath=[]), work,
                                                     work, work, release, input_mode=input_mode)
                    with zipfile.ZipFile(jar) as archive:
                        self.assertEqual("ci-input.mixins.json" in archive.namelist(), input_mode)
                        if branch == "V44":
                            meta = json.loads(archive.read("pack.mcmeta"))["pack"]
                            self.assertEqual(meta["pack_format"], 18)
                            self.assertTrue(meta["description"])
                        else:
                            self.assertNotIn("pack.mcmeta", archive.namelist())

    def test_all_twenty_branches_have_self_contained_sources(self):
        self.assertEqual(len(build.LOCKS), 20)
        for branch, spec in build.LOCKS.items():
            with self.subTest(branch=branch):
                item, cfg = context(branch)
                self.assertEqual(driver.contract(item,cfg), ["solo"])
                self.assertEqual(driver.installed(item, cfg, "solo"),
                                 {spec["product"]: cfg["product"], "observer.jar": cfg["observer"]})
                code = "\n".join(build.sources(branch,spec).values())
                self.assertNotIn("ChatImageWire.install", code)
                self.assertNotIn("startConnecting", code)
                self.assertNotIn("network-A", code)
                self.assertNotRegex(code, r"@[A-Z_]+@")
                self.assertTrue('save("world", world)' in code or '"world.json"' in code)
                for marker in ("CHATIMAGE_RELEASE","CHAT_SENT","events.jsonl","frames.csv",
                               "getSingleplayerServer", "isPublished", "isCreative", "CI-World-"):
                    self.assertTrue(marker in code, marker)

    def test_1181_uses_its_actual_world_creation_contract(self):
        # 1.18.2 introduced Writable and a dedicated settings record that 1.18.1 cannot link.
        v33 = build.world("V33")
        self.assertNotIn("builtinCopy", v33)
        self.assertNotIn("DedicatedServerProperties.WorldGenProperties", v33)
        for method in ("m_123086_", "m_64647_", "m_91202_"):
            self.assertIn(method, v33)
        self.assertIn("DedicatedServerProperties.WorldGenProperties", build.world("V34"))

    def test_native_contract_rejects_substitutions(self):
        item, cfg = context("V31")
        for fields in [dict(layer="L4"),dict(clientBuild="36.2.30"),dict(minecraft="1.18.1"),dict(case="network"),
                       dict(controls=["G1"]),dict(checks=["boot"]),dict(deployment="dual"),dict(jarHashes=["c"*64])]:
            with self.subTest(fields=fields), self.assertRaises(ValueError):
                driver.contract(dict(item, **fields), cfg)
        for fields in [dict(api="api.jar"),dict(addons={"extra.jar":"0"*64}),dict(observer="unverified"),
                       dict(mc="1.20.1"),dict(product="c"*64)]:
            with self.subTest(fields=fields), self.assertRaises(ValueError):
                driver.contract(item, dict(cfg, **fields))

    def test_async_capture_waits_before_reporting(self):
        for branch in ("V54","V56","V57","V58"):
            code = "\n".join(build.sources(branch,build.LOCKS[branch]).values())
            self.assertIn("pending.incrementAndGet()", code)
            self.assertIn("pending.decrementAndGet()", code)
            self.assertIn("pending.get()", code)

    def test_missing_or_mutated_object_fails_before_compile(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            lock = build.put(folder,b"observer")
            self.assertEqual(build.checked_object(folder,lock).read_bytes(),b"observer")
            (folder/lock["sha256"]).write_bytes(b"substitu")
            with self.assertRaises(ValueError):
                build.checked_object(folder,lock)
            with self.assertRaises(ValueError):
                build.checked_object(folder,dict(lock,sha256="../unknown"))

"""Offline checks for adapter provisioning. No Java processes or existing game caches."""
import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import MatrixFabric
import MatrixK16


class DriverProvisioningTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.jar = self.file("2.0.0/ChatImage-2.0.0+1.20+fabric.jar", b"new client")
        self.actual = MatrixK16.digest(self.jar)
        self.original = hashlib.sha256(b"observer build input").hexdigest()
        self.row = dict(server_jar=self.jar.name, server="Fabric", build="0.20.1",
                        runtime_mc="1.20", screening="候选")
        self.manifest = self.file("builds.json", json.dumps(dict(protocol=2, version="2.0.0", targets={
            "fabric-1.20": dict(file="fabric/" + self.jar.name, sha256=self.actual)})).encode())

    def file(self, name, content):
        target = self.root / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(content)
        return target

    def test_manifest_selects_the_tested_jar_and_rejects_wrong_bytes(self):
        self.assertEqual(MatrixK16.load_release(self.manifest)(self.row), self.jar)
        other = self.file("other/builds.json", self.manifest.read_bytes())
        self.file("other/2.0.0/" + self.jar.name, b"old client")
        with self.assertRaisesRegex(ValueError, "release digest"):
            MatrixK16.load_release(other)(self.row)

    def test_observer_index_is_derived_from_plan_and_installed_drivers(self):
        rows = {"V08": self.row, "P10": dict(screening="候选", kind="plugin", runtime_mc="1.20",
                                              client_refs="V08", server="Paper", build="#17")}
        rows["V08"]["kind"] = "native"
        snapshot = dict(plan=rows, jars={self.jar.name: dict(sha256=self.original)})
        self.assertFalse(list(MatrixK16.branches(self.root, rows, snapshot, None)))
        index = self.file("custom.json", b'[{"id":"P10","client":"V08"}]')
        custom = list(MatrixK16.branches(self.root, rows, snapshot, index))
        self.file("tests/.local/cluster-fabric-1230/drivers/V08/observer.jar", b"test observer")
        self.assertEqual(list(MatrixK16.branches(self.root, rows, snapshot, None)), custom)
        self.assertEqual(custom[0]["sha256"], self.original)

    def test_single_player_installs_new_manifest_bytes_independently_of_build_input(self):
        files = {name: self.file(name, name.encode()) for name in
                 ["client", "index", "api", "java.exe", "probe.jar", "fixtures.py"]}
        files[self.jar.name] = self.jar
        spec = dict(id="V08", mc="1.20", api=MatrixK16.digest(files["api"]),
                    product=self.original, index="test", assets="test")
        for key in ("client", "index"):
            spec[key + "_sha1"] = hashlib.sha1(files[key].read_bytes()).hexdigest()
        files["runtime.json"] = self.file("runtime.json", json.dumps(spec).encode())
        item = dict(planId="V08", client="V08", case="single", clientLoader="Fabric",
                    clientBuild="0.20.1", minecraft="1.20", jars=[self.jar.name], jarHashes=[self.actual],
                    checks=["boot", "world", "chat", "media", "gif"], controls=[])
        data = dict(item=item, inputs=files, binding=dict(challenge="1" * 32))

        def create_game(task, product, observer, folder):
            self.assertEqual(task["sha256"], self.actual)
            self.assertEqual(product, self.jar)
            (folder / "mods").mkdir(parents=True)
            (folder / "config").mkdir()
            return folder

        forge = SimpleNamespace(game_directory=create_game, game_command=lambda *args: [],
                                gradle_env=lambda home: dict(PATH=os.defpath))
        with patch.dict(sys.modules, {"clients": SimpleNamespace(forge=forge)}), patch.object(sys, "path", sys.path[:]):
            _, _, environment, _ = MatrixFabric.prepare(data, self.root)
            self.assertEqual(environment["CHATIMAGE_EXPECTED_SHA256"], self.actual)
            item["jarHashes"] = [self.original]
            with self.assertRaisesRegex(ValueError, "wrong single-player branch"):
                MatrixFabric.prepare(data, self.root)


if __name__ == "__main__":
    unittest.main()

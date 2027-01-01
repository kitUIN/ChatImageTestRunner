"""Check that the new minimal profile can never count a full Fabric API installation."""
from pathlib import Path
import sys
import unittest

tools = Path(__file__).resolve().parents[1] / "tools"
sys.path[:0] = [str(tools / "managed"), str(tools / "k16")]
import fabric_client as client


class MinimalClient(unittest.TestCase):
    def test_installed_files_and_contract_are_disjoint(self):
        item = dict(kind="native", clientLoader="Fabric", clientBuild="0.20.1", planId="V09",
                    client="V09", layer="L2", minecraft="1.20.1", jarHashes=["a"*64], jars=["product.jar"],
                    controls=[], checks=["boot","world","chat","media","gif"], case="single-minimal")
        cfg = dict(loader="Fabric", build="0.20.1", client="V09", mc="1.20.1",
                   observer="b"*64, addons={}, api=None, apiHash=None)
        full = dict(cfg, api="fabric-api.jar", apiHash="c"*64)
        self.assertEqual(client.contract(item,cfg), ["solo"])
        self.assertEqual(set(client.installed(item,cfg,"solo")), {"observer.jar","product.jar"})
        for wrong in (full, dict(cfg,apiHash="c"*64), dict(cfg,addons={"extra.jar":"d"*64})):
            with self.assertRaises(ValueError):
                client.contract(item,wrong)
        item["case"]="single"
        with self.assertRaises(ValueError):
            client.contract(item,cfg)
        self.assertEqual(client.contract(item,full),["solo"])
        self.assertIn("fabric-api.jar",client.installed(item,full,"solo"))

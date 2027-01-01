"""Controlled counterexamples for the minimum-install native extension adapter. Never game evidence."""
import io
from pathlib import Path
import sys
import tempfile
import unittest
from PIL import Image
TOOLS = Path(__file__).resolve().parents[1]/"tools"
sys.path[:0] = [str(TOOLS), str(TOOLS/"managed"), str(TOOLS/"k16")]
import BuildNativeSolo
import BuildSoloExtras as build
import solo_extras as extra
from test_native_solo import context


class SoloExtras(unittest.TestCase):
    def test_separate_view_preserves_all_six_programs_and_binds_new_markers(self):
        origin, run = "http://127.0.0.1:41290", "20270101-010203-5cbeea23"
        urls = extra.urls(origin, run)
        for branch, mc in (("V24", "1.21.9"), ("V25", "1.21.10")):
            item, cfg = context("V41")
            item.update(planId=branch, client=branch, minecraft=mc, server="Fabric", clientLoader="Fabric",
                        build="0.20.1", clientBuild="0.20.1", jars=["ChatImage-2.0.1+1.21.9+fabric.jar"],
                        id=f"{branch}.single-view.{branch}", case="single-view", checks=list(extra.VIEW))
            cfg.update(client=branch, mc=mc, loader="Fabric", build="0.20.1", java=21, soloExtra=1)
            split = dict(item, id=f"{branch}.single-view-no-reload.{branch}", case="single-view-no-reload",
                         checks=["commands", "parse", "confirm", "layout", "history", "recovery"])
            extra.contract(item, cfg)
            extra.contract(split, cfg)
            full = extra.program(item, urls)
            tasks = extra.program(split, urls)
            self.assertEqual([action for action in full if action[1] != "reload"], tasks)
            self.assertEqual(["before", "reload", "after"], [a[0] for a in full if a[1] == "reload"])
            self.assertEqual(set(split["checks"]), {case for _,case,_ in tasks})
            self.assertNotIn("/chatimage reload", [cmd.get("text") for _,_,cmd in tasks])
            self.assertNotEqual(extra.body(run, item, "fresh"), extra.body(run, split, "fresh"))
            for invalid in (dict(item, checks=split["checks"]), dict(split, checks=item["checks"]),
                            dict(split, id=item["id"]), dict(split, checks=split["checks"][:-1])):
                with self.assertRaises(ValueError):
                    extra.contract(invalid, cfg)
            for override in (dict(java=17), dict(api="api.jar"), dict(addons={"x":"y"}),
                             dict(loader="Forge"), dict(mc="1.21.8"), dict(soloExtra=2)):
                with self.assertRaises(ValueError):
                    extra.contract(split, dict(cfg, **override))
        with self.assertRaises(ValueError):
            extra.checks({"case":"single-view-no-reload", "planId":"V23"})

    def test_source_bindings_and_scope(self):
        self.assertEqual(30,len(build.FABRIC))
        for key,spec in BuildNativeSolo.LOCKS.items():
            item,cfg = context(key)
            item.update(id=f"{key}.single-view.{key}",case="single-view")
            item["checks"] = extra.checks(item)
            cfg.update(soloExtra=1)
            extra.contract(item,cfg)
            text = "\n".join(build.forge_sources(key,spec).values())
            self.assertNotRegex(text,r"@[A-Z_]+@")
            for expected in ("extra(mc,op)","decisionTime","historyFirst","textureRegistered","wallEnd"):
                self.assertIn(expected,text)
            self.assertNotIn("getSystemClipboard()",text)
            self.assertEqual(key!="V31","reload" in item["checks"])
            self.assertEqual(key!="V31","commands" in item["checks"])
            for patch in (dict(api="extra"),dict(addons={"foreign.jar":"b"*64}),dict(soloExtra=0),dict(product="f"*64)):
                with self.assertRaises(ValueError):
                    extra.contract(item,dict(cfg,**patch))
            for patch in (dict(id=f"{key}.single.{key}"),dict(checks=["chat"]),dict(controls=["G2"])):
                with self.assertRaises(ValueError):
                    extra.contract(dict(item,**patch),cfg)

    def test_case_program_order(self):
        for branch in ("V31","V41","V54"):
            item,cfg = context(branch)
            item.update(id=f"{branch}.single-view.{branch}",case="single-view")
            u = extra.urls("http://127.0.0.1:41000","20261231-114419-0a030006")
            steps = extra.program(item,u)
            self.assertEqual(set(extra.checks(item)),set(c for _,c,_ in steps))
            self.assertEqual(len(steps),len(set(label for label,_,_ in steps)))
            self.assertEqual(["gateCancel","gateAccept","image","gate"],
                             [cmd["mode"] for _,case,cmd in steps if case=="confirm"])
            self.assertEqual([u["a"],u["b"],u["a"]],
                             [cmd["url"] for _,case,cmd in steps if case=="history" and "url" in cmd])
            self.assertEqual(["bad","bad","image"],[cmd["mode"] for _,case,cmd in steps if case=="recovery"])
            self.assertEqual(404,extra.body("test",item,"missing")[1])
            self.assertNotEqual(extra.body("test",item,"a"),extra.body("test",item,"b"))
            self.assertNotEqual(extra.body("test",item,"a"),extra.body("next",item,"a"))

    def test_wrong_frame_marker_hidden_and_clipping_rejected(self):
        item = {"id":"V41.single-view.V41"}
        raw,_,marker = extra.body("test",item,"a")
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            away = Image.new("RGB",(854,480),(16,0,16))
            copied = away.copy()
            chart = Image.open(io.BytesIO(raw)).resize((320,160),Image.Resampling.NEAREST)
            copied.paste(chart,(44,122),chart)
            away.save(folder/"2-away.png")
            copied.save(folder/"2-shown.png")
            copied.save(folder/"2-again.png")
            reply = dict(box=[22,61,160,80],gui=[427,240],scale=2,pointer=[16,198],limit=160,
                         canPreview=True,texture="id",hitTime=5,returnTime=9,wallEnd=10)
            extra.verify_static(folder,2,reply,marker)
            for patch in (dict(pointer=[0,0]),dict(box=[320,61,160,80]),dict(scale=0),
                          dict(returnTime=11),dict(canPreview=False),dict(limit=96)):
                with self.assertRaises(ValueError):
                    extra.verify_static(folder,2,dict(reply,**patch),marker)
            with self.assertRaises(ValueError):
                extra.verify_static(folder,2,reply,"ffffff00")
            copied.save(folder/"2-away.png")
            with self.assertRaises(ValueError):
                extra.verify_static(folder,2,reply,marker)


if __name__=="__main__": unittest.main()

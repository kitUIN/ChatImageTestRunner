"""Offline protocol and negative replay tests. These do not launch or emulate game sessions."""
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
TOOLS=Path(__file__).resolve().parents[1]/"tools"
sys.path[:0]=[str(TOOLS),str(TOOLS/"managed"),str(TOOLS/"k16")]
import BuildNativeSolo
import BuildSoloExtras
import solo_input as driver
import solo_extras
from test_native_solo import context


class InputTests(unittest.TestCase):
    def test_26x_uses_the_target_mouse_and_keyboard_constants(self):
        template = (BuildNativeSolo.ROOT / "ChatProbe26.java.in").read_text(encoding="utf8")
        for n in (26, 27, 28, 29, 30, 56, 57, 58):
            for editing in (False, True):
                with self.subTest(branch=n, editing=editing):
                    source = BuildSoloExtras.actions(f"V{n}", template, {} if editing else None)
                    prefix = "com.mojang.blaze3d.platform.InputConstants."
                    self.assertEqual(source.count("MouseButtonInfo(" + prefix + "MOUSE_BUTTON_LEFT,0)"),
                                     3 if editing else 1)
                    self.assertNotIn("MouseButtonInfo(0,0)", source)
                    self.assertNotRegex(source, r"KeyEvent\(25[678],")
                    suffix = ",0,0,false)" if n in (29, 30) else ",0,0)"
                    for key, count in (("RETURN", 4), ("TAB", 2), ("ESCAPE", 1)):
                        self.assertEqual(source.count("KeyEvent(" + prefix + "KEY_" + key + suffix),
                                         count if editing else int(key == "RETURN"))
                    self.assertIn("Confirmation click missed", source)
                    self.assertIn("Missing confirmation prompt", source)
                    self.assertIn("Dialog result or parent differs", source)

    def test_explicit_input_and_preview_eligibility(self):
        for branch,spec in BuildNativeSolo.LOCKS.items():
            item,cfg=context(branch)
            cfg.update(soloExtra=2)
            for mode in ("single-input","single-attachment","single-preview"):
                item.update(case=mode,id=f"{branch}.{mode}.{branch}")
                if mode=="single-preview" and branch not in ("V35","V37"):
                    with self.assertRaises(ValueError): driver.checks(item)
                    continue
                item.update(checks=driver.checks(item))
                solo_extras.contract(item,cfg)
                with self.assertRaises(ValueError): solo_extras.contract(item,dict(cfg,soloExtra=1))
            src=BuildSoloExtras.forge_sources(branch,spec,True)
            self.assertIn("InputSources.java",src)
            code="\n".join(src.values())
            self.assertNotRegex(code,r"@[A-Z_]+@")
            self.assertNotIn(".getSystemClipboard()",code)
            self.assertIn("Frame.decode(bytes)",code)
            self.assertIn("Missing isolated clipboard mixins",code)
            self.assertIn("ci_wire",code)

    def test_no_old_wire_or_draft_data(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp)
            for kind,text,valid in [("SUGGEST","/ci_control",True),("SEND","ci-draft://private",False),
                                    ("PREVIEW","file:///abc",False),("UNSAFE","",False)]:
                values=[("OBSERVING",""),("BEGIN",""),(kind,text),("END","")]
                data=[dict(n=i+1,time=i,type=k,text=v,mode="draft") for i,(k,v) in enumerate(values)]
                path=root/"wire.jsonl"
                path.write_text("".join(json.dumps(e)+"\n" for e in data),encoding="ascii")
                if valid:
                    driver.groups(root,["draft"])
                    with self.assertRaises(ValueError): driver.groups(root,["other"])
                    path.write_bytes(path.read_bytes().rstrip())
                with self.assertRaises(ValueError): driver.groups(root,["draft"])

    def test_replay_requires_all_chunks_and_unique_terminal(self):
        data,_=driver.fixture("run",{"id":"V09.single-attachment.V09"},7)
        for upload in (True,False):
            size=24576
            init,param,end=(16,17,18) if upload else (19,20,36)
            def e(kind,out,**attrs): return dict(type="V2",kind=kind,out=out,**attrs)
            info=dict(size=len(data),sha=hashlib.sha256(data).hexdigest())
            rows=[e(init,True,**info),e(param,False,chunk=size,**info)]
            for i,j in enumerate(range(0,len(data),size)):
                chunk=data[j:j+size]
                rows.append(e(32,upload,index=i,len=len(chunk),raw=hashlib.sha256(chunk).hexdigest()))
            rows.extend([e(34,upload),e(end,not upload,**info)])
            for i,row in enumerate(rows): row["n"]=i+1
            self.assertGreater(driver.transfer(rows,data,upload),2)
            for bad in (rows[:-1],rows+[rows[-1]],rows[:2]+rows[3:],rows[::-1],
                        rows[:2]+[dict(rows[2],raw="0"*64)]+rows[3:]):
                with self.assertRaises(ValueError): driver.transfer(bad,data,upload)


if __name__=="__main__": unittest.main()

"""Offline control tests. These never create a game receipt, start a game or run a worker."""
from copy import deepcopy
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, call, patch
import json
import sys
import tempfile
import unittest

TOOLS=Path(__file__).resolve().parents[1]/"tools"
sys.path[:0]=[str(TOOLS),str(TOOLS/"managed"),str(TOOLS/"k16")]
import BuildNativeRecovery as build
import mod_network
import recovery_native as native
import recovery_replay as replay


class RecoveryTests(unittest.TestCase):
    def setUp(self):
        self.cfg=dict(client="V41",loader="Forge",build="47.4.32",mc="1.20.1",
                      recovery=dict(version=1,observer="a"*64,base="b"*64,expiry="c"*64))
        self.srv=dict(loader="forge",loaderVersion="47.4.32",header=None,itemHash="d"*64,observer="a"*64)
        self.item=dict(planId="V41",client="V41",kind="native",layer="L4",clientLoader="Forge",
                       deployment="mod",controls=[],minecraft="1.20.1",server="Forge",clientBuild="47.4.32",
                       build="47.4.32",jars=["ChatImage-2.0.1+1.20.1+forge.jar"],jarHashes=["e"*64])
        self.ref="ci://"+"4"*32+".gif"
        self.tx="5"*32
        self.source=bytes(range(256))*18
        self.nego=dict(features=23,max_chunk=4096,max_file=10000,download=10000)

    def test_six_separate_contracts_no_plugin_or_foreign_observer(self):
        for case in native.CASES:
            item=dict(self.item,id=f"V41.{case}.V41",case=case,checks=[case])
            binding=dict(id=item["id"],itemHash=self.srv["itemHash"])
            self.assertEqual([("empty" if case=="R04" else "mod",case)],
                             mod_network.contract(item,self.cfg,self.srv,binding))
            for change in [dict(kind="hybrid"),dict(checks=["R01"]),dict(deployment="dual"),dict(client="V09"),
                           dict(build="47.3.22"),dict(controls=["G1"]),dict(id="V41.network-full.V41")]:
                with self.subTest(case=case,change=change),self.assertRaises(ValueError):
                    native.contract(dict(item,**change),self.cfg,self.srv,binding)
            for change in [dict(style={"file":"addon"}),dict(observer="b"*64),dict(itemHash="e"*64)]:
                with self.assertRaises(ValueError):
                    native.contract(item,self.cfg,dict(self.srv,**change),binding)

    def test_empty_server_waits_for_both_world_frames_before_chat(self):
        for case in native.CASES:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as tmp:
                session=Mock(session=dict(through=case,players={}),clients={},seq=dict(server=4))
                session.event.side_effect=lambda role, kind, **kw: dict(player=role)
                def player(role,*args):
                    folder=Path(tmp)/role
                    folder.mkdir()
                    return SimpleNamespace(out=folder,trace=folder/"events.jsonl")
                def wait(label,predicate):
                    self.assertFalse(predicate())
                    session.action.assert_not_called()
                    session.roster.assert_not_called()
                    (session.clients[label[0]].out/"world-1.png").touch()
                    self.assertTrue(predicate())
                session.wait.side_effect=wait
                with patch.object(native.mp,"Player",player), patch.object(native.mp,"events",return_value=[dict(seq=3)]):
                    native.login(session,{},None,None,None,[])
                self.assertEqual([c.args[0] for c in session.wait.call_args_list],
                                 ["A first world frame","B first world frame"] if case=="R04" else [])
                self.assertEqual([c.args[0] for c in session.event.call_args_list if c.args[1]=="WELCOME"],
                                 [] if case=="R04" else ["A","B"])
                session.roster.assert_called_once_with("AB")
                self.assertEqual(session.action.call_args_list,[call("A","TEXT"),call("B","TEXT")])
                self.assertEqual(session.event.call_args_list[-2:],[call("A","TEXT_RECEIVED"),call("B","TEXT_RECEIVED")])
                session.barrier.assert_called_once_with("READY",server=4,A=3,B=3)

    def test_empty_server_missing_frame_blocks_text(self):
        session=Mock(session=dict(through="R04",players={}),clients={})
        session.event.side_effect=lambda role, kind, **kw: dict(player=role)
        session.wait.side_effect=[True,ValueError("B first world frame")]
        with patch.object(native.mp,"Player",return_value=SimpleNamespace(out=Path("missing"))):
            with self.assertRaisesRegex(ValueError,"B first world frame"):
                native.login(session,{},None,None,None,[])
        session.action.assert_not_called()
        session.barrier.assert_not_called()

    def test_pinned_plan_only(self):
        plan=dict(version=2,products={"a":"b"},csvSha256="3"*64,items=["V09.mod-server","V09.network-full.V09"])
        ids=build.select(plan,["V09"])["items"]
        self.assertEqual(["V09.mod-server",*[f"V09.{k}.V09" for k in native.CASES]],ids)
        for change in [dict(reuseBatch="old"),dict(items=plan["items"]+["V09.K01.V09"]),
                       dict(items=["V09.network-full.V09"]),dict(items=plan["items"]+["V09"])]:
            with self.assertRaises(ValueError):
                build.select(dict(plan,**change),["V09"])

    def test_hashed_index_requires_own_frames(self):
        for case in native.CASES:
            item=dict(self.item,case=case)
            evidence={k:dict(file="s/run/"+v) for k,v in
                      {case:"verified.json","environment":"session.json","events":"events/A.jsonl","exit":"server.json",
                       "frame":native.first_frame(case)}.items()}
            receipt=dict(status="PASS",checks=[case],controls=[],jarHashes=item["jarHashes"],evidence=evidence)
            native.check_index(receipt,"run",item)
            with self.assertRaises(ValueError):
                native.check_index(receipt,"other",item)
            receipt["evidence"][case]["file"]="s/run/receipt.json"
            with self.assertRaises(ValueError):
                native.check_index(receipt,"run",item)

    def trace(self,upload=False,cut=False):
        raw=self.source
        records=[]
        def event(t,**fields):
            records.append(dict(type=t,seq=len(records)+1,monotonic_ns=len(records)+1,transfer_id=self.tx,**fields))
        file=dict(size=len(raw),sha256=replay.sha(raw))
        chunk=dict(start=0,chunk_size=4096)
        if upload:
            event("PUT",**file)
            event("ACCEPT",**chunk)
        else:
            event("GET",ref=self.ref)
            event("META",ref=self.ref,**file,**chunk)
            event("ACK",next=0)
        for i,block in enumerate([raw[:4096],raw[4096:]]):
            if cut and i:
                event("DOWNLOAD_CUT",index=1)
                event("ACK",next=1)
                return records
            event("DATA",index=i,codec=0,raw_len=len(block),wire_len=len(block),sha256=replay.sha(block))
        event("FIN")
        if upload:
            event("STORED",ref=self.ref,ttl_seconds=86400,**file)
        else:
            event("RECEIVED")
        return records

    def test_exact_transfer_and_replay_rejects_duplicates_or_wrong_content(self):
        for upload in (True,False):
            events=self.trace(upload)
            def validate(rows):
                c=replay.Cursor(rows)
                _,details=replay.transport(c,self.nego,self.source,set(),ref=None if upload else self.ref,multi=True)
                self.assertEqual(2,details["chunks"])
                c.finish()
            validate(events)
            for bad in (events[:-1],events+[events[-1]],events[:-2]+events[-3:],
                        [dict(e,transfer_id="a"*32) if e["type"]=="DATA" else e for e in events],
                        [dict(e,sha256="b"*64) if e["type"]=="DATA" else e for e in events],
                        [dict(e,codec=4) if e["type"]=="DATA" else e for e in events]):
                with self.assertRaises(ValueError):
                    validate(bad)

    def test_first_chunk_ack_may_arrive_after_interception(self):
        good=self.trace(cut=True)
        for records in (good,good[:-2]+[good[-1],good[-2]]):
            c=replay.Cursor(records)
            _,d=replay.transport(c,self.nego,self.source,set(),ref=self.ref,cut=True,multi=True)
            self.assertEqual((1,2),(d["chunks"],d["expected"]))
            c.finish()
        for bad in (good[:-1],self.trace(),good[:-2]+[dict(good[-2],index=2),good[-1]],
                    good[:-1]+[dict(good[-1],next=2)]):
            with self.assertRaises(ValueError):
                replay.transport(replay.Cursor(bad),self.nego,self.source,set(),ref=self.ref,cut=True,multi=True)

    def test_raw_requires_hello_without_codec_flags(self):
        offer=dict(type="HELLO",features=20,max_file=40960,max_chunk=4096)
        welcome=dict(offer,type="WELCOME",features=16)
        self.assertEqual(16,replay.limits(replay.Cursor([offer,welcome]),raw=True)["features"])
        with self.assertRaises(ValueError):
            replay.limits(replay.Cursor([dict(offer,features=21),welcome]),raw=True)
        with self.assertRaises(ValueError):
            replay.limits(replay.Cursor([offer,dict(welcome,features=17)]))

    def test_expiry_ttl_ref_body_and_cleanup(self):
        refs=[self.ref,self.ref.replace("4","7")]
        hashes=["a"*64,"b"*64]
        doc=dict(run="example",before=100,after=86400101,ttl=86400,entries=[
            dict(ref=ref,sha256=digest,created=99,absent=True) for ref,digest in zip(refs,hashes)])
        replay.expiry(doc,"example",refs,hashes)
        for field,value in [("created",200),("absent",False),("ref",refs[1]),("sha256",hashes[1])]:
            data=deepcopy(doc)
            data["entries"][0][field]=value
            with self.assertRaises(ValueError):
                replay.expiry(data,"example",refs,hashes)
        with self.assertRaises(ValueError):
            replay.expiry(dict(doc,after=86400100),"example",refs,hashes)

    def test_identity_and_no_truncated_or_duplicate_events(self):
        self.assertEqual("c50fae525a983d32b436f6c1fc3f8f72",replay.offline_id("ChatImageA"))
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            path=root/"events/A.jsonl"
            path.parent.mkdir()
            e=dict(type="LOADED",endpoint="A",case_id="N01",session_id=root.name,seq=1,step=0,monotonic_ns=4,generation=1)
            line=json.dumps(e)+"\n"
            path.write_text(line)
            self.assertEqual([e],replay.timeline(root,dict(through="R07"),"A",3))
            for bad in (line.strip(),line+line,line.replace("{",'{"type":"JOINED",'),line.replace('"A"','"B"')):
                path.write_text(bad)
                with self.assertRaises(ValueError):
                    replay.timeline(root,dict(through="R07"),"A",3)

    def test_dual_requires_two_held_uploads_before_release(self):
        review=object.__new__(replay.Review)
        review.n=1
        review.control=replay.Cursor([dict(type="DUAL",seq=2,step=1,observed={})])
        bad=[dict(type=t,seq=n,step=1,transfer_id="1"*32,barrier=2,file_name="1.gif")
             for n,t in enumerate(["BEGIN","DUPLEX_BEGIN","PUT","ACCEPT","UNLOCKED","ACCEPT_HELD","DATA"],1)]
        review.events=dict(A=bad)
        with self.assertRaisesRegex(ValueError,"coexist"):
            review.duplex()

    def test_disk_failure_must_keep_isolated_marker_without_a_backing_copy(self):
        review=object.__new__(replay.Review)
        review.case="R07"
        review.run="example"
        with tempfile.TemporaryDirectory() as tmp:
            review.root=Path(tmp)
            def inspect():
                rows=[dict(type="WRITE_RESTORED",original=False,marker=replay.sha(b"example"))]
                review.cache(replay.Cursor(rows),self.ref,"B",1,self.source)
            marker=review.root/"blocked.bin"
            marker.write_bytes(b"example")
            inspect()
            marker.write_bytes(b"other")
            with self.assertRaises(ValueError):
                inspect()
            marker.write_bytes(b"example")
            path=review.root/"cache/B/1.bin"
            path.parent.mkdir(parents=True)
            path.write_bytes(self.source)
            with self.assertRaises(ValueError):
                inspect()

    def test_restart_distinguishes_errors_from_residual_downloads(self):
        clean=dict(type="DISCARDED",ref=self.ref,samples=0,disk_delta=0,visible=False,entry=False,in_flight=False,error="NONE")
        for error in ("NONE","NO_ATTACHMENT_CHANNEL","ATTACHMENT_UNAVAILABLE"):
            self.assertEqual(error,replay.discarded(replay.Cursor([dict(clean,error=error)]),self.ref))
        for key,invalid in [("error","INTEGRITY_FAILED"),("error","TIMEOUT"),("entry",True),("in_flight",True),
                            ("samples",1),("disk_delta",1),("visible",True),("ref","other"),("samples",False)]:
            with self.subTest(key=key),self.assertRaises(ValueError):
                replay.discarded(replay.Cursor([dict(clean,**{key:invalid})]),self.ref)
        for field in clean:
            if field=="type": continue
            bad=clean.copy()
            del bad[field]
            with self.subTest(missing=field),self.assertRaises(ValueError):
                replay.discarded(replay.Cursor([bad]),self.ref)

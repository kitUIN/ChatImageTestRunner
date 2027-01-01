"""Offline counterexamples for the three-group K01 observer and its add-on locks."""
import hashlib
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import MatrixHistory as history


class HistoryTests(unittest.TestCase):
    def setUp(self):
        self.events = [dict(type="JOINED")] + [dict(type="CHAT_SENT", message=message)
                                              for message in ("plain", "count", "count")]
        self.inputs = [dict(input=text, binding="key.keyboard.t", chatClass="net.minecraft.class_408",
                            messages=[dict(text="<MatrixSolo> plain")], heads=[])
                       for text in ("plain", "plain-edit", "count", "count", "continue")]
        self.inputs[-1]["messages"] = [dict(text="<MatrixSolo> count §7(x2)")]
        self.inputs[-1]["heads"] = [dict(name="MatrixSolo", opacity=1)]

    def verify(self, group="G3", heads=True):
        return history.verify_chat(group, self.inputs, self.events, "plain", "count", heads)

    def test_chatimage_alone_and_both_addon_groups_must_show_different_behavior(self):
        self.assertEqual(self.verify("G2"), self.verify("G3"))
        with self.assertRaises(ValueError):
            self.verify("G1")
        self.inputs[-1]["messages"] = [dict(text="count"), dict(text="count")]
        self.assertEqual(len(self.verify("G1")), 2)
        for group in ("G2", "G3"):
            with self.assertRaises(ValueError):
                self.verify(group)

    def test_chat_heads_must_actually_render_the_player(self):
        self.inputs[-1]["heads"][0]["name"] = "different player"
        self.verify(heads=False)
        with self.assertRaisesRegex(ValueError, "Chat Heads"):
            self.verify()

    def test_replayed_event_duplicate_chat_or_substituted_binding_fails(self):
        self.events.append(self.events[1])
        with self.assertRaisesRegex(ValueError, "outbound"):
            self.verify()
        self.events.pop()
        self.inputs[1]["messages"].append(dict(text="plain"))
        with self.assertRaisesRegex(ValueError, "repeated"):
            self.verify()
        self.inputs[1]["messages"].pop()
        self.inputs[1]["binding"] = "other key"
        with self.assertRaisesRegex(ValueError, "binding"):
            self.verify()

    def test_target_and_dependency_require_exact_plan_and_file_digest(self):
        with tempfile.TemporaryDirectory() as temp:
            local = Path(temp)
            book = local / "compat-plan-20261229"
            book.mkdir()
            root = local / "compat-2125/native/cache/mods"
            files = [root / "v1/chat.jar", root / "v2/yacl.jar"]
            for file in files:
                file.parent.mkdir(parents=True)
                file.write_bytes(file.name.encode())
            digests = [hashlib.sha512(f.read_bytes()).hexdigest() for f in files]
            reference = ["", "Chat Patches", "1.20.2", "Fabric", "202.6.4", "", "K01 / K08", "", "候选",
                         "", "chat.jar", "v1", "", "", digests[0]]
            history.write(book / "balanced.json", dict(refs=dict(V10=[reference])))
            history.write(book / "yacl.json", [dict(version_number="3.2.1+1.20.2-fabric", id="v2",
                files=[dict(filename="yacl.jar", primary=True, hashes=dict(sha512=digests[1]))])])
            plan = dict(client_target=history.TARGET["V10"], runtime_mc="1.20.2", server="Fabric",
                        build="0.20.1", conditions="API 0.91.6+1.20.2。YACL 3.2.1")
            self.assertEqual(files, list(history.partners(local, "V10", plan)))
            with self.assertRaisesRegex(ValueError, "metadata"):
                list(history.partners(local, "V10", dict(plan, conditions="other version")))
            files[-1].write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "SHA-512"):
                list(history.partners(local, "V10", plan))


if __name__ == "__main__":
    unittest.main()

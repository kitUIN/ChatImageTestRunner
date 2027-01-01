"""Re-run the independent wire, reconnect, cache and framebuffer assertions on the controller."""
from pathlib import Path
import json
import re
import shutil
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from common import check, digest, read
from network_evidence import verify_network


def replay(path):
    with zipfile.ZipFile(path) as bundle, tempfile.TemporaryDirectory(dir=Path.cwd()) as temp:
        receipt = json.loads(bundle.read("receipt.json"))
        outputs = []
        for details in receipt["sessions"]:
            through = details["through"]
            target = receipt["evidence"]["verified-"+through]["file"]
            check(re.fullmatch(r"s/[0-9a-f-]+/verified\.json", target), "bad evidence prefix")
            prefix = target.removesuffix("verified.json")
            folder = Path(temp)/through
            folder.mkdir()
            for entry in bundle.infolist():
                if not entry.filename.startswith(prefix):
                    continue
                name = entry.filename[len(prefix):]
                if name not in ("session.json", "verified.json", "server.json") and not name.startswith(
                        ("events/", "frames/", "cache/", "sources/")):
                    continue
                check(all(re.fullmatch(r"[A-Za-z0-9_+-][A-Za-z0-9_.+-]*", s) and not s.endswith(".")
                          for s in name.split("/")), "unsafe evidence component")
                destination = folder/name
                check(destination.resolve().is_relative_to(folder), "unsafe evidence path")
                destination.parent.mkdir(parents=True, exist_ok=True)
                with bundle.open(entry) as src, destination.open("xb") as dst:
                    shutil.copyfileobj(src, dst)
            session, core = read(folder/"session.json"), read(folder/"server.json")
            check(session["matrix_binding"] == receipt["binding"] and core["world"] == details["world"] and
                  session["session_id"] == prefix.split("/")[1] and core["released"] and core["exit_code"] == 0 and
                  not core.get("forced") and core["listeners"] == [["127.0.0.1", details["port"]]] and
                  core["channel"]["enabled"] == "true" and
                  all(core["channel"][k] == "1" for k in ("owned", "receivers", "senders")), "wrong server context")
            for phase in ("afterLogin", "afterTransfers"):
                check(len(core[phase]) == 2 and all(r[2]=="true" for r in core[phase]) and
                      {r[1].replace("-", "") for r in core[phase]} == set(session["players"].values()), "channel roster")
            expected = dict(plan_id=receipt["binding"]["itemHash"], world=details["world"], through=through,
                            server_sha256=receipt["jarHashes"][0], jar_sha256=receipt["jarHashes"][1])
            report = verify_network(folder, expected=expected, through=through, reconnect=through=="R01")
            check(json.loads(json.dumps(report)) == read(folder/"verified.json"), "raw replay differs")
            check(len(report["transmissions"]) == len(details["transfers"]), "transfer count")
            for tx, saved in zip(report["transmissions"], details["transfers"]):
                check(all(tx[key] == saved[key] for key in ("sender","receiver","asset")) and
                      tx["transfer"]["sha256"] == saved["source"] == saved["cache"] and
                      tx["preview"].get("frames",1) == saved["frames"] and
                      tx["preview"].get("ordered_cycles",0) == saved["cycles"] and
                      all(tx["transfer"][k]["duplicates"]==0 for k in ("upload","download")), "transfer discrepancy")
            outputs.append(dict(through=through,world=details["world"],transfers=len(report["transmissions"])))
        check([s["through"] for s in outputs] == ["N05","R01"] and len({s["world"] for s in outputs}) == 2,
              "missing independent worlds")
        return outputs


if __name__ == "__main__":
    print(json.dumps(replay(Path(sys.argv[1]))))

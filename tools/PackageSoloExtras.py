"""Export only minimum-install independent L2 observations from a trusted catalog and reviewed observer list."""
import argparse
import json
from pathlib import Path
import re
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from BuildNativeSolo import checked_object, check, digest, encoded, linked, pinned, put


def export(catalog, compiled, rows, output, scenarios, views=None):
    template = json.loads(catalog.read_bytes())
    check(template["release"]=="2.0.1" and template["version"]==1, "Wrong release")
    source = catalog.parent
    old = source/"objects"
    builds = json.loads(compiled.read_bytes())
    view_builds = json.loads(views.read_bytes()) if views else builds
    selected = set(rows or builds)
    check(len(set(scenarios)) == len(scenarios), "Duplicate scenario")
    if scenarios == ["single-preview"]:
        selected &= {"V03","V04","V05","V35","V37"}
    if "single-view-no-reload" in scenarios:
        check(selected <= {"V24", "V25"}, "Separate view leases only support V24 and V25")
    check(selected and selected <= set(builds) and all(re.fullmatch(r"V\d\d",r) and builds[r] for r in selected),
          "Unknown or unbuilt branch")
    output.mkdir(parents=True,exist_ok=False)
    root = output/"native-catalog"
    root.mkdir()
    for filename in ["release.json","matrix.csv"]:
        path = source/filename
        kind = "manifest" if filename=="release.json" else "csv"
        linked(pinned(path,template[kind]),root/filename)
    objects = root/"objects"
    objects.mkdir()
    profiles, products, seen, changed = {}, {}, {}, {}
    for source_id, profile in template["profiles"].items():
        key = source_id.split(".")[0]
        if key not in selected: continue
        variant = "single-minimal" if int(key[1:])<=30 else "single"
        if source_id != f"{key}.{variant}.{key}": continue
        original = json.loads(checked_object(old,profile["files"]).read_bytes())
        by_name = {e["path"]:e for e in original}
        check(len(by_name)==len(original) and not any(f.startswith(("api/","addon/")) for f in by_name),
              "Unexpected extra modules")
        product, = [n for n in by_name if n.startswith("mods/")]
        jar = Path(product).name
        check(product=="mods/"+jar and jar.startswith("ChatImage-2.0.1+"),"Wrong product path")
        sha = by_name[product]["sha256"]
        if jar not in products:
            linked(pinned(source/"2.0.1"/jar,sha),root/"2.0.1"/jar)
            products[jar] = sha
        check(products[jar]==sha,"Conflicting products")
        cfg = json.loads(checked_object(old,by_name["client.json"]).read_bytes())
        check(cfg["client"]==key and cfg["observer"]==by_name["observer.jar"]["sha256"] and
              not cfg.get("api") and not cfg.get("apiHash") and not cfg["addons"] and
              cfg.get("product",sha)==sha and profile["java"]==cfg["java"], "Invalid source client")
        changed[key] = dict(parent=profile["files"]["sha256"])
        for f in original:
            if f["path"] in ("client.json","observer.jar"): continue
            h = f["sha256"]
            if h not in seen:
                path = checked_object(old,f)
                linked(path,objects/h)
                seen[h] = f["size"]
            check(seen[h]==f["size"], "Inconsistent input size")
        for mode in (1,2):
            variants = [v for v in scenarios if (v in ("single-view", "single-view-no-reload")) == (mode==1)]
            if not variants: continue
            root_source = views if mode==1 and views else compiled
            locks = view_builds if mode==1 else builds
            obs = pinned(root_source.parent/key/"observer.jar",locks[key])
            with zipfile.ZipFile(obs) as z:
                is_input = "ci-input.mixins.json" in z.namelist() and "chatimage/tests/SoloWire.class" in z.namelist()
                check(is_input==(mode==2),"Wrong observer type")
                code = z.read("chatimage/tests/ChatProbe.class" if "chatimage/tests/ChatProbe.class" in z.namelist()
                              else "chatimage/tests/NativeSolo.class")
                check(b"decisionTime" in code, "No visual control support")
                if {"single-settings","single-life"}.intersection(variants):
                    check(b"worldStep" in code and b"settingsStep" in code, "Missing lifecycle support")
            replacement = put(objects,obs.read_bytes())
            changed[key]["view" if mode==1 else "input"] = replacement["sha256"]
            chosen = dict(cfg,observer=replacement["sha256"],product=sha,soloExtra=mode)
            by_name["observer.jar"] = dict(path="observer.jar",**replacement)
            by_name["client.json"] = dict(path="client.json",**put(objects,encoded(chosen)))
            pin = put(objects,encoded([by_name[k] for k in sorted(by_name)]))
            for scenario in variants:
                if scenario=="single-preview" and key not in ("V03","V04","V05","V35","V37"): continue
                profiles[f"{key}.{scenario}.{key}"] = dict(profile,files=pin,driver="native-extra-v1")
    check(set(changed)==selected,"Unresolved branch")
    queue = dict(version=2,name="ChatImage 2.0.1 minimum-install native solo extensions",
                 items=list(profiles),products=products,csvSha256=template["csv"])
    (root/"catalog.json").write_bytes(encoded(dict(template,profiles=profiles)))
    (output/"native-execution.json").write_bytes(encoded(queue))
    (output/"extra-inputs.json").write_bytes(encoded(dict(source=digest(catalog),compiled=digest(compiled),view=digest(views) if views else None,items=changed)))
    return dict(count=len(profiles),plan="native-execution.json",planSha256=digest(output/"native-execution.json"),
                catalog="native-catalog/catalog.json",catalogSha256=digest(root/"catalog.json"))


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--catalog",type=Path,required=True)
    p.add_argument("--sha256",required=True)
    p.add_argument("--compiled",type=Path,required=True)
    p.add_argument("--compiled-sha256",required=True)
    p.add_argument("--view-compiled",type=Path)
    p.add_argument("--view-sha256")
    p.add_argument("--output",type=Path,required=True)
    p.add_argument("--branches",default="")
    p.add_argument("--cli",type=Path)
    p.add_argument("--scenarios",choices=["single-view","single-view-no-reload","single-input","single-attachment","single-preview","single-settings","single-life"],nargs="+",default=["single-view"])
    a=p.parse_args()
    result = export(pinned(a.catalog.resolve(),a.sha256),pinned(a.compiled.resolve(),a.compiled_sha256),
                    a.branches.split(",") if a.branches else [], a.output.resolve(), a.scenarios,
                    pinned(a.view_compiled.resolve(),a.view_sha256) if a.view_compiled else None)
    if a.cli:
        (a.output/"handoff.json").write_bytes(encoded(dict(version=1,cli=digest(a.cli),native=result)))
    print(json.dumps(result))

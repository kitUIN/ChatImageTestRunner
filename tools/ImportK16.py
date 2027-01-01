"""One-way import of trusted local installations. Never execute code from an old batch."""
import argparse
import csv
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent / "k16"))
from common import check, digest, read, write

# Shared with LocalServerExtras.ObserverHash and the managed native network importer.
CHANNEL_AUDIT = "856433c12b2bf5d931f6264ada33a8b4424a2a2841bf070cfedde4f2ac974e0d"
PLAYER_TRACE = "264660ac66f20cccc2409933586a59973d5fc8a5ca4f3df5b65099f3a2bd203f"


class Store:
    def __init__(self, root):
        self.objects = root / "objects"
        self.objects.mkdir(parents=True, exist_ok=True)
        self.by_source = {}
        self.verified = set()

    def put(self, file, expected=None):
        if isinstance(file, bytes):
            sha = hashlib.sha256(file).hexdigest()
            size = len(file)
        else:
            if file in self.by_source:
                data = self.by_source[file]
                check(not expected or expected == data["sha256"], f"{file.name} digest mismatch")
                return data
            check(file.is_file() and not file.is_symlink(), f"missing or linked resource {file}")
            sha, size = digest(file), file.stat().st_size
        check(not expected or sha == expected, f"digest mismatch {file}")
        dest = self.objects / sha
        if sha not in self.verified:
            if not dest.is_file() or digest(dest) != sha:
                tmp = dest.with_suffix(".part")
                if isinstance(file, bytes):
                    tmp.write_bytes(file)
                else:
                    shutil.copyfile(file, tmp)
                check(digest(tmp) == sha, "resource changed during import")
                tmp.replace(dest)
            self.verified.add(sha)
        data = dict(sha256=sha, size=size)
        if not isinstance(file, bytes):
            self.by_source[file] = data
        return data


class Profile(dict):
    def __init__(self, store):
        super().__init__()
        self.store = store

    def add(self, name, source, expected=None):
        key = Path(name).as_posix()
        check(".." not in Path(key).parts and not Path(key).is_absolute(), "unsafe resource path")
        value = self.store.put(source, expected)
        check(self.setdefault(key, value) == value, "conflicting resources " + key)
        return value["sha256"]

    def tree(self, prefix, root, include=lambda p: True):
        for p in sorted(root.rglob("*")):
            if p.is_file() and "__pycache__" not in p.parts and include(p):
                self.add(Path(prefix) / p.relative_to(root), p)

    def data(self, name, value):
        return self.add(name, json.dumps(value, sort_keys=True, separators=(",", ":")).encode())

    def jdk(self, major, homes):
        home = homes.get(major)
        if not home:
            version = "1.8" if major == 8 else str(major)
            home = next((p.parent for p in sorted((Path.home()/".jdks").glob("*/release"))
                         if re.search(r'^JAVA_VERSION="' + re.escape(version) + r'[."]', p.read_text(), re.M)), None)
        check(home and (home/"bin/java.exe").is_file(), f"missing JDK {major}")
        key = "j" + str(major)
        self.add(key+"/release", home/"release")
        for sub in ("bin", "conf", "lib", "legal", "jre"):
            self.tree(key+"/"+sub, home/sub, lambda f: f.name != "src.zip")
        for f in home.iterdir():
            if f.is_file() and f.name.startswith(("LICENSE", "NOTICE", "DISCLAIMER", "ASSEMBLY", "THIRD")):
                self.add(key+"/"+f.name, f)
        return self[key+"/release"]["sha256"]

    def python(self):
        import PIL
        import psutil
        root = Path(sys.base_prefix)
        for p in [root/"python.exe", root/"LICENSE.txt", *root.glob("python*.dll"), *root.glob("vcruntime*.dll")]:
            self.add("py/"+p.name, p)
        self.tree("py/DLLs", root/"DLLs", lambda p: p.suffix in (".dll", ".pyd"))
        self.tree("py/Lib", root/"Lib", lambda p: not {"site-packages", "test", "ensurepip", "idlelib"}.intersection(p.parts)
                  and p.suffix in (".py", ".pem", ".txt"))
        for module in (PIL, psutil):
            folder = Path(module.__file__).parent
            self.tree("py/Lib/site-packages/"+folder.name, folder,
                      lambda p: p.suffix in (".py", ".pyd", ".dll"))
            for dist in folder.parent.glob(("pillow" if module == PIL else "psutil")+"-*.dist-info"):
                self.tree("py/licenses/"+dist.name, dist, lambda p: "LICENSE" in p.name)
        self.data("py/runtime.json", dict(version=list(sys.version_info[:3]), pillow=PIL.__version__, psutil=psutil.__version__))

    def assets(self, index, sha1):
        check(digest(index, "sha1") == sha1, "asset index mismatch")
        self.add("assets/indexes/"+index.name, index)
        for name, record in read(index)["objects"].items():
            if "/sounds/" in name or name.endswith((".ogg", ".wav", ".mp3", ".flac")):
                continue
            sha = record["hash"]
            check(re.fullmatch("[0-9a-f]{40}", sha), "invalid asset hash")
            key = Path("objects") / sha[:2] / sha
            source = index.parent.parent / key
            check(digest(source, "sha1") == sha, f"asset mismatch {name}")
            self.add("assets"/key, source)
        return index.stem

    def seal(self):
        files = [dict(path=name, **value) for name, value in sorted(self.items())]
        return self.store.put(json.dumps(files, separators=(",", ":")).encode())


def observer(profile, path, mc, loader, build):
    meta = read(path/"manifest.json")
    fabric = loader == "Fabric"
    jar = path/("observer.jar" if fabric else "observe.jar")
    check(mc == meta["mc"] and (meta["loader"] == build if fabric else
          (meta["loader"], meta["version"]) == (loader, build)) and digest(jar) == meta["driver"],
          "observer version/hash mismatch")
    body = jar.read_bytes()
    with zipfile.ZipFile(io.BytesIO(body)) as z:
        check(z.testzip() is None and any(p.endswith(".class") for p in z.namelist()), "broken observer")
        missing = "pack.mcmeta" not in z.namelist()
    if not fabric and missing:
        formats = {"1.16.5": 6, "1.18.1": 8, "1.18.2": 8, "1.19": 9, "1.19.2": 9,
                   "1.19.3": 12, "1.19.4": 13, "1.20.1": 15, "1.20.2": 18}
        check(mc in formats or loader == "NeoForge", "unknown pack format")
        if mc in formats:
            data = io.BytesIO(body)
            with zipfile.ZipFile(data, "a") as z:
                z.writestr(zipfile.ZipInfo("pack.mcmeta"), json.dumps(dict(pack=dict(
                    pack_format=formats[mc], description="ChatImage K16 test observer"))))
            body = data.getvalue()
    meta["driver"] = profile.add("observer.jar", body)
    profile.data("observer.json", meta)
    return meta


def forge(profile, source, branch, row, homes, install=None):
    mc, build, loader = row["runtime_mc"], row["build"], row["server"]
    custom = install is not None
    install = Path(install) if custom else source/"cluster-forge-1230/build"/branch
    game, lock = install/"client", read(install/"runtime.json")
    check((lock["mc"], lock["loader"], lock["version"]) == (mc, loader, build), "wrong loader")
    for key, expected in lock["artifacts"].items():
        check(".." not in Path(key).parts and not Path(key).is_absolute(), "unsafe client path")
        profile.add("game/"+key, game/key, expected)
    # Include runtime-discovered FML/language services, natives and patched JARs, even if missing from -cp.
    profile.tree("game/libraries", game/"libraries", lambda p: p.suffix == ".jar")
    profile.tree("game/natives", game/"natives", lambda p: p.suffix.lower() == ".dll")
    if loader == "Forge" and mc != "1.16.5":
        for lib in ("fmlcore", "javafmllanguage", "fmlloader"):
            check(any(k.endswith("/"+lib+"-"+mc+"-"+build+".jar") for k in profile), f"missing {lib} {build}")
    vanilla = read(game/"versions"/mc/(mc+".json"))
    check(vanilla["id"] == mc, "wrong Minecraft version")
    version = next(k for k in lock["artifacts"] if k.startswith("versions/") and k.endswith(".json"))
    ver = read(game/version)
    check(ver["id"].endswith(build) and ver["inheritsFrom"] == mc, "wrong installed loader")
    cp, overrides = [], set()
    for spec in [*ver["libraries"], *vanilla["libraries"]]:
        artifact = spec.get("downloads", {}).get("artifact")
        if not artifact:
            continue
        key = "game/libraries/"+artifact["path"]
        if key not in profile or artifact["path"] not in [k.removeprefix("libraries/") for k in lock["artifacts"]]:
            continue
        coord = tuple(spec["name"].split(":")[:2])
        if spec in vanilla["libraries"] and coord in overrides and "natives-" not in spec["name"]:
            continue
        if spec in ver["libraries"]:
            overrides.add(coord)
        if key not in cp:
            cp.append(key)
    indexes = [game/"assets/indexes"/(vanilla["assetIndex"]["id"]+".json")]
    for f in [*(source/"compat-2125/history/cross").glob("V*/runtime.json"),
              *(source/"compat-next-1230/l2").glob("V*/runtime.json")]:
        old = read(f)
        if old["mc"] == mc:
            indexes.append(Path(old["assets"])/"indexes"/(old["index"]+".json"))
    index = next(p for p in indexes if p.is_file() and digest(p, "sha1") == lock["index_sha1"])
    jv = 8 if mc == "1.16.5" else 25 if mc.startswith("26.") else 21 if mc.startswith("1.21") or mc=="1.20.6" else 17
    profile.jdk(jv, homes)
    driver = install/"driver" if custom else source/"k16d/correct"/branch
    observer(profile, driver if driver.is_dir() else install/"driver", mc, loader, build)
    return dict(classpath=cp, version="game/"+version, index=profile.assets(index, lock["index_sha1"]), java=jv, api=None)


def fabric(profile, source, branch, row, homes, network_observer=None):
    mc, build = row["runtime_mc"], row["build"]
    root = next(d/branch for d in (source/"compat-2125/history/cross", source/"compat-next-1230/l2")
                if (d/branch/"runtime.json").exists())
    lock = read(root/"runtime.json")
    check(mc == lock["mc"], "wrong Fabric MC")
    meta = network_observer or observer(profile, source/"cluster-fabric-1230/drivers"/branch, mc, "Fabric", build)
    cache = source/"compat-2125/native/cache"
    api = next(p for p in (cache/"mods").glob("*/*fabric-api*.jar") if digest(p)==meta["api"]==lock["api"])
    profile.add("api/"+api.name, api)
    index = Path(lock["assets"])/"indexes"/(lock["index"]+".json")
    data = next(entry for file in (source/"reports").glob("*/sources/fab-"+mc+".json")
                for entry in read(file) if entry["loader"]["version"]==build)
    libs = data["launcherMeta"]["libraries"]
    cp = []
    for coord in [*libs["common"], *libs["server"], dict(name=data["loader"]["maven"]),
                  *([dict(name=data["intermediary"]["maven"])] if data.get("intermediary",{}).get("maven") else [])]:
        _, name, ver = coord["name"].split(":")
        file = cache/"lib"/f"{name}-{ver}.jar"
        sha = coord.get("sha256")
        if not sha:
            check(digest(file, "sha1")== (cache/"checks"/(file.name+".sha1")).read_text().split()[0], "Fabric dependency")
        cp.append("game/lib/"+file.name)
        profile.add(cp[-1],file,sha)
    for name in lock["libs"]:
        f=Path(name)
        if f.name.startswith("asm-") or name.endswith(("-arm64.jar","-x86.jar")):
            continue
        cp.append("game/lib/"+f.name)
        profile.add(cp[-1],f,lock["hashes"][f.name])
    cp.append("game/client.jar")
    profile.add(cp[-1],Path(lock["client"]),meta["client"])
    profile.tree("game/natives",root/"natives",lambda f: f.suffix==".dll")
    profile.jdk(meta["java"],homes)
    return dict(classpath=cp,version=None,index=profile.assets(index,lock["index_sha1"]),java=meta["java"],api=api.name)


def plain(path, directory=False):
    info = path.lstat()
    check(not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
          and (stat.S_ISDIR if directory else stat.S_ISREG)(info.st_mode),
          f"expected a regular, unlinked {'directory' if directory else 'file'}: {path.name}")
    return info.st_size


def document(path):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            check(key not in result, f"duplicate key {key} in {path.name}")
            result[key] = value
        return result
    check(0 < plain(path) <= 16 * 1024 * 1024, f"invalid document size: {path.name}")
    doc = json.loads(path.read_bytes(), object_pairs_hook=unique)
    check(isinstance(doc, dict), f"expected an object in {path.name}")
    return doc


def release_manifest(root, explicit):
    if explicit is not None:
        return explicit
    version = (root / "version.txt").read_text(encoding="utf-8-sig").strip()
    check(re.fullmatch(r"\d+(?:\.\d+)+", version), "invalid project version")
    path = root / "ChatImage-jar" / f"ChatImage-{version}-builds.json"
    check(document(path)["version"] == version, "project and release versions differ")
    return path


def plugin_rows(csvfile, plan):
    check(plan.get("version") == 2 and isinstance(plan.get("items"), list) and plan["items"]
          and all(isinstance(k, str) for k in plan["items"]) and len(set(plan["items"])) == len(plan["items"]),
          "expected distinct K15/K16 items in a managed plan")
    actual = digest(csvfile)
    check(plan.get("csvSha256", actual) == actual, "plan and CSV hash differ")
    rows = {}
    with csvfile.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            key = row["plan_id"]
            check(key not in rows, "duplicate matrix ID " + key)
            rows[key] = row
    check(digest(csvfile) == actual, "CSV changed while reading")
    for item in plan["items"]:
        check(re.fullmatch(r"[A-Z][A-Z0-9]{1,31}(?:\.K16\.[A-Z][A-Z0-9]{1,31})?", item),
              "invalid plugin item " + item)
        parts = item.split(".")
        server = rows.get(parts[0])
        check(server and server["kind"] == "plugin" and server["screening"] == "候选" and
              server["server"] in ("Paper", "Leaves") and server["server_jar"].endswith("+bukkit.jar"),
              "blocked or unsupported K15 " + item)
        if len(parts) == 3:
            key = parts[-1]
            client = rows.get(key)
            check(client and client["kind"] == "native" and client["screening"] == "候选" and
                  key in server["client_refs"].split("|") and client["runtime_mc"] == server["runtime_mc"] and
                  client["server"] in ("Fabric", "Forge", "NeoForge") and
                  client["server_jar"].endswith("+" + client["server"].lower() + ".jar"),
                  "blocked or incompatible K16 branch " + item)
    return rows, actual


def workspace_product(folder, doc, key, release, expected):
    """Read only the immutable mc.py build snapshot. Never follow paths in build logs."""
    entries = doc["targets"]
    encoded = json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()
    check(doc.get("format") == 1 and hashlib.sha256(encoded).hexdigest() == doc.get("sha256"),
          "invalid artifacts.json fingerprint")
    entry = entries[key]
    base = release["targets"][key]
    loader, name = base["file"].split("/")
    version, code, mc = release["version"], release["code_version"], base["minecraft"]
    label = f"{version}+{mc}+{loader}"
    check(entry["target"] == key and entry["build_mc"] == mc and entry["release"] == label and
          entry["file"] == name == f"ChatImage-{label}.jar", "wrong target, Minecraft version or filename")
    check(entry["mod_version"] == version and entry["code_version"] == code and
          entry["core_sha256"] == release["core_sha256"] and
          re.fullmatch("[0-9a-f]{64}", entry["core_sha256"]), "incompatible mod/core version or hash")
    check(re.fullmatch("[0-9a-f]{64}", entry["input_sha256"]) and
          re.fullmatch("[0-9a-f]{40}|[0-9a-f]{64}", entry["commit"]), "invalid build inputs or commit")
    report = document(folder/"report.json")[key]
    check(report.get("ok") is True and report["stage"] == report["instance"] == "build" and
          report["source"] == "worktree" and report["target"] == key and report["artifact"] == entry and
          report["base_commit"] == entry["commit"] and report["minecraft_version"] == mc and
          all(report[k] == entry[k] for k in ("input_sha256", "mod_version", "code_version")),
          "missing, failed or inconsistent workspace build in report.json")
    plain(folder/"jars", directory=True)
    file = folder/"jars"/name
    check(0 < plain(file) == entry["size"] <= 128 * 1024 * 1024 and
          digest(file) == entry["sha256"] == expected, "workspace jar size or SHA-256 mismatch")
    # The managed plan still verifies the actual distribution layout using ReleaseCatalog.
    return dict(base, sha256=expected, input_sha256=entry["input_sha256"]), file


def resolve_products(plan, rows, manifest, patches, reports):
    release = document(manifest)
    ver = release["version"]
    check(re.fullmatch(r"\d+(?:\.\d+)+", ver) and release["protocol"] == 2, "unsupported release")
    sources = [(manifest, release)]
    for path in patches:
        other = document(path)
        check(all(other[k] == release[k] for k in ("version", "code_version", "core_sha256", "protocol")),
              f"incompatible patch: {path.name}")
        sources.append((path, other))
    ids = {part for item in plan["items"] for part in item.split(".") if part != "K16"}
    pins = plan.get("artifacts") or {}
    check(isinstance(pins, dict) and pins.keys() <= ids and
          all(isinstance(v, str) and re.fullmatch("[0-9a-f]{64}", v) for v in pins.values()),
          "invalid or out-of-scope product pins")
    wanted, names = {}, {}
    for target in sorted(ids):
        name = rows[target]["server_jar"]
        check(Path(name).name == name and name.endswith(".jar"), "unsafe filename")
        keys = [k for k, v in release["targets"].items() if Path(v["file"]).name == name]
        check(len(keys) == 1, f"{target}: expected a unique release entry for {name}")
        key = keys[0]
        names[key] = name
        if target in pins:
            check(wanted.setdefault(key, pins[target]) == pins[target],
                  f"{target}: conflicting hashes for shared product {name}")
    if plan.get("products") is not None:
        products = plan["products"]
        check(isinstance(products, dict) and set(products) == set(names.values()), "wrong frozen product set")
        for key, name in names.items():
            sha = products[name]
            check(isinstance(sha, str) and re.fullmatch("[0-9a-f]{64}", sha) and wanted.setdefault(key, sha) == sha,
                  "invalid or conflicting frozen product hash " + name)
    selected, files, used_reports = {}, {}, {}
    for key, name in names.items():
        base = release["targets"][key]
        expected = wanted.setdefault(key, base["sha256"])
        for path, catalog in sources:
            entry = catalog["targets"].get(key)
            if not entry or entry.get("sha256") != expected:
                continue
            check(entry["file"] == base["file"] and entry["minecraft"] == base["minecraft"],
                  f"{key}: patch filename or Minecraft version mismatch")
            file = path.parent/ver/name
            if file.is_file() and digest(file) == expected:
                selected[key], files[name] = entry, file
                break

    # Look up unresolved pins in one pass. Unrelated old/failed builds are not candidates.
    missing = names.keys() - selected.keys()
    rejected = {key: [] for key in missing}
    unreadable = []
    if reports is not None and missing:
        plain(reports, directory=True)
        for folder in sorted(reports.iterdir()):
            if not folder.is_dir():
                continue
            try:
                plain(folder, directory=True)
                if not (folder/"artifacts.json").is_file():
                    continue
                doc = document(folder/"artifacts.json")
                entries = doc.get("targets")
                check(isinstance(entries, dict), "invalid artifact target list")
            except (OSError, ValueError) as error:
                unreadable.append(f"{folder.name}: {error}")
                continue
            for key in missing.intersection(entries):
                if not isinstance(entries[key], dict) or entries[key].get("sha256") != wanted[key]:
                    continue
                try:
                    entry, file = workspace_product(folder, doc, key, release, wanted[key])
                except (OSError, ValueError, TypeError, KeyError) as error:
                    rejected[key].append(f"{folder.name}: {error}")
                    continue
                if key in selected:
                    check(selected[key] == entry, f"{key}: conflicting build inputs for {wanted[key]}")
                    continue
                selected[key], files[names[key]] = entry, file
                used_reports[key] = folder.name
    problems = []
    for key in sorted(names.keys() - selected.keys()):
        branches = ",".join(sorted(i for i in ids if rows[i]["server_jar"] == names[key]))
        detail = "; ".join((rejected[key] + unreadable)[:3]) or "no matching verified build"
        problems.append(f"{branches} ({key}) needs SHA-256 {wanted[key]}: {detail}")
    check(not problems, "product import failed; check --manifest, --patch or --reports-root: " + " | ".join(problems))
    release["targets"].update(selected)
    return release, files, used_reports


def select_release(args):
    """Freeze a fresh, complete manifest; never edit a release tree in place."""
    root, output = args.project.resolve(), args.output.resolve()
    catalog = release_manifest(root, args.manifest)
    release = document(catalog)
    with (args.csv or root/"docs/ChatImage-Compatibility-Plan.csv").open(encoding="utf-8-sig",newline="") as f:
        rows={row["plan_id"]:row for row in csv.DictReader(f)}
    pins=document(args.artifacts) if args.artifacts else {}
    if args.adopt_fixes:
        final=document(args.adopt_fixes)
        check(final["scope"]=="ChatImage "+release["version"]+" K16" and final["reportType"]=="consolidated",
              "expected final K16 index for the selected release")
        check(pins.setdefault("Bukkit",final["bukkitSha256"])==final["bukkitSha256"],"Bukkit pin differs")
        seen=set()
        for row in final["rows"]:
            check(row["id"] not in seen,"duplicate K16 branch")
            seen.add(row["id"])
            if row["status"]=="BLOCKED":
                continue
            core,case,branch=row["id"].split(".")
            check(row["status"]=="PASS" and case=="K16" and row["transfers"]==8 and
                  rows[core]["kind"]=="plugin" and branch in rows[core]["client_refs"].split("|") and
                  (row["minecraft"],row["server"],row["build"])==
                  (rows[core]["runtime_mc"],rows[core]["server"],rows[core]["build"]) and
                  (row["jar"],row["minecraft"],row["loader"],row["loaderVersion"])==
                  (rows[branch]["server_jar"],rows[branch]["runtime_mc"],rows[branch]["server"],rows[branch]["build"]),
                  "K16 product pin does not match the requested matrix")
            if row["clientSha256"]!=row["originalSha256"]:
                sha=row["clientSha256"]
                check(pins.setdefault(branch,sha)==sha,"inconsistent fix for "+branch)
        check(len(seen)==final["total"],"incomplete K16 index")
    names={key:Path(entry["file"]).name for key,entry in release["targets"].items()}
    check(len(set(names.values()))==len(names),"release filenames must be unique")
    requested={}
    for branch,sha in pins.items():
        if branch=="Bukkit":
            name=next(n for n in names.values() if n.endswith("+bukkit.jar"))
        else:
            check(branch in rows and rows[branch]["kind"]=="native","only native and Bukkit product IDs are valid")
            name=rows[branch]["server_jar"]
        check(name in names.values() and requested.setdefault(name,sha)==sha,"conflicting shared product pins")
    selectors={"T"+str(i):dict(server_jar=name) for i,name in enumerate(names.values())}
    source_plan=dict(items=list(selectors),artifacts={key:requested[value["server_jar"]] for key,value in selectors.items()
                                                    if value["server_jar"] in requested})
    merged,paths,reports=resolve_products(source_plan,selectors,catalog,args.patch,args.reports_root)
    selection=dict(base=digest(catalog),pins=pins,workspaceReports=reports,
                   changes={key:dict(previous=release["targets"][key]["sha256"],selected=entry["sha256"])
                            for key,entry in merged["targets"].items() if release["targets"][key]["sha256"]!=entry["sha256"]})
    if not args.read_only:
        check(not output.exists(),"select-release needs a new output directory")
        folder=output/merged["version"]
        folder.mkdir(parents=True)
        for name,path in paths.items():
            plain(path)
            shutil.copyfile(path,folder/name)
            check(digest(folder/name)==next(v["sha256"] for k,v in merged["targets"].items() if names[k]==name),
                  "product changed during import")
        write(output/"selection.json",selection)
        write(output/"release.json",merged)
    return dict(mode="READ_ONLY" if args.read_only else "FROZEN",products=len(paths),**selection)


def server_record(plugin, server, row, bukkit, previous):
    """Reuse verified installation files only. A new product still needs both live K15 boots."""
    for path in sorted((plugin/"runs"/server).glob("*/evidence.json"), reverse=True):
        runtime = path.parent / "server"
        if not (runtime/"server.jar").is_file():
            continue
        record = document(path)
        if (record["id"], record["server"], record["mc"], record["build"]) != (
                server, row["server"], row["runtime_mc"], row["build"]):
            continue
        boots = record["boots"]
        if len(boots) != 2 or not all(b.get("exit") == 0 for b in boots):
            continue
        if record["pluginSha256"] == bukkit:
            return runtime, record
        if previous is None or record.get("manifestSha256") != previous["manifest"]:
            continue
        installed = runtime/"plugins"/previous["name"]
        check(record["plugin"] == previous["name"] and record["pluginSha256"] == previous["sha256"] and
              plain(installed) > 0 and digest(installed) == previous["sha256"],
              server + " prior installation does not match the pinned Bukkit release")
        first, second = boots
        check(all(b.get("closed") and b.get("rebind") and b["ready"].get("enabled") == "true"
                  and b["ready"]["pluginVersion"] == previous["version"] for b in boots)
              and first["ready"]["world"] and first["ready"]["world"] == second["ready"]["world"]
              and first["postWorld"] and first["postWorld"] == second["preWorld"],
              server + " incomplete prior K15 installation evidence")
        return runtime, record
    raise ValueError(server + " needs an exact verified K15 installation or its --previous-manifest")


def prior_bukkit(path):
    if path is None:
        return None
    doc = document(path)
    matches = [t for k,t in doc["targets"].items() if k.startswith("bukkit-")]
    check(len(matches) == 1 and doc["protocol"] == 2, "expected one prior V2 Bukkit product")
    target = matches[0]
    name = f"ChatImage-{doc['version']}+{target['minecraft']}+bukkit.jar"
    check(re.fullmatch(r"ChatImage-[0-9.]+\+[0-9.]+\+bukkit\.jar", name)
          and target["file"] == "bukkit/" + name and re.fullmatch("[0-9a-f]{64}", target["sha256"]),
          "invalid prior Bukkit product")
    return dict(name=name, sha256=target["sha256"], version=doc["version"], manifest=digest(path))


def network_bundle(path, expected):
    check(path and expected and digest(path) == expected, "network bundle SHA-256 mismatch")
    bundle = document(path)
    check(bundle["version"] == 1 and digest(path) == expected, "invalid or changed network bundle")
    return bundle["profiles"], path.parent/"objects"


def network_bundles(paths, digests):
    check(len(paths) == len(digests), "each network bundle requires its own SHA-256")
    by_client = {}
    for path, expected in zip(paths, digests):
        bundle = network_bundle(path, expected)
        for key in bundle[0]:
            check(key not in by_client, "duplicate client across network bundles " + key)
            by_client[key] = bundle
    return by_client if paths else None


def network_client(profile, bundle, client, row):
    """Import only the native network client for this exact loader build, with no extra mods."""
    profiles, objects = bundle
    info = profiles[client]
    mc, loader, build = row["runtime_mc"], row["server"], row["build"]
    check((info["clientId"], info["minecraft"], info["loader"], info["build"]) == (client, mc, loader, build),
          "network client identity mismatch " + client)
    lock = info["files"]
    check(re.fullmatch("[0-9a-f]{64}", lock["sha256"]), "invalid client file index")
    index = objects / lock["sha256"]
    check(0 < plain(index) == lock["size"] <= 16777216 and digest(index) == lock["sha256"],
          "network client inventory mismatch " + client)
    seen = set()
    for entry in read(index):
        key, sha = entry["path"], entry["sha256"]
        check(re.fullmatch("[0-9a-f]{64}", sha) and key.casefold() not in seen and
              (key in ("client.json","observer.jar","observer.json","game/client.jar") or
               key.startswith(("api/","assets/","game/libraries/","game/natives/","game/versions/","game/lib/",
                               "py/",f"j{info['java']}/"))) and
              not any(part in ("", ".", "..", "eula.txt", "eula.json") or ":" in part or "\\" in part
                      for part in key.lower().split("/")), "unexpected native network file")
        seen.add(key.casefold())
        obj = objects / sha
        check(plain(obj) == entry["size"], "wrong client resource length " + key)
        profile.add(key, obj, sha)
    cfg = document(profile.store.objects / profile["client.json"]["sha256"])
    check((cfg["client"],cfg["mc"],cfg["loader"],cfg["build"],cfg["java"]) ==
          (client,mc,loader,build,info["java"]) and bool(cfg["api"]) == (loader == "Fabric")
          and (not cfg["api"] or profile["api/"+cfg["api"]]["sha256"] == cfg["apiHash"]),
          "network client metadata mismatch " + client)
    check(cfg["classpath"] and all(k.startswith("game/") and k in profile for k in cfg["classpath"])
          and "py/python.exe" in profile and f"j{info['java']}/bin/java.exe" in profile,
          "incomplete network client files " + client)
    if "observer.json" not in profile:
        profile.data("observer.json",dict(mc=mc,driver=profile["observer.jar"]["sha256"],api=cfg.get("apiHash")))
    meta = document(profile.store.objects/profile["observer.json"]["sha256"])
    check(meta["driver"] == profile["observer.jar"]["sha256"] and meta["mc"] == mc and
          (not cfg["api"] or meta["api"] == cfg["apiHash"]), "network observer lock mismatch " + client)
    return cfg


# Four older Fabric test observers construct a literal peer username instead of reading
# CHATIMAGE_PEER. Keep their immutable sources pinned and bind only the test identity.
PEERS = {
    "14731a00c42dad01d8c236cf87534d5858a3d0cfcb302c0f976125b4b47e6529": b"ChatImage",
    "14bbd2419eaf42cfeeb74f1824beb754279a1d15c7dadeb61ecfd8dceb00c373": b"CICompat",
    "cccf63b0b22ca88966c428586fef8e9bcafcf5e7a3fc0ff7f4e7ab310cb5a76d": b"CICompat",
    "111360e7535a9b9f4c6ec2bf17c715107fbd48acf344362c1e8aff43cfc25885": b"CIHybrid",
}


def bind_bukkit_peer(profile, server):
    sha = profile["observer.jar"]["sha256"]
    if sha not in PEERS:
        return
    check(re.fullmatch("[LP][0-9]{2}",server), "unexpected K16 test server ID")
    def constant(prefix):
        return b"\x01" + (len(prefix)+1).to_bytes(2,"big") + prefix + b"\x01"
    before, after = constant(PEERS[sha]), constant(("CIF"+server).encode("ascii"))
    jar = profile.store.objects/sha
    check(digest(jar) == sha, "observer changed during import")
    data = io.BytesIO()
    name = "chatimage/tests/ChatImageWire.class"
    with zipfile.ZipFile(jar) as previous, zipfile.ZipFile(data,"w",zipfile.ZIP_DEFLATED) as updated:
        check(previous.namelist().count(name)==1 and
              not any(p.upper().endswith((".RSA",".DSA",".EC",".SF")) for p in previous.namelist()),
              "unexpected signed or ambiguous test observer")
        for key in previous.namelist():
            body = previous.read(key)
            if key == name:
                check(body.count(before)==1, "wrong observer peer binding")
                body = body.replace(before,after)
            updated.writestr(zipfile.ZipInfo(key),body,compress_type=zipfile.ZIP_DEFLATED)
    meta = document(profile.store.objects/profile.pop("observer.json")["sha256"])
    profile["observer.jar"] = profile.store.put(data.getvalue())
    meta.update(driver=profile["observer.jar"]["sha256"],originalDriver=sha,peerPrefix="CIF"+server)
    profile.data("observer.json",meta)


def collect(args):
    root, output = args.project.resolve(), args.output.resolve()
    source = args.source or root/"tests/.local"
    csvfile = args.csv or root/"docs/ChatImage-Compatibility-Plan.csv"
    manifest = release_manifest(root, args.manifest)
    plan = document(args.plan)
    rows, csv_sha = plugin_rows(csvfile, plan)
    previous = prior_bukkit(args.previous_manifest)
    bundles = network_bundles(args.network_bundle, args.network_sha256)
    homes = {int(k):Path(v) for k,v in (pair.split("=",1) for pair in args.jdk)}
    release, paths, used_reports = resolve_products(plan, rows, manifest, args.patch, args.reports_root)
    ver = release["version"]
    chosen = release["targets"]
    check(not output.exists(), "K15/K16 import needs a new output directory")
    store = Store(output)
    products={}
    def add_product(profile, target):
        name = rows[target]["server_jar"]
        check(Path(name).name==name and name.endswith(".jar"),"unsafe filename")
        entry=next(t for t in chosen.values() if Path(t["file"]).name==name)
        expected=entry["sha256"]
        check((plan.get("artifacts") or {}).get(target,expected)==expected, "unexpected build for "+target)
        if name not in products:
            profile.add("mods/"+name,paths[name],expected)
            dest=output/ver/name
            dest.parent.mkdir(exist_ok=True)
            shutil.copyfile(store.objects/expected,dest)
            products[name]=dest
        else:
            profile.add("mods/"+name,products[name],expected)
        return expected
    profiles={}
    server_cache, client_cache, provenance, missing = {}, {}, {}, {}
    plugin=source/"compat-2125/plugin"
    for item in plan["items"]:
        parts=item.split(".")
        server=parts[0]
        row=rows[server]
        if server not in server_cache:
            profile=Profile(store)
            bukkit=add_product(profile,server)
            runtime,record=server_record(plugin,server,row,bukkit,previous)
            provenance[server]=dict(sourcePlugin=record["pluginSha256"],selectedPlugin=bukkit,
                                    evidence=digest(runtime.parent/"evidence.json"),status="NOT_RUN")
            protocol=record["boots"][0]["query"]["protocol"]
            check(protocol==record["boots"][1]["query"]["protocol"], "protocol changed")
            core=profile.add("server/server.jar",runtime/"server.jar",record["sha256"])
            upstream=record["upstream"]
            check(upstream["name"] == "mojang_"+row["runtime_mc"]+".jar", server+" wrong upstream filename")
            original=profile.add("server/cache/"+upstream["name"],runtime/"cache"/upstream["name"],upstream["sha256"])
            check(record["observer"] == CHANNEL_AUDIT, server+" wrong K15 channel observer")
            audit=profile.add("server/CIChannelAudit.jar",plugin/"CIChannelAudit.jar",CHANNEL_AUDIT)
            java=profile.jdk(record["java"],homes)
            installation=hashlib.sha256((java+bukkit+core+original+audit).encode()).hexdigest()
            info=dict(id=server,server=row["server"],mc=row["runtime_mc"],build=row["build"],java=record["java"],
                      sha256=core,protocol=protocol,release=ver)
            profile.data("server.json", info)
            profiles[server]=dict(files=profile.seal(),core=core,upstream=original,installation=installation,java=record["java"])
            for sub in ("libraries","versions","cache"):
                profile.tree("server/"+sub,runtime/sub,lambda p:p.suffix==".jar")
            server_cache[server]=profile
        if len(parts)==1:
            continue
        client=parts[-1]
        profile=Profile(store)
        profile.update(server_cache[server])
        add_product(profile,client)
        fab=rows[client]["server"]=="Fabric"
        if bundles is not None and client not in bundles:
            missing[item] = "no exact client in network bundle " + client
            continue
        if client not in client_cache:
            files=Profile(store)
            if bundles is not None:
                launcher=network_client(files,bundles[client],client,rows[client])
            else:
                files.python()
                launcher=(fabric if fab else forge)(files,source,client,rows[client],homes)
                files.data("client.json",dict(**launcher,client=client,loader=rows[client]["server"],build=rows[client]["build"],mc=row["runtime_mc"]))
            if rows[client]["server"] == "NeoForge" and ver == "2.0.1":
                with zipfile.ZipFile(store.objects/files["observer.jar"]["sha256"]) as jar:
                    path = "META-INF/neoforge.mods.toml" if "META-INF/neoforge.mods.toml" in jar.namelist() else "META-INF/mods.toml"
                    legacy = b'versionRange="[2.0.0,2.0.1)"' in jar.read(path)
                if legacy:
                    sys.path.insert(0, str(Path(__file__).resolve().parent))
                    from NetworkInputs import bind_observer
                    bind_observer(sys.modules[__name__], files, client, rows[client], paths)
            client_cache[client]=(files,launcher)
        files,launcher=client_cache[client]
        for key,value in files.items():
            check(profile.setdefault(key,value)==value, "conflicting client/server files " + key)
        if fab:
            bind_bukkit_peer(profile,server)
        profile.add("CIPlayerTrace.jar",source/"compat-2125/neo"/("plugin-fabric" if fab else "plugin")/"CIPlayerTrace.jar",PLAYER_TRACE)
        profiles[item]=dict(files=profile.seal(),java=launcher["java"])
    shutil.copyfile(csvfile,output/"matrix.csv")
    check(digest(output/"matrix.csv")==csv_sha, "CSV changed during import")
    if release == document(manifest):
        shutil.copyfile(manifest, output/"release.json")
    else:
        write(output/"release.json",release)
    write(output/"import.json",dict(servers=provenance,network=args.network_sha256,missing=missing))
    catalog=output/"catalog.json"
    write(catalog,dict(version=1,release=ver,csv=digest(output/"matrix.csv"),manifest=digest(output/"release.json"),profiles=profiles))
    print(json.dumps(dict(catalog=str(catalog),sha256=digest(catalog),items=list(profiles),
                          objects=len(store.verified),workspaceReports=used_reports,missing=missing)))
    return 1 if missing else 0


if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--project",type=Path,required=True)
    p.add_argument("--plan",type=Path)
    p.add_argument("--output",type=Path)
    p.add_argument("--manifest",type=Path)
    p.add_argument("--patch",type=Path,action="append",default=[])
    p.add_argument("--reports-root", type=Path, help="Local mc.py reports directory for exact workspace SHA-256 pins")
    p.add_argument("--csv",type=Path)
    p.add_argument("--source",type=Path)
    mode=p.add_mutually_exclusive_group()
    mode.add_argument("--network-inputs",action="store_true",help="Collect standalone client installations without launching them")
    mode.add_argument("--select-release",action="store_true",help="Freeze the complete release with explicit product corrections")
    p.add_argument("--artifacts",type=Path,help="Native plan IDs and/or Bukkit mapped to selected SHA-256s")
    p.add_argument("--client-lock",type=Path,help="Verified client inputs for the managed network-import branch")
    p.add_argument("--previous-manifest",type=Path,help="Allow verified K15 installation reuse from this release, never its results")
    p.add_argument("--network-bundle",type=Path,action="append",default=[],
                   help="Use native network client files for K16; repeat for disjoint incremental bundles")
    p.add_argument("--network-sha256",action="append",default=[],
                   help="Expected SHA-256 for each K16 network bundle, in the same order")
    p.add_argument("--adopt-fixes",type=Path,help="Use only changed client products in the specified final K16 index")
    p.add_argument("--read-only",action="store_true",help="Validate release inputs without copying products")
    p.add_argument("--jdk",action="append",default=[])
    args=p.parse_args()
    if (args.network_inputs or args.select_release) and (args.previous_manifest or args.network_bundle or args.network_sha256):
        p.error("previous installation and network bundle references apply only to K15/K16 imports")
    if args.select_release:
        if args.plan or (not args.read_only and not args.output):
            p.error("--select-release requires --read-only or a new --output, without --plan")
        if not args.output:
            args.output=Path.cwd()
        print(json.dumps(select_release(args),sort_keys=True))
        raise SystemExit(0)
    if args.read_only or args.artifacts or args.adopt_fixes or not args.plan or not args.output:
        p.error("runtime imports require --plan and --output; product selection flags require --select-release")
    if args.network_inputs:
        sys.path.insert(0,str(Path(__file__).resolve().parent))
        from NetworkInputs import import_clients
        raise SystemExit(import_clients(args,sys.modules[__name__]))
    raise SystemExit(collect(args))

"""Offline installation reader for the managed native/hybrid network adapter."""
import csv
import hashlib
import io
import json
from pathlib import Path
import re
import zipfile


def bind_observer(api, profile, client, row, products):
    """Retarget only the legacy NeoForge test dependency, never a product or installed source."""
    name = row["server_jar"]
    if row["server"] != "NeoForge" or not name.startswith("ChatImage-2.0.1+"):
        return
    check = api.check
    check(row["plan_id"] == client and row["kind"] == "native" and
          re.fullmatch(r"ChatImage-2\.0\.1\+\d+(?:\.\d+)+\+neoforge\.jar", name),
          "wrong native observer branch")
    # 1.20.x stores the mod version alone, while other releases also include the build MC.
    with zipfile.ZipFile(products[name]) as product:
        path = "META-INF/neoforge.mods.toml" if "META-INF/neoforge.mods.toml" in product.namelist() else "META-INF/mods.toml"
        toml = product.read(path).decode("utf-8-sig")
        versions = re.findall(r'(?m)^version\s*=\s*"([^"]+)"', toml)
        check(len(versions) == 1 and versions[0] in ("2.0.1", name.removeprefix("ChatImage-").removesuffix(".jar")) and
              re.search(r'(?m)^modId\s*=\s*"chatimage"', toml), "unexpected NeoForge product metadata")
        version = versions[0]

    def verified(key):
        pin = profile[key]
        data = (profile.store.objects / pin["sha256"]).read_bytes()
        check(len(data) == pin["size"] and hashlib.sha256(data).hexdigest() == pin["sha256"],
              "observer input changed after import")
        return data

    spec = json.loads(verified("observer.json"))
    check(spec["driver"] == profile["observer.jar"]["sha256"] and spec["mc"] == row["runtime_mc"] and
          spec.get("neo", spec.get("version")) == row["build"], "observer manifest and native branch differ")
    buf = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(verified("observer.jar"))) as source, zipfile.ZipFile(buf, "w") as copy:
        names = source.namelist()
        check(len(set(names)) == len(names) and path in names and
              not any(re.search(r"^META-INF/[^/]+\.(SF|RSA|DSA|EC)$", n, re.I) for n in names),
              "observer descriptor missing, duplicated or signed")
        old = b'versionRange="[2.0.0,2.0.1)"'
        exact = f'versionRange="[{version}]"'.encode("ascii")
        for entry in source.infolist():
            body = source.read(entry)
            if entry.filename == path:
                check(body.count(b'[[dependencies.ci_neo_test]]') == 1 and
                      body.count(b'modId="chatimage"') == 1 and body.count(b'versionRange=') == 1 and
                      re.search(rb'\[\[dependencies\.ci_neo_test\]\]\r?\nmodId="chatimage"\r?\n'
                                rb'(?:mandatory=true|type="required")\r?\n' +
                                re.escape(exact if exact in body else old), body),
                      "unrecognized legacy NeoForge observer dependency")
                if exact in body:
                    return
                body = body.replace(old, exact)
            copy.writestr(entry, body)
    spec["originalDriver"] = spec["driver"]
    spec["chatImageVersion"] = version
    # Immutable content store: the new descriptor and the updated lock get distinct hashes.
    profile["observer.jar"] = profile.store.put(buf.getvalue())
    spec["driver"] = profile["observer.jar"]["sha256"]
    profile["observer.json"] = profile.store.put(json.dumps(spec, sort_keys=True, separators=(",", ":")).encode())


def require_extended_observer(api, jar):
    # A capability guard only. Runtime acceptance still requires every raw event and game frame.
    code = b"".join(jar.read(name) for name in jar.namelist() if name.endswith(".class"))
    for marker in (b"CHATIMAGE_SUITE", b"CHATIMAGE_RELEASE", b"N06", b"SOURCE_MOVED", b"LEFT",
                   b"PREVIEW_DONE", b"R01", b"INTERRUPT_BEGIN", b"UPLOAD_CUT", b"STORED_HELD",
                   b"DISCONNECTED", b"RESUME", b"DRAINED", b"world-"):
        api.check(marker in code, "network-full observer lacks " + marker.decode("ascii"))


def import_clients(args, api):
    check, digest, read, write = api.check, api.digest, api.read, api.write
    project, output = args.project.resolve(), args.output.resolve()
    source = args.source or project / "tests/.local"
    check(not output.exists(), "network installation requires a new output directory")
    csvfile = args.csv or project / "docs/ChatImage-Compatibility-Plan.csv"
    plan = api.document(args.plan)
    check(plan["version"] == 2 and plan["items"] and plan.get("csvSha256", digest(csvfile)) == digest(csvfile),
          "network inputs require the original CSV and v2 plan")
    with csvfile.open(encoding="utf-8-sig", newline="") as file:
        rows = {r["plan_id"]: r for r in csv.DictReader(file)}
    homes = {int(k): Path(v) for k,v in (pair.split("=", 1) for pair in args.jdk)}
    targets, extended = {}, set()
    styles=api.document(Path(__file__).resolve().parent/"observers/style.lock.json")
    for task in plan["items"]:
        parts = task.split(".")
        row = rows[parts[0]]
        if len(parts)==3 and parts[1]=="K02" and parts[0] in ("V49","V50"):
            check(parts[0]==parts[2] and row["client_target"]=="Chat Heads 0.15.9","wrong avatar target")
            targets[parts[0]]=parts[2]
            continue
        if len(parts)==3 and parts[1]=="K04" and parts[0] in styles:
            check(parts[0]==parts[2] and row["kind"]=="native" and row["screening"]=="候选","wrong Styled Chat target")
            targets[parts[0]]=parts[2]
            continue
        if len(parts)==4 and parts[:3]==["V41A","K17","V41"] and parts[3] in ("mod","plugin"):
            check(row["screening"]=="候选" and row["build"]=="Trials/1.0.6" and row["platform"]=="Forge 47.3.22",
                  "wrong TrChat deployment")
            targets["V41A.K17"]="V41"
            continue
        if len(parts)==3 and parts[0]=="P11" and parts[1] in ("K13","K17") and parts[2] in ("V09","V41"):
            check(row["screening"]=="候选" and row["runtime_mc"]=="1.20.1" and
                  parts[2] in row["client_refs"].split("|"),"wrong P11 version or reference")
            targets["P11."+parts[2]]=parts[2]
            continue
        if len(parts)==3 and parts[0] in ("P25","L25") and parts[1] in ("K13","K17") and parts[2]=="V23":
            check(row["screening"]=="候选" and row["runtime_mc"]=="1.21.8" and row["client_refs"]=="V23","wrong chat plugin row")
            targets[parts[0]]=parts[2]
            continue
        if len(parts)==3 and parts[1]=="K03" and parts[0] in api.document(Path(__file__).resolve().parent/"observers/ncr.lock.json"):
            check(parts[0]==parts[2] and row["kind"]=="native" and row["screening"]=="候选","wrong NCR target")
            targets[parts[0]]=parts[2]
            continue
        if len(parts) != 3 or row["kind"] not in ("native", "hybrid") or parts[1] not in ("K16", "K18", "network", "network-full"):
            continue
        client = parts[2]
        if parts[1] == "network-full":
            check(row["kind"] == "native" and parts[0] == client, "network-full needs a matching native client")
            extended.add(client)
        check(row["screening"] == rows[client]["screening"] == "候选" and row["client_refs"] == client and
              row["runtime_mc"] == rows[client]["runtime_mc"] and
              (row["kind"] == "hybrid" or parts[1] in ("network", "network-full")), "invalid network selection")
        targets[parts[0]] = client
    check(targets, "no managed native or hybrid network branch in input")
    store = api.Store(output)
    common = api.Profile(store)
    common.python()
    profiles, missing = {}, {}
    for composite, client in sorted(targets.items()):
        target=composite.split(".")[0]
        row = rows[target]
        profile = api.Profile(store)
        profile.update(common)
        mc, loader = row["runtime_mc"], rows[client]["server"]
        build = row["platform"].split()[1] if row["kind"]=="hybrid" else rows[client]["build"]
        try:
            if mc=="1.20.1" and client in ("V09","V41"):
                cfg=legacy_inputs(api,profile,source,loader,build,homes,args.client_lock,composite=="V41A.K17")
                if target=="P11":
                    partner_inputs(api,profile,source,target)
                if composite=="V41A.K17":
                    trchat_inputs(api,profile,source)
            elif client in ("V21","V22","V23") and row["kind"]!="hybrid":
                version = int(client[1:])+2
                driver = source / "compat-next-1230" / ("driver"+str(version))
                spec = api.document(driver/"manifest.json")
                check(spec["loader"] == build and spec["mc"] == mc, "wrong Fabric version or API")
                spec["java"]=21
                if row["kind"]=="plugin":
                    spec["driver"]=partner_inputs(api,profile,source,target)
                else:
                    profile.add("observer.jar",driver/("ci-fabric-" + mc.replace(".","") + ".jar"),spec["driver"])
                profile.data("observer.json",spec)
                cfg = api.fabric(profile,source,client,rows[client],homes,network_observer=spec)
            elif row["kind"] == "native" and loader == "Fabric" and client in {
                    "V11", "V13", "V16", "V17", "V20", "V24", "V29", "V30"}:
                directory = Path(__file__).resolve().parents[1] / "artifacts/observers/native-fabric" / client
                spec = api.observer(profile, directory, mc, loader, build)
                cfg = api.fabric(profile, source, client, rows[client], homes, network_observer=spec)
            elif target == "V16A":
                cfg = arc_fabric(api,profile,source,mc,build,homes)
            elif target in ("V50","V50A"):
                cfg = neo_1211(api,profile,source,target,mc,build,homes)
            elif target == "V54" and (Path(__file__).resolve().parents[1]/".local/native-v54/runtime.json").is_file():
                install = Path(__file__).resolve().parents[1]/".local/native-v54"
                check((loader,mc,build) == ("NeoForge","1.21.5","21.5.101"), "wrong V54 selection")
                cfg = api.forge(profile, source, client, rows[client], homes, install=install)
            else:
                # Never infer that an adjacent native build can serve an embedded loader.
                check(rows[client]["build"]==build, f"missing exact {loader} {build} client and observer")
                install = api.fabric if loader=="Fabric" else api.forge
                cfg = install(profile,source,client,rows[client],homes)
            if row["kind"] == "hybrid":
                profile.add("CIPlayerTrace.jar",source/"compat-2125/neo/plugin/CIPlayerTrace.jar",
                            "264660ac66f20cccc2409933586a59973d5fc8a5ca4f3df5b65099f3a2bd203f")
            if f"{target}.K03.{target}" in plan["items"]:
                directory=Path(__file__).resolve().parent
                controls=api.document(directory/"observers/ncr.lock.json")
                if target in controls:
                    lock=controls[target]
                    check((lock["mc"],lock["loader"],lock["build"],lock["target"])==
                          (mc,loader,build,row["server_target"]),"wrong No Chat Reports controls")
                    profile.add("standalone.jar",directory.parent/"artifacts/observers/ncr-v1"/(target+".jar"),lock["sha256"])
            if f"{target}.K04.{target}" in plan["items"] and target in styles:
                style=styles[target]
                directory=Path(__file__).resolve().parents[1]/"artifacts/observers/style-v2"
                check((style["target"],style["mc"])==(row["server_target"],mc),"wrong Styled Chat lock")
                for variant in ("control","visual"):
                    sha=style[variant]
                    profile.add("style-"+variant+".jar",directory/(sha+".jar"),sha)
            if target in ("V49","V50") and f"{target}.K02.{target}" in plan["items"]:
                bundle=Path(__file__).resolve().parents[1]/"artifacts/observers/heads-v1"
                profile.add("heads-control.jar",bundle/"heads-control.jar","8459bda19f9dbbf1171f0e575ccd4573ee158e16e5ee74a8164dad026aced543")
                profile.add("heads-visual.jar",bundle/"heads-visual.jar","1025035c821c91adba144fe3a640bc60039d3f8cb440132bbdbb2696bd442dcf")
                profile.add("chat_heads.jar",source/"compat-2125/neo/heads/chat_heads-0.15.9-neoforge-1.21.jar",
                            "097f635a05e049c2e7b5636d2f171a48ac5973a424fd1ec56dd97df931b9984f")
            if row["kind"] == "native" and loader == "NeoForge" and row["server_jar"].startswith("ChatImage-2.0.1+"):
                name = row["server_jar"]
                manifest = args.manifest or project/"ChatImage-jar/ChatImage-2.0.1-builds.json"
                release = api.document(manifest)
                pins = [v["sha256"] for v in release["targets"].values() if v["file"] == "neoforge/"+name]
                check(Path(name).name == name and release["version"] == "2.0.1" and len(pins) == 1,
                      "no exact NeoForge product in release")
                jar_path = manifest.parent/"2.0.1"/name
                check(digest(jar_path) == pins[0] == (plan.get("products") or {}).get(name,pins[0]),
                      "selected NeoForge product hash changed")
                bind_observer(api, profile, client, rows[client], {name:jar_path})
            # Reject obsolete chat probes that lack the separate per-join real game frame.
            with zipfile.ZipFile(store.objects/profile["observer.jar"]["sha256"]) as jar:
                check(any(b"world-" in jar.read(name) for name in jar.namelist() if name.endswith(".class")),
                      "observer lacks a world framebuffer capture for each join")
                if client in extended:
                    require_extended_observer(api, jar)
            prefix = ("CICompat" if target in ("V21","V22") else
                      "CIHybrid" if target in ("V16A","V23","P25","L25") else "ChatImage")
            cfg["apiHash"] = profile["api/"+cfg["api"]]["sha256"] if cfg["api"] else None
            profile.data("client.json",dict(**cfg,client=client,loader=loader,build=build,mc=mc,playerPrefix=prefix))
            profiles[composite] = dict(minecraft=mc,loader=loader,build=build,clientId=client,java=cfg["java"],files=profile.seal())
        except (OSError,ValueError,KeyError,StopIteration,zipfile.BadZipFile) as error:
            # Do not print private paths or substitute an unpinned dependency.
            if isinstance(error, OSError):
                reason = Path(error.filename).name if error.filename else type(error).__name__
            else:
                reason = str(error) if str(error) and not any(c in str(error) for c in ("\\","/")) else type(error).__name__
            missing[composite] = f"{mc} {loader} {build} {reason}"
    file = output/"network.json"
    write(file,dict(version=1,profiles=profiles,missing=missing))
    print(json.dumps(dict(bundle=str(file),sha256=digest(file),installed=list(profiles),missing=missing,
                          objects=len(store.verified)),ensure_ascii=False))
    return 1 if missing else 0


def partner_inputs(api,profile,source,target):
    root = source/"compat-2125/plugin"
    jar = Path(__file__).resolve().parents[1]/"artifacts/observers/plugin1218-v1.jar"
    sha = profile["observer.jar"]["sha256"] if target=="P11" else profile.add(
        "observer.jar",jar,"78e27fbeeed54a2caefceb5fb3eefcb2859679d40182d6ae9613981dcb44c475")
    profile.add("partner/CIChatAudit.jar",root/"chat-driver/CIChatAudit.jar",
                "ee9f587da5546109aa5b84f7df380b0dd20049d2ea3d1416f39c416560b3ad5e")
    extra=root/"chat-plugins"
    pins={"SweetChat-1.0.8.jar":"fbe42b8fa4efecebba32c33031448d2a204e9b118e44400ba65f4560c8804541"} if target=="L25" else {
        "EssentialsX-2.21.2.jar":"0b759026f02f3c547c32886f3666db3c1f94cff73e141ae5648313fd0d0bdfc6",
        "EssentialsXChat-2.21.2.jar":"1ed739325a142d52eac9483eafdd3204b51eaa7556215f03e9063bdfdc0009db"}
    if target=="P11":
        pins={"EssentialsX-2.20.1.jar":"802ea30bda460ca4597e818925816933c123b08d8126a814fac28d03a61bf542",
              "EssentialsXChat-2.20.1.jar":"40aa5c20241ceb3007ebcb5cfbf19bf2c467b0c090ae50e70653ee87ab775ca6"}
    for name,expected in pins.items():
        profile.add("partner/"+name,extra/name,expected)
    if target=="L25":
        for path,expected in api.document(extra/"libraries-sha256.json").items():
            api.check(not Path(path).is_absolute() and ".." not in Path(path).parts and path.endswith((".pom",".jar")),
                      "invalid plugin library")
            profile.add("partner/libraries/"+path,extra/"libraries"/path,expected)
    return sha


def trchat_inputs(api,profile,source):
    stage=source/"compat-2125"
    base=stage/"hybrid/V41A"
    src=base/"dual_tr"
    profile.add("partner/CIChatAudit.jar",stage/"plugin/chat-driver/CIChatAudit.jar",
                "ee9f587da5546109aa5b84f7df380b0dd20049d2ea3d1416f39c416560b3ad5e")
    profile.add("partner/CIChannelAudit.jar",stage/"plugin/CIChannelAudit.jar",
                "856433c12b2bf5d931f6264ada33a8b4424a2a2841bf070cfedde4f2ac974e0d")
    profile.add("partner/TrChat-2.5.2.jar",stage/"hybrid/TrChat-2.5.2.jar",
                "8fe9bbe885fb97c4591f7d28e75f025e0e9eaa35010921c911ef07b19d62844f")
    profile.add("partner/PlaceholderAPI-2.12.3.jar",stage/"hybrid/PlaceholderAPI-2.12.3.jar",
                "fde03259f5af6938f3c33eeb4d814000a1adabf1d2304ce14970be81f609a437")
    lock=base/"tr-dependency-lock.json"
    api.check(api.digest(lock)=="07b27051ab99066edd2fba9b238d08911aecfaea1ee6a7f892b9704a311fb019","TrChat lock changed")
    for name,sha in api.document(lock).items():
        api.check(name.startswith(("libraries/","assets/")) and ".." not in Path(name).parts,"invalid TrChat path")
        profile.add("partner/"+name,src/name,sha)
    # Explicit, non-secret test resources. Database, Redis and saved settings are never imported.
    template=src/"plugins/TrChat"
    for key,sha in {"filter.yml":"33c183db77e3d3562071348477ff4c039d22f87be13e8745cece6664e0317ed7",
                    "function.yml":"65d0ec2f93338a4b3be1f22224c19d86b4e6727d4f55ecc5a94b8d8480b34cfb",
                    "channels/Normal.yml":"5dbeed6bf744b6210f404834d2fa78c02164e5b4d06a0fd5d9f168707f65cc6f"}.items():
        profile.add("partner/tr/"+key,template/key,sha)


def legacy_inputs(api,profile,source,loader,build,homes,registry,trchat=False):
    root=Path(__file__).resolve().parents[1]
    vanilla=source/"forge-dist/client-1.20.1-47.4.32"
    meta=vanilla/"versions/1.20.1/1.20.1.json"
    api.check(api.digest(meta)=="2fd6966ab8f75942995164e4e50e748e235869145c80a1b40a6b7e8819810fc4","wrong Minecraft version lock")
    assets=api.document(meta)["assetIndex"]
    index=profile.assets(vanilla/"assets/indexes/5.json",assets["sha1"])
    profile.jdk(17,homes)
    observer=root/"artifacts/observers/legacy-v1"
    if loader=="Fabric":
        api.check(build=="0.20.1" and registry is not None,"missing 1.20.1 Fabric client installation lock")
        pins=next(row["inputs"] for row in api.document(registry)["drivers"] if row["items"]==["V09.single.V09"])
        cp=[]
        for key in sorted(pins):
            if re.fullmatch(r"cp-\d{3}",key):
                cp.append("game/lib/"+key+".jar")
                profile.add(cp[-1],Path(pins[key]["path"]),pins[key]["sha256"])
        cp.append("game/client.jar")
        profile.add(cp[-1],Path(pins["client"]["path"]),pins["client"]["sha256"])
        profile.add("api/fabric-api.jar",Path(pins["api"]["path"]),pins["api"]["sha256"])
        profile.add("observer.jar",observer/"fabric.jar","14731a00c42dad01d8c236cf87534d5858a3d0cfcb302c0f976125b4b47e6529")
        return dict(index=index,api="fabric-api.jar",java=17,classpath=cp,version=None)
    api.check(loader=="Forge" and build in ("47.3.22","47.4.32"),"unsupported Forge build")
    game=vanilla if build=="47.4.32" else source/"compat-2125/client-47322"
    ver="1.20.1-forge-"+build
    f="versions/"+ver+"/"+ver+".json"
    profile.add("game/"+f,game/f,"9af3d5ee62d9ee9c4664f4320a77157eebb4af8aded1acc6da87242d19888127"
        if build=="47.4.32" else "bbcca372ef37c385155918c5780f554c6847adfe7495cc50e9b5ce7dd360493d")
    if trchat:
        profile.add("observer.jar",observer.parent/"legacy-v2/forge.jar","b341d3cc2c280a1094b80b05c20b28c3617dd36fa0d2b6514963eed942ff5df4")
    else:
        profile.add("observer.jar",observer/"forge.jar","ca11833d3ab36207f9026906fc27c6d09d892d69252cc1a66fe0674628592cd7")
    if build=="47.4.32":
        lock=api.document(root/"src/Runner.Minecraft/forge-1.20.1-win-x64.lock.json")
        jars={row["Path"]:row["Sha256"] for row in lock["Files"] if row["Path"].startswith("libraries/")}
        cp=["game/"+name for name in lock["ClassPath"]]
    else:
        api.check(api.digest(game/"dependencies.json")=="782102df189b4de571f60da11a1d94420467be159462c451800e84ae998a0d99",
                  "wrong 47.3.22 dependencies")
        jars={"libraries/"+name:sha for name,sha in api.document(game/"dependencies.json")["libs"].items()}
        cp=["game/"+name for name in jars]
    for name,sha in jars.items():
        api.check(".." not in Path(name).parts and not Path(name).is_absolute(),"invalid Forge dependency")
        path=game/name
        if not path.is_file():
            parts=name.split("/")
            cache=Path.home()/".gradle/caches/modules-2/files-2.1"/".".join(parts[1:-3])/parts[-3]/parts[-2]
            path=next(p for p in [vanilla/name,*cache.glob("*/"+parts[-1])] if p.is_file() and api.digest(p)==sha)
        profile.add("game/"+name,path,sha)
    profile.tree("game/libraries",game/"libraries",lambda p:p.suffix==".jar")
    return dict(index=index,api=None,java=17,classpath=cp,version="game/"+f)


def arc_fabric(api,profile,source,mc,build,homes):
    api.check((mc,build)==("1.21.1","0.16.14"),"wrong Fabric Arclight branch")
    base = source/"compat-2125"
    driver = base/"neo/arc-fabric/driver"
    spec = api.document(driver/"manifest.json")
    api.check((spec["mc"],spec["loader"])==(mc,build),"observer version mismatch")
    profile.add("observer.jar",driver/"ci-fr-1211.jar",spec["driver"])
    game = base/"neo/dist"
    installation = base/"hybrid/V16A"
    local = installation/"runtime/libraries"
    profile.add("api/fabric-api.jar",installation/"fabric-api.jar",spec["api"])
    profile.data("observer.json",spec)
    meta = api.document(game/"versions/1.21.1/1.21.1.json")
    names = {f.name:f for f in (game/"libraries").rglob("*.jar")}
    names.update({f.name:f for f in local.rglob("*.jar")})
    names["1.21.1.jar"] = game/"versions/1.21.1/1.21.1.jar"
    cp = []
    for name,sha in spec["inputs"].items():
        api.check(Path(name).name==name and name.endswith(".jar"),"invalid Fabric client library name")
        key = "game/client.jar" if name=="1.21.1.jar" else "game/lib/"+name
        path = names[name]
        if api.digest(path)!=sha:
            path = next(p for root in (local,game/"libraries") for p in root.rglob(name) if api.digest(p)==sha)
        profile.add(key,path,sha)
        cp.append(key)
    api.check("game/client.jar" in cp and len(cp)>10,"missing Fabric client")
    profile.jdk(21,homes)
    index = game/"assets/indexes"/(meta["assetIndex"]["id"]+".json")
    return dict(java=21,api="fabric-api.jar",version=None,classpath=cp,index=profile.assets(index,meta["assetIndex"]["sha1"]))


def neo_1211(api,profile,source,target,mc,build,homes):
    api.check(mc=="1.21.1" and build==("21.1.192" if target=="V50A" else "21.1.269"),"wrong NeoForge branch")
    base = source/"compat-2125/neo"
    root = base/"arclight" if target=="V50A" else base
    game,driver = root/"dist",root/"driver"
    spec = api.document(driver/"manifest.json")
    api.check((spec["mc"],spec["neo"])==(mc,build),"observer version mismatch")
    profile.add("observer.jar",driver/"ci-neo-1.21.1.jar",spec["driver"])
    profile.data("observer.json",spec)
    deps=api.document(root/"dependencies.json")
    version="neoforge-"+build
    api.check(deps["version"]==version,"wrong NeoForge client version")
    mcfile=game/"versions"/mc/(mc+".json")
    api.check(api.digest(mcfile)==deps["manifest"],"Minecraft version lock mismatch")
    meta=api.document(mcfile)
    ver=Path("versions")/version/(version+".json")
    loader=api.document(game/ver)
    api.check(loader["id"]==version and loader["inheritsFrom"]==mc,"wrong embedded NeoForge")
    installer = (source/"compat-2125"/("hybrid/V50A/runtime" if target=="V50A" else "native/cache/installer") /
                 (version+"-installer.jar"))
    api.check(api.digest(installer)==deps["installer"],"NeoForge installer mismatch")
    with zipfile.ZipFile(installer) as jar:
        api.check(json.loads(jar.read("version.json"))==loader,"NeoForge launcher metadata changed")
    cp=[]
    profile.add("game/"+ver.as_posix(),game/ver)
    for name,sha in deps["artifacts"].items():
        api.check(name.startswith(("versions/","libraries/")) and ".." not in Path(name).parts,"unsafe dependency")
        profile.add("game/"+name,game/name,sha)
        if name.startswith("libraries/") and not name.endswith(("-client.jar","-extra.jar")):
            cp.append("game/"+name)
    profile.tree("game/libraries",game/"libraries",lambda p:p.suffix==".jar")
    profile.jdk(21,homes)
    index = base/"dist/assets/indexes"/(meta["assetIndex"]["id"]+".json")
    return dict(java=21,api=None,version="game/"+ver.as_posix(),classpath=cp,index=profile.assets(index,meta["assetIndex"]["sha1"]))

"""Build and attach genuine Forge/NeoForge integrated-world observers to an offline client bundle."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import zipfile

ROOT = Path(__file__).resolve().parent / "observers/solo"
LOCKS = json.loads((ROOT/"sources.json").read_bytes())
TOOL = "forge_gradle/maven_downloader/net/minecraftforge/ForgeAutoRenamingTool/1.0.6/ForgeAutoRenamingTool-1.0.6-all.jar"
TOOL_SHA = "2837f72a024dfe05895ebcac6de1ab98328846b19237e579f5bd51fbc44efc7b"


def check(ok, detail):
    if not ok:
        raise ValueError(detail)


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def pinned(path, expected):
    check(re.fullmatch("[a-f0-9]{64}", expected) and path.is_file() and digest(path) == expected,
          f"Missing or changed input {path.name}")
    return path


def world(row):
    if row == "V31":
        return """net.minecraft.world.WorldSettings settings = new net.minecraft.world.WorldSettings(WORLD,
                net.minecraft.world.GameType.CREATIVE,false,net.minecraft.world.Difficulty.PEACEFUL,true,
                new net.minecraft.world.GameRules(),net.minecraft.util.datafix.codec.DatapackCodec.DEFAULT);
        net.minecraft.util.registry.DynamicRegistries.Impl registry = net.minecraft.util.registry.DynamicRegistries.builtin();
        Properties props = new Properties();
        props.setProperty("level-seed", "73");
        props.setProperty("level-type", "flat");
        props.setProperty("generate-structures", "false");
        mc.createLevel(WORLD, settings, registry, net.minecraft.world.gen.settings.DimensionGeneratorSettings.create(registry,props));"""
    old = row in ("V33", "V34", "V35", "V37")
    rules = "WorldDataConfiguration.DEFAULT.enabledFeatures()" if row in ("V52", "V53", "V54") else ""
    result = ("LevelSettings settings = new LevelSettings(WORLD, GameType.CREATIVE, false,\n"
              "                net.minecraft.world.Difficulty.PEACEFUL, true, new GameRules(" + rules + "), " +
              ("DataPackConfig" if old else "WorldDataConfiguration") + ".DEFAULT);\n        ")
    if row == "V33":
        # The 1.18.2 compile-time mapping has RegistryAccess.Writable and WorldGenProperties.
        # 1.18.1's exact SRG runtime instead takes RegistryHolder and a Properties object.
        return result + """try {
            Class<?> registry = net.minecraft.core.RegistryAccess.class;
            var create = registry.getMethod("m_123086_");
            Object holder = create.invoke(null);
            Properties props = new Properties();
            props.setProperty("level-seed", "73");
            props.setProperty("level-type", "flat");
            props.setProperty("generate-structures", "false");
            Class<?> generator = net.minecraft.world.level.levelgen.WorldGenSettings.class;
            Object gen = generator.getMethod("m_64647_", registry, Properties.class).invoke(null, holder, props);
            Minecraft.class.getMethod("m_91202_", String.class, LevelSettings.class, create.getReturnType(), generator)
                    .invoke(mc, WORLD, settings, holder, gen);
        } catch (ReflectiveOperationException e) { throw new IllegalStateException("1.18.1 world API mismatch", e); }"""
    if old:
        result += "var registry = net.minecraft.core.RegistryAccess.builtinCopy();\n        "
        if row == "V34":
            return result + """var props = new net.minecraft.server.dedicated.DedicatedServerProperties.WorldGenProperties(
                "73",new JsonObject(),false,"flat");
        mc.createLevel(WORLD, settings, registry, net.minecraft.world.level.levelgen.WorldGenSettings.create(registry, props));"""
        return result + """var flat = registry.registryOrThrow(net.minecraft.core.Registry.WORLD_PRESET_REGISTRY)
                .getHolderOrThrow(net.minecraft.world.level.levelgen.presets.WorldPresets.FLAT);
        mc.createWorldOpenFlows().createFreshLevel(WORLD,settings,registry,flat.value().createWorldGenSettings(73L,false,false));"""
    lookup, holder = ("lookupOrThrow", "getOrThrow") if rules else ("registryOrThrow", "getHolderOrThrow")
    screen = ", mc.screen" if row >= "V46" else ""
    return result + f"""mc.createWorldOpenFlows().createFreshLevel(WORLD, settings,
                new net.minecraft.world.level.levelgen.WorldOptions(73L, false, false),
                a -> a.{lookup}(net.minecraft.core.registries.Registries.WORLD_PRESET)
                      .{holder}(net.minecraft.world.level.levelgen.presets.WorldPresets.FLAT)
                      .value().createWorldDimensions(){screen});"""


def sources(branch, spec):
    # Every source template ships with Runner. Historical installations provide
    # only the hash-checked runtime API, toolchain mappings and dependencies.
    def template(file):
        return (ROOT/(file + ".java.in")).read_text(encoding="utf8")
    forge, legacy = spec["loader"] == "Forge", branch == "V31"
    entry = "ChatImageTest.java" if forge else "Entry.java"
    body = template("Forge8" if legacy else "Forge17" if forge else "Entry")
    if spec["java"] == 25:
        body = body.replace("FMLLoader.versionInfo()", "FMLLoader.getCurrent().getVersionInfo()")
        body = re.sub(r"^.*NeoForge.EVENT_BUS.addListener.*$", "", body, flags=re.M)
        probe = template("ChatProbe26")
        if branch != "V56":
            probe = (probe.replace("mc.getMainRenderTarget()", "mc.gameRenderer.mainRenderTarget()")
                     .replace("mc.gui.getChat()", "mc.gui.hud.getChat()")
                     .replace("mc.screen", "mc.gui.screen()").replace("mc.setScreen(", "mc.gui.setScreen(")
                     .replace("mc.getOverlay()", "mc.gui.overlay()")
                     .replace("net.minecraft.world.level.levelgen.presets.WorldPresets::createFlatWorldDimensions",
                              "a->a.lookupOrThrow(net.minecraft.core.registries.Registries.WORLD_PRESET)"
                              ".getOrThrow(net.minecraft.world.level.levelgen.presets.WorldPresets.FLAT)"
                              ".value().createWorldDimensions()"))
        return {entry: body, "ChatProbe.java": probe, "GameMixin.java": template("GameMixin26")}
    imports = """import io.github.kituin.ChatImageCode.ChatImageCode;
import io.github.kituin.chatimage.ChatImage;
import io.github.kituin.chatimage.tool.ChatImageStyle;
import net.minecraft.client.Minecraft;
import org.lwjgl.glfw.GLFW;
import java.io.IOException;
import java.nio.file.*;
"""
    if forge:
        imports += "import net.minecraftforge.event.TickEvent;\nimport net.minecraftforge.eventbus.api.SubscribeEvent;\n"
    elif branch in ("V44","V46"):
        imports += "import net.neoforged.neoforge.event.TickEvent;\n"
    else:
        imports += "import net.neoforged.neoforge.client.event.ClientTickEvent;\nimport net.neoforged.neoforge.client.event.RenderFrameEvent;\n"
    probe = template("Probe8" if legacy else "Probe")
    if legacy:
        imports += """import net.minecraft.client.renderer.texture.NativeImage;
import net.minecraft.util.ScreenShotHelper;
import com.mojang.blaze3d.matrix.MatrixStack;
import net.minecraft.client.gui.screen.ChatScreen;
import net.minecraft.client.gui.screen.MainMenuScreen;"""
    else:
        imports += """import com.mojang.blaze3d.platform.NativeImage;
import net.minecraft.client.Screenshot;
import net.minecraft.client.gui.screens.ChatScreen;
import net.minecraft.client.gui.screens.TitleScreen;
import net.minecraft.world.level.*;
"""
        if branch < "V41":
            imports += "import com.mojang.blaze3d.vertex.PoseStack;"
            probe = (probe.replace("GuiGraphics gui", "PoseStack gui")
                     .replace("x + 6,", "x + 12,").replace("y - 6,", "y - 12,")
                     .replace("screen.copyRect(part, col, row, 0, 0, cw, ch, false, false);",
                              "for (int j = 0; j < ch; j++) for (int i = 0; i < cw; i++) "
                              "part.setPixelRGBA(i,j,screen.getPixelRGBA(col+i,row+j));"))
        else:
            imports += "import net.minecraft.client.gui.GuiGraphics;"

    def event(name, tick):
        if "import net.neoforged.neoforge.client.event.ClientTickEvent;" in imports:
            return f"public static void {name}({tick}.Post tick) {{"
        return ("@SubscribeEvent\n    " if forge else "") + "public static void " + name + "(TickEvent." + (
            "ClientTickEvent" if name == "tick" else "RenderTickEvent") + " tick) {\n        if (tick.phase != TickEvent.Phase.END) return;"
    values = dict(IMPORTS=imports, WORLD=world(branch), PROBE=probe, TICK=event("tick","ClientTickEvent"),
                  RENDER=event("render","RenderFrameEvent"),
                  SCREENSHOT="ScreenShotHelper.takeScreenshot(mc.getWindow().getWidth(),mc.getWindow().getHeight(),mc.getMainRenderTarget())" if legacy else "Screenshot.takeScreenshot(mc.getMainRenderTarget())",
                  SERVER="net.minecraft.server.integrated.IntegratedServer" if legacy else "net.minecraft.client.server.IntegratedServer",
                  PACKET="net.minecraft.network.play.client.CChatMessagePacket" if legacy else "net.minecraft.network.protocol.game.ServerboundChatPacket",
                  MESSAGE="getMessage" if branch <= "V35" else "message",
                  TITLE="MainMenuScreen" if legacy else "TitleScreen",
                  TEXT="net.minecraft.util.text.ITextComponent" if legacy else "net.minecraft.network.chat.Component",
                  LINE="net.minecraft.client.gui.ChatLine" if legacy else "net.minecraft.client.GuiMessage",
                  CONTENT="getMessage" if branch <= "V35" else "content",
                  KEY="net.minecraft.client.settings.KeyBinding" if legacy else "net.minecraft.client.KeyMapping",
                  EDIT="net.minecraft.client.gui.widget.TextFieldWidget" if legacy else "net.minecraft.client.gui.components.EditBox")
    template = (ROOT/"NativeSolo.java.in").read_text(encoding="utf8")
    for token, value in values.items():
        template = template.replace(f"@{token}@", value)
    if branch >= "V42":
        template = template.replace("mc.clearLevel();", "mc.disconnect();")
    if not forge:
        template = template.replace("mc.options.keyChat.getKey()", "com.mojang.blaze3d.platform.InputConstants.getKey(mc.options.keyChat.saveString())")
    if branch == "V54":
        # Capture is asynchronous from 1.21.5. Freeze hit coordinates and phase before
        # scheduling readback, and never acknowledge a command until the PNG is on disk.
        template = template.replace("    private static Probe chat;", """    private static Probe chat;
    private static final java.util.concurrent.atomic.AtomicInteger pending =
            new java.util.concurrent.atomic.AtomicInteger();""")
        template = template.replace("if (cmd == null) {", "if (pending.get() > 0) return;\n            if (cmd == null) {")
        for var, tail in [("frame", 'frame.writeToFile(OUT.resolve(name + ".png"));'),
                          ("screen", 'Files.writeString(frames.resolve("frames.csv"), line, StandardOpenOption.CREATE, StandardOpenOption.APPEND);')]:
            header = f"try (NativeImage {var} = Screenshot.takeScreenshot(mc.getMainRenderTarget())) {{"
            check(header in template and tail in template, "unknown readback interface")
            indent = " " * (8 if var=="frame" else 12)
            start = "pending.incrementAndGet();\n" + indent + f"Screenshot.takeScreenshot(mc.getMainRenderTarget(), {var} -> {{\n" + indent + f"  try ({var}) {{"
            template = template.replace(header, start)
            end = "  } catch (Exception e) { fail(mc, e); } finally { pending.decrementAndGet(); }\n" + indent + "});"
            template = template.replace(tail + "\n" + indent + "}", tail + "\n" + indent + end)
        template = template.replace("name, now, hit, sw", "name, now, originalHit, sw")
        template = template.replace("phase == Phase.AWAY ? 0 : x, phase == Phase.AWAY ? 0 : y);", "px, py);")
        template = template.replace("            pending.incrementAndGet();", """            long originalHit = hit;
            int px = phase == Phase.AWAY ? 0 : x, py = phase == Phase.AWAY ? 0 : y;
            pending.incrementAndGet();""")
    return {entry:body, "NativeSolo.java":template}


def jdk(major):
    return next((Path.home()/".jdks").glob(f"azul-{major}.*"))/"bin"


def execute(work, command, log):
    with (work/log).open("w") as f:
        subprocess.run(command, cwd=work, stdout=f, stderr=subprocess.STDOUT, check=True, timeout=120,
                       creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))


def linked(path, dst):
    dst.parent.mkdir(parents=True, exist_ok=True)
    try:
        os.link(path,dst)
    except OSError:
        shutil.copyfile(path,dst)


def compile_observer(branch, files, cfg, objects, project, work, release, source_provider=sources, input_mode=False):
    spec = LOCKS[branch]
    source = project/"tests/.local"
    gradle = Path(os.environ.get("GRADLE_USER_HOME",Path.home()/".gradle"))/"caches"
    forge = "forge" in spec
    cp = []
    if forge:
        lock=spec["forge"]
        cp.append(pinned(gradle/lock["mapped"],lock["mappedSha"]))
    cp.append(release)
    with zipfile.ZipFile(release) as z:
        inner = [n for n in z.namelist() if n.lower().endswith(".jar") and "chatimagecode" in n.lower()]
        if inner:
            (work/"core.jar").write_bytes(z.read(inner[0]))
            cp.append(work/"core.jar")
    handles = []
    for name in files:
        if name.endswith(".jar") and name.startswith("game/libraries/") and (
            (not forge and (name.endswith(("-client.jar","-srg.jar","-extra.jar","-universal.jar")) or
                             "/minecraft-client-patched/" in name)) or
            (forge and any("/"+tag+"/" in name for tag in ("javafmllanguage","fmlcore","fmlloader")))):
            handles.append(name)
    for index,name in enumerate(dict.fromkeys(handles + cfg["classpath"])):
        entry=files[name]
        source_path=pinned(objects/entry["sha256"],entry["sha256"])
        path=work/"cp"/f"{index}.jar"
        linked(source_path,path)
        cp.append(path)
    for name,body in source_provider(branch,spec).items():
        (work/name).write_text(body,encoding="utf8")
    classes=work/"classes"
    classes.mkdir()
    java=cfg["java"]
    execute(work,[jdk(max(java,17))/"javac.exe","-J-XX:ActiveProcessorCount=2","-J-Duser.language=en","-J-Xmx512m","-encoding","UTF-8",
                  "-proc:none","--release",str(java),"-classpath",os.pathsep.join(map(str,cp)),
                  "-d",classes,*work.glob("*.java")],"compile.log")
    destination=work/("named.jar" if forge else "observer.jar")
    modern = not forge and branch not in ("V44","V46")
    mod="chatimage_test" if forge else "ci_neo_test"
    required='type="required"' if modern else 'mandatory=true'
    toml=f'''modLoader="javafml"
loaderVersion="[1,)"
license="MIT"
[[mods]]
modId="{mod}"
version="1.0.0"
displayName="ChatImage single-player observer"
[[dependencies.{mod}]]
modId="chatimage"
{required}
versionRange="[2.0.1,2.0.2)"
ordering="AFTER"
side="CLIENT"
'''
    with zipfile.ZipFile(destination,"w",zipfile.ZIP_DEFLATED) as z:
        for f in sorted(classes.rglob('*.class')):
            z.writestr(zipfile.ZipInfo(f.relative_to(classes).as_posix()),f.read_bytes())
        if input_mode:
            if modern:
                toml+='[[mixins]]\nconfig="ci-input.mixins.json"\n'
            else:
                z.writestr(zipfile.ZipInfo("META-INF/MANIFEST.MF"),"Manifest-Version: 1.0\r\nMixinConfigs: ci-input.mixins.json\r\n\r\n")
            z.writestr(zipfile.ZipInfo("ci-input.mixins.json"),json.dumps(dict(required=True,package="chatimage.tests.input",
                compatibilityLevel="JAVA_"+str(java),client=["VanillaSource","ImageSource"],injectors={"defaultRequire":1})))
        if java==25:
            toml+='[[mixins]]\nconfig="ci-solo.mixins.json"\n'
            mixins=dict(required=True,package="chatimage.tests.mixin",compatibilityLevel="JAVA_25",
                        client=["GameMixin","PointerMixin","ObserveMixin"],injectors={"defaultRequire":1})
            z.writestr(zipfile.ZipInfo("ci-solo.mixins.json"),json.dumps(mixins))
        z.writestr(zipfile.ZipInfo("META-INF/"+("neoforge." if modern else "")+"mods.toml"),toml)
        if forge:
            with zipfile.ZipFile(objects/files["observer.jar"]["sha256"]) as old:
                z.writestr(zipfile.ZipInfo("pack.mcmeta"),old.read("pack.mcmeta"))
        elif branch == "V44":
            # NeoForge 20.2.93 blocks title-screen world creation on a missing resource pack.
            z.writestr(zipfile.ZipInfo("pack.mcmeta"), json.dumps(dict(pack=dict(
                pack_format=18, description="ChatImage single-player observer"))))
    if forge:
        mapping=pinned(source/lock["mapping"],lock["mappingSha"])
        # Resolve inherited Minecraft widget members referenced through ChatImage's SettingSliderWidget.
        extra_libs = ["--lib", release] if input_mode else []
        execute(work,[jdk(17)/"java.exe","-XX:ActiveProcessorCount=2","-Xmx640m","-jar",pinned(gradle/TOOL,TOOL_SHA),
                      "--input",destination,"--output",work/"observer.jar","--map",mapping,"--lib",cp[0],
                      *extra_libs,"--threads","1"],"remap.log")
    return work/"observer.jar"


def encoded(value):
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, indent=2) + "\n").encode("utf8")


def checked_object(objects, file):
    key = file["sha256"]
    check(re.fullmatch("[a-f0-9]{64}", key), "invalid object key")
    p = objects/key
    check(p.stat().st_size == file["size"], "object length mismatch")
    return pinned(p, key)


def put(objects, data):
    key = sha256(data).hexdigest()
    path = objects/key
    try:
        with path.open("xb") as out:
            out.write(data)
    except FileExistsError:
        pinned(path, key)
    return dict(sha256=key, size=len(data))


def attach(branch, network, objects, work, project, manifest):
    spec = LOCKS[branch]
    profile = network["profiles"][branch]
    expected = [spec[k] for k in ("loader", "mc", "build", "java")]
    check([profile[k] for k in ("loader", "minecraft", "build", "java")] == expected and
          profile["clientId"] == branch, "source profile does not match this branch")
    entries = json.loads(checked_object(objects, profile["files"]).read_bytes())
    files = {f["path"]: f for f in entries}
    check(len(files) == len(entries) and all(re.fullmatch("[a-f0-9]{64}", f["sha256"]) for f in entries),
          "duplicate or invalid client manifest entry")
    cfg = json.loads(checked_object(objects, files["client.json"]).read_bytes())
    check([cfg[k] for k in ("loader","mc","build","java")] == expected and
          cfg["client"] == branch and not cfg["api"], "client description does not match observer")
    check(all(name.startswith("game/") and name in files for name in cfg["classpath"]),
          "invalid client classpath")
    product = spec["product"]
    release = project/"ChatImage-jar"/manifest["version"]/product
    artifact, = [r for r in manifest["targets"].values() if Path(r["file"]).name == product]
    pinned(release, artifact["sha256"])
    checked_object(objects, files["observer.jar"])
    observer = compile_observer(branch, files, cfg, objects, project, work, release)
    driver = put(objects, observer.read_bytes())
    cfg = dict(cfg, api=None, addons={}, observer=driver["sha256"], product=artifact["sha256"])
    chosen = [f for f in entries if f["path"].split("/",1)[0] in ("py", "game", "assets", "j"+str(spec["java"]))]
    chosen.extend([dict(path="client.json", **put(objects, encoded(cfg))),dict(path="observer.jar", **driver)])
    return dict(profile, files=put(objects, encoded(sorted(chosen, key=lambda r:r["path"]))))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", type=Path, required=True)
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--sha256",required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--jobs", type=int, choices=range(1,9), default=2)
    args = parser.parse_args()
    root = args.output.resolve()
    check(not root.exists(), "output must be new")
    path = pinned(args.bundle.resolve(), args.sha256)
    source = path.parent/"objects"
    network = json.loads(path.read_bytes())
    check(network["version"] == 1 and len(network["profiles"]) < 4096, "unsupported client bundle")
    project = args.project.resolve()
    version = (project/"version.txt").read_text(encoding="utf-8-sig").strip()
    check(version == "2.0.1", "this source lock is for ChatImage 2.0.1")
    manifest = json.loads((project/"ChatImage-jar"/f"ChatImage-{version}-builds.json").read_bytes())
    check(manifest["version"] == version, "release mismatch")
    objects = root/"objects"
    objects.mkdir(parents=True)
    # Only existing SHA-named inputs are linked into the new store. All new objects are
    # created exclusively. Never overwrite or patch a shared client, JDK or L4 observer.
    referenced = set()
    for profile in network["profiles"].values():
        lock = checked_object(source, profile["files"])
        referenced.add(lock.name)
        for entry in json.loads(lock.read_bytes()):
            key = entry["sha256"]
            check(re.fullmatch("[a-f0-9]{64}", key) and not (source/key).is_symlink(), "invalid runtime object")
            referenced.add(key)
    for key in sorted(referenced):
        linked(source/key, objects/key)
    def build(key):
        if key not in network["profiles"]:
            return key, None, network["missing"].get(key, "missing exact client installation")
        work = root/"build"/key
        work.mkdir(parents=True)
        try:
            return key, attach(key, network, objects, work, project, manifest), None
        except (OSError, ValueError, KeyError, StopIteration, subprocess.SubprocessError, zipfile.BadZipFile) as error:
            return key, None, str(error) if isinstance(error, ValueError) else type(error).__name__
    with ThreadPoolExecutor(args.jobs) as pool:
        results = list(pool.map(build, LOCKS))
    added, missing = [], {}
    for key, profile, err in results:
        item = f"{key}.single.{key}"
        check(item not in network["profiles"], "single-player profile already present")
        if profile is None:
            network["missing"][item] = missing[item] = err
        else:
            added.append(item)
            network["profiles"][item] = profile
            network["missing"].pop(item, None)
    output = root/"network.json"
    output.write_bytes(encoded(network))
    print(json.dumps(dict(bundle=str(output),sha256=digest(output),installed=added,missing=missing),ensure_ascii=False))
    return int(bool(missing))


if __name__=="__main__":
    raise SystemExit(main())

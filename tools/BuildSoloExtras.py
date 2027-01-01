"""Prepare isolated, release-pinned, minimum-install L2 observers. Never launch, sign, or overwrite a catalog."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import shutil
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from BuildNativeSolo import (checked_object, check, compile_observer, digest, encoded, execute,
                             jdk, linked, pinned, put, sources)
from BuildPartner import PINS
import SoloInput
import SoloLife
ROOT = Path(__file__).resolve().parent / "observers/extra"
FABRIC = json.loads((ROOT/"fabric-lock.json").read_bytes())


def actions(branch, source, more=None):
    n = int(branch[1:])
    yarn, old, modern = n <= 25, n == 31, 26 <= n <= 30 or n >= 56
    common = yarn or modern
    click = "chat.mouseClicked(markedX, markedY, 0)"
    button = "net.minecraft.client.gui.components.Button"
    press = "b.onPress();"
    style = "net.minecraft.network.chat.Style"
    click_event, hover_event = "net.minecraft.network.chat.ClickEvent", "net.minecraft.network.chat.HoverEvent"
    literal, color, fmt = "net.minecraft.network.chat.Component.literal", "withStyle", "net.minecraft.ChatFormatting"
    if old or 33 <= n <= 34:
        literal = "new net.minecraft.network.chat.TextComponent"
    if old:
        literal, style = "new net.minecraft.util.text.StringTextComponent", "net.minecraft.util.text.Style"
        fmt = "net.minecraft.util.text.TextFormatting"
        click_event, hover_event = "net.minecraft.util.text.event.ClickEvent", "net.minecraft.util.text.event.HoverEvent"
        button = "net.minecraft.client.gui.widget.button.Button"
    if yarn:
        button, press = "net.minecraft.client.gui.widget.ButtonWidget", "b.onPress();"
        literal = "new net.minecraft.text.LiteralText" if n <= 2 else "Text.literal"
        style, fmt, color = "Style", "net.minecraft.util.Formatting", "formatted"
        click_event, hover_event = "ClickEvent", "HoverEvent"
        if n >= 24:
            click = "chat.mouseClicked(new net.minecraft.client.gui.Click(markedX, markedY, new net.minecraft.client.input.MouseInput(0,0)),false)"
            press = "b.onPress(new net.minecraft.client.input.KeyInput(257,0,0));"
    if modern:
        # Left button and keyboard codes changed in 26.3. Compile against the target's own constants.
        click = ("chat.mouseClicked(new net.minecraft.client.input.MouseButtonEvent(markedX,markedY,"
                 "new net.minecraft.client.input.MouseButtonInfo(com.mojang.blaze3d.platform.InputConstants.MOUSE_BUTTON_LEFT,0)),false)")
        press = ("b.onPress(new net.minecraft.client.input.KeyEvent(com.mojang.blaze3d.platform.InputConstants.KEY_RETURN,0,0"
                 + (",false" if n in (29,30) else "") + "));")
    newer = 20 <= n <= 30 or n >= 54
    link = f'new {click_event}({click_event}.Action.OPEN_URL, "https://plain.invalid/")'
    tip = f'new {hover_event}({hover_event}.Action.SHOW_TEXT, {literal}("ordinary tooltip"))'
    if newer:
        link = f'new {click_event}.OpenUrl(java.net.URI.create("https://plain.invalid/"))'
        tip = f'new {hover_event}.ShowText({literal}("ordinary tooltip"))'
    if yarn:
        hud = "mc.inGameHud.getChatHud()"
        screen = "mc.currentScreen"
        resize = ("mc.options.guiScale = size;" if n <= 2 else "mc.options.getGuiScale().setValue(size);") + " mc.onResolutionChanged();"
        method = "getText" if n <= 2 else "getTextStyleAt"
        texture = "net.minecraft.client.texture.AbstractTexture"
    else:
        hud, screen = ("mc.gui.hud.getChat()", "mc.gui.screen()") if "mc.gui.hud.getChat()" in source else ("mc.gui.getChat()", "mc.screen")
        resize = ("mc.options.guiScale = size;" if n in (31,33,34) else "mc.options.guiScale().set(size);") + " mc.resizeDisplay();"
        method = "getClickedComponentStyleAt"
        texture = "net.minecraft.client.renderer.texture." + ("Texture" if old else "AbstractTexture")
    display = f"""
                {hud}.clear{'(false)' if yarn else 'Messages(false)'};
                if ("mix".equals(raw)) {{
                    {hud}.addMessage({literal}("prefix ").{color}({fmt}.RED)
                        .append({literal}(cmd.get("pair").getAsString()))
                        .append({literal}(" suffix").{color}({fmt}.BLUE)));
                }} else if ("plain".equals(raw)) {{
                    {hud}.addMessage({literal}("Ordinary link").setStyle({style}.EMPTY
                        .withClickEvent({link}).withHoverEvent({tip})));
                }} else {{
                    {hud}.addMessage({literal}(raw));
                }}"""
    if modern:
        display = display.replace(".addMessage(", ".addClientSystemMessage(")
        resize = resize.replace("resizeDisplay()", "resizeGui()")
    button_code = f"""
            boolean clicked = false;
            for (Object widget : {screen}.children()) {{
                if (!(widget instanceof {button})) continue;
                {button} b = ({button})widget;
                if (!(yes ? "Yes" : "No").equals(b.getMessage().getString())) continue;
                {press}
                clicked = true;
                break;
            }}
            if (!clicked) throw new IllegalStateException("Confirmation button missing");"""
    color_value = "getRgb" if yarn else "getValue"
    inspect = f"""
                if (s.getColor() != null) {{
                    red |= s.getColor().{color_value}() == 0xff5555;
                    blue |= s.getColor().{color_value}() == 0x5555ff;
                }}
                io.github.kituin.ChatImageCode.ChatImageCode code = ChatImageStyle.resolveHover(s.getHoverEvent());
                if (code != null && matched == null && target.equals(code.getUrl())) {{
                    matched = code; currentHover = s.getHoverEvent();
                    markedX = px; markedY = py;
                }}
                if (target.equals("plain") && code == null && !ordinary &&
                        s.getClickEvent() != null && s.getHoverEvent() != null &&
                        s.getClickEvent().equals({link}) && s.getHoverEvent().equals({tip})) {{
                    ordinary = true; markedX = px; markedY = py;
                }}"""
    search = f"""
            for (int py = chat.height - 30; py >= Math.max(5,chat.height - 135); py -= 2)
                for (int px = 6; px < Math.min(chat.width, 330); px += 2) {{
                    {style} s = {hud}.{method}(px, py);
                    if (s == null) continue;
                    {inspect}
                }}"""
    if modern:
        search = f"""
            Object hud = {hud};
            Field fld = hud.getClass().getDeclaredField("trimmedMessages");
            fld.setAccessible(true);
            int row = 0;
            for (Object obj : (List<?>)fld.get(hud)) {{
                if (!(obj instanceof GuiMessage.Line line)) continue;
                final int py = chat.height - 45 - row++ * 9;
                if (py < 5) break;
                int[] dx = {{4}};
                line.content().accept((idx, s, cp) -> {{
                    int px = dx[0] + 3;
                    dx[0] += mc.font.width(Component.literal(Character.toString(cp)).withStyle(s));
                    {inspect}
                    return true;
                }});
            }}"""
    if common:
        activate = "chat.x = markedX; chat.y = markedY; chat.visible = false; chat.active = true;"
        deactivate = "chat.active = false;"
    else:
        activate = """chat.x = markedX; chat.y = markedY; chat.hit = System.nanoTime();
            chat.ref = target; chat.label = matched == null ? "" : matched.getName();
            chat.visible = false; chat.phase = Phase.HOVER;"""
        deactivate = "chat.phase = Phase.IDLE;"
    tokens = dict(CONFIG="io.github.kituin.chatimage." + ("client.ChatImageClient" if common else "ChatImage") + ".CONFIG",
                  MC="MinecraftClient" if yarn else "Minecraft", TEXTURE=texture,
                  DATA="d" if common else "result", WIDTH="getScaledWidth" if yarn else "getGuiScaledWidth",
                  HEIGHT="getScaledHeight" if yarn else "getGuiScaledHeight", SCALE="getScaleFactor" if yarn else "getGuiScale",
                  DONE="done" if common else "finish", PHASE="phase" if common else "step", AGE="age" if common else "ticks",
                  RESIZE=resize, PROBE="Hover" if common else "Probe", OPEN="mc.openScreen" if n == 1 else
                  "mc.gui.setScreen" if screen == "mc.gui.screen()" else "mc.setScreen", DISPLAY=display,
                  SEARCH=search, SEQ="next" if common else "command", ACTIVATE=activate, DEACTIVATE=deactivate,
                  CLICK=click, LEFT="l" if common else "left", TOP="t" if common else "top", SCREEN=screen,
                  BUTTON=button_code)
    inc = (ROOT/"Actions.inc").read_text(encoding="utf8")
    if more is not None:
        inc += (ROOT/"Edit.inc").read_text(encoding="utf8") + (ROOT/"Lifecycle.inc").read_text(encoding="utf8")
        tokens.update(BUTTONCLASS=button,PRESSBUTTON=press)
        source,inc = SoloInput.attach(branch,source,inc,tokens)
        source,inc = SoloLife.attach(n,source,inc,tokens)
        more.update(SoloInput.additional(tokens))
    if n in (29,30):
        inc = inc.replace("map.get(id) instanceof @TEXTURE@", 'map.containsKey(id) && map.get(id) != null && map.get(id).getClass().getName().equals("net.minecraft.client.renderer.texture.TextureManager$Entry")')
    for k, v in tokens.items():
        inc = inc.replace("@"+k+"@", v)
    check(not re.search("@[A-Z_]+@", inc), "unexpanded Java adapter")
    after = 'String op=value("op");' if common else '++ticks;\n            if ("stop".equals(op))'
    check(source.count(after)==1, "unrecognized single-player protocol")
    source = source.replace(after, ('String op=value("op");\n            if(extra(mc,op))return;' if common else
                                   '++ticks;\n            if (extra(mc,op)) return;\n            if ("stop".equals(op))'))
    done = 'd.put("messages",items);' if common else 'result.put("messages", messages);'
    check(source.count(done)==1, "unrecognized completion method")
    source = source.replace(done, "inspect(mc);\n        "+done)
    if common:
        # Use the actual screen's rendered pointer. The base hover accesses value("url") for this command.
        source = source.replace("if(!active||visible)return;", 'if(!active||visible||value("url").equals("plain"))return;')
    return source.rstrip()[:-1] + inc + "\n}\n"


def forge_sources(branch, spec, input_mode=False):
    src = sources(branch,spec)
    key = "NativeSolo.java" if "NativeSolo.java" in src else "ChatProbe.java"
    src[key] = actions(branch,src[key],src if input_mode else None)
    return src


def remapper(gradle, project):
    for name, sha in PINS.items():
        if name.startswith("asm-"):
            file = project/"tests/.local/compat-2125/native/cache/lib"/name
        elif name.startswith(("tiny-remapper","mapping-io")):
            module, ver = name[:-4].rsplit("-",1)
            file = next((gradle/"modules-2/files-2.1/net.fabricmc"/module/ver).glob("*/"+name))
        else:
            continue
        yield pinned(file,sha)


def fabric(branch, files, cfg, objects, project, work, release, input_mode=False):
    n = int(branch[1:])
    check(cfg["loader"]=="Fabric" and cfg["build"]=="0.20.1", "wrong Fabric loader")
    root = project/"tests/.local"
    src = (root/"compat-next-1230/l2"/branch if n>=26 else
           root/"compat-2125/history/cross"/("V11" if 8<=n<=10 else branch))/"src"
    lock = FABRIC[branch]
    code = {f:pinned(src/f,sha).read_text(encoding="utf8") for f,sha in lock["sources"].items()}
    if n in (8,9):
        code["ChatProbe.java"] = code["ChatProbe.java"].replace("createDimensionsRegistryHolder(),mc.currentScreen);",
            "createDimensionsRegistryHolder());")
    code["ChatProbe.java"] = actions(branch,code["ChatProbe.java"],code if input_mode else None)
    for name,body in code.items():
        (work/name).write_text(body,encoding="utf8")
    java = jdk(cfg["java"])
    cp = []
    for i,name in enumerate(cfg["classpath"]):
        p = checked_object(objects,files[name])
        out = work/"cp"/f"{i}.jar"
        linked(p,out)
        if name != "game/client.jar": cp.append(out)
        else: client = out
    with zipfile.ZipFile(release) as jar:
        (work/"core.jar").write_bytes(jar.read("META-INF/jars/ChatImageCode-2.0.0.jar"))
    cp.append(work/"core.jar")
    if n < 26:
        gradle = Path(os.environ.get("GRADLE_USER_HOME",Path.home()/".gradle"))/"caches"
        loom = gradle/"fabric-loom"
        named = pinned(loom/lock["api"],lock["apiSha"])
        mapping = pinned(loom/lock["mapping"],lock["mapSha"])
        tools = os.pathsep.join(map(str,remapper(gradle,project)))
        def remap(source, destination, before, after, *libs):
            execute(work,[java/"java.exe","-XX:ActiveProcessorCount=2","-Xmx1350m","-XX:+UseSerialGC",
                         "-cp",tools,"net.fabricmc.tinyremapper.Main",source,destination,
                         mapping,before,after,*libs,"--ignoreConflicts"],"remap-"+after+".log")
        remap(release,work/"product.jar","intermediary","named")
        cp = [named,work/"product.jar",*cp]
    else:
        cp = [client,release,*cp]
    classes = work/"classes"
    classes.mkdir()
    execute(work,[java/"javac.exe","-J-XX:ActiveProcessorCount=2","-J-Xmx512m","-J-Duser.language=en",
                  "-encoding","UTF-8","-proc:none","-cp",os.pathsep.join(map(str,cp)),
                  "-d",classes,*sorted(work.glob("*.java"))],"compile.log")
    with zipfile.ZipFile(work/"named.jar","x") as jar:
        for path in sorted(classes.rglob("*.class")):
            jar.writestr(zipfile.ZipInfo(path.relative_to(classes).as_posix()),path.read_bytes())
    if n < 26: remap(work/"named.jar",work/"mapped.jar","named","intermediary",named,work/"product.jar",work/"core.jar")
    mixins = ["GameMixin"] if n<26 else ["GameMixin","PointerMixin","ObserveMixin"]
    with zipfile.ZipFile(work/("named.jar" if n>=26 else "mapped.jar")) as src, zipfile.ZipFile(work/"observer.jar","x") as jar:
        for name in sorted(src.namelist()):
            if name.endswith(".class"): jar.writestr(zipfile.ZipInfo(name),src.read(name))
        if input_mode:
            jar.writestr(zipfile.ZipInfo("ci-input.mixins.json"),json.dumps(dict(required=True,package="chatimage.tests.input",
                compatibilityLevel="JAVA_"+str(cfg["java"]),client=["VanillaSource","ImageSource"],injectors={"defaultRequire":1})))
        for name,doc in {
            "fabric.mod.json":dict(schemaVersion=1,id="ci_solo_extra",version="1.0.0",environment="client",
                entrypoints={"client":["chatimage.tests.Entry"]},mixins=["ci-solo.mixins.json"]+(["ci-input.mixins.json"] if input_mode else []),
                depends={"fabricloader":"0.20.1","minecraft":cfg["mc"],"chatimage":"2.0.1"}),
            "ci-solo.mixins.json":dict(required=True,package="chatimage.tests.mixin",
                compatibilityLevel="JAVA_"+str(cfg["java"]),client=mixins,injectors={"defaultRequire":1})
        }.items():
            jar.writestr(zipfile.ZipInfo(name),json.dumps(doc,sort_keys=True))
    return work/"observer.jar"


def build(project, catalog, branch, work, input_mode=False):
    source = catalog.parent
    primary = "single-minimal" if branch in FABRIC else "single"
    parent = f"{branch}.{primary}.{branch}"
    profile = json.loads(catalog.read_bytes())["profiles"][parent]
    objects = source/"objects"
    items = json.loads(checked_object(objects,profile["files"]).read_bytes())
    files = {entry["path"]:entry for entry in items}
    check(len(files)==len(items) and not any(f.startswith(("api/","addon/")) for f in files), "not a minimal client")
    cfg = json.loads(checked_object(objects,files["client.json"]).read_bytes())
    product, = [name for name in files if name.startswith("mods/")]
    release = pinned(source/"2.0.1"/Path(product).name,files[product]["sha256"])
    check(cfg["client"]==branch and not cfg["api"] and not cfg["addons"] and
          cfg["observer"]==files["observer.jar"]["sha256"] and product.startswith("mods/ChatImage-2.0.1+"),
          "Unexpected client inputs")
    work.mkdir(parents=True,exist_ok=False)
    if branch in FABRIC:
        observer = fabric(branch,files,cfg,objects,project,work,release,input_mode)
    else:
        observer = compile_observer(branch,files,cfg,objects,project,work,release,
                                    lambda k,spec: forge_sources(k,spec,input_mode),input_mode)
    return observer


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project",type=Path,required=True)
    parser.add_argument("--catalog",type=Path,required=True)
    parser.add_argument("--sha256",required=True)
    parser.add_argument("--input",action="store_true")
    parser.add_argument("--branches",default="")
    parser.add_argument("--output",type=Path,required=True)
    parser.add_argument("--jobs",type=int,choices=range(1,5),default=2)
    args=parser.parse_args()
    catalog=pinned(args.catalog.resolve(),args.sha256)
    source = json.loads(catalog.read_bytes())
    check(source["release"]=="2.0.1" and source["version"]==1, "wrong input catalog")
    available = [k.split(".")[0] for k in source["profiles"] if re.fullmatch(r"V\d\d\.single\.V\d\d",k)]
    keys = args.branches.split(",") if args.branches else available
    check(set(keys).issubset(available) and len(keys)==len(set(keys)), "unknown or repeated branch")
    root = args.output.resolve()
    root.mkdir(parents=True,exist_ok=False)
    def compile_one(branch):
        try:
            obs = build(args.project.resolve(),catalog,branch,root/branch,args.input)
            print(branch,"compiled",flush=True)
            return branch,digest(obs)
        except Exception as e:
            print(branch, type(e).__name__, str(e)[:220],flush=True)
            return branch,None
    with ThreadPoolExecutor(args.jobs) as workers:
        result = dict(workers.map(compile_one,keys))
    (root/"compiled.json").write_bytes(encoded(result))
    print(json.dumps(result))
    return int(not all(result.values()))


if __name__ == "__main__":
    raise SystemExit(main())

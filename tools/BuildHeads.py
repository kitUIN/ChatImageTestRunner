"""Build the image/standalone Chat Heads observer pair for the pinned NeoForge 1.21 branch."""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
import subprocess
import zipfile

BASE=Path(__file__).resolve().parent
sys.path.insert(0,str(BASE))
from ImportK16 import check,document,digest
from BuildNcrControls import source_files


def sources(local,standalone):
    base=local/"compat-2125/neo/heads/build"
    check(digest(base/"manifest.json")=="dbf952001ed55294118cfdbaf54662e880210478ee34ec03fdcd74d8564d88fc","wrong head observer source")
    files={}
    for name,sha in document(base/"manifest.json")["sources"].items():
        path=base/"src"/name
        check(digest(path)==sha,"head observer source changed")
        files[name]=path.read_text(encoding="utf8")
    hud=files["HeadChecks.java"]
    hud=hud.replace('for(int y=Math.max(0,expectedY-4);', '''if(!Files.exists(OUT.resolve("face.json")))
            Files.writeString(OUT.resolve("face.json"),JSON.toJson(Map.of("base",front,"overlay",hat)),StandardOpenOption.CREATE_NEW);
        for(int y=Math.max(0,expectedY-4);''')
    n=files["ChatImageNetwork.java"]
    t=n[:n.index("    private static void send(")]
    t=t.replace("private static Probe chat, interruptedChat;","private static Probe chat;\n    private static boolean opening;")
    t+="""
    private static boolean bound(Minecraft mc){
        if(!opening){
            if(mc.screen!=null)mc.setScreen(null);
            HeadChecks.binding(mc);
            opening=true;return false;
        }
        return mc.screen instanceof ChatScreen;
    }
    private static void send(Minecraft mc,String value){
        var screen=(ChatScreen)mc.screen;
        HeadChecks.type(screen,value);
        require(screen.keyPressed(GLFW.GLFW_KEY_ENTER,0,0),"chat did not submit");
        submitted=true;
    }
"""
    t+=n[n.index("    private static void upload("):n.index("    private static void interruptUpload(")]
    t+=n[n.index("    private static void release("):n.index('            if ("RESUME".equals(action))')]
    t+=n[n.index("            if (mc.player == null || mc.level == null || mc.getConnection() == null || mc.getOverlay() != null"):]
    t=t.replace('                case "INTERRUPT" -> interruptUpload(mc, n, barrier);','')
    t=t.replace('                    step(n);','                    if (!bound(mc)) return;\n                    step(n);')
    t=t.replace('                    chat = new Probe();\n                    mc.setScreen(chat);','                    chat = new Probe((ChatScreen)mc.screen);')
    t=t.replace('if (!submitted) upload(mc, n, barrier);','if (!submitted && bound(mc)) upload(mc, n, barrier);')
    t=t.replace('command++;','command++;\n        opening=false;')
    t=t.replace('mc.screen == chat,','mc.screen == chat.screen,').replace('mc.screen != chat ||','mc.screen != chat.screen ||')
    t=t.replace('private static final class Probe extends ChatScreen {','''public static int cursor(boolean horizontal) {
        if(chat==null)return 0;
        if(chat.pointer!=null)return horizontal?chat.pointer.x:chat.pointer.y;
        if(chat.hit==0||!(chat.phase==Phase.HOVER||chat.phase==Phase.RETURN))return 0;
        return horizontal?chat.x:chat.y;
    }
    private static final class Probe {
        final Minecraft minecraft=Minecraft.getInstance();
        final ChatScreen screen;
        int width,height;''')
    t=t[:t.index('        Probe() { super(""); }')]+'''        Probe(ChatScreen s){screen=s;width=s.width;height=s.height;}
'''+t[t.index('        void start(String key'):]
    t=t[:t.index('        @Override\n        public void tick()')]+t[t.index('        private ChatImageCode at('):]
    t=t.replace('        @Override\n        public void render(GuiGraphics gui, int mouseX, int mouseY, float partial) {',
        '        public void observe() {')
    t=t.replace('super.render(gui,pointer.x,pointer.y,partial);','').replace('super.render(gui, hover ? x : 0, hover ? y : 0, partial);','')
    t=t.replace("if(pointer.advance(mc,this,ticks))","if(pointer.advance(mc,screen,ticks))")
    t=t.replace('chat.sample(mc);','chat.observe();chat.sample(mc);')
    t=t.replace("            Path path = OUT.resolve","            if(chat!=null)chat.ticks++;\n            Path path = OUT.resolve")
    check("chat.ticks++" in t and "extends ChatScreen" not in t and "mc.setScreen(chat)" not in t,"unexpected chat class")
    if standalone:
        ctrl=local/"compat-2125/neo/driver"
        check(digest(ctrl/"manifest.json")==document(BASE/"observers/ncr-inputs.json")["V50"],"wrong standalone input")
        control=source_files(ctrl,"V50",document(ctrl/"manifest.json"))
        files["ChatImageWire.java"]=control["ChatImageWire.java"]
        entry=files["Entry.java"]
        entry=entry[:entry.index("            var source =")]+"""            if(ModList.get().isLoaded("chatimage"))throw new IllegalStateException("unexpected product");
            String hash="absent";
            var expected=Path.of("mods").toRealPath();
"""+entry[entry.index("            var version ="):]
        files["Entry.java"]=entry
        hud=hud.replace('import io.github.kituin.chatimage.tool.ChatImageStyle;','')
        hud=hud.replace("ChatImageStyle.resolveHover(style.getHoverEvent())!=null","style.getHoverEvent()!=null")
        t=t[:t.index('    private static void upload(')]+t[t.index('    public static void tick('):]
        t=t[:t.index('    private static String hash(')]+t[t.index('    private static boolean bound('):]
        t=t.replace("private static Probe chat;","private static HeadChecks.Pointer pointer;\n    static int ticks;")
        t=t.replace("if(chat!=null)chat.ticks++;","ticks++;")
        t=t.replace(" || !welcomed","").replace(" && welcomed &&"," &&")
        t=t[:t.index("                    require(ChatImage.CONFIG")]+t[t.index("                    if (HeadChecks.plain"):]
        t=t[:t.index('            require(n >= 1')]+"""
            if(action.equals("LONG")){
                if(!submitted && bound(mc))send(mc,"H1 Amber trail crosses the river beside the birch trees before the picture and continues after another long message.");
                if(chatSent)acknowledge();
            }else if(action.equals("CHECK")){
                if(pointer==null){
                    if(!bound(mc))return;
                    mc.options.chatWidth().set(1.0d);mc.options.chatHeightFocused().set(0.36d);
                    mc.gui.getChat().rescaleChat();mc.gui.getChat().resetChatScroll();
                    pointer=new HeadChecks.Pointer(1,"plain");ticks=0;
                }
                if(pointer.advance(mc,(ChatScreen)mc.screen,ticks))acknowledge();
            }else throw new IllegalStateException("unexpected control command");
"""+t[t.index('        } catch (Exception error) {\n            fail(mc, error);'):]
        t=t[:t.index("        if (chat == null) return;")]+"""    }
    public static int cursor(boolean horizontal){return pointer==null?0:horizontal?pointer.x:pointer.y;}
}"""
        t="\n".join(line for line in t.splitlines() if not line.startswith("import io.github.kituin."))
    files["HeadChecks.java"]=hud
    files["ChatImageNetwork.java"]=t
    pointer=(BASE/"observers/renderer/PointerMixin.java").read_text(encoding="utf8")
    files["PointerMixin.java"]=pointer.replace("ChatProbe","ChatImageNetwork").replace('targets="net.minecraft.class_408"',
        'value=net.minecraft.client.gui.screens.ChatScreen.class').replace('method_25394(Lnet/minecraft/class_332;IIF)V',
        'render(Lnet/minecraft/client/gui/GuiGraphics;IIF)V')
    return files


def build(project,output):
    local=project/"tests/.local"
    home=Path.home()/".jdks/azul-21.0.4/bin"
    p=local/"compat-2125/neo"
    dist=p/"dist"
    libs=dist/"libraries"
    cp=[*libs.glob("net/neoforged/neoforge/*/*-client.jar"),*libs.glob("net/minecraft/client/*/*-srg.jar"),
        *libs.glob("net/minecraft/client/*/*-extra.jar"),*libs.glob("net/neoforged/neoforge/*/*-universal.jar")]
    for name,sha in document(p/"dependencies.json")["artifacts"].items():
        check(".." not in Path(name).parts and not Path(name).is_absolute() and digest(dist/name)==sha,"changed 1.21.1 library")
        if name.startswith("libraries/") and name.endswith(".jar"):cp.append(dist/name)
    output.mkdir(parents=True,exist_ok=False)
    for standalone in (True,False):
        files=sources(local,standalone)
        if not standalone:
            jar=project/"ChatImage-jar/2.0.0/ChatImage-2.0.0+1.21.0+neoforge.jar"
            check(digest(jar)==document(p/"heads/build/manifest.json")["product"],"wrong ChatImage reference")
            cp.extend([jar,p/"heads/build/core.jar"])
        with tempfile.TemporaryDirectory(dir=output) as tmp:
            work=Path(tmp)
            (work/"classes").mkdir()
            for key,body in files.items():(work/key).write_text(body,encoding="utf8")
            proc=subprocess.run([home/"javac.exe","-J-Duser.language=en","-proc:none","-encoding","UTF-8","-cp",
                os.pathsep.join(map(str,dict.fromkeys(cp))),"-d","classes",*sorted(files)],cwd=work,
                creationflags=subprocess.CREATE_NO_WINDOW,stdin=subprocess.DEVNULL,stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,timeout=100)
            if proc.returncode:raise ValueError(proc.stdout.decode("utf8","replace")[:1100])
            target=output/("heads-control.jar" if standalone else "heads-visual.jar")
            with zipfile.ZipFile(target,"x") as jar:
                for path in sorted((work/"classes").rglob("*.class")):
                    data=path.read_bytes()
                    check(not standalone or b"io/github/kituin/" not in data,"unexpected product dependency")
                    jar.writestr(zipfile.ZipInfo(path.relative_to(work/"classes").as_posix()),data)
                jar.writestr(zipfile.ZipInfo("META-INF/neoforge.mods.toml"),'modLoader="javafml"\nloaderVersion="[1,)"\nlicense="MIT"\n[[mods]]\nmodId="ci_neo_test"\nversion="1.0.0"\ndisplayName="Chat Heads control"\n[[mixins]]\nconfig="heads.mixins.json"\n')
                jar.writestr(zipfile.ZipInfo("heads.mixins.json"),json.dumps(dict(required=True,package="chatimage.tests.mixin",
                    compatibilityLevel="JAVA_21",client=["PointerMixin"],injectors=dict(defaultRequire=1))))
            print(target.name,digest(target))


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--project",type=Path,required=True)
    parser.add_argument("--output",type=Path,required=True)
    args=parser.parse_args()
    build(args.project.resolve(),args.output.resolve())

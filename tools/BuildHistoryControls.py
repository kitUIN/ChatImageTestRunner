"""Build two product-independent/product-aware variants of the V09 K08 observer."""
from pathlib import Path
import argparse
import os
import re
import sys
import json
import zipfile
import subprocess
import tempfile

BASE=Path(__file__).resolve().parent
sys.path.insert(0,str(BASE))
from ImportK16 import check,plain,document,digest
from BuildPartner import PINS

FILES={
 "single/ChatProbe.java":"1238c1c84f5ce142c81beebaf2a43af105ba2be3ce6b2942856da6703089dbcc",
 "control/ChatProbe.java":"cb8d6774258d3242e07c225a8d4f5063a1f9ce5ac716d9cc1c1dc2478abd3f18",
 "control/Entry.java":"ea507a2a6ee3984652966317958c9bbde58e573447c6181ee0c2dda1b00cabcc",
 "GameMixin.java":"00d73c0c84a70cefefa7d48b20aabf28f44a3fe5d7e1ded1ae87818c5cb960db",
 "LoginMixin.java":"f58f3551b6c510cd16b8c4d1e15f4598743b4acfd148a60e9446e72ae2952274",
 "cross/driver20/ChatImageWire.java":"ba87eb95fd823800d4cc67c7e3e834f2eb2e553d3517a91427a520fdf299c96b"
}


def sources(history,media):
    for name,sha in FILES.items():
        path=history/name
        plain(path)
        check(digest(path)==sha,"changed integrated client source "+name)
    data={name:(history/name).read_text(encoding="utf8") for name in FILES}
    code=data["single/ChatProbe.java"]
    if not media:
        ctrl=data["control/ChatProbe.java"]
        code=code[:code.index("    static long last=")]+ctrl[ctrl.index("    static long last="):]
        code="\n".join(line for line in code.splitlines() if "import io.github.kituin" not in line)
        code=code.replace("if(mc.player==null||mc.level==null||mc.getOverlay()!=null||mc.player.tickCount<20)return;",
                          "if(!inFreshWorld(mc))return;")
    code=code.replace("if(chat==null||mc.screen!=chat){chat=new ScreenProbe();mc.setScreen(chat);}","""
                if(!(mc.screen instanceof ChatScreen current)){
                    check(age<45,"real chat did not open");
                    if(age==1){
                        var k=InputConstants.getKey(mc.options.keyChat.saveString());
                        emit("binding",k.getName());KeyMapping.click(k);
                    }
                    return;
                }
                emit("chatClass",current.getClass().getName());
                if(chat==null || current!=chat.screen)chat=new ScreenProbe(mc,current);
                """)
    code=code.replace("static class ScreenProbe extends ChatScreen {","""
    public static int cursor(boolean horizontal){return chat!=null && chat.active ? (horizontal?chat.x:chat.y):0;}
    static class ScreenProbe {
        final Minecraft minecraft;
        final ChatScreen screen;
        final int width,height;
        ScreenProbe(Minecraft mc,ChatScreen screen){
            this.screen=screen;minecraft=mc;width=screen.width;height=screen.height;
        }
    """)
    code=code.replace('ScreenProbe(){super("");}',"")
    code=code.replace('if(chat.getFocused()!=e)chat.setFocused(e);','check(chat.getFocused()==e,"search did not take focus");')
    code=re.sub(r"chat\.(mouseScrolled|children|mouseClicked|mouseReleased|getFocused|charTyped|keyPressed)\(",r"chat.screen.\1(",code)
    code=code.replace("@Override public void render(GuiGraphics g,int mx,int my,float d){","void observe(){")
    code=code.replace("super.render(g,active?x:0,active?y:0,d);","")
    code=code.replace("public static void frame(){","public static void frame(){if(cmd!=null && chat!=null)chat.observe();")
    check("extends ChatScreen" not in code and "if(!inFreshWorld(mc))" in code and "chat.screen.mouseClicked" in code and
          "void observe()" in code and "new ScreenProbe()" not in code, "unexpected history API")
    result={Path(name).name:text for name,text in data.items() if "ChatProbe" not in name}
    result["ChatProbe.java"]=code
    result["LoginMixin.java"]=result["LoginMixin.java"].replace(
        'if(net.fabricmc.loader.api.FabricLoader.getInstance().isModLoaded("chatimage"))',"")
    result["PointerMixin.java"]=(BASE/"observers/renderer/PointerMixin.java").read_text(encoding="utf8")
    return result


def build(project,registry,output):
    stage=project/"tests/.local/compat-2125"
    installation=document(registry)
    root=Path.home()/".gradle/caches"
    tag="1.20.1-loom.mappings.1_20_1.layered+hash.40359-v2"
    game=next((root/"fabric-loom/minecraftMaven/net/minecraft/minecraft-merged"/tag).glob("*.jar"))
    mapping=root/"fabric-loom/1.20.1/loom.mappings.1_20_1.layered+hash.40359-v2/mappings.tiny"
    entry=next(e for e in installation["drivers"] if e["items"]==["V09.K01.V09"])
    pins=entry["inputs"]
    def source(key):
        path=Path(pins[key]["path"])
        check(digest(path)==pins[key]["sha256"],"changed compiler input "+key)
        return path
    jdk=source("java.exe").parent
    cp=[game]+[source(k) for k in sorted(pins) if k.startswith("cp-")]
    tools=[]
    for name,sha in PINS.items():
        if name.startswith("asm-"):
            path=stage/"native/cache/lib"/name
        elif name.startswith(("tiny-remapper","mapping-io")):
            module,ver=name[:-4].rsplit("-",1)
            path=next((root/"modules-2/files-2.1/net.fabricmc"/module/ver).glob("*/"+name))
        else:continue
        check(digest(path)==sha,"remapping dependency changed")
        tools.append(path)
    output.mkdir(parents=True,exist_ok=False)
    record={}
    for media in (False,True):
        with tempfile.TemporaryDirectory(dir=output) as tmp:
            work=Path(tmp)
            files=sources(stage/"history",media)
            for name,body in files.items():
                (work/name).write_text(body,encoding="utf8")
            if media:
                for name,sha in [("named.jar","da8e25494f9bfd5dd0a1b87fb3a73221884244f910d7c6086d3e05e69bd399e1"),
                                 ("core.jar",PINS["core.jar"])]:
                    path=stage/"fabdriver"/name
                    check(digest(path)==sha,"wrong named mod input")
                    cp.append(path)
            def invoke(exe,*args):
                p=subprocess.run([jdk/(exe+".exe"),*args],cwd=work,stdin=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW,
                    stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=120)
                if p.returncode:raise ValueError(p.stdout.decode("utf8","replace")[:1024])
            (work/"classes").mkdir()
            invoke("javac","-J-Duser.language=en","-proc:none","-encoding","UTF-8","-cp",os.pathsep.join(map(str,cp)),
                   "-d","classes",*sorted(files))
            with zipfile.ZipFile(work/"named.jar","x") as jar:
                for file in (work/"classes").rglob("*.class"):
                    jar.write(file,file.relative_to(work/"classes").as_posix())
            invoke("java","-XX:ActiveProcessorCount=2","-Xmx1200m","-cp",os.pathsep.join(map(str,tools)),
                   "net.fabricmc.tinyremapper.Main","named.jar","mapped.jar",mapping,"named","intermediary",*cp,"--ignoreConflicts")
            descriptors={"fabric.mod.json":dict(schemaVersion=1,id="chatimage_search",version="1.0.0",environment="client",
                entrypoints={"client":["chatimage.tests.Entry"]},mixins=["ci-k08.mixins.json"],
                depends={"fabricloader":"0.20.1","minecraft":"1.20.1"}),
                "ci-k08.mixins.json":dict(required=True,package="chatimage.tests.mixin",compatibilityLevel="JAVA_17",
                client=["GameMixin","LoginMixin","PointerMixin"],injectors={"defaultRequire":1})}
            name="visual.jar" if media else "probe.jar"
            dest=output/name
            with zipfile.ZipFile(work/"mapped.jar") as src,zipfile.ZipFile(dest,"x") as jar:
                for key in sorted(src.namelist()):
                    if key.endswith(".class"):
                        raw=src.read(key)
                        check(media or b"io/github/kituin" not in raw,"unexpected product dependency")
                        jar.writestr(zipfile.ZipInfo(key),raw)
                for key,value in descriptors.items():
                    jar.writestr(zipfile.ZipInfo(key),json.dumps(value,sort_keys=True))
            record[name]=dict(path=str(dest),sha256=digest(dest))
    new={k:v for k,v in pins.items() if not k.startswith("addon-chat_heads")}
    new.update(record)
    installation["drivers"].append(dict(items=["V09.K08.V09"],inputs=new))
    with (output/"matrix-drivers.json").open("x",encoding="utf8") as f:
        json.dump(installation,f,sort_keys=True)
    print(json.dumps({k:v["sha256"] for k,v in record.items()}))


if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--project",type=Path,required=True)
    p.add_argument("--client-lock",type=Path,required=True)
    p.add_argument("--output",type=Path,required=True)
    args=p.parse_args()
    build(args.project.resolve(),args.client_lock.resolve(),args.output.resolve())

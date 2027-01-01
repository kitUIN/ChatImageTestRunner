"""Build the standalone integrated-world observer from locally pinned version-specific Java sources."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import zipfile

BASE=Path(__file__).resolve().parent
sys.path.insert(0,str(BASE))
from BuildPartner import PINS,digest
from ImportK16 import document,plain,check


def named_api(mc,loom):
    # Compile-time API only. All game/runtime inputs are selected by the exact branch.
    mc={"1.20.4":"1.20.3","1.20.6":"1.20.5","1.21.1":"1.21","1.21.3":"1.21.2",
        "1.21.7":"1.21.6","1.21.8":"1.21.6","1.21.10":"1.21.9"}.get(mc,mc)
    jar=next((loom/"minecraftMaven/net/minecraft/minecraft-merged").glob(mc+"-net.fabricmc.yarn*/*.jar"))
    mapping=next((loom/mc).glob("net.fabricmc.yarn*/mappings.tiny"))
    return jar,mapping


def standalone(code):
    check(code.count("if(phase==0){chat=new Hover();")==1,"unknown integrated observer source")
    head=code.split("if(phase==0){chat=new Hover();")[0]
    head="\n".join(line for line in head.splitlines() if "import io.github.kituin." not in line and "static Hover chat;" not in line)
    head=head.replace('Map.of("world",world,','Map.of("player",mc.player.getName().getString(),"world",world,')
    check("ChatImage" not in head and "chatClass" in head and "mc.player.getName()" in head,"unsupported control template")
    return head+"""
            throw new IllegalArgumentException("Unsupported independent control action");
        }catch(Throwable t){fail(t);}
    }
    public static void beginFrame(){}
    public static void frame(){}
}
"""


def renderer_sources(sources,media):
    root=BASE/"observers/renderer"
    code=sources["ChatProbe.java"]
    if media:
        code=code.replace('Map.of("world",world,','Map.of("player",mc.player.getName().getString(),"world",world,')
        code=code.replace('if(phase==0){chat=new Hover();mc.setScreen(chat);phase=1;age=0;return;}','''if(phase==0){
                if(mc.currentScreen!=null)mc.setScreen(null);
                var k=mc.options.chatKey.getBoundKeyTranslationKey();
                d.put("binding",k);KeyBinding.onKeyPressed(InputUtil.fromTranslationKey(k));
                chat=null;phase=1;age=0;return;
            }
            if(phase==1&&!(mc.currentScreen instanceof ChatScreen)){check(age<55,"Chat key not handled");return;}
            if(phase==1&&chat==null){chat=new Hover(mc);d.put("chatClass",mc.currentScreen.getClass().getName());}''')
        code=code.replace("static class Hover extends ChatScreen{","static class Hover{final MinecraftClient client;final int width,height;")
        code=code.replace('Hover(){super("");}','Hover(){super("",false);}')
        code=code.replace('Hover(){super("",false);}','Hover(MinecraftClient c){client=c;width=c.currentScreen.width;height=c.currentScreen.height;}')
        code=code.replace('@Override public void render(MatrixStack g,int mx,int my,float delta){','void observe(){')
        code=code.replace('@Override public void render(DrawContext g,int mx,int my,float delta){','void observe(){')
        code=code.replace('super.render(g,active?x:0,active?y:0,delta);','')
        code=code.replace("public static void frame(){","public static void frame(){if(cmd!=null&&chat!=null)chat.observe();")
        code=code.replace('if(phase==5&&pending.get()==0&&age>2)done(mc);',
            'if(phase==5&&pending.get()==0&&age>2){texture(mc);done(mc);}')
        code=code.replace('chat.active=false;done(mc);}', 'chat.active=false;texture(mc);done(mc);}')
        code=code.rstrip()[:-1]+(root/"Media.inc").read_text(encoding="utf8")+"\n}\n"
        check("extends ChatScreen" not in code and "texture(mc)" in code and "void observe()" in code,"observer template changed")
        sources["PointerMixin.java"]=(root/"PointerMixin.java").read_text(encoding="utf8")
    sources["Backend.java"]=(root/"Backend.java").read_text(encoding="utf8")
    sources["ChatProbe.java"]=code.replace('String op=value("op");','String op=value("op");\n'+(root/"Commands.inc").read_text(encoding="utf8"))


def history_sources(sources,media,major):
    root=BASE/"observers/renderer"
    code=sources["ChatProbe.java"]
    command=(root/"History.inc").read_text(encoding="utf8")
    if major<11:
        command=command.replace("screen.height-70,0,cmd","screen.height-70,cmd")
    if media:
        renderer_sources(sources,True)
        code=sources["ChatProbe.java"]
        del sources["Backend.java"]
        code=code.replace((root/"Commands.inc").read_text(encoding="utf8"),"")
        start=code.index("            if(phase==0){\n                if(mc.currentScreen!=null)mc.setScreen(null);\n                var k=mc.options.chatKey")
        end=code.index("            if(phase==1&&age>=11)",start)
        code=code[:start]+command+"\n            if(phase==0){chat=new Hover(mc);phase=1;age=0;return;}\n"+code[end:]
        code=code.replace("getPosition(this,x,y,bw,bh)","getPosition(client.currentScreen,x,y,bw,bh)")
        code=code.replace('value("tag")','value("mark")')
        code=code.replace('d.put("resource",id.toString());','d.put("texture",id.toString());d.put("registered",true);')
        code=code.replace('if(value("mark").equals("restore")){','''if(original!=null && !value("mark").equals("first")){
            d.put("firstReleased",original.getId()==null && !registered(mc,originalId));
            d.put("replacement",frame!=original && !id.equals(originalId));
        }
        if(value("mark").equals("restore")){''')
        if major<11:
            sources["PointerMixin.java"]=sources["PointerMixin.java"].replace("class_332","class_4587")
    else:
        code=code.replace('throw new IllegalArgumentException("Unsupported independent control action");',
                          command+'\n            throw new IllegalArgumentException("unknown history command");')
    code=code.replace('d.put("messages",items);',(root/"Rows.inc").read_text(encoding="utf8")+'\n        d.put("messages",items);')
    check("searchEvidence" in code and "clearedValue" in code,"history controls not installed")
    sources["ChatProbe.java"]=code


def build(key,settings,base,output,tools,media=False,history=False,style=False):
    inputs=base["inputs"].copy()
    def fetch(k):
        path=Path(inputs[k]["path"])
        plain(path)
        check(digest(path)==inputs[k]["sha256"],key+" input changed "+k)
        return path
    runtime=fetch("runtime.json")
    info=document(runtime)
    mc=info["mc"]
    check(info["id"]==key,"client version differs")
    plain(runtime.parent/"src",directory=True)
    sources={}
    for name,sha in settings["sources"].items():
        path=runtime.parent/"src"/name
        plain(path)
        check(digest(path)==sha,"source changed "+name)
        code=path.read_text(encoding="utf8")
        if name=="GameMixin.java":
            code=code.split("\n@Mixin(value=")[0]
        sources[name]=standalone(code) if name=="ChatProbe.java" and not media else code
    if style:
        from BuildStyle import style_sources
        style_sources(sources,media,int(key[1:]))
    elif history:
        history_sources(sources,media,int(key[1:]))
    elif key=="V23":
        if media:
            renderer_sources(sources,True)
            del sources["Backend.java"]
        root=BASE/"observers/renderer"
        original=sources["ChatProbe.java"].replace((root/"Commands.inc").read_text(encoding="utf8"),"")
        original=original.replace("if(!started&&mc.currentScreen instanceof TitleScreen",
             "if(!started&&Menu.tick(mc))return;\n            if(!started&&mc.currentScreen instanceof TitleScreen")
        check("Menu.tick(mc)" in original,"unsupported Mod Menu startup")
        sources["Menu.java"]=(root/"Menu.java").read_text(encoding="utf8")
        sources["ChatProbe.java"]=original
    elif key in ("V24","V25"):
        renderer_sources(sources,media)
    for path in map(Path,info["mods"]):
        plain(path)
        check(settings["partners"][path.name]==info["hashes"][path.name]==digest(path),"partner input changed")
        inputs["addon-"+path.name]=dict(path=str(path),sha256=digest(path))
    check(len(info["mods"])==len(settings["partners"]),"partner inputs omitted")
    cp=[fetch(k) for k in inputs if k.startswith("cp-")]
    major=int(key[1:])
    java=fetch("java.exe").parent
    jvm=25 if major>=26 else 21 if major>=12 else 17
    if major>=26:
        jar,mapping=fetch("client"),None
    else:
        jar,mapping=named_api(mc,Path.home()/".gradle/caches/fabric-loom")
    cp.insert(0,jar)
    if media:
        named={"product-named.jar":("c002dd10641d3486591c2810e2290420fb861fd23c73e8076c04c2f470ef5b64" if key=="V24" else
                                    "c2cdc1e463c08bf89f6c5e06a078047825fedd175874c6050ab02198bda94c62"),
               "core.jar":"24f06a84ccca9c13291879addf013bf04b864bec7c988ae3a96e411c7fc05866"}
        if history or style:
            lock=document(BASE/("observers/style-inputs.json" if style else "observers/history-inputs.json"))[key]
            named={"product-named.jar":lock["product"],"core.jar":lock["core"]}
        if key=="V23":
            named["product-named.jar"]="35d64425ac60f1f66602b08fb25aea714249c0f8b16fd836400e69a804784aea"
        for name,sha in named.items():
            path=runtime.parent/name
            check(digest(path)==sha,"named renderer dependency mismatch")
            cp.append(path)
    with tempfile.TemporaryDirectory(dir=output) as folder:
        root=Path(folder)
        for name,text in sources.items():
            (root/name).write_text(text,encoding="utf8")
        classes=root/"classes"
        classes.mkdir()
        def invoke(exe,*args):
            proc=subprocess.run([java/(exe+".exe"),*args],cwd=root,stdin=subprocess.DEVNULL,
                creationflags=subprocess.CREATE_NO_WINDOW,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=90)
            if proc.returncode:
                raise RuntimeError(proc.stdout.decode("utf8","replace")[:380])
        invoke("javac","-J-XX:ActiveProcessorCount=2","-proc:none","-encoding","UTF-8","-cp",os.pathsep.join(map(str,cp)),
               "-d",classes,*sorted(root.glob("*.java")))
        with zipfile.ZipFile(root/"named.jar","x") as built:
            for file in classes.rglob("*.class"):
                built.write(file,file.relative_to(classes).as_posix())
        if mapping:
            invoke("java","-Xmx1200m","-XX:ActiveProcessorCount=2","-cp",os.pathsep.join(map(str,tools)),
                   "net.fabricmc.tinyremapper.Main","named.jar","mapped.jar",mapping,"named","intermediary",*cp,"--ignoreConflicts")
        metadata={"fabric.mod.json":dict(schemaVersion=1,id="chatimage_control",version="1.0.0",environment="client",
            entrypoints={"client":["chatimage.tests.Entry"]},mixins=["ci-control.mixins.json"],
            depends={"fabricloader":"0.20.1","minecraft":mc}),
            "ci-control.mixins.json":dict(required=True,package="chatimage.tests.mixin",compatibilityLevel="JAVA_"+str(min(jvm,21)),
            client=["GameMixin","PointerMixin"] if media else ["GameMixin"],injectors={"defaultRequire":1})}
        with zipfile.ZipFile(root/("mapped.jar" if mapping else "named.jar")) as source,zipfile.ZipFile(root/"probe.jar","x") as built:
            for name in sorted(source.namelist()):
                if name.endswith(".class"):
                    data=source.read(name)
                    check(media or b"io/github/kituin/" not in data,"standalone observer links the tested product")
                    built.writestr(zipfile.ZipInfo(name),data)
            for name,value in metadata.items():
                built.writestr(zipfile.ZipInfo(name),json.dumps(value,sort_keys=True))
        sha=digest(root/"probe.jar")
        path=output/(sha+".jar")
        if not path.exists():
            with path.open("xb") as f:
                f.write((root/"probe.jar").read_bytes())
        check(digest(path)==sha,"probe content differs")
    inputs["probe.jar"]=dict(path=str(path),sha256=sha)
    return dict(items=[f"{key}.K01.{key}"],inputs=inputs)


def collect(args):
    source=document(args.client_lock)
    locks=document(BASE/"observers/control-inputs.json")
    lib=args.project.resolve()/"tests/.local/compat-2125/native/cache/lib"
    tools=[]
    for name,sha in PINS.items():
        if name.startswith("asm-"):
            path=lib/name
        elif name.startswith(("tiny-remapper","mapping-io")):
            module,ver=name[:-4].rsplit("-",1)
            path=next((Path.home()/".gradle/caches/modules-2/files-2.1/net.fabricmc"/module/ver).glob("*/"+name))
        else:
            continue
        check(digest(path)==sha,"changed remapping tool "+name)
        tools.append(path)
    output=args.output.resolve()
    output.mkdir(parents=True,exist_ok=False)
    registry={d["items"][0]:d for d in source["drivers"] if len(d["items"])==1 and
              re.fullmatch(r"V\d\d\.(single|K01|K08)\.V\d\d",d["items"][0])}
    ok={}
    missing={}
    for key,settings in locks.items():
        if args.history:
            if key not in document(BASE/"observers/history-inputs.json") or f"{key}.K08.{key}" in registry:
                continue
            try:
                base=registry[f"{key}.single.{key}"]
                entry=build(key,settings,base,output,tools,history=True)
                visual=build(key,settings,base,output,tools,media=True,history=True)
                entry["inputs"]["visual.jar"]=visual["inputs"]["probe.jar"]
                entry["items"]=[f"{key}.K08.{key}"]
                registry[entry["items"][0]]=entry
                ok[key]=True
            except (OSError,ValueError,KeyError,StopIteration,RuntimeError,subprocess.SubprocessError) as e:
                missing[key]=str(e) or type(e).__name__
            continue
        if key+".K01."+key in registry:
            continue
        try:
            entry=build(key,settings,registry[f"{key}.single.{key}"],output,tools)
            if key in ("V23","V24","V25"):
                visual=build(key,settings,registry[f"{key}.single.{key}"],output,tools,media=True)
                entry["inputs"]["visual.jar"]=visual["inputs"]["probe.jar"]
                if key=="V25":
                    shader=output/"NeutralV25.zip"
                    with zipfile.ZipFile(shader,"x") as pack:
                        for f in sorted((BASE/"observers/NeutralV25/shaders").glob("*")):
                            pack.writestr(zipfile.ZipInfo("shaders/"+f.name),f.read_bytes())
                    entry["inputs"]["shader.zip"]=dict(path=str(shader),sha256=digest(shader))
            registry[entry["items"][0]]=entry
            ok[key]=entry["inputs"]["probe.jar"]["sha256"]
        except (OSError,ValueError,KeyError,StopIteration,RuntimeError,subprocess.SubprocessError) as e:
            missing[key]=str(e) or type(e).__name__
    with (output/"matrix-drivers.json").open("x",encoding="utf8") as f:
        json.dump(dict(version=1,drivers=list(registry.values())),f,sort_keys=True)
    print(json.dumps(dict(observers=ok,missing=missing)))
    return 1 if missing else 0


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--project",type=Path,required=True)
    parser.add_argument("--client-lock",type=Path,required=True)
    parser.add_argument("--output",type=Path,required=True)
    parser.add_argument("--history",action="store_true",help="Add independent Chat Patches search and restart observers")
    raise SystemExit(collect(parser.parse_args()))

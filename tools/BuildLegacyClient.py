"""Produce locked Fabric and Forge 1.20.1 observers without starting the game."""
from pathlib import Path
import argparse
import json
import os
import sys
import subprocess
import tempfile
import zipfile

BASE=Path(__file__).resolve().parent
sys.path.insert(0,str(BASE))
from BuildPartner import PINS
from ImportK16 import check,digest,document


def sources(stage,forge):
    new=BASE/"observers/plugin1218"
    prefix="forgeprobe/" if forge else "fabsystem/"
    files={}
    for path,sha in document(BASE/"observers/legacy-client.lock.json").items():
        if path.startswith(prefix):
            check(digest(stage/path)==sha,"unexpected Java input "+path)
            files[Path(path).name]=(stage/path).read_text(encoding="utf8")
    wire=files["ChatImageWire.java"]
    template=(new/"ChatImageWire.java").read_text(encoding="utf8")
    fields=template[template.index("    static volatile boolean rejection"):template.index("    static int currentGeneration")]
    wire=wire.replace("    private static int step, sequence, generation = 1;",
        "    private static int step, sequence, generation = 1;\n"+fields+"    static int currentGeneration(){return generation;}")
    wire=wire.replace("        switch (f.type) {","        v2Packets++;\n        switch (f.type) {")
    wire=wire.replace("            String message = packet.message();","""            String message = packet.message();
            if(message.contains("file:") || message.contains("ci-draft:") || message.contains("\\\\")) {
                partner("LEAK","chat");throw new IOException("local data in output");
            }
            partner("SENT",message);""")
    wire=wire.replace('String message = packet.body().content();','''String message = packet.body().content();
            partner("RECEIVED",packet.unsignedContent()==null?message:packet.unsignedContent().getString());''')
    wire=wire.replace('if (pos < 0) return;\n        String message = raw.substring(pos+start.length());','''String message;
        if ("TrChat".equals(System.getenv("PARTNER"))) {
            if(raw.contains("consecutively repeated phrases") || raw.contains("连续重复") || raw.contains("重复词组")){
                partner("REJECT",raw);denied=true;return;
            }
            if(raw.contains("K17DENY")){partner("DENIED_VISIBLE",raw);return;}
            int split=raw.indexOf(": ");
            if(split<0)return;
            message=raw.substring(split+2);
            if(!message.equals("ci-"+RUN+"-"+other) &&
               !(ROLE.equals("B") && message.startsWith("[[CICode,")))return;
        } else {
            if (pos < 0) return;
            message=raw.substring(pos+start.length());
        }
        partner("RECEIVED",raw);''')
    wire=wire.replace('row.put("seq", ++sequence);','row.put("seq", rejection ? ++rejectedSequence : ++sequence);')
    wire=wire.replace("            trace.write(JSON.toJson(row));",'''            if(rejection){
                Files.writeString(OUT.resolve("denied.jsonl"),JSON.toJson(row)+"\\n",StandardOpenOption.CREATE,StandardOpenOption.APPEND);
                return;
            }
            trace.write(JSON.toJson(row));''')
    check("denied.jsonl" in wire and "rejection ? ++rejectedSequence" in wire,"unsupported cancellation observer")
    check(wire.count('partner("RECEIVED"')==2 and "v2Packets++" in wire and "currentGeneration()" in wire,"unrecognized wire")
    files["ChatImageWire.java"]=wire
    network=files["ChatImageNetwork.java"]
    network=network.replace("private static boolean closed", "private static int recordedWorld;\n    private static boolean closed")
    network=network.replace(" || chat == null) return;\n        Minecraft mc = Minecraft.getInstance();\n        if (mc.screen != chat",
        """) return;
        Minecraft mc = Minecraft.getInstance();
        if(mc.level!=null && mc.player!=null && mc.player.tickCount>=20 && mc.getOverlay()==null &&
           welcomed && recordedWorld<currentGeneration()){
            try(var frame=Screenshot.takeScreenshot(mc.getMainRenderTarget())){
                recordedWorld=currentGeneration();frame.writeToFile(OUT.resolve("world-"+recordedWorld+".png"));
            }catch(Exception error){fail(mc,error);return;}
        }
        if(chat==null)return;
        if (mc.screen != chat""")
    check("recordedWorld=currentGeneration()" in network,"world capture hook absent")
    files["ChatImageNetwork.java"]=network
    chat=(new/"PartnerChat.java").read_text(encoding="utf8")
    chat=chat.replace("K17DENY [[CICode,","K17DENY 弹幕弹幕弹幕弹幕 [[CICode,")
    chat=chat.replace("Screenshot.takeScreenshot(mc.getMainRenderTarget(),img->{","try(var img=Screenshot.takeScreenshot(mc.getMainRenderTarget())){")
    chat=chat.replace("Screenshot.takeScreenshot(mc.getMainRenderTarget(),screen->{","try(var screen=Screenshot.takeScreenshot(mc.getMainRenderTarget())){")
    chat=chat.replace("        });","        }catch(Throwable e){failure=e;}")
    if forge:
        chat=chat.replace("io.github.kituin.chatimage.client.ChatImageClient","io.github.kituin.chatimage.ChatImage")
        chat=chat.replace("ChatImageClient.CONFIG","ChatImage.CONFIG")
        chat=chat.replace("public static void tick() {","""@net.minecraftforge.eventbus.api.SubscribeEvent
    public static void tick(net.minecraftforge.event.TickEvent.ClientTickEvent tick) {
        if(tick.phase!=net.minecraftforge.event.TickEvent.Phase.END)return;""")
        chat=chat.replace("public static void render(){","""@net.minecraftforge.eventbus.api.SubscribeEvent
    public static void render(net.minecraftforge.event.TickEvent.RenderTickEvent tick){
        if(tick.phase!=net.minecraftforge.event.TickEvent.Phase.END)return;""")
        entry=files["ChatImageTest.java"]
        entry=entry[:entry.index('        if (role.equals("chat-probe"')]+"""        ChatImageWire.install();
        MinecraftForge.EVENT_BUS.register(System.getenv("PARTNER")==null ? ChatImageNetwork.class : PartnerChat.class);
    }
}
"""
        files["ChatImageTest.java"]=entry
    else:
        files["GameMixin.java"]=files["GameMixin.java"].replace("ChatImageNetwork.tick();",
            'if(System.getenv("PARTNER")==null)ChatImageNetwork.tick();else PartnerChat.tick();').replace(
            "ChatImageNetwork.render();",'if(System.getenv("PARTNER")==null)ChatImageNetwork.render();else PartnerChat.render();')
    files["PartnerChat.java"]=chat
    pointer=(new/"PointerMixin.java").read_text(encoding="utf8")
    pointer=pointer.replace("return PartnerChat.pointer(", 'return System.getenv("PARTNER")==null ? value : PartnerChat.pointer(')
    if forge:
        pointer=pointer.replace('targets="net.minecraft.class_408"','value=net.minecraft.client.gui.screens.ChatScreen.class')
        pointer=pointer.replace("method_25394(Lnet/minecraft/class_332;IIF)V","m_88315_(Lnet/minecraft/client/gui/GuiGraphics;IIF)V")
    files["PointerMixin.java"]=pointer
    return files


def build(project,registry,output,forge):
    local=project/"tests/.local"
    stage=local/"compat-2125"
    pins=next(d for d in registry["drivers"] if d["items"]==["V09.single.V09"])["inputs"]
    def checked(path,expected):
        check(digest(path)==expected,"changed input "+path.name)
        return path
    cp=[checked(Path(pin["path"]),pin["sha256"]) for key,pin in sorted(pins.items()) if key.startswith("cp-")]
    java=checked(Path(pins["java.exe"]["path"]),pins["java.exe"]["sha256"]).parent
    gradle=Path.home()/".gradle/caches"
    if forge:
        base=gradle/"forge_gradle/minecraft_user_repo/net/minecraftforge/forge"
        api=next(p for p in base.glob("1.20.1-*_mapped_*/*.jar") if digest(p)=="d8ca8778a5bf934153864e41174978bc6a81a4ddfe800eb59dfbdd20777408f1")
        tool=checked(gradle/"forge_gradle/maven_downloader/net/minecraftforge/ForgeAutoRenamingTool/1.0.6/ForgeAutoRenamingTool-1.0.6-all.jar",
                     "2837f72a024dfe05895ebcac6de1ab98328846b19237e579f5bd51fbc44efc7b")
        mapping=checked(stage/"forgeprobe/build/createMcpToSrg/output.tsrg","246dc9d32f075e71167debb9b4ad1bb75be6a0a8584c08c5c06cc6b7b73d5d15")
        cp=[api,checked(stage/"forgeprobe/input/release.jar","5330d8ec994c30def6e3b029c414de7ab68616bbf13f047a8c58fb1fb9e5f6aa"),
            checked(stage/"forgeprobe/input/core.jar","d032eaf4783994b970849500d1a7fd0d4f7a332fc3b1b4548498155bf1da6349"),*cp]
        cp.extend((local/"forge-dist/client-1.20.1-47.4.32/libraries/net/minecraftforge").glob("*/*/*.jar"))
    else:
        loom=gradle/"fabric-loom"
        api=next((loom/"minecraftMaven/net/minecraft/minecraft-merged").glob("1.20.1-loom.mappings.1_20_1.layered+hash.40359-v2/*.jar"))
        mapping=loom/"1.20.1/loom.mappings.1_20_1.layered+hash.40359-v2/mappings.tiny"
        cp=[api,checked(stage/"fabsystem/named.jar","03c90e82b42ebd456e26878cb6b9552e27d596bb69a9e3de0322d6febc671597"),
             checked(stage/"fabsystem/core.jar",PINS["core.jar"]),*cp]
        tools=[p for p in cp if p.name.startswith("asm-")]
        for name,sha in PINS.items():
            if name.startswith(("mapping-io","tiny-remapper")):
                module,ver=name[:-4].rsplit("-",1)
                tools.append(checked(next((gradle/"modules-2/files-2.1/net.fabricmc"/module/ver).glob("*/"+name)),sha))
    with tempfile.TemporaryDirectory(dir=output) as tmp:
        work=Path(tmp)
        files=sources(stage,forge)
        for name,code in files.items():(work/name).write_text(code,encoding="utf8")
        def invoke(exe,*args):
            proc=subprocess.run([java/(exe+".exe"),*args],cwd=work,stdin=subprocess.DEVNULL,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,
                                timeout=150,creationflags=subprocess.CREATE_NO_WINDOW)
            if proc.returncode:raise ValueError(proc.stdout.decode("utf8","replace")[:1400])
        (work/"classes").mkdir()
        invoke("javac","-J-Duser.language=en","-J-XX:ActiveProcessorCount=2","-proc:none","-encoding","UTF-8","-cp",
               os.pathsep.join(map(str,cp)),"-d","classes",*sorted(files))
        with zipfile.ZipFile(work/"named.jar","x") as jar:
            for path in (work/"classes").rglob("*.class"):
                jar.write(path,path.relative_to(work/"classes").as_posix())
        if forge:
            invoke("java","-Xmx768m","-XX:ActiveProcessorCount=2","-jar",tool,"--input",work/"named.jar","--output",work/"mapped.jar",
                   "--map",mapping,"--lib",api,"--threads","1")
        else:
            invoke("java","-Xmx768m","-XX:ActiveProcessorCount=2","-cp",os.pathsep.join(map(str,tools)),
                   "net.fabricmc.tinyremapper.Main","named.jar","mapped.jar",mapping,"named","intermediary",*cp,"--ignoreConflicts")
        path=output/("forge.jar" if forge else "fabric.jar")
        with zipfile.ZipFile(work/"mapped.jar") as source,zipfile.ZipFile(path,"x") as jar:
            for name in sorted(source.namelist()):
                if name.endswith(".class"):jar.writestr(zipfile.ZipInfo(name),source.read(name))
            def add(name,doc):
                jar.writestr(zipfile.ZipInfo(name),json.dumps(doc,sort_keys=True) if isinstance(doc,dict) else doc)
            if forge:
                add("META-INF/MANIFEST.MF","Manifest-Version: 1.0\r\nMixinConfigs: ci-legacy.mixins.json\r\n\r\n")
                add("META-INF/mods.toml",(stage/"forgeprobe/src/main/resources/META-INF/mods.toml").read_bytes())
                add("pack.mcmeta",dict(pack=dict(pack_format=15,description="Runner chat observer")))
            else:
                add("fabric.mod.json",dict(schemaVersion=1,id="chatimage_partner",version="1.0.0",environment="client",
                    entrypoints=dict(client=["chatimage.tests.Entry"]),mixins=["ci-legacy.mixins.json"],
                    depends=dict(fabricloader="0.20.1",minecraft="1.20.1",chatimage="*")))
            add("ci-legacy.mixins.json",dict(required=True,package="chatimage.tests.mixin",compatibilityLevel="JAVA_17",
                client=["PointerMixin"] if forge else ["GameMixin","LoginMixin","PointerMixin"],injectors=dict(defaultRequire=1)))
        return digest(path)


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--project",type=Path,required=True)
    parser.add_argument("--client-lock",type=Path,required=True)
    parser.add_argument("--output",type=Path,required=True)
    args=parser.parse_args()
    args.output=args.output.resolve()
    args.output.mkdir(parents=True,exist_ok=False)
    for forge in (False,True):
        print(("Forge" if forge else "Fabric"),build(args.project.resolve(),document(args.client_lock),args.output,forge))

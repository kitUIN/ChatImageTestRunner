"""Build no-product chat controls against the exact local Forge and NeoForge APIs."""
import argparse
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
from ImportK16 import check, digest, document


def source_files(folder,key,lock):
    source=folder/"src"
    files={}
    for name,sha in lock["sources"].items():
        if name=="Observers.java":
            continue  # Product-only preview mixins are absent on the standalone control.
        check(name in ("Entry.java","ChatImageTest.java","ChatImageNetwork.java","ChatImageWire.java")
              and digest(source/name)==sha,"changed Java source "+name)
        text=(source/name).read_text(encoding="utf8")
        files[name]="\n".join(line for line in text.splitlines() if not line.startswith(("import io.github.kituin.","import static io.github.kituin.")))
    wire=files["ChatImageWire.java"]
    out=wire[:wire.index("    private static String sha256(")]
    outgoing=wire[wire.index("value instanceof ServerboundChatPacket packet"):wire.index("    public void channelRead(")]
    incoming=wire[wire.index("value instanceof net.minecraft.network.protocol.game.ClientboundSystemChatPacket system"):
                  wire.index("    // R01:")]
    wire=out+"""    @Override
    public void write(ChannelHandlerContext ctx,Object value,ChannelPromise promise) throws Exception {
        if ("""+outgoing+"""    public void channelRead(ChannelHandlerContext ctx,Object value) throws Exception {
        if ("""+incoming+"\n}\n"
    check("Frame " not in wire and "ServerboundChatPacket" in wire and "observedSystemChat(" in wire,"bad wire template")
    files["ChatImageWire.java"]=wire
    forge="ChatImageTest.java" in files
    name="ChatImageTest.java" if forge else "Entry.java"
    entry=files[name]
    start=entry.index("Path release =" if forge else "var source =")
    end=entry.index("var info =" if forge else "var version =")
    entry=entry[:start]+'if(ModList.get().isLoaded("chatimage"))throw new IllegalStateException("Unexpected product");\n'+(
        '        String sha="absent";\n        ' if forge else '            String hash="absent";\n            ')+entry[end:]
    files[name]=entry
    game=files["ChatImageNetwork.java"]
    head=game[:game.index("    private static String hash(")].replace("private static Probe chat, interruptedChat;","private static boolean opening;")
    head=head.replace("import net.minecraft.client.Minecraft;","import net.minecraft.client.Minecraft;\nimport net.minecraft.client.KeyMapping;")
    tick=game[game.index("    public static void tick("):game.index("            if (\"RESUME\".equals(action))")]
    if forge:tick="    @SubscribeEvent\n"+tick
    gui="mc.gui.screen()" if key in ("V57","V58") else "mc.screen"
    v26=int(key[1:])>=56
    char="new net.minecraft.client.input.CharacterEvent(c)" if v26 else "c,0"
    enter="new net.minecraft.client.input.KeyEvent(com.mojang.blaze3d.platform.InputConstants.KEY_RETURN,0,0)" if v26 else "257,0,0"
    tick+=f"""
            if(mc.player==null || mc.level==null || mc.player.tickCount<35 || lastWorld==0)return;
            require("TEXT".equals(action),"standalone control supports plain chat only");
            if(!opening){{
                var key=mc.options.keyChat.saveString();
                KeyMapping.click(com.mojang.blaze3d.platform.InputConstants.getKey(key));
                event("KEY","binding",key);opening=true;return;
            }}
            if(!submitted){{
                if(!({gui} instanceof ChatScreen screen))return;
                var text="ci-"+RUN+"-"+ROLE;
                for(char c:text.toCharArray())screen.charTyped({char});
                require(((net.minecraft.client.gui.components.EditBox)screen.getFocused()).getValue().equals(text),"control input changed");
                event("INPUT","text",text,"screen",screen.getClass().getName());
                screen.keyPressed({enter});
                submitted=true;
            }}
            if(textSent)acknowledge();
        }}catch(Exception e){{fail(mc,e);}}
    }}
"""
    render=game[game.index("    public static void render("):game.index("        if (chat == null) return;")].replace("&& welcomed &&","&&")
    if forge:render="    @SubscribeEvent\n"+render
    files["ChatImageNetwork.java"]=head+tick+render+"    }\n}\n"
    return files


def build(local,output,key,expected):
    root=local/("compat-2125/neo" if key=="V50" else "cluster-forge-1230/build/"+key)
    driver=root/"driver"
    check(digest(driver/"manifest.json")==expected,"observer lock mismatch")
    lock=document(driver/"manifest.json")
    game=root/("dist" if key=="V50" else "client")
    forge=lock.get("loader")=="Forge"
    mc=lock["mc"]
    loader=lock.get("version",lock.get("neo"))
    major=25 if mc.startswith("26.") else 21 if mc.startswith(("1.21","1.20.6")) else 17
    jdk=next((Path.home()/".jdks").glob(f"azul-{major}.*"))/"bin"
    sources=source_files(driver,key,lock)
    libs=game/"libraries"
    gradle=Path.home()/".gradle/caches/forge_gradle"
    runtime=document(root/("dependencies.json" if key=="V50" else "runtime.json"))
    cp=[]
    if forge:
        hashes=lock["extra"]
        mapped=next(f for f in (gradle/"minecraft_user_repo/net/minecraftforge/forge").glob(mc+"-*_mapped_*/*.jar")
                    if not f.name.endswith(("-sources.jar","-launcher.jar","-recomp.jar")) and digest(f)==hashes["mapped"])
        mapping=local/("forge-"+mc)/"build/forge"/("forge-"+mc)/"build/createMcpToSrg/output.tsrg"
        tool=gradle/"maven_downloader/net/minecraftforge/ForgeAutoRenamingTool/1.0.6/ForgeAutoRenamingTool-1.0.6-all.jar"
        check(digest(mapping)==hashes["mapping"] and digest(tool)==hashes["reobf"] and
              hashes["reobf"]=="2837f72a024dfe05895ebcac6de1ab98328846b19237e579f5bd51fbc44efc7b","wrong Forge mappings")
        cp.append(mapped)
        cp.extend((libs/"net/minecraftforge").glob("fmlcore/*/*.jar"))
        cp.extend((libs/"net/minecraftforge").glob("javafmllanguage/*/*.jar"))
    else:
        cp.extend(libs.glob("net/neoforged/minecraft-client-patched/*/*.jar"))
        cp.extend(libs.glob("net/neoforged/neoforge/*/*-client.jar"))
        cp.extend(libs.glob("net/minecraft/client/*/*-srg.jar"))
        cp.extend(libs.glob("net/minecraft/client/*/*-extra.jar"))
        cp.extend(libs.glob("net/neoforged/neoforge/*/*-universal.jar"))
    for name,sha in runtime["artifacts"].items():
        check(not Path(name).is_absolute() and ".." not in Path(name).parts,"invalid dependency")
        if not name.endswith(".jar") or name.startswith("versions/") and major!=25:
            continue
        file=game/name
        check(digest(file)==sha,"wrong runtime jar")
        cp.append(file)
    with tempfile.TemporaryDirectory(dir=output) as temp:
        work=Path(temp)
        for name,code in sources.items():
            (work/name).write_text(code,encoding="utf8")
        def invoke(exe,*args):
            proc=subprocess.run([jdk/(exe+".exe"),*args],cwd=work,creationflags=subprocess.CREATE_NO_WINDOW,
                stdout=subprocess.PIPE,stderr=subprocess.STDOUT,stdin=subprocess.DEVNULL,timeout=120)
            if proc.returncode:raise RuntimeError(proc.stdout.decode("utf8","replace")[:650])
        (work/"classes").mkdir()
        invoke("javac","-J-Duser.language=en","-J-XX:ActiveProcessorCount=2","-proc:none","-encoding","UTF-8",
               "-cp",os.pathsep.join(map(str,dict.fromkeys(cp))),"-d","classes",*sorted(sources))
        with zipfile.ZipFile(work/"api.jar","x") as jar:
            for file in (work/"classes").rglob("*.class"):
                jar.write(file,file.relative_to(work/"classes").as_posix())
        if forge:
            invoke("java","-Xmx680m","-XX:ActiveProcessorCount=2","-jar",tool,"--input",work/"api.jar",
                   "--output",work/"mapped.jar","--map",mapping,"--lib",mapped,"--threads","1")
        target=output/(key+".jar")
        with zipfile.ZipFile(work/("mapped.jar" if forge else "api.jar")) as src,zipfile.ZipFile(target,"x") as jar:
            for name in sorted(src.namelist()):
                if not name.endswith(".class"):continue
                data=src.read(name)
                check(b"io/github/kituin/" not in data,"product link in G2 standalone observer")
                jar.writestr(zipfile.ZipInfo(name),data)
            mod="chatimage_test" if forge else "ci_neo_test"
            toml='modLoader="javafml"\nloaderVersion="[1,)"\nlicense="MIT"\n[[mods]]\nmodId="'+mod+'"\nversion="1.0.0"\ndisplayName="Runner text control"\n'
            jar.writestr(zipfile.ZipInfo("META-INF/"+("mods.toml" if forge or key=="V46" else "neoforge.mods.toml")),toml)
            if forge:
                jar.writestr(zipfile.ZipInfo("pack.mcmeta"),json.dumps(dict(pack=dict(
                    pack_format={"V35":9,"V37":9,"V38":12,"V39":13,"V42":18}[key],description="NCR control"))))
        return dict(loader="Forge" if forge else "NeoForge",build=loader,mc=mc,sha256=digest(target))


def collect(args):
    local=args.project.resolve()/"tests/.local"
    output=args.output.resolve()
    output.mkdir(parents=True,exist_ok=False)
    locks=document(BASE/"observers/ncr-inputs.json")
    ok={}
    if args.extend:
        previous=args.extend.resolve()
        for key,metadata in document(previous/"controls.json").items():
            check(key in locks and digest(previous/(key+".jar"))==metadata["sha256"],"old control mismatch")
            with (output/(key+".jar")).open("xb") as dest:
                dest.write((previous/(key+".jar")).read_bytes())
            ok[key]=metadata
    missing={}
    for key,sha in locks.items():
        if key in ok:continue
        try:ok[key]=build(local,output,key,sha)
        except (OSError,ValueError,KeyError,RuntimeError,StopIteration,subprocess.SubprocessError) as e:
            missing[key]=str(e) or type(e).__name__
    with (output/"controls.json").open("x",encoding="utf8") as stream:json.dump(ok,stream,sort_keys=True)
    print(json.dumps(dict(compiled=list(ok),missing=missing)))
    return int(bool(missing))


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--project",type=Path,required=True)
    parser.add_argument("--output",type=Path,required=True)
    parser.add_argument("--extend",type=Path)
    raise SystemExit(collect(parser.parse_args()))

"""Build version-specific Fabric style observers for the real in-game chat UI."""
from pathlib import Path
import argparse
import json
import sys
import subprocess
import re

BASE=Path(__file__).resolve().parent
sys.path.insert(0,str(BASE))
from ImportK16 import check,document,digest
from BuildPartner import PINS


def style_sources(sources,media,n):
    from BuildControls import renderer_sources
    root=BASE/"observers/renderer"
    if media:
        renderer_sources(sources,True)
        del sources["Backend.java"]
    code=sources["ChatProbe.java"].replace((root/"Commands.inc").read_text(encoding="utf8"),"")
    body=(root/"Style.inc").read_text(encoding="utf8")
    if n>=20:
        body=body.replace("return click.getValue();","""if(click instanceof ClickEvent.SuggestCommand c)return c.command();
        if(click instanceof ClickEvent.OpenUrl c)return c.uri().toString();
        return "";""")
    if n>=24:
        body=body.replace("screen.mouseClicked(px,py,0)","screen.mouseClicked(new net.minecraft.client.gui.Click(px,py,new net.minecraft.client.input.MouseInput(0,0)),false)")
    if n<=3:
        body=body.replace("ConfirmLinkScreen","ConfirmChatLinkScreen")
    if n==2:body=body.replace("hud.getTextStyleAt(","hud.getText(")
    body=body.replace("SET_MODE",'''ChatImageClient.CONFIG.experimentalTextComponentCompatibility=cmd.get("enabled").getAsBoolean();
        d.put("enabled",ChatImageClient.CONFIG.experimentalTextComponentCompatibility);''' if media else
        'throw new IllegalStateException("no ChatImage on the target-only control");')
    if not media:
        body=body.replace('throw new IllegalStateException("no ChatImage on the target-only control");','check(false,"no ChatImage on the target-only control");')
    body=body.replace("LOOKUP",'''var code=ChatImageStyle.resolveHover(style.getHoverEvent());
               if(code!=null)codes.putIfAbsent(code.getUrl(),List.of(i,j,code.getName()==null?"":code.getName()));''' if media else "")
    code=code.replace('Map.of("text",t.getString())','Map.of("text",t.getString(),"parts",parts(t))')
    code=code[:code.index("    static void launch(")]+code[code.index("    public static void tick("):]
    a=code.index("            if(!started&&")
    b=code.index("            if(cmd==null)",a)
    code=code[:a]+'''            if(mc.player==null||mc.world==null||mc.getOverlay()!=null||mc.player.age<35)return;
            if(!entered){
                check(mc.getServer()==null && mc.getNetworkHandler()!=null,"expected real dedicated game");
                Files.writeString(out.resolve("world.json"),G.toJson(Map.of("world",System.getenv("CHATIMAGE_WORLD"),
                    "player",mc.player.getUuidAsString(),"ticks",mc.player.age,"remote",true)));
                snap(mc,"world");wire(mc);entered=true;
            }
'''+code[b:]
    # Preserve the real bound-key submit path and only intercept input observation.
    start=code.index('            if(op.equals("send")')
    code=code[:start]+'            if(command(mc,op))return;\n'+code[start:]
    if media:
        start=code.index("            if(phase==0){\n                if(mc.currentScreen!=null)mc.setScreen(null);\n                var k=mc.options.chatKey")
        end=code.index("            if(phase==1&&age>=11)",start)
        code=code[:start]+"            if(phase==0){chat=new Hover(mc);phase=1;age=0;return;}\n"+code[end:]
        code=code.replace("getPosition(this,x,y,bw,bh)","getPosition(client.currentScreen,x,y,bw,bh)")
        if n==2:code=code.replace("getTextStyleAt(","getText(")
        if n<11:sources["PointerMixin.java"]=sources["PointerMixin.java"].replace("class_332","class_4587")
    code=code.rstrip()[:-1]+body+"\n}\n"
    check("parts(t)" in code and "command(mc,op)" in code and "setScreen(chat)" not in code and
          "static void launch(" not in code,"unexpected style template")
    sources["ChatProbe.java"]=code


def collect(args):
    from BuildControls import build
    locks=document(BASE/"observers/control-inputs.json")
    versions=document(BASE/"observers/style-inputs.json")
    registry={d["items"][0]:d for d in document(args.client_lock)["drivers"] if len(d["items"])==1}
    tools=[]
    for name,sha in PINS.items():
        if name.startswith("asm-"):
            path=args.project.resolve()/"tests/.local/compat-2125/native/cache/lib"/name
        elif name.startswith(("tiny-remapper","mapping-io")):
            module,ver=name[:-4].rsplit("-",1)
            path=next((Path.home()/".gradle/caches/modules-2/files-2.1/net.fabricmc"/module/ver).glob("*/"+name))
        else:continue
        check(digest(path)==sha,"remapping dependency changed")
        tools.append(path)
    output=args.output.resolve()
    output.mkdir(parents=True,exist_ok=False)
    ok={}
    if args.extend:
        for key,profile in document(args.extend/"controls.json").items():
            for sha in profile.values():
                check(re.fullmatch("[a-f0-9]{64}",sha) and digest(args.extend/(sha+".jar"))==sha,"control hash mismatch")
                if not (output/(sha+".jar")).exists():
                    with (output/(sha+".jar")).open("xb") as target:target.write((args.extend/(sha+".jar")).read_bytes())
            ok[key]=profile
    missing={}
    for key in versions:
        if key in ok:continue
        try:
            base=registry[f"{key}.single.{key}"]
            control=build(key,locks[key],base,output,tools,style=True)
            visual=build(key,locks[key],base,output,tools,style=True,media=True)
            ok[key]=dict(control=control["inputs"]["probe.jar"]["sha256"],visual=visual["inputs"]["probe.jar"]["sha256"])
        except (OSError,RuntimeError,ValueError,StopIteration,KeyError,subprocess.SubprocessError) as error:
            missing[key]=str(error) or type(error).__name__
    with (output/"controls.json").open("x",encoding="utf8") as f:json.dump(ok,f,sort_keys=True)
    print(json.dumps(dict(compiled=list(ok),missing=missing)))
    return int(bool(missing))


if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--project",type=Path,required=True)
    p.add_argument("--client-lock",type=Path,required=True)
    p.add_argument("--output",type=Path,required=True)
    p.add_argument("--extend",type=Path)
    raise SystemExit(collect(p.parse_args()))

package chatimage.tests;

import com.mojang.blaze3d.platform.InputConstants;
import com.mojang.blaze3d.platform.NativeImage;
import io.github.kituin.ChatImageCode.ClientStorage;
import io.github.kituin.ChatImageCode.ImageAccess;
import io.github.kituin.chatimage.client.ChatImageClient;
import io.github.kituin.chatimage.tool.ChatImageStyle;
import net.minecraft.client.GuiMessage;
import net.minecraft.client.KeyMapping;
import net.minecraft.client.Minecraft;
import net.minecraft.client.Screenshot;
import net.minecraft.client.gui.components.EditBox;
import net.minecraft.client.gui.screens.ChatScreen;
import net.minecraft.client.gui.screens.inventory.tooltip.DefaultTooltipPositioner;
import net.minecraft.network.chat.Component;
import org.lwjgl.glfw.GLFW;

import java.io.IOException;
import java.lang.reflect.Modifier;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.stream.Collectors;
import static chatimage.tests.ChatImageWire.*;

/** Exercises the active vanilla or modded ChatScreen opened by the game's actual key binding. */
public final class PartnerChat {
    private static final boolean FALLBACK = "K13".equals(System.getenv("CHATIMAGE_SUITE"));
    private static final AtomicInteger pending = new AtomicInteger();
    private static int command=1, age, x,y, width,height, left,top, frames, state, stepNo;
    private static long hit, first, next;
    private static boolean world, closed, moving, opened;
    private static String draft, target;
    private static Path input, directory;
    private static Set<Path> before;
    private static volatile Throwable failure;

    private static void require(boolean ok,String reason) {
        if (!ok) throw new IllegalStateException(reason);
    }
    private static String hash(Path file) throws Exception {
        return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(Files.readAllBytes(file)));
    }
    private static void acknowledge() throws Exception {
        var ack=Files.createDirectories(OUT.resolve("acks"));
        Files.move(Files.writeString(ack.resolve(command+".tmp"),"ok\n",StandardOpenOption.CREATE_NEW),ack.resolve(command+".txt"));
        command++;
        age=0;
        opened=false;
    }
    private static void fail(Minecraft mc,Throwable t) {
        t.printStackTrace();
        closed=true;
        try { Files.writeString(OUT.resolve("error.txt"),"command "+command+" "+t.getClass().getSimpleName()); }
        catch(IOException ignored) {}
        mc.stop();
    }
    private static Set<Path> history() throws Exception {
        Path root=Path.of(ChatImageClient.CONFIG.cachePath,"history");
        if (!Files.isDirectory(root)) return Set.of();
        try (var stream=Files.list(root)) {
            return stream.filter(p->Files.isRegularFile(p) && !Files.isSymbolicLink(p) && p.toString().endsWith(".bin"))
                    .collect(Collectors.toSet());
        }
    }
    private static boolean chat(Minecraft mc) {
        if (!opened) {
            if (mc.screen!=null) mc.setScreen(null);
            String key=mc.options.keyChat.saveString();
            KeyMapping.click(InputConstants.getKey(key));
            partner("KEY",key);
            opened=true;
            return false;
        }
        if (!(mc.screen instanceof ChatScreen)) return false;
        require(mc.screen.getFocused() instanceof EditBox,"Unexpected chat input");
        return true;
    }
    private static void send(Minecraft mc,String text) {
        var widget=(EditBox)mc.screen.getFocused();
        for (char c:text.toCharArray()) mc.screen.charTyped(c,0);
        require(widget.getValue().equals(text),"Chat input changed");
        partner("SCREEN",mc.screen.getClass().getName());
        require(mc.screen.keyPressed(GLFW.GLFW_KEY_ENTER,0,0),"Chat submit was not handled");
    }
    private static boolean hint(Minecraft mc) throws Exception {
        for (Object owner:new Object[]{mc.gui,mc.gui.getChat()}) {
            for (var f:owner.getClass().getDeclaredFields()) {
                if (Modifier.isStatic(f.getModifiers())) continue;
                if (!List.class.isAssignableFrom(f.getType()) && !Component.class.isAssignableFrom(f.getType())) continue;
                f.setAccessible(true);
                Object value=f.get(owner);
                if (value instanceof Component c && c.getString().contains("does not support ChatImage V2")) return true;
                if (value instanceof List<?> list)
                    for(Object msg:list) if (msg instanceof GuiMessage line &&
                            line.content().getString().contains("does not support ChatImage V2")) return true;
            }
        }
        return false;
    }
    private static void snap(Minecraft mc,String name) {
        pending.incrementAndGet();
        Screenshot.takeScreenshot(mc.getMainRenderTarget(),img->{
            try (img) { img.writeToFile(OUT.resolve(name+".png")); }
            catch(Throwable err){failure=err;}finally{pending.decrementAndGet();}
        });
    }
    public static void tick() {
        if(closed)return;
        Minecraft mc=Minecraft.getInstance();
        try {
            if (failure!=null) throw new IllegalStateException(failure);
            if(Files.exists(OUT.resolve("stop"))){closed=true;mc.stop();return;}
            if(mc.player==null || mc.level==null || mc.player.tickCount<30 || mc.getOverlay()!=null)return;
            require(!mc.hasSingleplayerServer(),"Expected remote world");
            if(!world){world=true;snap(mc,"world-1");return;}
            if(FALLBACK) require(v2Packets==0,"V2 traffic without a provider");
            if(!FALLBACK&&!welcomed)return;
            var file=OUT.resolve("commands/"+command+".txt");
            if(!Files.isRegularFile(file))return;
            String[] parts=Files.readString(file).trim().split(" ");
            String action=parts[0];
            int n=Integer.parseInt(parts[1]), barrier=Integer.parseInt(parts[2]);
            age++;
            require(age<1700,"Observer action timed out");
            if(action.equals("STOP")){
                if(pending.get()>0)return;
                partner("STOP",Integer.toString(v2Packets));
                closed=true;acknowledge();mc.stop();return;
            }
            if (moving) { // wait for asynchronous upload, feedback or text
                if(action.equals("DRAFT")){
                    if(age<30 || !hint(mc))return;
                    require(mc.screen instanceof ChatScreen,"Editable draft screen was lost");
                    var box=(EditBox)mc.screen.getFocused();
                    require(box.getValue().equals(draft),"Draft contents changed");
                    mc.screen.charTyped('Z',0);
                    require(box.getValue().equals(draft+"Z"),"Draft not editable");
                    partner("DRAFT","retained/editable/no_attachment_channel");
                    snap(mc,"draft");
                } else if (action.equals("DENY")) {
                    if (!denied || !chatSent) return;
                    require(rejection,"unexpected denial");
                    Files.move(input,OUT.resolve("denied.bin"));
                    rejection=false;
                    chatSent=false;
                } else if (action.equals("TEXT") ? !textSent : !chatSent) return;
                moving=false;acknowledge();return;
            }
            if(action.equals("ARM")){
                if(!chat(mc))return;
                if(!FALLBACK)step(n);
                snap(mc,"armed-"+n);acknowledge();return;
            }
            if(action.equals("MOVE")){
                require(chatSent && input!=null,"Source moved before chat");
                Path saved=Files.createDirectories(OUT.resolve("moved")).resolve(n+".bin");
                Files.move(input,saved);
                event("SOURCE_MOVED","barrier",barrier,"original_missing",Files.notExists(input),"sha256",hash(saved));
                input=null;acknowledge();return;
            }
            if(action.equals("OPEN")){
                require(mc.screen instanceof ChatScreen, "Chat closed before preview");
                if(state==0){
                    stepNo=n;
                    target=FALLBACK?Files.readString(OUT.resolve("url.txt")):receivedRef;
                    require(target!=null && !ClientStorage.ContainImage(target),"Expected cold cache");
                    before=history();
                    directory=Files.createDirectories(OUT.resolve("frames/"+n));
                    event("PERMITTED","barrier",barrier);
                    x=0;y=0;hit=0;first=0;next=0;frames=0;state=1;
                    return;
                }
                if(state!=4 || pending.get()!=0)return;
                var copies=history().stream().filter(p->!before.contains(p)).toList();
                require(copies.size()==1,"Wrong number of cache objects");
                Path cache=Files.createDirectories(OUT.resolve("cache")).resolve(n+".bin");
                Files.copy(copies.get(0),cache);
                event("CACHE","ref",target,"sha256",hash(cache));
                event("PREVIEW_DONE","ref",target);
                state=0;acknowledge();return;
            }
            if (!chat(mc))return;
            if(action.equals("TEXT"))send(mc,"ci-"+RUN+"-"+ROLE);
            else if(action.equals("HTTP"))send(mc,"[[CICode,url="+Files.readString(OUT.resolve("url.txt"))+",name=Probe-1]]");
            else if(action.equals("DRAFT")){
                require(FALLBACK && v2Packets==0,"Unexpected local attempt");
                draft="[[CICode,url="+ImageAccess.fileUri(OUT.resolve("input/draft.png"))+",name=Private]]";
                send(mc,draft);
            } else if(action.equals("DENY")){
                rejection=true;
                input=OUT.resolve("input/denied.png");
                event("BEGIN","denied",true);
                send(mc,"K17DENY [[CICode,url="+ImageAccess.fileUri(input)+",name=Denied]]");
            } else if(action.equals("SEND")){
                step(n);input=OUT.resolve("input/"+n+(n==1?".png":".gif"));
                event("BEGIN","barrier",barrier);
                send(mc,"[[CICode,url="+ImageAccess.fileUri(input)+",name=Probe-"+n+"]]");
            } else throw new IllegalStateException("Unsupported command");
            moving=true;
        } catch(Throwable t){fail(mc,t);}
    }

    private static io.github.kituin.ChatImageCode.ChatImageCode at(Minecraft mc,int col,int row) {
        var style=mc.gui.getChat().getClickedComponentStyleAt(col,row);
        if(style==null)return null;
        var code=ChatImageStyle.resolveHover(style.getHoverEvent());
        return code!=null && target.equals(code.getUrl()) && ("Probe-"+stepNo).equals(code.getName()) ? code:null;
    }
    public static int pointer(boolean horizontal) {
        if(state==0 || state==2 || state==4)return 0;
        var mc=Minecraft.getInstance();
        if(x==0){
            for(int row=mc.screen.height-30;row>Math.max(0,mc.screen.height-155)&&x==0;row-=2)
                for(int col=3;col<Math.min(365,mc.screen.width);col+=2)if(at(mc,col,row)!=null){x=col;y=row;break;}
        }
        if(x!=0 && hit==0){hit=System.nanoTime();eventAt(hit,"HOVER","ref",target);partner("HIT",Long.toString(System.currentTimeMillis()));}
        return horizontal?x:y;
    }
    public static void render(){
        if(closed || state==0 || state==4 || pending.get()>0)return;
        Minecraft mc=Minecraft.getInstance();
        if(!(mc.screen instanceof ChatScreen) || x==0)return;
        try {
            long now=System.nanoTime();
            if (now<next)return;
            int count=stepNo==1?1:stepNo==2?4:16;
            String prefix=stepNo==1?"":stepNo==2?"gif-":"chunks-";
            if(state==2){
                capture(mc,prefix+"away",now,false);
                hit=0;state=3;next=now+250_000_000L;return;
            }
            var code=at(mc,x,y);
            if (code==null || hit==0 || code.getFrame().getId()==null)return;
            var cfg=ChatImageClient.CONFIG;
            width=code.getFrame().getWidth();height=code.getFrame().getHeight();
            if(width<=0 || height<=0)return;
            int sw=mc.screen.width,sh=mc.screen.height,bw=width+cfg.paddingLeft+cfg.paddingRight,bh=height+cfg.paddingTop+cfg.paddingBottom;
            var pos=DefaultTooltipPositioner.INSTANCE.positionTooltip(sw,sh,x,y,bw,bh);
            left=Math.max(6,Math.min(pos.x(),sw-bw-6))+cfg.paddingLeft;
            top=Math.max(6,Math.min(pos.y(),sh-bh-6))+cfg.paddingTop;
            if(state==3){capture(mc,prefix+"return",now,false);state=4;return;}
            if(first==0)first=now;
            capture(mc,count==1?"chart":prefix+String.format(Locale.ROOT,"%03d",frames),now,frames>0);
            frames++;next=now+65_000_000L;
            if(count==1 || now-first>(2L*count*300+1800)*1_000_000L){state=2;next=now+300_000_000L;}
        }catch(Throwable e){fail(mc,e);}
    }
    private static void capture(Minecraft mc,String name,long now,boolean crop){
        int gw=mc.getWindow().getGuiScaledWidth(),gh=mc.getWindow().getGuiScaledHeight();
        int px=state==2?0:x,py=state==2?0:y;
        long hover=hit;
        pending.incrementAndGet();
        Screenshot.takeScreenshot(mc.getMainRenderTarget(),screen->{
            try(screen){
                int sw=screen.getWidth(),sh=screen.getHeight();
                var file=directory.resolve(name+".png");
                if(crop){
                    int col=Math.round((float)left*sw/gw),row=Math.round((float)top*sh/gh);
                    int w=Math.round((float)(left+width)*sw/gw)-col,h=Math.round((float)(top+height)*sh/gh)-row;
                    try(NativeImage part=new NativeImage(w,h,false)){
                        screen.copyRect(part,col,row,0,0,w,h,false,false);
                        part.writeToFile(file);
                    }
                }else screen.writeToFile(file);
                String line=String.format(Locale.ROOT,"%s,%d,%d,%d,%d,%f,%d,%d,%d,%d,%d,%d,%d,%d%n",name,now,hover,sw,sh,
                        (double)mc.getWindow().getGuiScale(),left,top,width,height,gw,gh,px,py);
                Files.writeString(directory.resolve("frames.csv"),line,StandardOpenOption.CREATE,StandardOpenOption.APPEND);
            }catch(Throwable e){failure=e;}finally{pending.decrementAndGet();}
        });
    }
}

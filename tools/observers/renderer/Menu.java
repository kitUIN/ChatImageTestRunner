package chatimage.tests;

import java.lang.reflect.Field;
import java.nio.file.Files;
import java.nio.file.StandardOpenOption;
import java.util.*;
import net.fabricmc.loader.api.FabricLoader;
import net.minecraft.client.MinecraftClient;
import net.minecraft.client.gui.screen.Screen;
import net.minecraft.client.gui.screen.TitleScreen;
import net.minecraft.client.gui.widget.ClickableWidget;
import net.minecraft.client.gui.widget.TextFieldWidget;

/** Observe and click actual widgets. Configuration APIs are never invoked by the test. */
public final class Menu {
    static int phase,wait;
    static Screen parent,settings,title;
    static final List<String> actions=new ArrayList<>();
    static Object field(Object source,String key) throws Exception{
        Field f=source.getClass().getDeclaredField(key);f.setAccessible(true);return f.get(source);
    }
    static void click(Screen screen,ClickableWidget target,double ratio){
        if(!target.active||!target.visible)throw new IllegalStateException("inactive widget");
        double x=target.getX()+target.getWidth()*ratio,y=target.getY()+target.getHeight()/2.;
        if(!screen.mouseClicked(x,y,0))throw new IllegalStateException("screen ignored click");
        screen.mouseReleased(x,y,0);
    }
    static ClickableWidget labelled(Screen screen,String prefix){
        return screen.children().stream().filter(w->w instanceof ClickableWidget).map(w->(ClickableWidget)w)
          .filter(w->w.getMessage().getString().startsWith(prefix)).findFirst().orElseThrow();
    }
    static String selected() throws Exception{
        Object entry=parent.getClass().getMethod("getSelectedEntry").invoke(parent);
        if(entry==null) return "";
        Object mod=entry.getClass().getMethod("getMod").invoke(entry);
        return (String)Class.forName("com.terraformersmc.modmenu.util.mod.Mod").getMethod("getId").invoke(mod);
    }
    static void search(String query) throws Exception{
        var box=(TextFieldWidget)field(parent,"searchBox");
        click(parent,box,.33);
        if(parent.getFocused()!=box)throw new IllegalStateException("search did not take focus");
        for(char c:query.toCharArray()) parent.charTyped(c,0);
        if(!box.getText().equals(query))throw new IllegalStateException("search text differs");
    }
    static boolean tick(MinecraftClient mc) throws Exception{
        if(phase==99)return false;
        var loader=FabricLoader.getInstance();
        var group=System.getenv("MATRIX_MENU_GROUP");
        boolean product=loader.isModLoaded("chatimage");
        boolean partner=loader.isModLoaded("modmenu");
        if(!partner || System.getenv("MATRIX_MENU_RESTART").equals("true")){
            phase=99;return false;
        }
        if(mc.getOverlay()!=null||mc.currentScreen==null)return true;
        Screen current=mc.currentScreen;
        if(phase==0&&!(current instanceof TitleScreen))return true;
        if(++wait<(phase==0?60:14))return true;
        wait=0;
        switch(phase){
            case 0 -> {
                title=current;
                ChatProbe.snap(mc,"menu-title");
                click(current,labelled(current,"Mods"),.5);
                actions.add("mods");phase=1;
            }
            case 1 -> {
                if(!current.getClass().getName().equals("com.terraformersmc.modmenu.gui.ModsScreen"))
                    throw new IllegalStateException("wrong menu");
                parent=current;
                search(product?"chatimage":"modmenu");
                actions.add("search");phase=2;
            }
            case 2 -> {
                String key=product?"chatimage":"modmenu";
                if(!selected().equals(key)){
                    var list=(ClickableWidget)field(parent,"modList");
                    if(!current.mouseClicked(list.getX()+list.getWidth()/2.,list.getY()+14,0))
                        throw new IllegalStateException("mod row did not accept selection");
                    current.mouseReleased(list.getX()+list.getWidth()/2.,list.getY()+14,0);
                }
                phase=3;
            }
            case 3 -> {
                if(!selected().equals(product?"chatimage":"modmenu"))throw new IllegalStateException("wrong selected mod");
                ChatProbe.snap(mc,"menu-entry");
                actions.add("selected:"+selected());
                if(product){
                    if(!Boolean.TRUE.equals(parent.getClass().getMethod("getModHasConfigScreen",String.class).invoke(parent,"chatimage")))
                        throw new IllegalStateException("missing integration");
                    click(current,(ClickableWidget)field(parent,"configureButton"),.5);
                    actions.add("configure");phase=4;
                }else phase=8;
            }
            case 4 -> {
                if(!current.getClass().getName().equals("io.github.kituin.chatimage.gui.ConfigScreen"))
                    throw new IllegalStateException("unexpected configuration screen");
                settings=current;
                ChatProbe.snap(mc,"menu-chatimage");
                click(current,labelled(current,"Image size setting"),.5);
                actions.add("size");phase=5;
            }
            case 5 -> {
                if(!current.getClass().getName().equals("io.github.kituin.chatimage.gui.LimitPaddingScreen"))
                    throw new IllegalStateException("unexpected size screen");
                var slider=labelled(current,"Horizontal Length Limit");
                actions.add("before:"+slider.getMessage().getString());
                click(current,slider,.27);
                phase=6;
            }
            case 6 -> {
                actions.add("after:"+labelled(current,"Horizontal Length Limit").getMessage().getString());
                ChatProbe.snap(mc,"menu-width");
                click(current,labelled(current,"Back"),.5);phase=7;
            }
            case 7 -> {
                if(current!=settings)throw new IllegalStateException("configuration opened twice or parent lost");
                click(current,labelled(current,"Back"),.5);actions.add("back");phase=8;
            }
            case 8 -> {
                if(current!=parent)throw new IllegalStateException("original mod list lost");
                ChatProbe.snap(mc,"menu-return");
                var box=(TextFieldWidget)field(current,"searchBox");
                click(current,box,.5);
                for(int i=0;i<16;i++)current.keyPressed(259,0,0);
                search(product?"modmenu":"minecraft");
                actions.add("search-again");phase=9;
            }
            case 9 -> {
                if(!selected().equals(product?"modmenu":"minecraft")){
                    var list=(ClickableWidget)field(parent,"modList");
                    current.mouseClicked(list.getX()+list.getWidth()/2.,list.getY()+14,0);
                    current.mouseReleased(list.getX()+list.getWidth()/2.,list.getY()+14,0);
                }
                phase=10;
            }
            case 10 -> {
                if(!selected().equals(product?"modmenu":"minecraft"))throw new IllegalStateException("other menu item unavailable");
                actions.add("second:"+selected());
                ChatProbe.snap(mc,"menu-other");
                current.close();phase=11;
            }
            case 11 -> {
                if(!(current instanceof TitleScreen))throw new IllegalStateException("title not restored");
                actions.add("title");
                Files.writeString(ChatProbe.out.resolve("menu.json"),ChatProbe.G.toJson(Map.of("group",group,"actions",actions)),
                                  StandardOpenOption.CREATE_NEW);
                phase=99;
            }
            default -> throw new IllegalStateException();
        }
        return true;
    }
}

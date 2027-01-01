"""Version differences for UI controls and loading an existing integrated world."""
import re
from pathlib import Path


def attach(n,source,inc,tokens):
    yarn,old,modern=n<=25,n==31,26<=n<=30 or n>=56
    common=yarn or modern
    tokens["SETTINGS_CHILDREN"] = tokens["SCREEN"] + ".children()"
    if n == 6:
        # Fabric 1.19.3 installs a single GridWidget on both pages, not its individual controls.
        tokens["SETTINGS_CHILDREN"] = "settingsGrid(mc.currentScreen).children()"
        inc += """
    private static net.minecraft.client.gui.widget.GridWidget settingsGrid(net.minecraft.client.gui.screen.Screen screen) {
        net.minecraft.client.gui.widget.GridWidget grid = null;
        for (Object child : screen.children()) {
            if (!(child instanceof net.minecraft.client.gui.widget.GridWidget)) continue;
            if (grid != null) throw new IllegalStateException("Multiple settings grids");
            grid = (net.minecraft.client.gui.widget.GridWidget)child;
        }
        if (grid == null) throw new IllegalStateException("Missing settings grid");
        return grid;
    }
"""
    bind = "configKey=io.github.kituin.chatimage.KeyBindings.gatherManaKeyMapping;"
    if common:
        field = "configKeyBinding" if n<=30 else "configKey"
        bind = f'''Field binding = io.github.kituin.chatimage.client.ChatImageClient.class.getDeclaredField("{field}");
            binding.setAccessible(true);
            configKey=(@KEYTYPE@)binding.get(null);'''
    key = "KeyBinding" if yarn else "net.minecraft.client.settings.KeyBinding" if old else "net.minecraft.client.KeyMapping"
    press = ("KeyBinding.onKeyPressed(InputUtil.fromTranslationKey(configKey.getBoundKeyTranslationKey()));" if yarn else
             key+".click(com.mojang.blaze3d.platform.InputConstants.getKey(configKey.saveString()));")
    if not common:
        press = key+".click(configKey.getKey());"
        if n<=42:
            event = "KeyInputEvent" if n<=34 else "Key"
            press+=f"net.minecraftforge.common.MinecraftForge.EVENT_BUS.post(new net.minecraftforge.client.event.InputEvent.{event}(configKey.getKey().getValue(),0,1,0));"
        else:
            press+="net.neoforged.neoforge.common.NeoForge.EVENT_BUS.post(new net.neoforged.neoforge.client.event.InputEvent.Key(configKey.getKey().getValue(),0,1,0));"
    if n >= 44 and not modern:
        press = press.replace("configKey.getKey()", "com.mojang.blaze3d.platform.InputConstants.getKey(configKey.saveString())")
    control = """if (!@SCREEN@.mouseClicked(x,y,0)) throw new IllegalStateException("Missed slider");
                @SCREEN@.mouseReleased(x,y,0);"""
    if modern or n in (24,25):
        click = ("new net.minecraft.client.gui.Click(x,y,new net.minecraft.client.input.MouseInput(0,0))" if yarn else
                 "new net.minecraft.client.input.MouseButtonEvent(x,y,new net.minecraft.client.input.MouseButtonInfo("
                 "com.mojang.blaze3d.platform.InputConstants.MOUSE_BUTTON_LEFT,0))")
        control = f"""if (!@SCREEN@.mouseClicked({click},false)) throw new IllegalStateException("Missed slider");
                @SCREEN@.mouseReleased({click});"""
    control=control.replace("@SCREEN@",tokens["SCREEN"])
    coords = "slider.x","slider.y"
    if n in range(6,31) or n>=38:
        coords = "slider.getX()","slider.getY()"
    if common:
        prefix='if(!started||mc.player==null'
        disconnect="mc.world.disconnect();mc.disconnect();" if n==14 else re.search(r'ended=true;(mc\.(?:world|level)\.disconnect.+?;)mc\.(?:stop|scheduleStop)\(\);return;',source).group(1)
        source=source.replace('static final String world=', 'static String world=')
        source=source.replace('out.resolve("world.json")','out.resolve(worldProof()+".json")').replace('snap(mc,"world");wire(mc);','snap(mc,worldProof());wire(mc);')
    else:
        prefix='if (!launched || mc.player == null'
        disconnect="mc.level.disconnect();" + ("mc.clearLevel();" if n<=41 else "mc.disconnect();")
        source=source.replace('static final String WORLD =', 'static String WORLD =')
        source=source.replace('save("world", world);','save(worldProof(), world);').replace('snap(mc, "world");','snap(mc, worldProof());')
    if source.count(prefix)!=1: raise ValueError("Unknown world readiness gate")
    source=source.replace(prefix,'if (transition(mc)) return;\n            '+prefix)
    if yarn:
        if n<=2: reopen="mc.startIntegratedServer(world);"
        elif n<=9: reopen="mc.createIntegratedServerLoader().start(new TitleScreen(),world);"
        elif n==10:
            # 1.20.2 runs with its own intermediary API. Choose its exact Screen,String overload at runtime.
            reopen="""Object loader=mc.createIntegratedServerLoader();
            java.lang.reflect.Method load = null;
            for (java.lang.reflect.Method m : loader.getClass().getDeclaredMethods()) {
                Class<?>[] params = m.getParameterTypes();
                if (params.length==2 && params[0]==net.minecraft.client.gui.screen.Screen.class &&
                    params[1]==String.class && java.lang.reflect.Modifier.isPublic(m.getModifiers())) {
                    if (load!=null) throw new IllegalStateException("Ambiguous world open path");
                    load=m;
                }
            }
            if (load==null) throw new IllegalStateException("No exact world loader");
            load.invoke(loader,new TitleScreen(),world);"""
        else: reopen="mc.createIntegratedServerLoader().start(world, () -> {throw new IllegalStateException(\"World reopening failed\");});"
    else:
        if n<=34 and not modern: reopen="mc.loadLevel(WORLD);"
        elif n<=44 and not modern: reopen="mc.createWorldOpenFlows().loadLevel(new TitleScreen(),WORLD);"
        else:
            method="checkForBackupAndLoad" if n==46 else "openWorld"
            reopen=f'mc.createWorldOpenFlows().{method}({"world" if modern else "WORLD"}, () -> {{throw new IllegalStateException("World reopening failed");}});'
    if n == 38:
        hook = "if (!opening) return false;"
        if inc.count(hook) != 1:
            raise ValueError("Missing V38 world transition")
        inc = inc.replace(hook, "if (!opening) return observeReopen(mc);")
        inc += (Path(__file__).parent / "observers/extra/V38Reopen.inc").read_text(encoding="utf8")
        reopen = 'event("REOPEN_BEGIN", WORLD); ' + reopen + ' event("REOPEN_RETURN", WORLD);'
    tokens.update(KEYTYPE=key,BIND=bind.replace("@KEYTYPE@",key),KEYNAME="getBoundKeyTranslationKey" if yarn else "saveString",
                  PRESS=press,CONSUME="wasPressed" if yarn else "consumeClick",SLIDERX=coords[0],SLIDERY=coords[1],
                  SLIDECONTROL=control,WORLDNAME="world" if common else "WORLD",DISCONNECT=disconnect,
                  CONNECTION="mc.getNetworkHandler()" if yarn else "mc.getConnection()",REOPEN=reopen)
    inc=inc.replace('if ("flags".equals(op)) {','''if ("settings".equals(op)) { settingsStep(mc); return true; }
        if ("world".equals(op)) { worldStep(mc); return true; }
        if ("flags".equals(op)) {''')
    return source,inc

package chatimage.tests;

import java.util.Map;
import java.util.Optional;
import net.fabricmc.loader.api.FabricLoader;
import net.minecraft.client.MinecraftClient;
import org.lwjgl.opengl.GL11;

/** Inspect the renderer on the actual game thread after the player's world has loaded. */
public final class Backend {
    public static void set(boolean enabled, MinecraftClient mc) throws Exception {
        Class<?> iris=Class.forName("net.irisshaders.iris.Iris");
        Object config=iris.getMethod("getIrisConfig").invoke(null);
        config.getClass().getMethod("setShaderPackName",String.class).invoke(config,"NeutralV25.zip");
        iris.getMethod("toggleShaders",MinecraftClient.class,boolean.class).invoke(null,mc,enabled);
    }
    public static void record(Map<String,Object> result, MinecraftClient mc) throws Exception {
        var loader=FabricLoader.getInstance();
        result.put("renderer",GL11.glGetString(GL11.GL_RENDERER));
        result.put("scale",mc.getWindow().getScaleFactor());
        result.put("worldSeed",mc.getServer().getOverworld().getSeed());
        boolean sodium=loader.isModLoaded("sodium");
        boolean iris=loader.isModLoaded("iris");
        result.put("sodium",sodium);
        result.put("iris",iris);
        if(sodium) {
            Class<?> backend=Class.forName("net.caffeinemc.mods.sodium.client.render.SodiumWorldRenderer");
            Object active=backend.getMethod("instance").invoke(null);
            if(!backend.isInstance(active))throw new IllegalStateException("Sodium backend inactive");
            result.put("backend",active.getClass().getName());
        }
        if(iris) {
            Class<?> api=Class.forName("net.irisshaders.iris.api.v0.IrisApi");
            Class<?> plugin=Class.forName("net.irisshaders.iris.Iris");
            result.put("active",api.getMethod("isShaderPackInUse").invoke(api.getMethod("getInstance").invoke(null)));
            result.put("pack",String.valueOf(plugin.getMethod("getCurrentPackName").invoke(null)));
            result.put("fallback",plugin.getMethod("isFallback").invoke(null));
            result.put("error",((Optional<?>)plugin.getMethod("getStoredError").invoke(null)).isPresent());
        }
    }
}

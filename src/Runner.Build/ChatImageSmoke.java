package chatimage.tests;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import net.minecraft.client.Minecraft;
import net.minecraft.client.Screenshot;
import net.minecraft.client.gui.screens.TitleScreen;
import net.minecraftforge.event.TickEvent;
import net.minecraftforge.eventbus.api.SubscribeEvent;

// Boot-only subscriber for releases predating the configuration API used by the chat tests.
// ChatImageTest verifies the run directory and the loaded release before registering this class.
public final class ChatImageSmoke {
    private static final String ID = System.getProperty("chatimage.test.run");
    private static final Path OUTPUT = Path.of(System.getenv("CHATIMAGE_EVIDENCE"));
    private static boolean rendered, closed;
    private static int ticks;
    private static long titleStart;

    @SubscribeEvent
    public static void tick(TickEvent.ClientTickEvent event) {
        if (closed || event.phase != TickEvent.Phase.END) return;
        Minecraft mc = Minecraft.getInstance();
        boolean failed = !"smoke-boot".equals(System.getenv("CHATIMAGE_ROLE"))
                || ++ticks > 2400 || Files.exists(OUTPUT.resolve("stop"));
        if (!failed && !(rendered && mc.screen instanceof TitleScreen && mc.getOverlay() == null)) return;
        closed = true;
        System.out.println("CHATIMAGE_TEST " + ID + (failed ? " failed" : " complete"));
        mc.stop();
    }

    @SubscribeEvent
    public static void render(TickEvent.RenderTickEvent event) {
        if (closed || rendered || event.phase != TickEvent.Phase.END) return;
        Minecraft mc = Minecraft.getInstance();
        if (!(mc.screen instanceof TitleScreen) || mc.getOverlay() != null) {
            titleStart = 0;
            return;
        }
        long now = System.nanoTime();
        if (titleStart == 0) titleStart = now;
        if (now - titleStart < 2_100_000_000L) return;
        try (var image = Screenshot.takeScreenshot(mc.getMainRenderTarget())) {
            image.writeToFile(OUTPUT.resolve("boot.png"));
        } catch (IOException failure) {
            throw new IllegalStateException(failure);
        }
        rendered = true;
        System.out.println("CHATIMAGE_BOOT " + ID + " rendered");
    }
}

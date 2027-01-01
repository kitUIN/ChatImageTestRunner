package chatimage.tests;

import java.nio.file.Path;
import net.minecraft.class_310;
import net.minecraft.class_412;
import net.minecraft.class_442;
import net.minecraft.class_642;

/**
 * Fabric intermediary names for 1.16.5 only. When the isolated legacy client
 * settles on the title screen without starting its requested local game, use
 * the same game-owned ConnectScreen that the existing R01 observer uses.
 */
final class FirstJoin {
    private static boolean handled;
    private static int titleTicks;
    private static final String PRODUCT = "d81e729f0d7499faebda64f4c92a8905ac962e396f29a068c323c718b38e8cde";

    static void tick(class_310 mc, int command, boolean left) {
        if (handled) return;
        // Never retry a connection. Also do not interfere with R01, RAW or server-restart actions.
        if (command != 1 || left || mc.field_1687 != null || mc.field_1724 != null ||
                mc.method_1562() != null || mc.field_1755 instanceof class_412) {
            handled = true;
            return;
        }
        if (mc.method_18506() != null || !(mc.field_1755 instanceof class_442)) {
            titleTicks = 0;
            return;
        }
        if (++titleTicks < 12) return;
        handled = true;
        String role = System.getenv("CHATIMAGE_ROLE");
        String run = System.getProperty("chatimage.test.run", "");
        String output = System.getenv("CHATIMAGE_EVIDENCE");
        String lease = System.getenv("CHATIMAGE_LEASE");
        String host = System.getenv("CHATIMAGE_JOIN");
        if (!("network-A".equals(role) || "network-B".equals(role)) ||
                !"local".equals(System.getenv("CHATIMAGE_NODE")) ||
                !PRODUCT.equals(System.getenv("CHATIMAGE_EXPECTED_SHA256")) ||
                lease == null || !lease.matches("[0-9a-f]{32}") ||
                !run.matches("[0-9]{8}-[0-9]{6}-[0-9a-f]{8}") || output == null ||
                !run.equals(Path.of(output).getFileName().toString()) ||
                host == null || !host.matches("127\\.0\\.0\\.1:[1-9][0-9]{0,4}") ||
                Integer.parseInt(host.substring(10)) > 65535 || mc.method_1496()) {
            throw new IllegalStateException("V01 test client requires the current isolated loopback session");
        }
        System.out.println("CI_V01_LOCAL_JOIN " + role);
        mc.method_1507(new class_412(mc.field_1755, mc, new class_642("ChatImage", host, false)));
    }
}

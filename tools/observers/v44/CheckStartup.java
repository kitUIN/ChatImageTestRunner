import java.nio.file.Files;
import java.nio.file.Path;

/** Regression check on the actual observer, without a client or server. */
public final class CheckStartup {
    public static void main(String[] args) throws Exception {
        var network = Class.forName("chatimage.tests.ChatImageNetwork");
        var initial = network.getDeclaredField("firstConnect");
        var command = network.getDeclaredField("command");
        var acknowledge = network.getDeclaredMethod("acknowledge");
        initial.setAccessible(true);
        command.setAccessible(true);
        acknowledge.setAccessible(true);
        if (initial.getBoolean(null) || command.getInt(null) != 1) {
            throw new AssertionError("Manual startup fallback unavailable");
        }
        boolean fixed = args[0].equals("fixed");
        var output = Path.of(System.getenv("CHATIMAGE_EVIDENCE"), "acks");
        for (int i = 1; i <= 15; i++) {
            acknowledge.invoke(null);
            if (command.getInt(null) != i + 1 || !Files.readString(output.resolve(i + ".txt")).equals("ok\n")) {
                throw new AssertionError("ACK changed");
            }
            if (initial.getBoolean(null) != fixed) {
                throw new AssertionError("Unexpected startup state after Quick Play");
            }
        }
        initial.setBoolean(null, true);
        acknowledge.invoke(null);
        if (!initial.getBoolean(null)) throw new AssertionError("Manual startup state reset");
        System.out.println(args[0] + " Quick Play, 15 command acknowledgements and manual startup state OK");
    }
}

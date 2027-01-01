package chatimage.tests;

import net.minecraft.class_310;

/** Test-only order barrier for legacy Fabric clients that call ConnectScreen from the game constructor. */
public final class JoinBarrier {
    private static Thread connector;
    private static Object screen;
    private static boolean finished;
    private static boolean started;
    private static boolean localContext(String address, int port) {
        String run=System.getProperty("chatimage.test.run","");
        String lease=System.getenv("CHATIMAGE_LEASE");
        String role=System.getenv("CHATIMAGE_ROLE");
        String pinned=System.getenv("CHATIMAGE_EXPECTED_SHA256");
        return run.matches("[0-9]{8}-[0-9]{6}-[a-f0-9]{8}") && lease!=null && lease.matches("[0-9a-f]{32}") &&
                ("network-A".equals(role) || "network-B".equals(role)) && "local".equals(System.getenv("CHATIMAGE_NODE")) &&
                ("2ca489b9fa56f54aba71884e531fa11c56370f26e6ce8a4a48658b726ecb7ac0".equals(pinned) ||
                 "d857f6b3c4c7712e7f2c74de4193eab68feac88e5750327a1d9562e7cd0fc17a".equals(pinned)) &&
                "127.0.0.1".equals(address) && port>0 && port<=65535 &&
                (address+":"+port).equals(System.getenv("CHATIMAGE_JOIN"));
    }
    public static synchronized void schedule(Thread original, Object owner, String address, int port) {
        if (!localContext(address,port) || owner==null || connector!=null || original.getState()!=Thread.State.NEW)
            throw new IllegalStateException("Invalid or duplicate local test connection");
        if (started) {
            original.start(); // Rejoin after R01/R03/R05. The initial reload was already verified.
            return;
        }
        connector=original;
        screen=owner;
        System.out.println("CI_JOIN_WAIT initial-resource-reload");
    }
    public static synchronized void complete() {
        finished=true;
    }
    public static synchronized void rendered(class_310 client) {
        if (connector==null || !finished || client.method_18506()!=null) return;
        if (client.field_1755!=screen) throw new IllegalStateException("Initial connection screen changed before reload completed");
        Thread initial=connector;
        connector=null;
        screen=null;
        started=true;
        System.out.println("CI_JOIN_READY initial-resource-reload overlay-cleared");
        initial.start();
    }
}

package chatimage.tests;
import java.net.InetAddress;
import java.util.UUID;
import java.nio.charset.StandardCharsets;

public final class VerifyV01Chat {
    static void check(boolean valid) { if (!valid) throw new AssertionError(); }
    static UUID id(String name) {
        return UUID.nameUUIDFromBytes(("OfflinePlayer:"+name).getBytes(StandardCharsets.UTF_8));
    }
    static void reject(Runnable test) {
        try { test.run(); throw new AssertionError("unexpected endpoint accepted"); }
        catch(IllegalStateException expected) { }
    }
    public static void main(String... args) throws Exception {
        int port=Integer.parseInt(args[1]);
        String prefix=args[2];
        String actor=prefix+System.getenv("CHATIMAGE_ROLE").substring(8);
        LocalChat test;
        try {
            test=LocalChat.install("name".equals(args[0])?"stranger":actor,!"real".equals(args[0]),
                    "external".equals(args[0])?"192.0.2.1":"127.0.0.1",port);
        } catch(IllegalStateException expected) {
            if ("ok".equals(args[0])) throw expected;
            return;
        }
        check("ok".equals(args[0]) && !test.chatAllowed() && !test.serversAllowed() && !test.realmsAllowed());
        InetAddress peer=InetAddress.getByAddress(new byte[]{127,0,0,1});
        InetAddress other=InetAddress.getByAddress(new byte[]{127,0,0,2});
        InetAddress remote=InetAddress.getByAddress(new byte[]{(byte)192,0,2,1});
        reject(()->LocalChat.connecting(remote,port));
        reject(()->LocalChat.connecting(other,port));
        reject(()->LocalChat.connecting(peer,port+1));
        check(!test.chatAllowed() && test.isBlockedPlayer(id(prefix+"B")));
        LocalChat.connecting(peer,port);
        for (int n=0;n<2;n++) {
            check(test.chatAllowed() && !test.serversAllowed() && !test.realmsAllowed());
            check(!test.isBlockedPlayer(id(prefix+"A")) && !test.isBlockedPlayer(id(prefix+"B")));
            check(!test.isBlockedPlayer(new UUID(0,0)) && test.isBlockedPlayer(id("stranger")));
            check(test.isBlockedPlayer(id(prefix+"C")) && test.isBlockedPlayer(null));
            reject(()->LocalChat.connecting(remote,port));
            reject(()->LocalChat.connecting(other,port));
            reject(()->LocalChat.connecting(peer,port+1));
            LocalChat.connecting(peer,port);
        }
    }
}

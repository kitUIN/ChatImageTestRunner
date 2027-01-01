package chatimage.tests;

import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.mojang.authlib.minecraft.SocialInteractionsService;
import java.io.IOException;
import java.net.InetAddress;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;

/**
 * Two-person offline test double for the local 1.16.5 observer. Does not read
 * launcher profiles, contact a service, or change any account or game settings.
 */
public final class LocalChat implements SocialInteractionsService {
    private static final String RELEASE="d81e729f0d7499faebda64f4c92a8905ac962e396f29a068c323c718b38e8cde";
    private static volatile LocalChat bound;
    private final int port;
    private final Set<UUID> players;
    private volatile boolean local;
    private static void require(boolean valid) {
        if (!valid) throw new IllegalStateException("V01 local social test requires a matching disposable loopback session");
    }
    private static UUID player(String name) {
        return UUID.nameUUIDFromBytes(("OfflinePlayer:"+name).getBytes(StandardCharsets.UTF_8));
    }
    private LocalChat(int port,String prefix) {
        this.port=port;
        this.players=Set.of(player(prefix+"A"),player(prefix+"B"));
    }
    private static String read(Path path) throws IOException {
        require(Files.isRegularFile(path,LinkOption.NOFOLLOW_LINKS) && path.toRealPath().equals(path) &&
                Files.size(path)>0 && Files.size(path)<65536);
        return Files.readString(path);
    }
    private static boolean is(JsonObject o,String field,String value) {
        return o.has(field) && value!=null && value.equals(o.get(field).getAsString());
    }
    public static synchronized LocalChat install(String name,boolean disposable,String server,int port) throws IOException {
        String run=System.getProperty("chatimage.test.run","");
        String role=System.getenv("CHATIMAGE_ROLE"), lease=System.getenv("CHATIMAGE_LEASE");
        require(bound==null && disposable && "127.0.0.1".equals(server) && port>0 && port<=65535 &&
                ("127.0.0.1:"+port).equals(System.getenv("CHATIMAGE_JOIN")) &&
                RELEASE.equals(System.getenv("CHATIMAGE_EXPECTED_SHA256")) &&
                ("network-A".equals(role) || "network-B".equals(role)) &&
                "local".equals(System.getenv("CHATIMAGE_NODE")) && lease!=null && lease.matches("[a-f0-9]{32}") &&
                run.matches("[0-9]{8}-[0-9]{6}-[a-f0-9]{8}"));
        String id=role.substring(8);
        Path game=Path.of("").toRealPath();
        Path root=game.getParent().getParent().getParent().getParent();
        require(game.equals(root.resolve("client-runs").resolve(run).resolve(id).resolve("run")) &&
                game.equals(Path.of(System.getProperty("user.home")).toRealPath()) &&
                root.resolve("signals").resolve(id).resolve(run).equals(Path.of(System.getenv("CHATIMAGE_EVIDENCE")).toRealPath()));
        String challenge=read(root.resolve("local-permission"));
        require(challenge.matches("[0-9a-f]{32}"));
        JsonObject s=new JsonParser().parse(read(root.resolve("s").resolve(run).resolve("session.json"))).getAsJsonObject();
        JsonObject b=s.getAsJsonObject("matrix_binding"), locations=s.getAsJsonObject("roles");
        require(is(b,"challenge",challenge) && is(s,"lease_id",lease) && is(s,"session_id",run) &&
                is(s,"runtime_mc","1.16.5") && is(s,"branch","Fabric") && is(s,"loader_version","0.20.1") &&
                is(s,"world",System.getenv("CHATIMAGE_WORLD")) && is(s,"jar_sha256",RELEASE) &&
                is(s,"authentication","offline") && is(s,"placement","local") && is(s,"connection","loopback") &&
                is(s,"through",System.getenv("CHATIMAGE_SUITE")) && s.get("port").getAsInt()==port &&
                is(locations,"A","local") && is(locations,"B","local") && is(locations,"server","local"));
        String item=b.get("id").getAsString();
        boolean plugin="P01.K16.V01".equals(item);
        require(plugin || item.matches("V01\\.(network-full|R0[2-7])\\.V01"));
        String prefix=plugin ? "CIFP01" : "ChatImage";
        require((prefix+id).equals(name) && (prefix+("A".equals(id)?"B":"A")).equals(System.getenv("CHATIMAGE_PEER")));
        bound=new LocalChat(port,prefix);
        System.out.println("CI_V01_TEST_SOCIAL local-only "+role);
        return bound;
    }
    // Called before the Minecraft transport opens any connection, including a rejoin.
    public static void connecting(InetAddress address,int port) {
        LocalChat test=bound;
        require(test!=null && address!=null && "127.0.0.1".equals(address.getHostAddress()) && port==test.port);
        test.local=true;
    }
    @Override public boolean serversAllowed() { return false; }
    @Override public boolean realmsAllowed() { return false; }
    @Override public boolean chatAllowed() { return local; }
    @Override public boolean isBlockedPlayer(UUID candidate) {
        return !local || candidate==null || (!players.contains(candidate) && !new UUID(0,0).equals(candidate));
    }
}

package chatimage.tests;

import com.google.gson.Gson;
import io.github.kituin.ChatImageCode.protocol.Frame;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import io.netty.channel.ChannelDuplexHandler;
import io.netty.channel.ChannelHandlerContext;
import io.netty.channel.ChannelPromise;
import net.minecraft.client.multiplayer.ClientPacketListener;
import net.minecraft.network.protocol.common.ClientboundCustomPayloadPacket;
import net.minecraft.network.protocol.game.ClientboundPlayerChatPacket;
import net.minecraft.network.protocol.game.ServerboundChatPacket;
import net.minecraft.network.protocol.game.ServerboundCommandSuggestionPacket;
import net.minecraft.network.protocol.common.ServerboundCustomPayloadPacket;

import java.io.BufferedWriter;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.HexFormat;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.UUID;
import java.util.regex.Pattern;

import static io.github.kituin.ChatImageCode.protocol.Frame.*;

/** Observes the actual play connection in the isolated client, before Forge consumes each payload. */
public final class ChatImageWire extends ChannelDuplexHandler {
    static final String ROLE = System.getenv("CHATIMAGE_ROLE").substring("network-".length());
    static final String RUN = System.getProperty("chatimage.test.run");
    static final Path OUT = Path.of(System.getenv("CHATIMAGE_EVIDENCE"));
    private static final String WORLD = System.getenv("CHATIMAGE_WORLD");
    private static final boolean RECONNECT = "R01".equals(System.getenv("CHATIMAGE_SUITE"));
    private static final Pattern REF = Pattern.compile("ci://[a-f0-9]{32}\\.(?:png|gif)\\b");
    private static final Gson JSON = new Gson();
    private static BufferedWriter trace;
    private static int step, sequence, generation = 1;
    static volatile boolean rejection, denied, acceptedLocal, attempted;
    static volatile String rejectedRef;
    static volatile int v2Packets;
    private static int rejectedSequence;
    static synchronized void partner(String kind, String body) {
        try {
            Files.writeString(OUT.resolve("partner.jsonl"), JSON.toJson(Map.of(
                "event", kind, "value", body, "time", System.nanoTime())) + "\n", StandardOpenOption.CREATE, StandardOpenOption.APPEND);
        } catch (IOException e) { throw new UncheckedIOException(e); }
    }
    static int currentGeneration() { return generation; }
    static volatile String receivedRef;
    static volatile boolean welcomed, textReceived, textSent, chatSent, disconnected;

    private final UUID player;
    private final ClientPacketListener listener;
    private final int connection;
    private boolean cut;
    private static volatile int interruptBarrier, resumeBarrier;
    private static volatile String interruptedId;
    private static volatile Runnable lateDelivery;

    private ChatImageWire(ClientPacketListener login) {
        player = net.minecraft.client.Minecraft.getInstance().player.getGameProfile().getId();
        listener = login;
        connection = generation;
    }

    static void install() throws IOException {
        trace = Files.newBufferedWriter(OUT.resolve("events.jsonl"), StandardOpenOption.CREATE_NEW);
        event("LOADED", "node", System.getenv("CHATIMAGE_NODE"), "lease_id", System.getenv("CHATIMAGE_LEASE"),
                "jar_sha256", System.getenv("CHATIMAGE_EXPECTED_SHA256"),
                "runtime_mc", net.minecraft.SharedConstants.getCurrentVersion().name());
        // The mod starts HELLO from ClientTickEvent.END after LoggingIn.
    }

    public static synchronized void joined(ClientPacketListener login) {
        if (resumeBarrier > 0) generation++;
        var observer = new ChatImageWire(login);
        String id = identifier(observer.player);
        if (resumeBarrier > 0) {
            event("JOINED", "player", id, "world", WORLD, "barrier", resumeBarrier);
            resumeBarrier = 0;
        } else {
            event("JOINED", "player", id, "world", WORLD);
        }
        io.netty.channel.Channel channel;
        try {
            var field=net.minecraft.network.Connection.class.getDeclaredField("field_11651");
            field.setAccessible(true);
            channel=(io.netty.channel.Channel)field.get(login.getConnection());
        } catch(ReflectiveOperationException e) {throw new RuntimeException(e);}
        if(!(channel.remoteAddress() instanceof java.net.InetSocketAddress peer) || !peer.getAddress().isLoopbackAddress()) throw new IllegalStateException("expected loopback");
        channel.pipeline().addBefore("packet_handler", "chatimage_test", observer);
        System.out.println("CI_V50_OBSERVER "+ROLE+" "+generation+" "+channel.pipeline().names());
    }

    static synchronized void step(int number) {
        if (number <= step) throw new IllegalStateException("Unexpected step " + number);
        step = number;
        chatSent = false;
        receivedRef = null;
    }

    static synchronized void event(String kind, Object... fields) {
        eventAt(System.nanoTime(), kind, fields);
    }

    static synchronized void eventAt(long nanos, String kind, Object... fields) {
        var row = new LinkedHashMap<String, Object>();
        row.put("endpoint", ROLE);
        row.put("session_id", RUN);
        row.put("case_id", step == 0 ? "N01" : RECONNECT ? "R01" : step < 4 ? "N02" : step < 7 ? "N05" : "N06");
        row.put("step", step);
        row.put("generation", generation);
        row.put("seq", rejection ? ++rejectedSequence : ++sequence);
        row.put("monotonic_ns", nanos);
        row.put("type", kind);
        for (int i = 0; i < fields.length; i += 2) row.put((String) fields[i], fields[i + 1]);
        try {
            if (rejection) {
                Files.writeString(OUT.resolve("denied.jsonl"),JSON.toJson(row)+"\n", StandardOpenOption.CREATE, StandardOpenOption.APPEND);
                return;
            }
            trace.write(JSON.toJson(row));
            trace.newLine();
            trace.flush();
        } catch (IOException failure) {
            throw new UncheckedIOException(failure);
        }
    }

    private static String identifier(UUID id) {
        return id.toString().replace("-", "");
    }

    private static String sha256(byte[] data) {
        try {
            return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(data));
        } catch (NoSuchAlgorithmException impossible) {
            throw new AssertionError(impossible);
        }
    }

    private static Frame decode(CustomPacketPayload payload, boolean outgoing) throws ReflectiveOperationException {
        var readFrame=payload.getClass().getDeclaredMethod("frame");
        readFrame.setAccessible(true);
        Frame frame=Frame.decode((byte[])readFrame.invoke(payload));
        frame.checkDirection(outgoing);
        return frame;
    }

    private void frame(Frame f) {
        String id = identifier(f.id);
        if (connection != generation) throw new IllegalStateException("Unexpected late network frame");
        v2Packets++;
        switch (f.type) {
            case HELLO, WELCOME -> {
                event(f.type == HELLO ? "HELLO" : "WELCOME", "features", f.features,
                        "max_chunk", f.maxChunk, "max_file", f.maxFile);
                if (f.type == WELCOME) welcomed = true;
            }
            case PUT -> {
                event("PUT", "transfer_id", id, "size", f.size, "sha256", HexFormat.of().formatHex(f.hash));
                if (interruptBarrier > 0) interruptedId = id;
            }
            case ACCEPT -> event("ACCEPT", "transfer_id", id, "chunk_size", f.chunkSize, "start", f.start);
            case STORED -> event("STORED", "transfer_id", id, "ref", f.ref, "size", f.size,
                    "sha256", HexFormat.of().formatHex(f.hash), "ttl_seconds", f.ttlSeconds);
            case GET -> event("GET", "transfer_id", id, "ref", f.ref);
            case META -> event("META", "transfer_id", id, "ref", f.ref, "size", f.size,
                    "sha256", HexFormat.of().formatHex(f.hash), "chunk_size", f.chunkSize, "start", f.start);
            case DATA -> event("DATA", "transfer_id", id, "index", f.index, "codec", f.codec,
                    "wire_len", f.payload.length, "raw_len", f.rawLen, "sha256", sha256(f.unpack(f.codec)));
            case ACK -> event("ACK", "transfer_id", id, "next", f.next);
            case NACK -> event("NACK", "transfer_id", id, "missing", f.missing);
            case FIN, RECEIVED -> event(f.type == FIN ? "FIN" : "RECEIVED", "transfer_id", id);
            default -> event("UNEXPECTED", "transfer_id", id, "frame", f.type, "code", f.code);
        }
    }

    @Override
    public void write(ChannelHandlerContext ctx, Object value, ChannelPromise promise) throws Exception {
        if (value instanceof ServerboundCustomPayloadPacket packet
                && "chatimage:v2_c2s".equals(packet.payload().type().id().toString())) {
            Frame f = decode(packet.payload(), true);
            if (!cut && interruptBarrier > 0 && step == 1 && f.type == DATA && f.index == 1) {
                interruptConnection(ctx, f, null);
                promise.tryFailure(new java.nio.channels.ClosedChannelException());
                return;
            }
            if (!cut) frame(f);
        } else if (value instanceof ServerboundChatPacket packet) {
            String message = packet.message();
            if (message.contains("file:") || message.contains("ci-draft:") || message.contains("\\")) {
                partner("LEAK", "chat"); throw new IOException("local path in chat");
            }
            partner("SENT",message);
            boolean plain = message.equals("ci-" + RUN + "-" + ROLE);
            event(plain ? "TEXT_SENT" : "CHAT_SENT", "message", message);
            if (plain) textSent = true;
            else chatSent = true;
        } else if (value instanceof ServerboundCommandSuggestionPacket packet) {
            if (packet.getCommand().contains("file:") || packet.getCommand().contains("ci-draft:") || packet.getCommand().contains("\\")) {
                partner("LEAK","suggestion"); throw new IOException("local path in suggestion");
            }
            event("SUGGEST", "message", packet.getCommand());
        }
        super.write(ctx, value, promise);
    }

    @Override
    public void channelRead(ChannelHandlerContext ctx, Object value) throws Exception {
        if (value instanceof ClientboundCustomPayloadPacket packet
                && "chatimage:v2_s2c".equals(packet.payload().type().id().toString())) {
            Frame f = decode(packet.payload(), false);
            if (!cut && interruptBarrier > 0 && step == 2 && f.type == STORED) {
                interruptConnection(ctx, f, packet);
                return;
            }
            if (!cut) frame(f);
         } else if (value instanceof net.minecraft.network.protocol.game.ClientboundSystemChatPacket system && !system.overlay()) {
            observedSystemChat(system.content(), "system");
        } else if (value instanceof net.minecraft.network.protocol.game.ClientboundDisguisedChatPacket system) {
            observedSystemChat(system.message(), "disguised");
        } else if (value instanceof ClientboundPlayerChatPacket packet && !player.equals(packet.sender())) {
            String message = packet.body().content();
            partner("RECEIVED",packet.unsignedContent()==null ? message : packet.unsignedContent().getString());
            boolean plain = message.equals("ci-" + RUN + "-" + ("A".equals(ROLE) ? "B" : "A"));
            event(plain ? "TEXT_RECEIVED" : "CHAT_RECEIVED", "message", message, "from", identifier(packet.sender()));
            if (plain) textReceived = true;
            else {
                var match = REF.matcher(message);
                if (match.find()) receivedRef = match.group();
            }
        }
        super.channelRead(ctx, value);
    }

    private void observedSystemChat(net.minecraft.network.chat.Component component, String type) throws IOException {
        String raw = component.getString();
        String other = "A".equals(ROLE) ? "B" : "A";
        String name = "CIHybrid" + other;
        String start = "<"+name+"> ";
        int pos = raw.indexOf(start);
        if (raw.contains("K17REJECT")) { denied=true; partner("REJECT",raw); return; }
        if (raw.contains("K17DENY")) { partner("DENIED_VISIBLE",raw); return; }
        String message;
        if (pos>=0) message=raw.substring(pos+start.length());
        else if ("SweetChat".equals(System.getenv("PARTNER")) && "B".equals(ROLE) &&
                (raw.contains("ci-"+RUN+"-A") || raw.contains("[[CICode,"))) {
            message=raw.startsWith("[K17PREFIX] ") ? raw.substring("[K17PREFIX] ".length()) : raw;
        } else if ("SweetChat".equals(System.getenv("PARTNER")) && "A".equals(ROLE) && raw.contains("ci-"+RUN+"-B")) {
            message=raw.startsWith("[K17PREFIX] ") ? raw.substring("[K17PREFIX] ".length()) : raw;
        } else return;
        partner("RECEIVED",raw);
        var info = listener.getPlayerInfo(name);
        if (info==null || !name.equals(info.getProfile().getName())) throw new IOException("System chat not tied to an online player");
        String id = identifier(info.getProfile().getId());
        var trace = new LinkedHashMap<String,Object>();
        trace.put("time",System.nanoTime());
        trace.put("type",type);
        trace.put("text",raw);
        trace.put("name",name);
        trace.put("player",id);
        trace.put("tree",net.minecraft.network.chat.ComponentSerialization.CODEC.encodeStart(listener.registryAccess().createSerializationContext(com.mojang.serialization.JsonOps.INSTANCE),component).getOrThrow().toString());
        Files.writeString(OUT.resolve("system.jsonl"),JSON.toJson(trace)+"\n",StandardOpenOption.CREATE,StandardOpenOption.APPEND);
        boolean plain = message.equals("ci-" + RUN + "-" + other);
        event(plain ? "TEXT_RECEIVED" : "CHAT_RECEIVED", "message",message,"from",id);
        if (plain) textReceived = true;
        else {
            var match = REF.matcher(message);
            if (match.find()) receivedRef = match.group();
        }
    }

    // R01: inject faults only on the designated sender's isolated play channel.
    static synchronized void interrupt(int barrier) {
        if (!RECONNECT || !"A".equals(ROLE) || step < 1 || step > 2 || barrier <= 0 || interruptedId != null) {
            throw new IllegalStateException("Invalid interruption");
        }
        interruptBarrier = barrier;
        event("INTERRUPT_BEGIN", "barrier", barrier);
    }

    private void interruptConnection(ChannelHandlerContext ctx, Frame f, ClientboundCustomPayloadPacket held)
            throws IOException {
        if (!identifier(f.id).equals(interruptedId)) throw new IllegalStateException("Wrong interrupted transfer");
        Map<String, Object> record = new LinkedHashMap<>();
        record.put("type", held == null ? "UPLOAD_CUT" : "STORED_HELD");
        record.put("transfer_id", interruptedId);
        record.put("barrier", interruptBarrier);
        if (held != null) {
            record.put("ref", f.ref);
            record.put("sha256", HexFormat.of().formatHex(f.hash));
            record.put("ttl_seconds", f.ttlSeconds);
            lateDelivery = () -> held.handle(listener);
        }
        Files.writeString(OUT.resolve("break-" + step + ".json"), JSON.toJson(record), StandardOpenOption.CREATE_NEW);
        cut = true;
        ctx.close();
    }

    @Override
    public void channelInactive(ChannelHandlerContext ctx) throws Exception {
        welcomed = false;
        if (cut) {
            event("DISCONNECTED", "transfer_id", interruptedId);
            disconnected = true;
        }
        super.channelInactive(ctx);
    }

    static synchronized void resume(int barrier) {
        if (barrier <= 0 || interruptedId == null || welcomed || !disconnected) {
            throw new IllegalStateException("Not disconnected");
        }
        disconnected = false;
        interruptBarrier = 0;
        resumeBarrier = barrier;
    }

    static synchronized void releaseHeld() {
        if (interruptedId == null || !welcomed || (step == 2 && lateDelivery == null)) {
            throw new IllegalStateException("Missing reconnection or held frame");
        }
        if (lateDelivery != null) {
            lateDelivery.run();
            lateDelivery = null;
        }
    }

    static synchronized void drained(boolean unchanged) {
        if (interruptedId == null || !welcomed || lateDelivery != null) {
            throw new IllegalStateException("Missing reconnection or retained frame");
        }
        event("DRAINED", "transfer_id", interruptedId, "draft_unchanged", unchanged);
        interruptedId = null;
    }
}

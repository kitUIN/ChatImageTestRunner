import io.github.kituin.ChatImageCode.protocol.Frame;
import io.github.kituin.chatimage.network.VanillaPayload;
import io.netty.buffer.Unpooled;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.util.Arrays;
import java.util.UUID;
import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.neoforged.neoforge.network.custom.payload.SimplePayload;

/** Offline regression probe. Exercises the supplied observer and the installed NeoForge payload codec. */
public final class CheckWire {
    private static Method decode;

    private static Frame observe(CustomPacketPayload packet, boolean client) throws Exception {
        try {
            return (Frame) decode.invoke(null, packet, client);
        } catch (InvocationTargetException error) {
            if (error.getCause() instanceof Frame.Invalid invalid) throw invalid;
            throw error;
        }
    }

    private static void invalid(CustomPacketPayload packet, boolean client, int reason) throws Exception {
        try {
            observe(packet, client);
        } catch (Frame.Invalid invalid) {
            if (invalid.code == reason) return;
            throw invalid;
        }
        throw new AssertionError("Accepted invalid frame");
    }

    private static void check(CustomPacketPayload packet, Frame frame, boolean client) throws Exception {
        if (!Arrays.equals(frame.encode(), observe(packet, client).encode())) {
            throw new AssertionError("V2 frame changed");
        }
    }

    private static void exercise(Frame frame, boolean client, boolean baseline) throws Exception {
        var data = new FriendlyByteBuf(Unpooled.buffer());
        var transport = new FriendlyByteBuf(Unpooled.buffer());
        var vanilla = new FriendlyByteBuf(Unpooled.buffer());
        try {
            byte[] original = frame.encode();
            data.writeByte(0x7f).writeBytes(original);
            data.readByte();
            var outgoing = SimplePayload.outbound(data, Integer.MIN_VALUE, null);
            outgoing.write(transport);
            if (transport.getUnsignedByte(0) != 0x80 || transport.getUnsignedByte(5) != 2) {
                throw new AssertionError("Unexpected packet framing");
            }
            var incoming = SimplePayload.inbound(transport, null);
            try {
                if (baseline) {
                    invalid(outgoing, client, Frame.UNSUPPORTED_VERSION);
                    invalid(incoming, client, Frame.UNSUPPORTED_VERSION);
                } else {
                    check(outgoing, frame, client);
                    check(incoming, frame, client);
                    if (data.readerIndex() != 1 || incoming.payload().readerIndex() != 5
                            || data.refCnt() != 1 || incoming.payload().refCnt() != 1) {
                        throw new AssertionError("Observer consumed a packet buffer");
                    }
                    if (frame.type != Frame.DATA) invalid(incoming, !client, Frame.INVALID_FRAME);
                    data.setByte(1, 3);
                    invalid(outgoing, client, Frame.UNSUPPORTED_VERSION);
                }
            } finally {
                incoming.payload().release();
            }
            var plain = new VanillaPayload(null, original);
            check(plain, frame, client);
            plain.write(vanilla);
            var vanillaInbound = SimplePayload.inbound(vanilla, null);
            try {
                check(vanillaInbound, frame, client);
            } finally {
                vanillaInbound.payload().release();
            }
        } finally {
            data.release();
            transport.release();
            vanilla.release();
        }
    }

    public static void main(String[] args) throws Exception {
        decode = Class.forName("chatimage.tests.ChatImageWire")
                .getDeclaredMethod("decodePayload", CustomPacketPayload.class, boolean.class);
        decode.setAccessible(true);
        boolean baseline = args[0].equals("baseline");
        Frame hello = Frame.hello(0, Frame.MAX_FILE, Frame.MAX_CHUNK, 4);
        exercise(hello, true, baseline);
        exercise(hello.welcome(hello), false, baseline);
        exercise(Frame.data(new UUID(1, 1), 1, new byte[4096], 0), true, baseline);
        System.out.println(args[0] + " HELLO/WELCOME/DATA and vanilla framing OK");
    }
}

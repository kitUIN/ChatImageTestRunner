package chatimage.tests;

import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.neoforged.neoforge.network.custom.payload.SimplePayload;

/** Copy the application payload without changing any packet-owned state. */
final class V44Payload {
    private V44Payload() {}

    static void copy(CustomPacketPayload packet, FriendlyByteBuf out) {
        if (packet instanceof SimplePayload simple && simple.packetIndex() == Integer.MIN_VALUE) {
            // NeoForge 20.2.93 serializes a login index before the channel data.
            // The channel discriminator already supplies the V2 version byte.
            var data = simple.payload();
            out.writeBytes(data, data.readerIndex(), data.readableBytes());
        } else {
            // On a vanilla connection inbound() reads the V2 byte as the index.
            // Re-serializing that packet restores the complete application frame.
            packet.write(out);
        }
    }
}

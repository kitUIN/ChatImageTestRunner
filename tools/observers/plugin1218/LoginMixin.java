package chatimage.tests.mixin;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;
import chatimage.tests.*;
@Mixin(targets="net.minecraft.class_634",remap=false)
abstract class LoginMixin {
 @Inject(method="method_11120(Lnet/minecraft/class_2678;)V",at=@At("TAIL"),remap=false)
 private void ciLogin(net.minecraft.network.protocol.game.ClientboundLoginPacket p,CallbackInfo c){
  ChatImageWire.joined((net.minecraft.client.multiplayer.ClientPacketListener)(Object)this);
 }
}

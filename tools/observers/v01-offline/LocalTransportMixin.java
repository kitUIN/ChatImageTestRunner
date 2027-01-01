package chatimage.tests.mixin;

import chatimage.tests.LocalChat;
import java.net.InetAddress;
import net.minecraft.class_2535;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfoReturnable;

@Mixin(targets="net.minecraft.class_2535",remap=false)
abstract class LocalTransportMixin {
    @Inject(method="method_10753(Ljava/net/InetAddress;IZ)Lnet/minecraft/class_2535;",
            at=@At("HEAD"),remap=false,require=1)
    private static void runner$localOnly(InetAddress address,int port,boolean nativeTransport,
            CallbackInfoReturnable<class_2535> callback) {
        LocalChat.connecting(address,port);
    }
}

package chatimage.tests.mixin;

import chatimage.tests.JoinBarrier;
import net.minecraft.class_310;
import net.minecraft.class_639;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Redirect;

@Mixin(targets="net.minecraft.class_412",remap=false)
abstract class DeferConnectMixin {
    @Redirect(method="method_2130(Lnet/minecraft/class_310;Lnet/minecraft/class_639;)V",
              at=@At(value="INVOKE",target="Ljava/lang/Thread;start()V"),require=1,remap=false)
    private void runner$connectAfterReload(Thread original,class_310 client,class_639 address) {
        JoinBarrier.schedule(original,this,address.method_2952(),address.method_2954());
    }
}

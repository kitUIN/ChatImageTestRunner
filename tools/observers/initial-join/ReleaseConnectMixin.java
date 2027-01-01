package chatimage.tests.mixin;

import chatimage.tests.JoinBarrier;
import net.minecraft.class_310;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;

@Mixin(targets="net.minecraft.class_310",remap=false)
abstract class ReleaseConnectMixin {
    @Inject(method="method_1523(Z)V",at=@At("TAIL"),require=1,remap=false)
    private void runner$releaseJoin(boolean tick,CallbackInfo callback) {
        JoinBarrier.rendered((class_310)(Object)this);
    }
}

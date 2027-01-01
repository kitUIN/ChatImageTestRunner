package chatimage.tests.mixin;

import chatimage.tests.JoinBarrier;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;

@Mixin(targets="net.minecraft.class_6360",remap=false)
abstract class ReloadCompleteMixin {
    @Inject(method="method_36562()V",at=@At("RETURN"),require=1,remap=false)
    private void runner$reloadComplete(CallbackInfo callback) {
        JoinBarrier.complete();
    }
}

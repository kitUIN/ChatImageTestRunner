package chatimage.tests.mixin;

import chatimage.tests.PartnerChat;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.ModifyVariable;

@Mixin(targets="net.minecraft.class_408", remap=false)
abstract class PointerMixin {
    @ModifyVariable(method="method_25394(Lnet/minecraft/class_332;IIF)V", at=@At("HEAD"), argsOnly=true, ordinal=0, remap=false)
    private int x(int value) { return PartnerChat.pointer(true); }
    @ModifyVariable(method="method_25394(Lnet/minecraft/class_332;IIF)V", at=@At("HEAD"), argsOnly=true, ordinal=1, remap=false)
    private int y(int value) { return PartnerChat.pointer(false); }
}

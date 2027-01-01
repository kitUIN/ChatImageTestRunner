package chatimage.tests.mixin;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;
import chatimage.tests.*;
@Mixin(targets="net.minecraft.class_310",remap=false)
abstract class GameMixin {
 @Inject(method="method_1574()V", at=@At("TAIL"),remap=false)
 private void ciTick(CallbackInfo c){PartnerChat.tick();}
 @Inject(method="method_1523(Z)V", at=@At("TAIL"),remap=false)
 private void ciRender(boolean b,CallbackInfo c){PartnerChat.render();}
}

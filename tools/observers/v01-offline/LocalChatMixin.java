package chatimage.tests.mixin;

import chatimage.tests.LocalChat;
import com.mojang.authlib.minecraft.SocialInteractionsService;
import com.mojang.authlib.yggdrasil.YggdrasilAuthenticationService;
import java.io.IOException;
import net.minecraft.class_542;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfoReturnable;

@Mixin(targets="net.minecraft.class_310",remap=false)
abstract class LocalChatMixin {
    @Inject(method="method_31382(Lcom/mojang/authlib/yggdrasil/YggdrasilAuthenticationService;Lnet/minecraft/class_542;)Lcom/mojang/authlib/minecraft/SocialInteractionsService;",
            at=@At("HEAD"),cancellable=true,remap=false,require=1)
    private void runner$offlineChat(YggdrasilAuthenticationService unused, class_542 config,
            CallbackInfoReturnable<SocialInteractionsService> result) throws IOException {
        result.setReturnValue(LocalChat.install(config.field_3278.field_3299.method_1676(),
            "0".equals(config.field_3278.field_3299.method_1674()),config.field_3281.field_3294,config.field_3281.field_3295));
    }
}

package chatimage.tests.mixin;

import chatimage.tests.CaptureBox;
import io.github.kituin.chatimage.preview.ImagePreview;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.Unique;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfoReturnable;

// Observe the exact coordinates used for the texture blit. No returned argument, draw, or product state is altered.
@Mixin(value=ImagePreview.class,remap=false)
abstract class MeasurePreviewMixin {
    @Unique private int ciRunner$x;
    @Unique private int ciRunner$y;
    @Unique private int ciRunner$axes;

    @Inject(method="imageX(I)I", at=@At("RETURN"), require=1, remap=false)
    private void ciRunner$readX(int left, CallbackInfoReturnable<Integer> result) {
        ciRunner$x = result.getReturnValueI();
        ciRunner$axes |= 1;
    }
    @Inject(method="imageY(I)I", at=@At("RETURN"), require=1, remap=false)
    private void ciRunner$readY(int top, CallbackInfoReturnable<Integer> result) {
        ciRunner$y = result.getReturnValueI();
        ciRunner$axes |= 2;
    }
    @Inject(method="drawn()V", at=@At("RETURN"), require=1, remap=false)
    private void ciRunner$observed(CallbackInfo callback) {
        ImagePreview preview = (ImagePreview)(Object)this;
        if (ciRunner$axes == 3) CaptureBox.drawn(ciRunner$x,ciRunner$y,preview.width,preview.height);
        ciRunner$axes = 0;
    }
}

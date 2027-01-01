namespace Runner.Testing;

public static partial class MediaFrames
{
    // SKCodec reports zero animation frames for an ordinary PNG. Use the same bounded
    // decoder as every other game frame, including CRC, no-APNG and completeness checks.
    public static void VerifyFaultNotice(byte[] png, string sha256)
    {
        ClientProof.Require(Digest(png) == sha256, "提示画面摘要不符");
        var (pixels, width, height) = BootFrame.Decode(png);
        ClientProof.Require(width <= 4096 && height <= 4096 && !BootFrame.IsTitleScreen(pixels, width, height),
            "提示画面的尺寸或游戏状态错误");
        ClientProof.Require(pixels.Distinct().Take(64).Count() == 64, "提示画面无内容");
    }
}

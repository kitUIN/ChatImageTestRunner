using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using SkiaSharp;

namespace Runner.Testing;

internal static class BootFrame
{
    public static void Verify(ReadOnlySpan<byte> frame)
    {
        var (pixels, width, height) = Decode(frame);
        if (!IsTitleScreen(pixels, width, height))
            throw new InvalidDataException("未在游戏帧中检测到主菜单按钮");
    }

    internal static (byte[] Pixels, int Width, int Height) Decode(ReadOnlySpan<byte> frame, bool small = false)
    {
        if (frame.Length is 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException("缺少游戏帧或文件过大");

        using var png = new MemoryStream(frame.Length);
        CopyImageChunks(frame, png, small);
        png.Position = 0;
        using var codec = SKCodec.Create(png);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.FrameCount > 1)
            throw new InvalidDataException("需要单帧 PNG 截图");

        // PIL converts to RGB without compositing against a background.
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (codec.GetPixels(info, out var pixels) != SKCodecResult.Success)
            throw new InvalidDataException("PNG 像素数据不完整或损坏");

        bool visible = false, varied = false;
        for (var i = 0; i < pixels.Length && !(visible && varied); i += 4)
        {
            visible |= pixels[i + 3] != 0;
            varied |= pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] || pixels[i + 2] != pixels[2];
        }
        if (!visible || !varied)
            throw new InvalidDataException("游戏帧完全透明或为纯色");
        return (pixels, info.Width, info.Height);
    }

    // Check every CRC and bound the allocation before invoking the decoder. Only
    // forward pixel-related chunks, so compressed metadata is never expanded.
    private static void CopyImageChunks(ReadOnlySpan<byte> input, Stream output, bool small)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!input.StartsWith(signature))
            throw new InvalidDataException("游戏帧不是 PNG");

        output.Write(signature);
        input = input[8..];
        bool hasData = false, dataEnded = false;
        for (var index = 0; input.Length >= 12 && index < 4096; index++)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(input);
            if (size < 0 || size > input.Length - 12)
                throw new InvalidDataException("PNG 数据块长度错误");
            var chunk = input[..(size + 12)];
            input = input[chunk.Length..];
            if (Crc32.HashToUInt32(chunk[4..^4]) != BinaryPrimitives.ReadUInt32BigEndian(chunk[^4..]))
                throw new InvalidDataException("PNG 数据块校验失败");

            var type = Encoding.ASCII.GetString(chunk[4..8]);
            if (!type.All(char.IsAsciiLetter) || char.IsAsciiLetterLower(type[2]))
                throw new InvalidDataException("PNG 数据块类型错误");
            if ((index == 0) != (type == "IHDR"))
                throw new InvalidDataException("PNG 图像头缺失或重复");
            if (hasData && type != "IDAT")
                dataEnded = true;

            switch (type)
            {
                case "IHDR":
                    if (size != 13)
                        throw new InvalidDataException("PNG 图像头长度错误");
                    int width = BinaryPrimitives.ReadInt32BigEndian(chunk[8..]);
                    int height = BinaryPrimitives.ReadInt32BigEndian(chunk[12..]);
                    if (width < (small ? 1 : 640) || height < (small ? 1 : 480) || (long)width * height > 4096 * 2160)
                        throw new InvalidDataException("游戏帧分辨率不符合要求");
                    break;
                case "PLTE" or "tRNS":
                    if (hasData)
                        throw new InvalidDataException("PNG 调色板或透明度数据顺序错误");
                    break;
                case "IDAT":
                    if (dataEnded)
                        throw new InvalidDataException("PNG 像素数据不连续");
                    hasData = true;
                    break;
                case "IEND":
                    if (!hasData || size != 0 || !input.IsEmpty)
                        throw new InvalidDataException("PNG 结束块错误");
                    output.Write(chunk);
                    return;
                case "acTL" or "fcTL" or "fdAT":
                    throw new InvalidDataException("游戏帧不能是动画");
                default:
                    if (!char.IsAsciiLetterLower(type[0]))
                        throw new InvalidDataException("未知 PNG 关键数据块");
                    continue;
            }
            output.Write(chunk);
        }
        throw new InvalidDataException("PNG 数据块过多或文件被截断");
    }

    // Forge uses GUI scale 2. Sample both wide buttons away from localized labels.
    internal static bool IsTitleScreen(byte[] pixels, int width, int height)
    {
        int guiWidth = (width + 1) / 2, guiHeight = (height + 1) / 2;
        (int Min, int Max) Sample(int x, int y)
        {
            int column = (int)((x + 0.5) * width / guiWidth);
            int row = (int)((y + 0.5) * height / guiHeight);
            int pos = (row * width + column) * 4;
            int r = pixels[pos], g = pixels[pos + 1], b = pixels[pos + 2];
            return (Math.Min(r, Math.Min(g, b)), Math.Max(r, Math.Max(g, b)));
        }

        var dark = 0;
        for (var row = 0; row < 2; row++)
        {
            int top = guiHeight / 4 + 48 + 24 * row;
            foreach (int offset in (ReadOnlySpan<int>)[-90, -65, 65, 90])
            {
                int x = guiWidth / 2 + offset;
                for (int y = top; y <= top + 19; y += 19)
                {
                    var border = Sample(x, y);
                    if (border.Max < 48)
                        dark++;
                    else if (border.Min < 210)
                        return false;
                }
                var inside = Sample(x, top + 5);
                if (inside.Min < 60 || inside.Max > 210 || inside.Max - inside.Min > 90)
                    return false;
            }
        }
        return dark >= 8;
    }
}

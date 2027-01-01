using System.Security.Cryptography;
using System.Text.Json;
using SkiaSharp;

namespace Runner.Testing;

public static partial class MediaFrames
{
    internal const string Generator = "chatimage-media-1";
    internal static readonly string[] Assets = ["chart.png", "loop.gif", "chunks.gif"];
    internal static readonly SKColor[] Colors = [
        new(236, 48, 48), new(42, 215, 75), new(50, 94, 240), new(250, 205, 32)
    ];
    private const int DelayMs = 300;

    internal static int Count(string asset) => asset switch
    {
        "chart.png" => 1, "loop.gif" => 4, "chunks.gif" => 16,
        _ => throw new InvalidDataException("未知的媒体素材")
    };

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Marker(string seed, string role, string caseId, int message, string asset) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(new object[] { Generator, seed, role, caseId, message, asset }))[..8];

    public static byte[] Generate(string seed, string role, string caseId, int message, string asset)
    {
        uint marker = Convert.ToUInt32(Marker(seed, role, caseId, message, asset), 16);
        int count = Count(asset);
        return count == 1 ? Chart(marker) : Animation(marker, count);
    }

    // 32 identity bits, a sync byte, and the current frame number plus its complement.
    private static void Stamp(uint marker, int index, int width, int height, Action<int, int, bool> cell)
    {
        ulong bits = ((ulong)marker << 16) | 0xa500u | (uint)(index * 16 + 15 - index);
        for (int i = 0; i < 48; i++)
            cell(i % 16 * width / 16, (i < 32 ? i / 16 : 11) * height / 12, ((bits >> (47 - i)) & 1) != 0);
    }

    private static byte[] Chart(uint marker)
    {
        using var bitmap = new SKBitmap(240, 120);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        canvas.Clear(SKColors.Transparent);
        for (int i = 0; i < 4; i++)
        {
            paint.Color = Colors[i];
            canvas.DrawRect(i % 2 * 120 + 4, i / 2 * 60 + 4, 112, 52, paint);
        }
        paint.Color = SKColors.White;
        canvas.DrawCircle(120, 60, 24, paint);
        paint.Color = SKColors.Transparent;
        paint.BlendMode = SKBlendMode.Src;
        canvas.DrawCircle(120, 60, 14, paint);
        Stamp(marker, 0, 240, 120, (x, y, white) =>
        {
            paint.Color = white ? SKColors.White : SKColors.Black;
            canvas.DrawRect(x, y, 15, 10, paint);
        });
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static byte[] Animation(uint marker, int count)
    {
        const int width = 128, height = 96;
        using var stream = new MemoryStream();
        stream.Write("GIF89a"u8);
        stream.Write([width, 0, height, 0, 0xf7, 0, 0]); // 256-entry global palette
        foreach (var color in Colors) stream.Write([color.Red, color.Green, color.Blue]);
        stream.Write([0, 0, 0, 255, 255, 255]);
        for (int i = 6; i < 256; i++) stream.Write([(byte)i, (byte)i, (byte)i]);
        stream.Write([0x21, 0xff, 11]);
        stream.Write("NETSCAPE2.0"u8);
        stream.Write([3, 1, 0, 0, 0]); // loop forever

        var rng = new Random(unchecked((int)marker));
        byte[] pixels = new byte[width * height];
        for (int frame = 0; frame < count; frame++)
        {
            Array.Fill(pixels, (byte)(frame % 4));
            if (count == 16)
            {
                // Incompressible edges exercise multi-packet transfers while the center stays legible.
                for (int i = 0; i < pixels.Length; i++)
                    if (i % width is < 25 or > 102 || i / width is < 19 or > 76)
                        pixels[i] = (byte)rng.Next(6, 256);
            }
            Stamp(marker, frame, width, height, (x, y, white) =>
            {
                for (int dy = 0; dy < 8; dy++) pixels.AsSpan((y + dy) * width + x, 8).Fill(white ? (byte)5 : (byte)4);
            });
            stream.Write([0x21, 0xf9, 4, 8, DelayMs / 10, 0, 0, 0]); // restore background after 300 ms
            stream.Write([0x2c, 0, 0, 0, 0, width, 0, height, 0, 0, 8]);
            WriteGifData(stream, pixels);
        }
        stream.WriteByte(0x3b);
        return stream.ToArray();
    }

    // GIF LZW. Clear the dictionary before the code width grows, so every code is nine bits.
    private static void WriteGifData(Stream stream, byte[] pixels)
    {
        const int clear = 256, end = 257;
        var table = new Dictionary<int, int>();
        using var data = new MemoryStream();
        int buffer = 0, bits = 0;
        void Emit(int code)
        {
            buffer |= code << bits;
            bits += 9;
            while (bits >= 8)
            {
                data.WriteByte((byte)buffer);
                buffer >>= 8;
                bits -= 8;
            }
        }

        Emit(clear);
        int prefix = pixels[0];
        foreach (byte value in pixels.AsSpan(1))
        {
            int key = (prefix << 8) | value;
            if (table.TryGetValue(key, out int code))
            {
                prefix = code;
                continue;
            }
            Emit(prefix);
            if (table.Count == 252)
            {
                Emit(clear);
                table.Clear();
            }
            else table.Add(key, 258 + table.Count);
            prefix = value;
        }
        Emit(prefix);
        Emit(end);
        if (bits > 0) data.WriteByte((byte)buffer);
        for (int i = 0; i < data.Length; i += 255)
        {
            int length = Math.Min(255, (int)data.Length - i);
            stream.WriteByte((byte)length);
            stream.Write(data.GetBuffer(), i, length);
        }
        stream.WriteByte(0);
    }
}

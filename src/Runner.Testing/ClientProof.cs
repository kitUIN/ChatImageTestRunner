using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Runner.Testing;

internal static class ClientProof
{
    private static readonly JsonSerializerOptions JsonOptions = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    internal static void Require([DoesNotReturnIf(false)] bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static T Read<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException
            or ArgumentException or IndexOutOfRangeException)
        {
            // Do not expose paths or untrusted field values in the exported failure message.
            throw new InvalidDataException("客户端证据缺失、损坏或格式无效", ex);
        }
    }

    internal static void CheckDirectory(string path) =>
        Require(Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),
            "证据目录不存在或指向链接");

    internal static byte[] Bytes(string dir, string file, int limit = 2 * 1024 * 1024)
    {
        CheckDirectory(dir);
        string path = Path.Combine(dir, file);
        Require(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),
            $"缺少或非法的证据文件 {file}");
        using var stream = File.OpenRead(path);
        Require(stream.Length > 0 && stream.Length <= limit, $"证据文件 {file} 大小不符");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static string Text(string dir, string file, int limit = 65536) =>
        new UTF8Encoding(false, true).GetString(Bytes(dir, file, limit));

    internal static JsonElement Json(string dir, string file) =>
        JsonSerializer.Deserialize<JsonElement>(Bytes(dir, file, 65536), JsonOptions);

    internal static int Number(string field) => int.Parse(field, NumberStyles.None, CultureInfo.InvariantCulture);
}

internal readonly record struct MediaImage(byte[] Pixels, int Stride, int Left, int Top, int Width, int Height)
{
    internal static MediaImage Decode(byte[] png, bool small = false)
    {
        var (pixels, width, height) = BootFrame.Decode(png, small);
        return new MediaImage(pixels, width, 0, 0, width, height);
    }

    internal SKColor At(int x, int y)
    {
        int i = ((Top + y) * Stride + Left + x) * 4;
        return new SKColor(Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]);
    }

    internal SKColor Sample(double x, double y) => At((int)(x * Width), (int)(y * Height));

    internal static bool Close(SKColor a, SKColor b, int tolerance = 45) =>
        Math.Abs(a.Red - b.Red) <= tolerance && Math.Abs(a.Green - b.Green) <= tolerance &&
        Math.Abs(a.Blue - b.Blue) <= tolerance;
}

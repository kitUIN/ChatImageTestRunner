using System.Buffers;
using System.Security.Cryptography;

namespace Runner.Minecraft;

public static class RuntimeFileIO
{
    // Keep file work independent of the number of game sessions admitted by the scheduler.
    public static ParallelOptions CreateParallelOptions(CancellationToken ct) => new()
    {
        CancellationToken = ct,
        MaxDegreeOfParallelism = Parallelism(Environment.GetEnvironmentVariable("CHATIMAGE_RUNNER_FILE_PARALLELISM"))
    };

    internal static int Parallelism(string? value) =>
        int.TryParse(value, out int count) && count is >= 1 and <= 6 ? count : Math.Min(2, Environment.ProcessorCount);

    public static string Hash(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        return Hash(file, ct);
    }

    // Read large blocks directly on the bounded file workers. Pool the buffer so each
    // file does not allocate a new large array. A held stream must stay open for linking.
    public static string Hash(FileStream file, CancellationToken ct = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = file.Read(buffer, 0, buffer.Length);
                if (read == 0) return Convert.ToHexStringLower(hash.GetHashAndReset());
                hash.AppendData(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

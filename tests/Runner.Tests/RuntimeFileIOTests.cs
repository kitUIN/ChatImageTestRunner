using Runner.Core;
using Runner.Minecraft;

namespace Runner.Tests;

public sealed class RuntimeFileIOTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(131071)]
    [InlineData(131072)]
    [InlineData(131073)]
    [InlineData(393233)]
    public void ReadsEveryBlockAndLeavesTheHeldFileOpen(int size)
    {
        var path = Path.GetTempFileName();
        try
        {
            var bytes = new byte[size];
            new Random(17).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            var expected = Protocol.Hash(bytes);
            Assert.Equal(expected, RuntimeFileIO.Hash(path));
            using var input = File.OpenRead(path);
            Assert.Equal(expected, RuntimeFileIO.Hash(input));
            Assert.Equal(input.Length, input.Position);
        }
        finally { File.Delete(path); }
    }

    private sealed class CancelAfterRead(string path, CancellationTokenSource stop) : FileStream(path, FileMode.Open, FileAccess.Read)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, Math.Min(count, 1024));
            stop.Cancel();
            return read;
        }
    }

    [Fact]
    public void CancellationStopsBetweenReadsAndDoesNotReturnAPartialDigest()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[256 * 1024]);
            using var stop = new CancellationTokenSource();
            using var input = new CancelAfterRead(path, stop);
            Assert.Throws<OperationCanceledException>(() => RuntimeFileIO.Hash(input, stop.Token));
            Assert.Equal(1024, input.Position);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("7")]
    [InlineData("bad")]
    public void InvalidOrMissingParallelismUsesConservativeDefault(string? value) =>
        Assert.Equal(Math.Min(2, Environment.ProcessorCount), RuntimeFileIO.Parallelism(value));

    [Theory]
    [InlineData("1", 1)]
    [InlineData("3", 3)]
    [InlineData("6", 6)]
    public void ExplicitParallelismIsRespected(string value, int expected) =>
        Assert.Equal(expected, RuntimeFileIO.Parallelism(value));
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Runner.Minecraft;

namespace Runner.Tests;

public sealed class ProbeConsoleTests
{
    private sealed class Pipe : TextReader
    {
        internal readonly Channel<string> Lines = Channel.CreateBounded<string>(1);
        private int reading;
        public override async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref reading,1) != 0) throw new InvalidOperationException("overlapping reads");
            try { return await Lines.Reader.WaitToReadAsync(ct) ? await Lines.Reader.ReadAsync(ct) : null; }
            finally { Volatile.Write(ref reading,0); }
        }
    }

    private static async Task Answer(TcpListener listener, Func<Task> before, CancellationToken ct, int protocol=754)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        var handshake = new byte[19];
        await stream.ReadExactlyAsync(handshake,ct);
        Assert.Equal(242,handshake[2]);
        Assert.Equal(5,handshake[3]);
        await before();
        var data = Encoding.UTF8.GetBytes($"{{\"version\":{{\"name\":\"1.16.5\",\"protocol\":{protocol}}}}}");
        byte[] packet = [(byte)(data.Length+2),0,(byte)data.Length,..data];
        await stream.WriteAsync(packet,ct);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    public async Task QuietAndVerboseServersPreserveOrderedLinesAndNextCommand(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var input = new Pipe();
        int observed = 0;
        var console = new ProbeConsole(input,line =>
        {
            Assert.Equal(observed < count ? "class-"+observed : "next-marker",line);
            observed++;
            return Task.CompletedTask;
        },ct);
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var send = Answer(listener,async () =>
        {
            for (int i = 0; i < count; i++)
                await input.Lines.Writer.WriteAsync("class-"+i,ct);
        },ct);
        var version = await console.QueryAsync(((IPEndPoint)listener.LocalEndpoint).Port,"1.16.5",754);
        Assert.Equal(new ServerVersion("1.16.5",754),version);
        await send;
        var marker = console.UntilAsync("next-marker");
        await input.Lines.Writer.WriteAsync("next-marker",ct);
        await marker;
        input.Lines.Writer.Complete();
        await console.UntilAsync("");
        await console.FinishAsync();
        Assert.Equal(count+1,observed);
    }

    [Fact]
    public async Task FatalLineDuringQueryCancelsSocketAndFailsAttempt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var input = new Pipe();
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var console = new ProbeConsole(input,line => throw new InvalidDataException(line),timeout.Token);
        var query = console.QueryAsync(((IPEndPoint)listener.LocalEndpoint).Port,"1.16.5",754);
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        await input.Lines.Writer.WriteAsync("/FATAL]",timeout.Token);
        var error = await Assert.ThrowsAsync<InvalidDataException>(()=>query);
        Assert.Equal("/FATAL]",error.Message);
        Assert.False(timeout.IsCancellationRequested);
        await console.FinishAsync();
    }

    [Fact]
    public async Task ReplyMustStillMatchExpectedProtocolAndCannotReplaceMissingMarker()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var input = new Pipe();
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var console = new ProbeConsole(input,_=>Task.CompletedTask,timeout.Token);
        var send = Answer(listener,()=>Task.CompletedTask,timeout.Token,753);
        await Assert.ThrowsAsync<InvalidDataException>(()=>
            console.QueryAsync(((IPEndPoint)listener.LocalEndpoint).Port,"1.16.5",754));
        await send;
        input.Lines.Writer.Complete();
        await Assert.ThrowsAsync<InvalidDataException>(()=>console.UntilAsync("missing"));
        await console.FinishAsync();
    }

    [Fact]
    public async Task ExternalCancellationNeverBecomesSuccessfulReply()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var input = new Pipe();
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var console = new ProbeConsole(input,_=>Task.CompletedTask,timeout.Token);
        var query = console.QueryAsync(((IPEndPoint)listener.LocalEndpoint).Port,"1.16.5",754);
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>query);
        await console.FinishAsync();
    }
}

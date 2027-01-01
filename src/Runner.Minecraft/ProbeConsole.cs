namespace Runner.Minecraft;

// The Java 8 class trace goes to stdout. The first status request can load
// enough classes to fill the OS pipe before the JVM can send its response.
// Use a single reader, never queue a backlog and preserve order across commands.
internal sealed class ProbeConsole(TextReader input, Func<string,Task> observe, CancellationToken token)
{
    private Task<string?>? pending;
    private Task<string?> Next() => pending ??= input.ReadLineAsync(token).AsTask();

    private async Task<string?> ConsumeAsync()
    {
        var line = await Next();
        pending = null;
        if (line != null) await observe(line);
        return line;
    }

    internal async Task UntilAsync(string fragment)
    {
        while (await ConsumeAsync() is { } line)
            if (fragment.Length > 0 && line.Contains(fragment,StringComparison.Ordinal)) return;
        ServerRuntime.Require(fragment.Length == 0, $"专服提前结束，未观察到 {fragment}");
    }

    internal async Task<ServerVersion> QueryAsync(int port, string name, int protocol)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var response = ServerEndpoint.QueryAsync(port,lifetime.Token,name,protocol);
        try
        {
            while (!response.IsCompleted)
            {
                // When the socket wins, UntilAsync takes over exactly this pending
                // read. Waiting for another console line here would deadlock a quiet server.
                if (await Task.WhenAny(response,Next()) == response) break;
                if (await ConsumeAsync() == null) break;
            }
        }
        catch
        {
            await lifetime.CancelAsync();
            try { await response; }
            catch (Exception e) when (e is not OutOfMemoryException) { } // preserve console failure
            throw;
        }
        return await response;
    }

    // Only a failed attempt can leave a read in flight. The process has exited
    // before this is called, so no consumer is left racing stream disposal.
    internal async Task FinishAsync()
    {
        if (pending == null) return;
        try { await pending; }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Runner.Tests")]

namespace Runner.Minecraft;

internal sealed record ServerListener(int Pid, string Address, int Port);
internal sealed record ServerVersion(string Name, int Protocol)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool? PreventsChatReports { get; init; }
}

internal static class ServerEndpoint
{
    // Read Windows' TCP_TABLE_OWNER_PID_LISTENER. The JVM uses the IPv4 stack, so
    // the table must contain exactly the requested loopback endpoint for this PID.
    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sort,
        int family, int tableClass, int reserved);

    private static ServerListener[] Listeners()
    {
        const int insufficientBuffer = 122;
        int size = 0;
        byte[]? buffer = null;
        for (int retry = 0; retry < 5; retry++)
        {
            int result = GetExtendedTcpTable(buffer, ref size, false, (int)AddressFamily.InterNetwork, 3, 0);
            if (result == 0 && buffer != null) return ParseListeners(buffer);
            if (result != insufficientBuffer || size is < 4 or > 16 * 1024 * 1024)
                throw new IOException($"读取本机专服端口归属失败 ({result})");
            buffer = new byte[size];
        }
        throw new IOException("本机端口状态持续变化，未能确认监听进程");
    }

    internal static ServerListener[] ParseListeners(ReadOnlySpan<byte> table)
    {
        const int rowSize = 24;
        int count = table.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(table) : -1;
        if (count < 0 || count > (table.Length - 4) / rowSize) throw new InvalidDataException("端口表不完整");
        var result = new ServerListener[count];
        for (int i = 0; i < count; i++)
        {
            var row = table.Slice(4 + rowSize * i, rowSize);
            result[i] = new ServerListener(BinaryPrimitives.ReadInt32LittleEndian(row[20..]),
                new IPAddress(row.Slice(4, 4)).ToString(), BinaryPrimitives.ReadUInt16BigEndian(row[8..]));
        }
        return result;
    }

    public static ServerListener Owner(int pid, int port)
    {
        var owners = Listeners().Where(row => row.Pid == pid ||
            row.Port == port && row.Address is "127.0.0.1" or "0.0.0.0").ToArray();
        if (owners.Length != 1 || owners[0] != new ServerListener(pid, "127.0.0.1", port))
            throw new InvalidDataException("监听进程或地址与本次专服不一致");
        return owners[0];
    }

    public static bool Released(int port) =>
        Listeners().All(row => row.Port != port || row.Address is not ("127.0.0.1" or "0.0.0.0"));

    // The caller verifies port ownership immediately before the status exchange.
    public static async Task<ServerVersion> QueryAsync(int port, CancellationToken ct,
        string expectedName = "1.20.1", int expectedProtocol = 763)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        using var stream = client.GetStream();
        // All supported Play versions encode the protocol as a two-byte VarInt.
        if (expectedProtocol is < 128 or > 16383) throw new ArgumentOutOfRangeException(nameof(expectedProtocol));
        byte[] request = [16, 0, (byte)(128 | (expectedProtocol & 127)), (byte)(expectedProtocol >> 7),
            9, .. "127.0.0.1"u8, (byte)(port >> 8), (byte)port, 1, 1, 0];
        await stream.WriteAsync(request, deadline.Token);
        return await ReadVersionAsync(stream, deadline.Token, expectedName, expectedProtocol);
    }

    internal static async Task<ServerVersion> ReadVersionAsync(Stream input, CancellationToken ct,
        string expectedName = "1.20.1", int expectedProtocol = 763)
    {
        int length = 0;
        var prefix = new byte[1];
        for (int shift = 0; ; shift += 7)
        {
            if (shift > 14) throw new InvalidDataException("专服状态包长度编码错误");
            await input.ReadExactlyAsync(prefix, ct);
            length |= (prefix[0] & 127) << shift;
            if (prefix[0] < 128) break;
        }
        if (length is < 2 or > 1048576) throw new InvalidDataException("专服状态包长度错误");
        var packet = new byte[length];
        await input.ReadExactlyAsync(packet, ct);
        using var reader = new BinaryReader(new MemoryStream(packet));
        if (reader.Read7BitEncodedInt() != 0 || reader.Read7BitEncodedInt() != length - reader.BaseStream.Position)
            throw new InvalidDataException("专服状态包不完整或类型错误");
        using var doc = JsonDocument.Parse(packet.AsMemory((int)reader.BaseStream.Position),
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
        if (!doc.RootElement.TryGetProperty("version", out var version) ||
            !version.TryGetProperty("name", out var name) || name.GetString() != expectedName ||
            !version.TryGetProperty("protocol", out var protocol) || !protocol.TryGetInt32(out int value) || value != expectedProtocol)
            throw new InvalidDataException($"专服状态查询未确认 Minecraft {expectedName} 协议 {expectedProtocol}");
        return new ServerVersion(name.GetString()!, value)
        {
            PreventsChatReports = doc.RootElement.TryGetProperty("preventsChatReports", out var prevents) &&
                prevents.ValueKind is JsonValueKind.True or JsonValueKind.False ? prevents.GetBoolean() : null
        };
    }
}

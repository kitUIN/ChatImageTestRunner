using Runner.Core;

namespace Runner.Multiplayer;

internal sealed class EventCursor(WireEvent[] rows)
{
    private int index;
    public string? Next => index == rows.Length ? null : rows[index].Kind;

    public WireEvent Take(string kind)
    {
        if (Next != kind) throw new InvalidDataException($"缺少 {kind} 或事件顺序错误");
        return rows[index++];
    }

    public void Finish()
    {
        if (Next != null) throw new InvalidDataException("本步出现额外的联机事件");
    }
}

internal sealed record Limits(int Features, int Chunk, int Upload, int Download)
{
    public static Limits Negotiate(EventCursor events, bool rawOnly = false)
    {
        const int directional = 16;
        var hello = events.Take("HELLO");
        var welcome = events.Take("WELCOME");
        int offered = hello.Number("features"), selected = welcome.Number("features");
        int file = hello.Number("max_file"), server = welcome.Number("max_file");
        int chunk = welcome.Number("max_chunk");
        bool separate = (selected & directional) != 0;
        if (offered is < 0 or > 255 || rawOnly && (offered & 3) != 0 ||
            (selected & ~(7 | directional)) != 0 || (selected & ~offered) != 0 ||
            chunk < 4096 || chunk > hello.Number("max_chunk") || hello.Number("max_chunk") > 24576 ||
            file is <= 0 or > (16 << 20) || server is <= 0 or > (16 << 20) || !separate && server > file)
            throw new InvalidDataException("V2 协商的功能、分片或文件大小限制无效");
        return new Limits(selected, chunk, server, separate ? file : server);
    }
}

internal static class TransportProof
{
    // null reference means PUT. Cut 1 also covers R05 at the second incoming DATA.
    // FIN may precede the final ACK on either side, but never the last DATA.
    public static (WireEvent Terminal, long Finished) Check(EventCursor events, Limits limits, byte[] source,
        bool multi, string? reference = null, int cut = 0)
    {
        bool upload = reference == null;
        var first = events.Take(upload ? "PUT" : "GET");
        var meta = events.Take(upload ? "ACCEPT" : "META");
        var digest = Protocol.Hash(source);
        var file = upload ? first : meta;
        int chunk = meta.Number("chunk_size");
        if (first.Id != meta.Id || chunk < 4096 || chunk > limits.Chunk || meta.Number("start") != 0 ||
            file.Number("size") != source.Length || file.Hash != digest || source.Length <= 0 ||
            source.Length > (upload ? limits.Upload : limits.Download) ||
            !upload && (first.Ref != reference || meta.Ref != reference))
            throw new InvalidDataException("V2 文件、引用、摘要或协商参数不符");

        int count = (source.Length + chunk - 1) / chunk;
        if (multi && count < 2) throw new InvalidDataException("大 GIF 未分片传输");
        var seen = new HashSet<int>();
        int ack = -1;
        long finished = -1;
        while (events.Next is "DATA" or "ACK" or "NACK" or "FIN")
        {
            var row = events.Take(events.Next);
            if (row.Id != first.Id) throw new InvalidDataException("分片混用了不同的传输编号");
            switch (row.Kind)
            {
                case "ACK":
                    int next = row.Number("next");
                    if (next < 0 || next < ack || next > count || !upload && ack < 0 && next != 0)
                        throw new InvalidDataException("V2 确认进度异常");
                    for (int n = Math.Max(0, ack); n < next; n++)
                        if (!seen.Contains(n)) throw new InvalidDataException("确认了未传输的分片");
                    ack = next;
                    break;
                case "NACK":
                    int previous = -1;
                    var missing = row.Json.GetProperty("missing");
                    if (missing.GetArrayLength() is < 1 or > 32) throw new InvalidDataException("缺片请求数量异常");
                    foreach (var item in missing.EnumerateArray())
                    {
                        int n = item.GetInt32();
                        if (n < ack || n <= previous || n >= count) throw new InvalidDataException("缺片请求序号异常");
                        previous = n;
                    }
                    break;
                case "DATA":
                    int index = row.Number("index");
                    if (index < 0 || index >= count || finished >= 0 || !upload && ack < 0 || cut > 0 && index != seen.Count)
                        throw new InvalidDataException("V2 分片序号或时机异常");
                    var piece = source.AsSpan(index * chunk, Math.Min(chunk, source.Length - index * chunk));
                    int codec = row.Number("codec"), wire = row.Number("wire_len");
                    bool valid = codec == 0 ? wire == piece.Length :
                        codec is 1 or 2 && (limits.Features & codec) != 0 && wire > 0 && wire < piece.Length;
                    if (!valid || row.Number("raw_len") != piece.Length || row.Hash != Protocol.Hash(piece))
                        throw new InvalidDataException("V2 分片字节、长度或压缩方式错误");
                    seen.Add(index);
                    break;
                case "FIN":
                    if (seen.Count != count || finished >= 0 || cut == 1)
                        throw new InvalidDataException("V2 完成帧过早或重复");
                    finished = row.Time;
                    break;
            }
        }
        if (cut == 1 ? seen.Count != 1 || seen.Count >= count : finished < 0)
            throw new InvalidDataException("V2 数据未完整传输或未在第二片前中断");
        var terminal = events.Take(cut > 0 ? upload ? "DISCONNECTED" : "DOWNLOAD_CUT" : upload ? "STORED" : "RECEIVED");
        if (!upload && cut > 0)
        {
            // The observer can see DATA(1) before the client's delayed ACK(1).
            // Require that the client actually consumed DATA(0) before shutdown.
            if (ack == 0)
            {
                var delayed = events.Take("ACK");
                if (delayed.Id != first.Id) throw new InvalidDataException("下载确认引用其他传输");
                ack = delayed.Number("next");
            }
            if (cut != 1 || terminal.Number("index") != 1 || ack != 1)
                throw new InvalidDataException("未在接收第二片前中断下载");
        }
        if (terminal.Id != first.Id || upload && cut == 0 &&
            (terminal.Hash != digest || terminal.Number("size") != source.Length || terminal.Number("ttl_seconds") < 0))
            throw new InvalidDataException("V2 传输结束事件不符");
        return (terminal, finished);
    }
}

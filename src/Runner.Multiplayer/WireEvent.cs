using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;

namespace Runner.Multiplayer;

internal readonly record struct WireEvent(JsonElement Json)
{
    public int Number(string name) => Json.GetProperty(name).GetInt32();
    public string Text(string name) => Json.GetProperty(name).GetString() ?? throw new InvalidDataException("联机事件字段为空");
    public bool Flag(string name) => Json.GetProperty(name).GetBoolean();
    public long Time => Json.GetProperty("monotonic_ns").GetInt64();
    public int Step => Number("step");
    public int Seq => Number("seq");
    public string Kind => Text("type");
    public string Id => Text("transfer_id");
    public string Ref => Text("ref");
    public string Hash => Text("sha256");

    private const string Common = " endpoint session_id case_id step generation seq monotonic_ns type ";
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 3 };
    private static readonly Regex Reference = new(@"\Aci://[a-f0-9]{32}\.(?:png|gif)\z");
    private static readonly Regex Attachment = new(@"\A\[\[CICode,url=ci://[a-f0-9]{32}\.(?:png|gif),name=Probe-[1-7]\]\]\z");

    public static WireEvent Breakpoint(string path)
    {
        var row = new WireEvent(JsonElement.Parse(ReadBytes(path, 1024), Options));
        row.Validate(true);
        return row;
    }

    public static byte[] ReadBytes(string path, int max, bool live = false)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("联机证据不允许链接");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, live ? FileShare.ReadWrite : FileShare.Read);
        var length = stream.Length;
        if (length > max) throw new InvalidDataException("联机证据文件过大");
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // The JVM flushes every JSON object followed by a newline. Only a live read
    // may omit the incomplete tail. Never forward arbitrary chat or log text.
    public static WireEvent[] Read(string path, bool live = false)
    {
        if (live && !File.Exists(path)) return [];
        var bytes = ReadBytes(path, 2 << 20, live);
        var rows = new List<WireEvent>();
        int offset = 0;
        while (Array.IndexOf(bytes, (byte)'\n', offset) is var end && end >= 0)
        {
            if (end - offset > 4096 || rows.Count >= 4096)
                throw new InvalidDataException("联机事件超出上限");
            var row = new WireEvent(JsonElement.Parse(bytes.AsSpan(offset, end - offset), Options));
            row.Validate(false);
            rows.Add(row);
            offset = end + 1;
        }
        if (!live && (offset != bytes.Length || rows.Count == 0))
            throw new InvalidDataException("联机事件缺失或结尾不完整");
        return rows.ToArray();
    }

    internal void Validate(bool breakpoint)
    {
        var fields = Kind switch
        {
            "LOADED" => "node lease_id jar_sha256 runtime_mc",
            "JOINED" => Step == 0 ? "player world" : "player world barrier",
            "HELLO" or "WELCOME" => "features max_chunk max_file",
            "TEXT_SENT" or "CHAT_SENT" or "SUGGEST" => "message",
            "TEXT_RECEIVED" or "CHAT_RECEIVED" => "message from",
            "INTERRUPT_BEGIN" or "BEGIN" or "PERMITTED" or "LEFT" => "barrier",
            "RAW_LEAVE" or "RAW_ONLY" => "barrier",
            "DUPLEX_BEGIN" => "barrier file_name",
            "ACCEPT_HELD" => "transfer_id",
            "UNLOCKED" => "transfer_id barrier",
            "DOWNLOAD_CUT" => "transfer_id index",
            "DISCARDED" => "ref samples disk_delta",
            "OFFLINE" => "",
            "SOURCE_MOVED" => "barrier original_missing sha256",
            "HOVER" or "PREVIEW_DONE" => "ref",
            "CACHE" => "ref sha256",
            "DISCONNECTED" or "FIN" or "RECEIVED" => "transfer_id",
            "DRAINED" => "transfer_id draft_unchanged",
            "PUT" => "transfer_id size sha256",
            "ACCEPT" => "transfer_id chunk_size start",
            "GET" => "transfer_id ref",
            "META" => "transfer_id ref size sha256 chunk_size start",
            "DATA" => "transfer_id index codec wire_len raw_len sha256",
            "ACK" => "transfer_id next",
            "NACK" => "transfer_id missing",
            "STORED" => "transfer_id ref size sha256 ttl_seconds",
            "UPLOAD_CUT" => "transfer_id barrier",
            "STORED_HELD" => "transfer_id barrier ref sha256 ttl_seconds",
            _ => throw new InvalidDataException("驱动报告了异常联机事件")
        };
        if (breakpoint != (Kind is "UPLOAD_CUT" or "STORED_HELD"))
            throw new InvalidDataException("联机断点证据位置错误");
        var allowed = (breakpoint ? " type " : Common) + (fields.Length == 0 ? "" : fields + " ");
        int count = 0;
        foreach (var field in Json.EnumerateObject())
        {
            count++;
            var name = field.Name;
            if (name.Contains(' ') || !allowed.Contains(" " + name + " ", StringComparison.Ordinal))
                throw new InvalidDataException("联机事件含未知字段");
            bool safe = name switch
            {
                "message" => Kind is "TEXT_SENT" or "TEXT_RECEIVED"
                    ? Regex.IsMatch(Text(name), @"\Aci-[0-9]{8}-[0-9]{6}-[a-f0-9]{8}-[AB]\z")
                    : Attachment.IsMatch(Text(name)),
                "ref" => Reference.IsMatch(Ref),
                "file_name" => Text(name) == "shared.gif",
                "transfer_id" or "from" or "player" or "lease_id" or "node" =>
                    Text(name) is { Length: 32 } id && id.All(char.IsAsciiHexDigitLower) && id.Any(c => c != '0'),
                "sha256" or "jar_sha256" => Protocol.IsSha(Text(name)),
                "endpoint" or "session_id" or "case_id" or "world" or "runtime_mc" or "type" =>
                    Regex.IsMatch(Text(name), @"\A[a-zA-Z0-9_.-]{1,96}\z"),
                "monotonic_ns" => Time >= 0,
                "draft_unchanged" or "original_missing" => field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "missing" => field.Value.EnumerateArray().All(v => v.TryGetInt32(out _)),
                _ => field.Value.TryGetInt32(out _)
            };
            if (!safe) throw new InvalidDataException("联机事件含非测试消息或参数无效");
        }
        if (count != allowed.Count(c => c == ' ') - 1)
            throw new InvalidDataException("联机事件缺少必要字段");
    }
}

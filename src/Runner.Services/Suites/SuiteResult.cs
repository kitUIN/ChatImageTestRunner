using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Runner.Services.Suites;

public sealed record SuiteItemResult(string Id, string Status, string Detail, int Attempts = 0,
    bool Unstable = false, string? JobId = null, string? EvidencePath = null, string? ReleaseSha256 = null,
    string? Node = null, string? Scope = null, string? EvidenceSha256 = null);

public sealed record SuiteTaskResult(string Id, string Kind, string Status, SuiteItemResult[] Items,
    string? Detail = null, string? BatchId = null, string? ReportPath = null, int? VerifiedCases = null);

public sealed record SuiteResult(int Version, string Name, string RunId, string PlanSha256,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt, string Status, int ExitCode,
    string ResultPath, SuiteTaskResult[] Tasks, string? Target = null, string? Detail = null)
{
    public Dictionary<string, int> Counts => Tasks.SelectMany(t => t.Items).GroupBy(i => i.Status)
        .ToDictionary(g => g.Key, g => g.Count());

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };
    private static readonly JsonSerializerOptions Indented = new(Json) { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static string Folder(string dataDir, string runId)
    {
        if (!Guid.TryParseExact(runId, "N", out _)) throw new ArgumentException("运行编号无效");
        return Path.GetFullPath(Path.Combine(dataDir, "reports", "suite-" + runId));
    }

    public static SuiteResult Read(string dataDir, string runId)
    {
        var path = Path.Combine(Folder(dataDir, runId), "result.json");
        if (!File.Exists(path)) throw new FileNotFoundException("未找到最终结果，请检查运行编号和数据目录，或等待本轮结束");
        var result = JsonSerializer.Deserialize<SuiteResult>(File.ReadAllBytes(path), Json);
        if (result?.RunId != runId || result.Version != 1) throw new InvalidDataException("运行编号或报告版本不匹配");
        return result;
    }

    public void Publish()
    {
        // The final file is the completion signal. Never expose a partially written result.
        string temp = ResultPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, Indented));
        File.Move(temp, ResultPath);
    }
}

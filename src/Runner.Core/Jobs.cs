namespace Runner.Core;

public sealed record JobView(string Id, string Status, string Step, string Node, string ReportPath, string EvidencePath,
    string Cases = "boot", string BatchId = "", int Attempt = 0)
{
    public bool Finished => Status is "PASS" or "FAIL" or "BLOCKED" or "CANCELLED";
}

public sealed record CaseOutcome(string Case, string Status, string Detail, string RunId, string Node, int Attempt);
public sealed record Job(string Project, JobView View, int Attempt = 0, Assignment? Owner = null,
    DateTimeOffset? Expires = null, BootPlan? Plan = null, string? Receipt = null, string? FrameSha256 = null,
    string Mode = "fast", bool BuildFromSource = false, CaseOutcome[]? Outcomes = null,
    bool StrictRelease = false, string? BatchCases = null);

public sealed record PreparedBoot(BootPlan Plan, IReadOnlyDictionary<string, string> Sources);

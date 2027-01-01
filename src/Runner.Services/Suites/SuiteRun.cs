using System.Text;
using Runner.Build;
using Runner.Core;
using Runner.Reporting;
using Runner.Services.Compatibility;

namespace Runner.Services.Suites;

// Trusted controller settings are supplied separately from the submitted plan.
public sealed record SuiteInputs(string? Project = null, string? Manifest = null, string? Inventory = null,
    string? Csv = null, bool Build = false, int MaxParallel = 8, string? Drivers = null, MatrixSettings? Settings = null);

public sealed record SuitePreview(string Id, string Kind, string[] Items, int Blocked, int Sessions,
    TestPlan? Check = null, CompatPlan? Compatibility = null, MatrixRuntime? Matrix = null);

public sealed partial class SuiteRun
{
    private readonly byte[] source;
    private readonly SuiteInputs inputs;
    private readonly ReleaseCatalog? catalog;
    public string Name { get; }
    public string PlanSha256 { get; }
    public IReadOnlyList<SuitePreview> Tasks { get; }
    private bool HasChecks => Tasks.Any(t => t.Check is { NoChanges: false });
    public bool NeedsController => HasChecks || Tasks.Any(t => t.Matrix != null);

    public static SuiteRun Load(string path, SuiteInputs inputs, CancellationToken ct, bool checksOnly = false)
    {
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > 1024 * 1024) throw new InvalidDataException("计划必须为非空 UTF-8 JSON，最大 1 MiB");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        var utf8 = new UTF8Encoding(false, true);
        var text = utf8.GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
        var plan = SuitePlan.Parse(text);
        if (checksOnly && plan.Tasks.Any(task => task.Kind != "check"))
            throw new InvalidDataException("基础回归计划仅接受 check 任务");
        return new SuiteRun(bytes, plan, inputs, ct);
    }

    public string Stage(string dataDir, string runId)
    {
        var folder = SuiteResult.Folder(dataDir, runId);
        Directory.CreateDirectory(folder);
        using var file = new FileStream(Path.Combine(folder, "plan.json"), FileMode.CreateNew, FileAccess.Write);
        file.Write(source);
        return folder;
    }

    private SuiteRun(byte[] source, SuitePlan plan, SuiteInputs inputs, CancellationToken ct)
    {
        this.source = source;
        this.inputs = inputs;
        PlanSha256 = Protocol.Hash(source);
        Name = plan.Name;
        if (inputs.MaxParallel <= 0) throw new ArgumentException("--max-parallel 必须为正数");
        static string Required(string? value, string name) => !string.IsNullOrWhiteSpace(value) ? value :
            throw new ArgumentException($"计划需要指定 {name}");

        if (plan.Tasks.Any(t => t.Kind == "inspect"))
            catalog = new ReleaseCatalog(Required(inputs.Manifest, "发行清单 --manifest"));

        // Inspect each installation once even when multiple tasks reference the same CSV row.
        CompatPlan? matrix = null;
        var compat = plan.Tasks.Where(t => t.Kind == "compat").ToArray();
        if (compat.Length > 0)
        {
            var csv = inputs.Csv ?? Path.Combine(Required(inputs.Project, "工程目录 --project 或兼容计划 --csv"),
                "docs", "ChatImage-Compatibility-Plan.csv");
            string? ids = compat.Any(t => t.Ids == null) ? null :
                string.Join(',', compat.SelectMany(t => t.Ids!).Distinct());
            matrix = CompatPlan.Load(csv, Required(inputs.Manifest, "发行清单 --manifest"),
                Required(inputs.Inventory, "环境清单 --inventory"), ids, ct);
        }

        var tasks = new List<SuitePreview>();
        foreach (var task in plan.Tasks)
        {
            ct.ThrowIfCancellationRequested();
            switch (task.Kind)
            {
                case "check":
                    var check = Reports.Plan(task.Mode!, task.Cases ?? [], task.ChangedPaths);
                    tasks.Add(new(task.Id, task.Kind, check.Cases, check.Unimplemented.Length,
                        check.Sessions.Count, Check: check));
                    break;
                case "inspect":
                    var targets = catalog!.Targets.ToArray();
                    ValidateSelection(task.Id, task.Targets, targets);
                    tasks.Add(new(task.Id, task.Kind, task.Targets ?? targets, 0, 0));
                    break;
                case "matrix":
                    (inputs.Settings ?? new(inputs.MaxParallel)).Validate();
                    var csv = inputs.Csv ?? Path.Combine(Required(inputs.Project, "工程目录 --project 或兼容计划 --csv"),
                        "docs", "ChatImage-Compatibility-Plan.csv");
                    var full = new MatrixRuntime(new(csv, Required(inputs.Manifest, "发行清单 --manifest"),
                        inputs.Inventory, inputs.Drivers, inputs.Project), task.Ids == null ? null : string.Join(',', task.Ids), false, ct);
                    tasks.Add(new(task.Id, task.Kind, full.Plan.Items.Select(i => i.Id).ToArray(),
                        full.Plan.Items.Count(i => i.Blocker != null), full.Plan.Items.Length, Matrix: full));
                    break;
                case "compat":
                    ValidateSelection(task.Id, task.Ids, matrix!.Items.Select(i => i.Id));
                    var subset = task.Ids == null ? matrix :
                        matrix with { Items = matrix.Items.Where(i => task.Ids.Contains(i.Id)).ToArray() };
                    tasks.Add(new(task.Id, task.Kind, subset.Items.Select(i => i.Id).ToArray(), subset.Blocked,
                        subset.Ready, Compatibility: subset));
                    break;
                default: throw new InvalidDataException($"未知任务类型 {task.Kind}");
            }
        }
        Tasks = tasks.AsReadOnly();
    }

    private static void ValidateSelection(string id, string[]? selected, IEnumerable<string> available)
    {
        if (selected?.Except(available).FirstOrDefault() is { } unknown)
            throw new InvalidDataException($"任务 {id} 在清单中找不到 {unknown}");
    }
}

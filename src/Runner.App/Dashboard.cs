using CommunityToolkit.Mvvm.ComponentModel;
using Runner.Core;
using Runner.Services;

namespace Runner.App;

public sealed record JobRow(JobView Job, bool Controller)
{
    public bool CanCancel => Controller && !Job.Finished;
    public bool CanRetry => Controller && Job.Status is "FAIL" or "BLOCKED" or "CANCELLED";
    public bool HasReport => !string.IsNullOrEmpty(Job.ReportPath);
    public bool HasEvidence => !string.IsNullOrEmpty(Job.EvidencePath);
    public string Summary => $"{Job.Cases}   ·   {Job.Id[..Math.Min(10, Job.Id.Length)]}   ·   #{Math.Max(1, Job.Attempt)}"
        + (string.IsNullOrEmpty(Job.BatchId) ? "" : $"   /   {Job.BatchId[..Math.Min(10, Job.BatchId.Length)]}");
    public string Step => string.IsNullOrEmpty(Job.Node) ? Job.Step : $"{Job.Node}   ·   {Job.Step}";
    public string Color => Job.Status switch
    {
        "PASS" => "#10865D",
        "FAIL" => "#D54245",
        "BLOCKED" or "CANCELLED" => "#BE700F",
        _ => "#2081CA"
    };
}

public sealed record BatchRow(BatchView Batch)
{
    public string Title => $"{Batch.Mode}   ·   {Batch.Status}   ·   {Batch.Id[..Math.Min(10, Batch.Id.Length)]}";
    public bool HasReport => !string.IsNullOrWhiteSpace(Batch.ReportPath);
}

public sealed partial class Dashboard : ObservableObject
{
    [ObservableProperty] public partial string Project { get; set; } = "";
    [ObservableProperty] public partial string Activity { get; set; } = "";
    [ObservableProperty] public partial bool Running { get; set; }
    [ObservableProperty] public partial bool ReducedMotion { get; set; }
    [ObservableProperty] public partial IReadOnlyList<BatchRow> Batches { get; set; } = [];
    [ObservableProperty] public partial string WorkerStatus { get; set; } = "";
    [ObservableProperty] public partial string EnvironmentSummary { get; set; } = "";
    [ObservableProperty] public partial string CacheSize { get; set; } = "…";
    [ObservableProperty] public partial string Log { get; set; } = "";
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string Fingerprint { get; set; } = "";
    [ObservableProperty] public partial bool Listening { get; set; }
    [ObservableProperty] public partial bool Paired { get; set; }
    [ObservableProperty] public partial bool Controller { get; set; }
    [ObservableProperty] public partial bool Worker { get; set; }
    [ObservableProperty] public partial bool HasDevices { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial IReadOnlyList<DeviceView> Devices { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<JobRow> Jobs { get; set; } = [];

    public void Refresh(RunnerHost host, bool replacingPairing, bool english)
    {
        if (Controller)
        {
            Address = host.Address;
            Fingerprint = host.Fingerprint;
            Listening = !string.IsNullOrEmpty(Address);
            var devices = host.Devices;
            if (!Devices.SequenceEqual(devices)) Devices = devices;
            HasDevices = devices.Count > 0;
        }
        else if (Worker)
        {
            WorkerStatus = host.WorkerStatus;
            Paired = host.IsPaired && !replacingPairing;
            Address = host.PairedAddress;
        }

        var (jobs, batches) = Controller ? host.ReadDashboard() :
            (host.IsPaired ? host.Jobs : Array.Empty<JobView>(), Array.Empty<BatchView>());
        if (Jobs.Any(row => row.Controller != Controller) || !Jobs.Select(row => row.Job).SequenceEqual(jobs))
            Jobs = jobs.Select(job => new JobRow(job, Controller)).ToList();
        if (!Batches.Select(b => b.Batch).SequenceEqual(batches))
            Batches = batches.Select(b => new BatchRow(b)).ToArray();
        var running = jobs.Count(j => j.Status == "RUNNING");
        var waiting = jobs.Count(j => !j.Finished) - running;
        var finished = jobs.Count(j => j.Finished);
        Running = running > 0;
        Activity = english
            ? $"Running {running}     /     Preparing or queued {waiting}     /     Finished {finished}"
            : $"运行中 {running}     /     准备和等待中 {waiting}     /     已结束 {finished}";
        Log = string.Join(Environment.NewLine, host.Logs.Take(200));
    }
}

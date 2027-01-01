#:property PublishAot=false
#:project ../src/Runner.Services/Runner.Services.csproj
using System.Text.Json;
using Runner.Services;
using Runner.Services.Compatibility;

// An opt-in live test. The worker owns all JVMs. Neither process creates consent.
if (args.Length != 5) throw new ArgumentException("Expected PROJECT MANIFEST INVENTORY IDS EMPTY_OUTPUT");
string project = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[4]);
if (Directory.Exists(output)) throw new IOException("Choose a new output directory.");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(25));
var inputs = new MatrixInputs(Path.Combine(project, "docs/ChatImage-Compatibility-Plan.csv"), args[1]);
var controller = new MatrixRuntime(inputs, args[3], true, timeout.Token);
var executor = new MatrixRuntime(inputs with { Inventory = args[2] }, args[3], true, timeout.Token);
if (executor.Ready != controller.Plan.Items.Length)
    throw new InvalidDataException(JsonSerializer.Serialize(executor.Missing));

await using var main = new RunnerHost(Path.Combine(output, "controller"), localEnabled: false, deferController: true);
await using var worker = new RunnerHost(Path.Combine(output, "worker"), localEnabled: false, deferController: true)
    { AllowServer = true, MemoryLimitMb = 8192 };
worker.UseProjectConsent(project);
await main.ListenAsync("https://127.0.0.1:0");
await worker.PairAsync(main.Address, main.Fingerprint, main.CreatePairingCode(), "matrix-loopback");
var task = worker.RunMatrixWorkerAsync(executor, 2, false, timeout.Token);
try
{
    var result = await main.RunMatrixAsync(controller, new(2, 0, 45), null, false, timeout.Token);
    Console.WriteLine(JsonSerializer.Serialize(new { result.Batch, result.Status, result.Counts, result.ReportPath }));
    if (result.Status != "PASS" || result.Rows.Any(row => row.Lease?.Node != main.Devices.Single().Id ||
        row.Evidence == null || row.Attempts != 1)) return 1;
    var recovered = await main.RunMatrixAsync(controller, new(), result.Batch, false, timeout.Token);
    if (recovered.Status != "PASS" || !result.Rows.SequenceEqual(recovered.Rows))
        throw new InvalidDataException("Resume replay changed the completed result.");
    return 0;
}
finally
{
    await timeout.CancelAsync();
    await task;
}

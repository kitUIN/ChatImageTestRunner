#:property PublishAot=false
#:project ../src/Runner.Services/Runner.Services.csproj
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Runner.Services;
using Runner.Services.Compatibility;

// Explicit live acceptance. Only a new loopback identity, never the user's production cluster.
if (args.Length != 5) throw new ArgumentException("Expected CLI PROJECT CATALOG PLAN NEW_OUTPUT");
string cli = Path.GetFullPath(args[0]), project = Path.GetFullPath(args[1]), catalog = Path.GetFullPath(args[2]),
    output = Path.GetFullPath(args[4]), agent = Path.Combine(output,"agent");
if (Directory.Exists(output)) throw new IOException("Choose an empty test directory");
var plan = ManagedPlan.Read(args[3]);
if (plan.Items is not ["P07.K16.V37"] || plan.ReuseBatch != null) throw new ArgumentException("Expected the isolated P07 fixture");
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
var runtime = MatrixRuntime.Open(plan, catalog, limit.Token, loopback: true);
string trust = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(catalog)));
await using var main = new RunnerHost(Path.Combine(output,"main"), true, true, false)
    { AllowServer = true, AllowNetwork = true, MemoryLimitMb = 4096 };
main.UseProjectConsent(project);
await main.ListenAsync("https://127.0.0.1:0");
await using (var first = new RunnerHost(agent, false, true, false))
    await first.PairAsync(main.Address, main.Fingerprint, main.CreatePairingCode(), "isolated-test");
var start = new ProcessStartInfo(cli) { UseShellExecute=false, CreateNoWindow=true };
foreach (string arg in new[] { "agent","--data-dir",agent,"--consent-project",project,"--allow-server","--allow-network",
    "--once","--trust-catalog",trust }) start.ArgumentList.Add(arg);
var task = main.RunMatrixAsync(runtime, new(2, 0, 60, Strict:true), null, false, limit.Token);
using var process = Process.Start(start)!;
try
{
    var result = await task;
    Console.WriteLine(JsonSerializer.Serialize(new { result.Status, result.Batch, result.Counts, result.ReportPath }));
    if (result.Rows is not [{Lease.Node:"local",Status:"PASS"}, {Lease.Node:not "local",Status:"PASS"}]) return 1;
    var verified = MatrixResult.Read(main.DataDir, result.Batch, true);
    var resumed = await main.RunMatrixAsync(runtime, new(), result.Batch, false, limit.Token);
    if (!verified.Rows.SequenceEqual(resumed.Rows)) throw new InvalidDataException("Re-ran stable evidence");
    return 0;
}
finally
{
    if (!process.HasExited) { try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { process.Kill(true); } }
}

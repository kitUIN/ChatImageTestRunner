# Run a full batch on a separate loopback Worker. PowerShell 7 and a pre-existing
# local test-server opt-in for this ChatImage checkout are required on the test PC.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Controller,
    [Parameter(Mandatory)][string]$Worker,
    [string]$Cases,
    [string]$ExpectedRelease,
    [int]$TimeoutSeconds = 2700
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path (Join-Path $PSScriptRoot '../artifacts/win-x64/Cli/Runner.Cli.exe')).Path
$project = (Resolve-Path $Project).Path
$controller = [IO.Path]::GetFullPath($Controller)
$worker = [IO.Path]::GetFullPath($Worker)
if ($controller -eq $worker) { throw 'Use different state directories.' }
$selection = @('--mode','full')
if ($Cases) { $selection += @('--cases',$Cases) }
$plan = & $exe plan @selection | ConvertFrom-Json
$servers = $plan.sessions | Where-Object { $_.serverSlots -gt 0 }
if ($servers) {
    $consent = Get-Content -Raw -LiteralPath (Join-Path $Project 'tests/.local/eula.json') | ConvertFrom-Json
    if ($consent.accepted -isnot [bool] -or !$consent.accepted -or $consent.url -cne 'https://www.minecraft.net/eula') {
        throw 'No valid local project opt-in for server tests.'
    }
}

function Start-SuiteProcess([string[]]$Arguments,[switch]$Execute) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    if ($Execute) {
        $info.WorkingDirectory = Split-Path -Parent $exe
        $info.Environment['PATH'] = [Environment]::SystemDirectory
        foreach ($key in @($info.Environment.Keys)) {
            if ($key -match 'JAVA|JDK|GRADLE|DOTNET|MAVEN|PYTHON') { [void]$info.Environment.Remove($key) }
        }
    }
    return [Diagnostics.Process]::Start($info)
}

$node = $null
$server = Start-SuiteProcess (@('check','--project',$project,'--build','--data-dir',$controller,
    '--no-local','--listen','https://127.0.0.1:0','--timeout',"$TimeoutSeconds") + $selection)
try {
    $errors = $server.StandardError.ReadToEndAsync()
    $invite = $server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(60)).GetAwaiter().GetResult() | ConvertFrom-Json
    if (!$invite.address) { throw "Controller failed. $($errors.Result)" }
    $output = $server.StandardOutput.ReadToEndAsync()
    $first = $true
    $limit = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds + 60)
    while (!$server.HasExited) {
        if ([DateTime]::UtcNow -gt $limit) { throw 'Controller timed out.' }
        $parameters = @('worker','--once','--memory','8192','--data-dir',$worker)
        if ($servers) { $parameters += @('--allow-server','--allow-network','--consent-project',$project) }
        if ($first) { $parameters += @('--name','SuiteWorker','--address',$invite.address,'--fingerprint',$invite.fingerprint) }
        $node = Start-SuiteProcess $parameters -Execute
        if ($first) { $node.StandardInput.WriteLine($invite.pairingCode); $first = $false }
        $node.StandardInput.Close()
        $workerOut = $node.StandardOutput.ReadToEndAsync()
        $workerErr = $node.StandardError.ReadToEndAsync()
        while (!$node.WaitForExit(500)) {
            if ($server.HasExited -or [DateTime]::UtcNow -gt $limit) { break }
        }
        if ($server.HasExited -and !$node.WaitForExit(5000)) { break }
        if (!$node.HasExited) { throw 'Worker timed out.' }
        if ($node.ExitCode -gt 1) { throw "Worker failed. $($workerErr.Result)" }
        $returned = ($workerOut.Result.Trim() -split "\r?\n")[-1] | ConvertFrom-Json
        Write-Host "$($returned.cases) $($returned.status)"
        $node.Dispose()
        $node = $null
        if ($server.WaitForExit(1000)) { break }
    }
    Write-Host $errors.Result
    $batch = $output.Result | ConvertFrom-Json
    if (!$batch.id) { throw 'Missing batch receipt' }
    $jobs = & $exe status --data-dir $controller | ConvertFrom-Json
    $jobs = @($jobs | Where-Object batchId -eq $batch.id)
    if ($jobs.Count -ne $plan.sessions.Count) { throw 'Session coverage mismatch' }
    foreach ($job in $jobs) {
        if ($job.status -ne 'PASS') { continue }
        if (!$job.node -or $job.node -eq 'local') { throw 'Expected remote assignment' }
        $proof = Join-Path $job.evidencePath 'result.json'
        if (!(Test-Path $proof)) { $proof = Join-Path $job.evidencePath 'session.json' }
        $session = Get-Content -Raw -LiteralPath $proof | ConvertFrom-Json
        if ($ExpectedRelease -and $session.task.plan.release.sha256 -ne $ExpectedRelease) { throw 'Release mismatch' }
        & $exe verify --job $job.id --data-dir $controller
        if ($LASTEXITCODE -ne 0) { throw "Evidence replay failed for $($job.cases)" }
    }
    Write-Host "$($batch.summary) $($batch.reportPath)"
    if ($server.ExitCode -ne 0 -or $batch.status -ne 'PASS') { throw 'Some cases did not pass. Inspect the batch report.' }
}
finally {
    foreach ($child in $node,$server) {
        if ($null -ne $child) {
            if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
            $child.Dispose()
        }
    }
}

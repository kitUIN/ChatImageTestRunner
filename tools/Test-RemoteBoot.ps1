# PowerShell 7. Runs two real client sessions through the published executable.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [string]$State = (Join-Path $PSScriptRoot "../.local/smoke-$([Guid]::NewGuid().ToString('N').Substring(0,8))")
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path (Join-Path $PSScriptRoot '../artifacts/win-x64/Cli/Runner.Cli.exe')).Path
$project = (Resolve-Path $Project).Path
$controller = [IO.Path]::GetFullPath((Join-Path $State 'controller'))
$worker = [IO.Path]::GetFullPath((Join-Path $State 'worker'))
if (Test-Path -LiteralPath $worker) { throw 'Choose an unused Worker state directory for the cold-cache test.' }

function Start-RunnerProcess([string[]]$Arguments, [switch]$CleanWorker) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.RedirectStandardInput = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    if ($CleanWorker) {
        $info.WorkingDirectory = Split-Path -Parent $exe
        $info.Environment['PATH'] = [Environment]::SystemDirectory
        foreach ($key in @($info.Environment.Keys)) {
            if ($key -match 'JAVA|JDK|GRADLE|DOTNET|MAVEN|PYTHON') { [void]$info.Environment.Remove($key) }
        }
    }
    return [Diagnostics.Process]::Start($info)
}

$url = 'https://127.0.0.1:0'
foreach ($round in 1,2) {
    $node = $null
    $main = Start-RunnerProcess @('boot','--project',$project,'--data-dir',$controller,'--no-local','--listen',$url,'--timeout','900')
    try {
        $errors = $main.StandardError.ReadToEndAsync()
        $identity = $main.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(40)).GetAwaiter().GetResult() | ConvertFrom-Json
        if (!$identity.address) { throw "Listener failed. $($errors.Result)" }
        $url = $identity.address
        $output = $main.StandardOutput.ReadToEndAsync()
        $deadline = [DateTime]::UtcNow.AddMinutes(6)
        do {
            Start-Sleep -Milliseconds 700
            if ($main.HasExited) { throw "Controller failed. $($errors.Result)" }
            $history = & $exe status --data-dir $controller | ConvertFrom-Json
            if ($LASTEXITCODE -ne 0 -or [DateTime]::UtcNow -gt $deadline) { throw 'Controller did not become ready.' }
        } until ($history[0].status -eq 'QUEUED')
        Write-Host "Round $round queued, starting isolated worker"
        $workerArgs = @('worker','--once','--data-dir',$worker)
        if ($round -eq 1) { $workerArgs += @('--address',$url,'--fingerprint',$identity.fingerprint,'--name','Loopback') }
        $node = Start-RunnerProcess $workerArgs -CleanWorker
        if ($round -eq 1) { $node.StandardInput.WriteLine($identity.pairingCode) }
        $node.StandardInput.Close()
        $workerErrors = $node.StandardError.ReadToEndAsync()
        $workerOutput = $node.StandardOutput.ReadToEndAsync()
        while (!$main.WaitForExit(500)) {
            if ($node.HasExited -and $node.ExitCode -ne 0) { throw "Worker failed. $($workerErrors.Result) $($workerOutput.Result)" }
        }
        Write-Host $errors.Result
        if ($main.ExitCode -ne 0 -or !$node.WaitForExit(15000) -or $node.ExitCode -ne 0) {
            throw "Remote run failed. $($output.Result)"
        }
        $job = $output.Result | ConvertFrom-Json
        if ($job.status -ne 'PASS' -or $job.node -eq 'local' -or !$job.node) { throw 'Not a verified remote pass' }
        & $exe verify --job $job.id --data-dir $controller
        if ($LASTEXITCODE -ne 0) { throw 'Offline replay failed' }
        $frame = Join-Path $job.evidencePath 'boot.png'
        $session = Get-Content -Raw (Join-Path $job.evidencePath 'session.json') | ConvertFrom-Json
        if ($session.frameSha256 -ne (Get-FileHash $frame).Hash -or $session.task.jobId -ne $job.id) { throw 'Evidence mismatch' }
        if ($round -eq 1) {
            $first = $job.node
            $cache = Get-ChildItem (Join-Path $worker 'cache') -File -Recurse
            $lastWrite = ($cache | Measure-Object LastWriteTimeUtc -Maximum).Maximum
            if ($cache.Count -eq 0) { throw 'No downloaded resources' }
        } else {
            $again = Get-ChildItem (Join-Path $worker 'cache') -File -Recurse
            if ($job.node -ne $first -or $again.Count -ne $cache.Count -or ($again | Measure-Object LastWriteTimeUtc -Maximum).Maximum -ne $lastWrite) {
                throw 'Pairing or cache was not reused'
            }
        }
        Write-Host "PASS $($job.reportPath)"
    } finally {
        foreach ($child in $node,$main) {
            if ($null -ne $child) {
                if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
                $child.Dispose()
            }
        }
    }
}

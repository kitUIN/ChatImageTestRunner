# Run foreground under a terminal, CI agent, or Task Scheduler. Never accepts EULA or pairs devices.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$DataDir,
    [string]$Runner = (Join-Path $PSScriptRoot '../artifacts/matrix/win-x64/Cli/Runner.Cli.exe'),
    [string]$Inventory, [string]$Drivers, [string]$Csv, [string[]]$Ids,
    [string]$Listen, [switch]$NoLocal, [switch]$Worker,
    [switch]$AllowServer, [switch]$AllowNetwork, [string]$ConsentProject,
    [switch]$ServerOnly, [switch]$Preview,
    [ValidateRange(1024,65536)][int]$Memory = 8192,
    [ValidateRange(1,256)][int]$MaxParallel = 8,
    [ValidateRange(0,10)][int]$Retries = 1,
    [ValidateRange(0,10)][int]$MaxRestarts = 3,
    [ValidateRange(1,86400)][int]$Discovery = 180,
    [ValidateRange(1,86400)][int]$JobTimeout = 3600,
    [ValidateRange(0,4294967)][int]$Timeout = 0,
    [string]$Resume, [switch]$RetryFailed
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($Worker -and ($Listen -or $NoLocal -or $Resume -or $RetryFailed -or $Timeout)) {
    throw 'Worker 不接受主节点监听、续跑和整轮时限选项'
}
if ($RetryFailed -and !$Resume) { throw '重试失败项需指定 -Resume' }
if ($Preview -and $Resume) { throw '预览不能续跑' }
$Runner = (Resolve-Path -LiteralPath $Runner).Path
$command = if ($Worker) { 'matrix-worker' } else { 'matrix' }
$options = @($command, '--project', $Project, '--manifest', $Manifest, '--data-dir', $DataDir,
             '--memory', $Memory, '--max-parallel', $MaxParallel)
if ($Inventory) { $options += @('--inventory', $Inventory) }
if ($Drivers) { $options += @('--drivers', $Drivers) }
if ($Csv) { $options += @('--csv', $Csv) }
if ($Ids) { $options += @('--ids', ($Ids -join ',')) }
if ($Listen) { $options += @('--listen', $Listen) }
if ($NoLocal) { $options += '--no-local' }
if ($AllowServer) { $options += '--allow-server' }
if ($AllowNetwork) { $options += '--allow-network' }
if ($ConsentProject) { $options += @('--consent-project', $ConsentProject) }
if ($ServerOnly) { $options += '--server-only' }
if ($Preview) { $options += '--preview' }
if (!$Worker) { $options += @('--retries', $Retries, '--discovery', $Discovery, '--job-timeout', $JobTimeout) }

$elapsed = [Diagnostics.Stopwatch]::StartNew()
for ($restart = 0; $restart -le $MaxRestarts; $restart++) {
    $reportRoot = Join-Path $DataDir 'reports'
    $known = if (!$Resume -and !$Worker -and (Test-Path -LiteralPath $reportRoot)) {
        Get-ChildItem -LiteralPath $reportRoot -Directory -Filter 'matrix-*' | Select-Object -ExpandProperty Name
    }
    $attempt = $options
    if ($Timeout) {
        $remaining = $Timeout - [int][math]::Floor($elapsed.Elapsed.TotalSeconds)
        if ($remaining -lt 1) { throw '已超过整轮时限' }
        $attempt += @('--timeout', $remaining)
    }
    if ($Resume) { $attempt += @('--resume', $Resume) }
    if ($RetryFailed -and $restart -eq 0) { $attempt += '--retry-failed' }

    # A normal verdict, invalid configuration, and Ctrl+C are all deliberate stops.
    # Pass stdout through as a single document only after the child exits normally.
    $output = & $Runner @attempt
    $code = $LASTEXITCODE
    if ($Preview -or $code -in 0,1,2,130,-1073741510 -or $restart -eq $MaxRestarts) {
        $output
        exit $code
    }
    if (!$Worker -and !$Resume -and (Test-Path -LiteralPath $reportRoot)) {
        $created = @(Get-ChildItem -LiteralPath $reportRoot -Directory -Filter 'matrix-*' |
            Where-Object { $_.Name -notin $known -and $_.Name -cmatch '^matrix-[a-f0-9]{32}$' -and
                (Test-Path -LiteralPath (Join-Path $_.FullName 'plan.json')) })
        if ($created.Count -gt 1) { throw '检测到多个新批次，无法确定恢复目标' }
        if ($created.Count -eq 1) { $Resume = $created[0].Name.Substring(7) }
    }
    [Console]::Error.WriteLine("Runner 异常退出 $code，准备第 $($restart + 1) 次恢复")
    Start-Sleep -Seconds ([Math]::Min(30, [Math]::Pow(2, $restart + 1)))
}

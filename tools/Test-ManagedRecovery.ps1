[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Catalog,
    [Parameter(Mandatory)][string]$ConsentProject,
    [Parameter(Mandatory)][string]$NewDataDirectory,
    [string]$Runner = (Join-Path $PSScriptRoot '..\artifacts\win-x64\Cli\Runner.Cli.exe')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Runner = (Resolve-Path -LiteralPath $Runner).Path
if (Test-Path -LiteralPath $NewDataDirectory) { throw 'Use a new data directory for fault injection' }
$data = (New-Item -ItemType Directory -Path $NewDataDirectory).FullName
$plan = Join-Path $data 'k15.json'
@{version=2;name='K15 recovery test';items=@('P07')} | ConvertTo-Json | Set-Content -LiteralPath $plan -Encoding utf8
$job = & $Runner submit --catalog $Catalog --plan $plan --data-dir $data --allow-server --consent-project $ConsentProject --timeout 240 | ConvertFrom-Json
if (!$job.ticket -or $LASTEXITCODE) { throw $job.error }
$ticket = $job.ticket
$receipt = Join-Path $data "managed/$ticket/controller.json"
$log = Join-Path $data "reports/matrix-$ticket/results.jsonl"
$deadline = [DateTime]::UtcNow.AddSeconds(60)
try {
    do {
        if ([DateTime]::UtcNow -gt $deadline -or (Test-Path -LiteralPath $job.completion)) {throw 'No owned live K15 instance'}
        Start-Sleep -Milliseconds 150
        if (!(Test-Path -LiteralPath $log)) {continue}
        $start = Get-Content -LiteralPath $log -First 1 | ConvertFrom-Json
        if (!$start.lease.challenge) {continue}
        $suffix = $start.lease.challenge.Substring(0,12)
        $temp = Get-ChildItem -LiteralPath (Join-Path $env:TEMP 'cit') -Directory -Filter "*$suffix"
        if (!$temp) {continue}
        $auth = Get-ChildItem -Path (Join-Path $temp.FullName 'instances/*/server/eula.txt') -File -ErrorAction SilentlyContinue
    } until ($auth)
    $owner = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
    $controller = Get-CimInstance Win32_Process -Filter "ProcessId = $($owner.pid)"
    if ($controller.ExecutablePath -ne $Runner -or $controller.CommandLine -notlike "*_execute*$ticket*" -or
        (Get-Process -Id $owner.pid).StartTime.ToUniversalTime().Ticks -ne $owner.started) { throw 'Controller identity changed' }
    Stop-Process -Id $owner.pid -Force
    $outcome = & $Runner wait --ticket $ticket --data-dir $data --timeout 260 | ConvertFrom-Json
    if ($outcome.status -ne 'PASS') {throw "Recovery failed $($outcome.status)"}
    $events = Get-Content -LiteralPath $log | ConvertFrom-Json
    if (($events.status -join ',') -ne 'RUNNING,CANCELLED,RUNNING,PASS') {throw 'Unexpected lease sequence'}
    if (Test-Path -LiteralPath $auth.FullName) {throw 'Temporary permission was left behind'}
    [pscustomobject]@{ticket=$ticket;status='PASS';temporaryGrantRemoved=$true;attempts=2} | ConvertTo-Json -Compress
}
finally {
    if (!(Test-Path -LiteralPath $job.completion)) { & $Runner cancel --ticket $ticket --data-dir $data | Out-Null }
}

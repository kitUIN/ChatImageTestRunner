[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Catalog,
    [string]$Runner = (Join-Path $PSScriptRoot '..\artifacts\win-x64\Cli\Runner.Cli.exe'),
    [string]$Plan = (Join-Path $PSScriptRoot '..\examples\k16-acceptance.json')
)

# A closed, unpaired loopback controller cannot start a game. Its long discovery window
# makes an inherited PowerShell capture pipe readily distinguishable from a real submit.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$store = Join-Path ([IO.Path]::GetTempPath()) ('handoff-' + [guid]::NewGuid().ToString('N'))
$clock = [Diagnostics.Stopwatch]::StartNew()
$job = & $Runner submit --plan $Plan --catalog $Catalog --data-dir $store --no-local --listen https://127.0.0.1:0 --discovery 40 | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$job.ticket) { throw "Submit failed $($job.error)" }
$params = @('--data-dir', $store, '--ticket', $job.ticket)
$elapsed = $clock.ElapsedMilliseconds
try {
    if ($elapsed -ge 30000) { throw 'Submit held the capture pipe until discovery ended' }
    $waiting = & $Runner wait @params --timeout 1 | ConvertFrom-Json
    if ($waiting.status -ne 'WAIT_TIMEOUT') { throw 'Disconnecting from wait changed the job' }
    $paused = & $Runner pause @params | ConvertFrom-Json
    if ($paused.status -ne 'PAUSED') { throw 'Pause did not publish a checkpoint' }
    $resume = & $Runner resume @params | ConvertFrom-Json
    if ($resume.ticket -ne $job.ticket) { throw 'Resume did not reuse the ticket' }
    $final = & $Runner cancel @params | ConvertFrom-Json
    if ($final.status -ne 'CANCELLED' -or $final.exitCode -ne 130) { throw 'Cancel did not stop discovery' }
    $again = & $Runner wait @params | ConvertFrom-Json
    if ($again.status -ne $final.status) { throw 'Wait did not return the committed event' }
    [pscustomobject]@{submitMs=$elapsed; data=$store; ticket=$job.ticket; status='PASS'} | ConvertTo-Json -Compress
}
finally {
    if (!(Test-Path -LiteralPath $job.completion)) { & $Runner cancel @params | Out-Null }
}

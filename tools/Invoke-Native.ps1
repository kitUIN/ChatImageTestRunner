# Requires PowerShell 7. Reads the local controller profile. No credentials or consent in the plan.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Package,
    [Parameter(Mandatory)][ValidateSet('native','bukkit')][string] $Scope,
    [ValidateSet('Plan','Preflight','Discover','Submit','Wait','Result','Verify','Pause','Resume','Diagnose')]
    [string] $Action = 'Plan',
    [string] $Distribution,
    [switch] $OfferUpdate,
    [switch] $RetryFailed,
    [string] $Item,
    [string] $Profile = (Join-Path $env:LOCALAPPDATA 'ChatImageTestRunner/baseline.json')
)
$ErrorActionPreference = 'Stop'
$Scope = $Scope.ToLowerInvariant()
$root = (Resolve-Path -LiteralPath $Package).Path
$runner = Join-Path $PSScriptRoot '../artifacts/win-x64/Cli/Runner.Cli.exe'
$binding = Get-Content -Raw -LiteralPath (Join-Path $root 'handoff.json') | ConvertFrom-Json
$entry = $binding.$Scope
if ($binding.version -ne 1 -or !$entry) { throw 'Missing package or scope' }
$plan = Join-Path $root $entry.plan
$catalog = Join-Path $root $entry.catalog
$state = Join-Path $root 'state'
$ticketFile = Join-Path $root "$Scope.ticket.json"
if ($OfferUpdate -and $Action -ne 'Discover') { throw 'OfferUpdate is only for Discover' }
if ($RetryFailed -and $Action -ne 'Resume') { throw 'RetryFailed is only for Resume' }
if ($Distribution -and $Action -notin 'Discover','Submit') { throw 'Distribution is only for Discover or Submit' }
if ($Action -eq 'Diagnose' -and !$Item) { throw 'Specify an item to diagnose' }

function Assert-NativeInput([string] $Path, [string] $Expected) {
    if (!$Expected -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "Frozen input changed. Prepare a new plan before dispatching $Path"
    }
}

$common = @('--data-dir', $state)
if ($Action -in 'Plan','Preflight','Discover','Submit') {
    Assert-NativeInput $runner $binding.cli
    Assert-NativeInput $plan $entry.planSha256
    Assert-NativeInput $catalog $entry.catalogSha256
    $common += @('--plan', $plan, '--catalog', $catalog)
    if ($Action -eq 'Plan') {
        $raw = & $runner plan @common
        $code = $LASTEXITCODE
        if ($code -ne 0) { $raw; exit $code }
        $review = $raw | ConvertFrom-Json
        $blocked = @($review.items | Where-Object blocker)
        if ($review.items.Count -ne $entry.count) { throw 'Unexpected item count' }
        [ordered]@{scope=$Scope; stage=$review.stage; count=$review.items.Count; blocked=$blocked
            ticketSaved=(Test-Path -LiteralPath $ticketFile); signed=(Test-Path -LiteralPath "$catalog.approval")} |
            ConvertTo-Json -Depth 6
        if ($blocked.Count) { exit 1 }
        exit 0
    }
    $config = Get-Content -Raw -LiteralPath $Profile | ConvertFrom-Json
    if ($Action -in 'Preflight','Submit') {
        if (!$config.local -or !$config.allowServer -or !$config.allowNetwork -or !$config.consentProject) {
            throw 'The controller profile must already permit local server and multiplayer tests'
        }
        $common += @('--allow-server','--allow-network','--consent-project',$config.consentProject,
                     '--memory',[string]$config.memory,'--graphics','1','--max-parallel','4','--strategy','pipeline')
    }
    if ($Action -in 'Discover','Submit') {
        if (!$config.listen -or !$config.identity -or !$config.preferred) { throw 'Missing paired controller profile' }
        $common += @('--listen',$config.listen,'--identity-dir',$config.identity)
        if ($Distribution) { $common += @('--distribution',(Resolve-Path -LiteralPath $Distribution).Path) }
        if ($OfferUpdate) { $common += '--offer-update' }
    }
    if ($Action -eq 'Discover') {
        $raw = & $runner discover @common --timeout 120
        $code = $LASTEXITCODE
        $raw
        if ($code -ne 0) { exit $code }
        $inventory = $raw | ConvertFrom-Json
        if (!($inventory.nodes | Where-Object { $_.id -eq $config.preferred -and $_.status -eq 'READY' })) {
            throw 'The preferred paired worker has not confirmed readiness'
        }
        exit 0
    }
    if ($Action -eq 'Submit') {
        # Keep an exclusive package lock through the atomic ticket write. Never submit twice on reconnect.
        $lock = [IO.File]::Open((Join-Path $root 'dispatch.lock'),'OpenOrCreate','ReadWrite','None')
        try {
            if (Test-Path -LiteralPath $ticketFile) { throw "Ticket already exists. Use Wait or Result for $Scope" }
            $other = if ($Scope -eq 'native') { 'bukkit' } else { 'native' }
            $previous = Join-Path $root "$other.ticket.json"
            if (Test-Path -LiteralPath $previous) {
                $prior = Get-Content -Raw -LiteralPath $previous | ConvertFrom-Json
                if ($prior.ticket -cnotmatch '^[0-9a-f]{32}$' -or !(Test-Path -LiteralPath (Join-Path $state "managed/$($prior.ticket)/completed.json"))) {
                    throw "Wait for the $other controller before starting this scope"
                }
            }
            if (!(Test-Path -LiteralPath "$catalog.approval")) { throw 'Use the trusted publisher to sign the reviewed catalog first' }
            $raw = & $runner submit @common --strict --retries 0 --require-remote --discovery 120
            $code = $LASTEXITCODE
            if ($code -ne 0) { $raw; exit $code }
            $record = $raw | ConvertFrom-Json
            if ($record.status -ne 'SUBMITTED' -or $record.ticket -cnotmatch '^[0-9a-f]{32}$') {
                $raw; throw 'No valid ticket. Check controller state before retrying.'
            }
            $raw
            $temp = "$ticketFile.$($record.ticket).tmp"
            [IO.File]::WriteAllText($temp, ($record | ConvertTo-Json -Compress))
            [IO.File]::Move($temp,$ticketFile)
        } finally { $lock.Dispose() }
        exit 0
    }
} else {
    $job = Get-Content -Raw -LiteralPath $ticketFile | ConvertFrom-Json
    if ($job.ticket -cnotmatch '^[0-9a-f]{32}$') { throw 'Invalid ticket' }
    $common += @('--ticket',$job.ticket)
    if ($Action -eq 'Resume') {
        Assert-NativeInput $runner $binding.cli
        Assert-NativeInput $catalog $entry.catalogSha256
        Assert-NativeInput $plan $entry.planSha256
        if ($RetryFailed) { $common += '--retry-failed' }
    }
    if ($Action -eq 'Diagnose') { $common += @('--id',$Item) }
}
& $runner ($Action.ToLowerInvariant()) @common
exit $LASTEXITCODE

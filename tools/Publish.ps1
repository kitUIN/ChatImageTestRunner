[CmdletBinding()]
param(
    [ValidateSet('App','Cli','Both')][string]$Project = 'Both',
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../artifacts/win-x64')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$names = if ($Project -eq 'Both') { 'Cli', 'App' } else { $Project }
foreach ($name in $names) {
    $output = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) $name
    dotnet publish (Join-Path $root "src/Runner.$name/Runner.$name.csproj") -c Release -r win-x64 --self-contained true -o $output `
        -p:RuntimeFrameworkVersion=10.0.16 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None -p:DebugSymbols=false -p:EnableCompressionInSingleFile=true
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish Runner.$name" }
    Get-FileHash (Join-Path $output "Runner.$name.exe")
}

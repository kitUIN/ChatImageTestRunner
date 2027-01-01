# One-time offline import of the compatibility caches. No Python launchers or saved worlds are used.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Cache,
    [Parameter(Mandatory)][string]$References,
    [string]$Output = (Join-Path $PSScriptRoot '../.local/compat-runtime'),
    [string]$Jdks = (Join-Path $HOME '.jdks')
)
$ErrorActionPreference = 'Stop'
$Project = (Resolve-Path -LiteralPath $Project).Path
$Cache = (Resolve-Path -LiteralPath $Cache).Path
$Output = [IO.Path]::GetFullPath($Output)
$mods = Get-ChildItem "$Cache/native/cache/mods/*/*.jar" -File
$refs = (Get-Content -LiteralPath $References -Raw | ConvertFrom-Json -AsHashtable).refs
$pinsFile = Join-Path $Project 'docs/ChatImage-Compatibility-Addons.json'
$pins = if (Test-Path -LiteralPath $pinsFile) {
    Get-Content -LiteralPath $pinsFile -Raw | ConvertFrom-Json -AsHashtable
} else { @{} }
$hybridLocks = Get-Content -LiteralPath "$PSScriptRoot/../src/Runner.Minecraft/hybrid.lock.json" -Raw |
    ConvertFrom-Json -AsHashtable
$pluginLocks = Get-Content -LiteralPath "$PSScriptRoot/../src/Runner.Minecraft/arclight-plugin.lock.json" -Raw |
    ConvertFrom-Json -AsHashtable
foreach ($key in $pluginLocks.Keys) { $hybridLocks.Add($key,$pluginLocks[$key]) }
$entries = [ordered]@{}

function Copy-CompatFile([string]$Source, [string]$Destination, [string]$Expected) {
    if ((Get-Item -LiteralPath $Source).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "不允许链接 $Source" }
    if (!$Expected) { $Expected = (Get-FileHash -LiteralPath $Source).Hash }
    if (!(Test-Path -LiteralPath $Destination)) {
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $Destination))
        [IO.File]::Copy($Source, $Destination)
    }
    if ((Get-FileHash -LiteralPath $Destination).Hash -ne $Expected) { throw "摘要不匹配 $Destination" }
}

function Copy-HybridInstallation([string]$Source, [string]$Destination, $Profile) {
    # Import only pinned inputs. Never clone a live instance, scripts, configs, worlds or consent.
    foreach ($file in $Profile.files.Keys) {
        $origin = switch ($file) {
            'HyObserver.jar' { "$Cache/hybrid/$file" }
            'fabric-api.jar' { "$Source/$file" }
            default { if ($file.StartsWith('foxlaunch-data/')) { "$Source/dual/$file" } else { "$Source/runtime/$file" } }
        }
        Copy-CompatFile $origin "$Destination/$file" $Profile.files[$file]
    }
    $libs = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($item in Get-ChildItem -LiteralPath "$Source/runtime/libraries" -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '混合服依赖不允许链接' }
        if ($item.PSIsContainer -or $item.Extension -eq '.part') { continue }
        $file = [IO.Path]::GetRelativePath("$Source/runtime", $item.FullName).Replace('\','/')
        $libs.Add($file, (Get-FileHash -LiteralPath $item.FullName).Hash.ToLowerInvariant())
    }
    foreach ($file in $Profile.extraLibraries.Keys) { $libs.Add($file, $Profile.extraLibraries[$file]) }
    $list = [Text.StringBuilder]::new()
    foreach ($file in $libs.Keys) { [void]$list.Append($file).Append([char]0).Append($libs[$file]) }
    $digest = [Security.Cryptography.SHA256]::Create()
    try { $hash = [Convert]::ToHexString($digest.ComputeHash([Text.Encoding]::UTF8.GetBytes($list.ToString()))) }
    finally { $digest.Dispose() }
    if ($hash -ne $Profile.libraries) { throw '混合服运行库与内置锁不一致' }
    foreach ($file in $libs.Keys) {
        $folder = if ($Profile.extraLibraries.Contains($file)) { 'dual' } else { 'runtime' }
        Copy-CompatFile "$Source/$folder/$file" "$Destination/$file" $libs[$file]
    }
}

foreach ($row in Import-Csv -LiteralPath "$Project/docs/ChatImage-Compatibility-Plan.csv") {
    if ($row.screening -ne '候选') { continue }
    $id = $row.plan_id
    $mc = $row.runtime_mc
    if ($id -notmatch '^[A-Z][0-9]+[A-Z]?$' -or $mc -notmatch '^\d+(\.\d+)+$') { throw '非法计划编号或版本' }
    $hybrid = if ($row.kind -eq 'hybrid') { $hybridLocks[$id] }
    if (!$hybrid -and (($mc -eq '1.16.5' -and $row.server -notin 'Fabric','Forge','Paper') -or
        ($row.kind -eq 'hybrid' -and ($row.server -ne 'Arclight' -or $row.platform -notmatch '^Forge ')))) { continue }
    try {
        $major = if ($mc -eq '1.16.5' -and ($row.server -eq 'Forge' -or $hybrid)) { '1.8' }
            elseif ($mc -eq '1.16.5' -and $row.server -eq 'Paper') { 16 }
            elseif ([version]$mc -ge [version]'26.0') { 25 }
            elseif ([version]$mc -ge [version]'1.20.5') { 21 }
            else { 17 }
        $jdk = Get-ChildItem -LiteralPath $Jdks -Directory | Where-Object { $_.Name -like "azul-$major.*" } |
            Sort-Object Name -Descending | Select-Object -First 1
        if (!$jdk) { throw "未找到 Java $major" }
        $runtime = Join-Path $Output $id
        $setup = [ordered]@{ server=$row.server; minecraft=$mc; build=$row.build; javaHome=$jdk.FullName }
        if ($row.kind -eq 'plugin') {
            $meta = Get-Content -LiteralPath "$Cache/plugin/cache/$id.json" -Raw | ConvertFrom-Json
            $upstream = $meta.upstream
            # Paperclip 1.16.5 stores the original Mojang digest in its patch properties.
            if (!$upstream -and $mc -eq '1.16.5' -and $row.server -eq 'Paper') {
                $properties = $meta.patch -split '\r?\n'
                $hashes = @($properties -cmatch '^originalHash=')
                $versions = @($properties -cmatch '^version=')
                if ($versions.Count -ne 1 -or $versions[0] -cne "version=$mc" -or $hashes.Count -ne 1 -or
                    $hashes[0] -cnotmatch '^originalHash=([a-fA-F0-9]{64})$') { throw 'Paperclip 原版摘要不匹配' }
                $upstream = @{ name="mojang_$mc.jar"; sha256=$Matches[1] }
            }
            if ($meta.id -ne $id -or $meta.mc -ne $mc -or $meta.server -ne $row.server -or
                $meta.build -ne $row.build -or $upstream.name -ne "mojang_$mc.jar" -or
                !$meta.sha256 -or !$upstream.sha256) { throw '插件服缓存不匹配' }
            $setup.coreHash = $meta.sha256
            $setup.upstreamHash = $upstream.sha256.ToLowerInvariant()
            Copy-CompatFile "$Cache/plugin/cache/$id.jar" "$runtime/server.jar" $setup.coreHash
            Copy-CompatFile "$Cache/plugin/cache/mojang_$mc.jar" "$runtime/cache/mojang_$mc.jar" $setup.upstreamHash
            Copy-CompatFile "$Cache/plugin/CIChannelAudit.jar" "$runtime/CIChannelAudit.jar" '856433c12b2bf5d931f6264ada33a8b4424a2a2841bf070cfedde4f2ac974e0d'
        } elseif ($hybrid) {
            if ($hybrid.server -cne $row.server -or $hybrid.minecraft -cne $mc -or $hybrid.build -cne $row.build -or
                $hybrid.platform -cne $row.platform) { throw '混合服核心或加载器与内置锁不一致' }
            Copy-HybridInstallation "$Cache/hybrid/$id" $runtime $hybrid
        } elseif ($row.kind -eq 'hybrid') {
            $runtime = "$Cache/hybrid/$id/runtime"
        } else {
            if ($row.server -eq 'Fabric') {
                if ($row.conditions -notmatch '^API ([^。]+)') { throw '缺少 Fabric API 版本' }
                $apiName = "fabric-api-$($Matches[1]).jar"
                $api = @($mods | Where-Object Name -eq $apiName)
                if ($api.Count -ne 1) { throw "未找到唯一的 $apiName" }
                Copy-CompatFile $api[0].FullName "$runtime/fabric-api.jar"
                Copy-CompatFile "$Cache/native/cache/mc/$mc/server.jar" "$runtime/server.jar"
                $intermediary = if ($major -eq 25) { '0.0.0' } else { $mc }
                if ($row.build -notmatch '^\d+(\.\d+)+$') { throw '非法 Fabric 版本' }
                $lib = "$Cache/native/cache/lib"
                foreach ($name in @("fabric-loader-$($row.build).jar", "intermediary-$intermediary.jar") +
                    @(Get-ChildItem -LiteralPath $lib -File | Where-Object Name -Match '^(asm-|sponge-mixin-).+\.jar$' |
                        Select-Object -ExpandProperty Name)) {
                    Copy-CompatFile "$lib/$name" "$runtime/libraries/$name"
                }
            } else {
                $runtime = "$Cache/native/dist/$id"
                if ($row.server -eq 'Forge' -and !(Test-Path -LiteralPath $runtime)) {
                    $runtime = "$Project/tests/.local/forge-dist/forge-$mc-$($row.build)"
                }
            }
            if ($row.server_target -ne '仅 ChatImage') {
                if ($pins.Contains($id)) {
                    $pin = $pins[$id]
                    if ($pin.minecraft -ne $mc -or $pin.loader -ne $row.server) { throw '共装模组与平台不符' }
                    $name, $versionId, $file, $sha512 = $pin.target, $pin.versionId, $pin.file, $pin.sha512
                } else {
                    $targets = @($refs[$id] | Where-Object { $_[6] -match 'K14' })
                    if ($targets.Count -ne 1) { throw '缺少唯一的 K14 模组记录' }
                    $target = $targets[0]
                    $version = $target[4] -replace '^.*-v(?=\d)', ''
                    $name, $versionId, $file, $sha512 = "$($target[1]) $version", $target[11], $target[10], $target[14]
                }
                if ($name -cne $row.server_target -or $versionId -notmatch '^[a-zA-Z0-9]+$' -or
                    $file -notmatch '^[^\\/:]+\.jar$' -or $sha512 -notmatch '^[a-f0-9]{128}$') { throw '共装目标与计划不符' }
                $jar = "$Cache/native/cache/mods/$versionId/$file"
                if ((Get-FileHash -LiteralPath $jar -Algorithm SHA512).Hash -ne $sha512) { throw '共装模组摘要不匹配' }
                $setup.addon = $jar
                $setup.addonHash = (Get-FileHash -LiteralPath $jar).Hash.ToLowerInvariant()
                $setup.target = $row.server_target
            }
        }
        $setup.runtime = (Resolve-Path -LiteralPath $runtime).Path
        $entries[$id] = $setup
    } catch { Write-Warning "$id $($_.Exception.Message)" }
}
if (!$entries.Count) { throw '没有可导入的运行环境' }
[void][IO.Directory]::CreateDirectory($Output)
$path = Join-Path $Output 'inventory.json'
$entries | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$path.tmp" -Encoding utf8
Move-Item -LiteralPath "$path.tmp" -Destination $path -Force
Write-Output "已导入 $($entries.Count) 个环境，清单保存在 $path"

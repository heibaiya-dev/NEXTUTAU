#Requires -Version 5.1

[CmdletBinding()]
param(
    [string]$Version,
    [string]$VpkPath,
    [string]$OutputDirectory,
    [switch]$IncludeYegouProvider,
    [string]$YegouRelayEndpoint,
    [switch]$BundleYegouApiKey,
    [switch]$SkipPortableOutput,
    [switch]$VersionOnly
)

$ErrorActionPreference = 'Stop'
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'OpenUtau/OpenUtau.csproj'
$yearPattern = '[1-9][0-9]'
$versionComponent = '(?:0|[1-9][0-9]{0,2})'
$numberPattern = "${versionComponent}(?:\.${versionComponent}){0,3}"
$iterationPattern = '[1-9][0-9]{0,8}'
$buildNamePattern = '[A-Za-z][A-Za-z0-9]{0,31}'
$types = @('Alpha', 'Beta', 'Canary', 'Snapshot')

$relay = $null
if ($BundleYegouApiKey -and (-not $IncludeYegouProvider -or $PSBoundParameters.ContainsKey('YegouRelayEndpoint'))) {
    throw '-BundleYegouApiKey requires -IncludeYegouProvider and cannot be combined with a relay.'
}
if ($PSBoundParameters.ContainsKey('YegouRelayEndpoint')) {
    if (-not $IncludeYegouProvider -or -not [Uri]::TryCreate($YegouRelayEndpoint, [UriKind]::Absolute, [ref]$relay) `
            -or $relay.Scheme -cne 'https' -or $relay.IsLoopback -or $relay.IdnHost.TrimEnd('.') -match '(^|\.)yegou\.work$' `
            -or $relay.UserInfo -or $relay.Query -or $relay.Fragment) {
        throw 'A Yegou distribution build requires -IncludeYegouProvider and a separate HTTPS relay URL without credentials, query, or fragment.'
    }
}

if (-not $PSBoundParameters.ContainsKey('Version')) {
    $year = (Read-Host '年份（两位，例如 26）').Trim()
    if ($year -cnotmatch "^${yearPattern}\z") { throw '请输入两位年份（例如 26）。' }
    $number = (Read-Host '版本号（例如 1 或 1.1.1.1）').Trim()
    if ($number -cnotmatch "^${numberPattern}\z") { throw '请输入 1–4 段版本号（每段 0–999，不加前导零）。' }

    Write-Host '  1. Alpha'
    Write-Host '  2. Beta'
    Write-Host '  3. Canary'
    Write-Host '  4. Snapshot'
    Write-Host '  5. 正式版（无后缀）'
    $choice = (Read-Host '选择发布类型（1–5，也可输入类型名）').Trim()
    $Version = "$year.$number"
    if ($choice -notin @('5', '正式版', 'Stable')) {
        $type = if ($choice -match '^[1-4]$') { $types[[int]$choice - 1] } else { $types -eq $choice | Select-Object -First 1 }
        if (-not $type) { throw '请选择 1–5，或输入 Alpha、Beta、Canary、Snapshot、正式版。' }
        $iteration = (Read-Host 'V 号（例如 1 或 333，不加 V）').Trim()
        if ($iteration -cnotmatch "^${iterationPattern}\z") { throw 'V 号必须是 1–999999999 之间的整数，不加前导零。' }
        $buildName = (Read-Host '构建名（回车使用 Aurora；输入 - 不加构建名）').Trim()
        if ($buildName -eq '') { $buildName = 'Aurora' }
        if ($buildName -ne '-') {
            if ($buildName -cnotmatch "^${buildNamePattern}\z") { throw '构建名须以英文字母开头，最多 32 位，只能包含英文字母和数字。' }
            $Version += "-$buildName"
        }
        $Version += "-${type}V$iteration"
    }
}

# Reject shell/MSBuild argument delimiters before invoking MSBuild; the props file is the final validator.
$versionError = '版本格式应为 YY.N[.N...][-[BuildName-]TypeVn]；构建名可留空，类型为 Alpha、Beta、Canary、Snapshot，正式版无后缀。'
$typePattern = $types -join '|'
if ($Version -cnotmatch "^${yearPattern}\.${numberPattern}(?:(?:-${buildNamePattern})?-(?:${typePattern})V${iterationPattern})?\z") { throw $versionError }
$parsed = & dotnet msbuild $project -nologo "-p:NextUtauReleaseVersion=$Version" -getProperty:NextUtauReleaseVersion,NextUtauPackageVersion,NextUtauPrerelease,NextUtauVersionValid,ApplicationIcon
if ($LASTEXITCODE -ne 0) { throw 'Unable to resolve the version.' }
$release = ($parsed | ConvertFrom-Json).Properties
if ($release.NextUtauVersionValid -ne 'true') { throw $versionError }
$label = $release.NextUtauReleaseVersion
$packVersion = $release.NextUtauPackageVersion
if ($VersionOnly) {
    Write-Output $label
    return
}
$icon = Join-Path (Split-Path -Parent $project) $release.ApplicationIcon

$preview = $release.NextUtauPrerelease -eq 'true'
$channel = if ($preview) { 'win-x64-beta' } else { 'win-x64' }
if ($OutputDirectory) {
    $releaseDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
} else {
    $variant = if ($BundleYegouApiKey) { '-yegou-bundled' } elseif ($relay) { '-yegou-relay' } elseif ($IncludeYegouProvider) { '-yegou' } else { '' }
    $releaseDir = Join-Path $repo "dist/NEXTUTAU-$label-win-x64$variant"
    if (Test-Path -LiteralPath $releaseDir) {
        $stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
        $runId = [Guid]::NewGuid().ToString('N').Substring(0, 6)
        $releaseDir += "-$stamp-$runId"
    }
}
if (Test-Path -LiteralPath $releaseDir) { throw "The output folder already exists: $releaseDir" }
if (-not $VpkPath) {
    $localVpk = Join-Path $repo '.tools/vpk/vpk.exe'
    $VpkPath = if (Test-Path -LiteralPath $localVpk) { $localVpk } else { 'vpk' }
}
if (-not (Get-Command $VpkPath -CommandType Application -ErrorAction SilentlyContinue)) {
    throw 'Velopack CLI (vpk) not found. Install it or pass -VpkPath.'
}
Write-Host "Output directory: $releaseDir"
$stage = Join-Path $repo ('_tools/builds/' + $label + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$publish = Join-Path $stage 'publish'
$packages = Join-Path $stage 'packages'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Write-Host "Publishing $label ($packVersion), Windows x64 / DirectML"
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:OpenUtauOnnxBackend=DirectML "-p:NextUtauReleaseVersion=$label" -o $publish -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$directVersion = '1.15.4'
$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
$direct = Join-Path $nugetRoot "microsoft.ai.directml/$directVersion/bin/x64-win/DirectML.dll"
if (-not (Test-Path -LiteralPath $direct)) {
    $archive = Join-Path $stage 'directml.zip'
    Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/$directVersion/microsoft.ai.directml.$directVersion.nupkg" -OutFile $archive -UseBasicParsing
    $extract = Join-Path $stage 'directml'
    Expand-Archive -LiteralPath $archive -DestinationPath $extract
    $direct = Join-Path $extract 'bin/x64-win/DirectML.dll'
}
Copy-Item -LiteralPath $direct -Destination (Join-Path $publish 'DirectML.dll') -Force
foreach ($plugin in @('OpenUtau.Plugin.Arabic.dll', 'OpenUtau.Plugin.Icelandic.dll')) {
    $file = Join-Path $publish "Plugins/$plugin"
    if (-not (Test-Path -LiteralPath $file)) {
        $source = Join-Path $repo "OpenUtau/bin/Release/net10.0-windows/win-x64/Plugins/$plugin"
        Copy-Item -LiteralPath $source -Destination $file
    }
}
$prefsJson = @{ Beta = $preview } | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText((Join-Path $publish 'prefs-default.json'), $prefsJson, $utf8NoBom)
$presetPath = Join-Path $publish 'assistant-provider-preset.json'
try {
if ($IncludeYegouProvider) {
    $preset = [ordered]@{
        Id = if ($BundleYegouApiKey) { 'preset-yegou-bundled' } elseif ($relay) { 'preset-yegou-relay' } else { 'preset-yegou' }
        Name = 'Yegou'
        Endpoint = if ($relay) { $relay.AbsoluteUri.TrimEnd('/') } else { 'https://yegou.work/v1' }
        Model = 'deepseek-v4.1-flash'
        AllowAnonymous = [bool]$relay
        ContextWindow = 1000000
        MaxOutputTokens = 128000
        ReasoningEfforts = @('low', 'high', 'max')
    }
    if ($BundleYegouApiKey) {
        $secureKey = Read-Host 'Yegou API Key (hidden input; recipients of this installer can extract the key)' -AsSecureString
        try {
            $preset['BundledApiKey'] = [Net.NetworkCredential]::new('', $secureKey).Password
            if ($preset['BundledApiKey'] -cnotmatch '^sk-[A-Za-z0-9_-]{10,509}\z') { throw 'Invalid Yegou API Key format.' }
            [IO.File]::WriteAllText($presetPath, ($preset | ConvertTo-Json -Compress), $utf8NoBom)
        } finally {
            $preset.Remove('BundledApiKey')
            $secureKey.Dispose()
        }
    } else {
        [IO.File]::WriteAllText($presetPath, ($preset | ConvertTo-Json -Compress), $utf8NoBom)
    }
}
$notes = Join-Path $stage 'release-notes.md'
[System.IO.File]::WriteAllText($notes, "# NEXTUTAU $label$([Environment]::NewLine)", $utf8NoBom)
& $VpkPath pack --packId NEXTUTAU.Local --packVersion $packVersion --packDir $publish --mainExe NEXTUTAU.exe `
    --packTitle NEXTUTAU --icon $icon --channel $channel --runtime win-x64 `
    --framework vcredist143-x64 --releaseNotes $notes --outputDir $packages
if ($LASTEXITCODE -ne 0) { throw 'Velopack packing failed.' }
} finally {
    if ($BundleYegouApiKey -and (Test-Path -LiteralPath $presetPath -PathType Leaf)) {
        Remove-Item -LiteralPath $presetPath
    }
}

$setup = @(Get-ChildItem -LiteralPath $packages -Filter '*-Setup.exe' -File)
$portable = @(Get-ChildItem -LiteralPath $packages -Filter '*-Portable.zip' -File)
if ($setup.Count -ne 1 -or $portable.Count -ne 1) { throw 'Velopack did not return one installer and one portable archive.' }
New-Item -ItemType Directory -Path $releaseDir | Out-Null
$artifacts = @((Join-Path $releaseDir "NEXTUTAU-$label-win-x64-Setup.exe"))
Copy-Item -LiteralPath $setup[0].FullName -Destination $artifacts[0]
if (-not $SkipPortableOutput) {
    $artifacts += Join-Path $releaseDir "NEXTUTAU-$label-win-x64-Portable.zip"
    Copy-Item -LiteralPath $portable[0].FullName -Destination $artifacts[1]
}
$checksums = foreach ($file in $artifacts) {
    "$((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($file))"
}
$checksumText = ($checksums -join [Environment]::NewLine) + [Environment]::NewLine
[System.IO.File]::WriteAllText((Join-Path $releaseDir 'SHA256SUMS.txt'), $checksumText, $utf8NoBom)
Get-Item -LiteralPath $artifacts | Select-Object FullName, Length

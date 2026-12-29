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
$iterationPattern = '[1-9][0-9]{0,8}(?:\.[1-9][0-9]{0,8})?'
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
        $iteration = (Read-Host 'V 号（例如 4 或 4.1，不加 V）').Trim()
        if ($iteration -cnotmatch "^${iterationPattern}\z") { throw 'V 号可带一段修订号，每段为 1 至 9 位正整数，不加前导零。' }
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
$versionError = '版本格式应为 YY.N[.N...][-[BuildName-]TypeVn[-Fast|-Flash|-LTSC]]；构建名可留空，类型为 Alpha、Beta、Canary、Snapshot，正式版无后缀。'
$typePattern = $types -join '|'
if ($Version -cnotmatch "^${yearPattern}\.${numberPattern}(?:(?:-${buildNamePattern})?-(?:${typePattern})V${iterationPattern}(?:-?(?:Fast|Flash|LTSC))?)?\z") { throw $versionError }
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
$relativeStage = '_tools/builds/' + $label + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$stage = Join-Path $repo $relativeStage
$publish = Join-Path $stage 'publish'
$packages = Join-Path $stage 'packages'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Write-Host "Publishing $label ($packVersion), Windows x64 / DirectML"
# MSBuild embeds PublishDir in a quoted item transform. Keep it relative to OpenUtau/
# so apostrophes in the Windows profile or checkout path cannot break the expression.
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:OpenUtauOnnxBackend=DirectML "-p:NextUtauReleaseVersion=$label" "-p:PublishDir=../$relativeStage/publish/" -clp:ErrorsOnly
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
# 安装包声明了 VC 运行库前置依赖，便携版没有安装步骤。仅使用 Visual Studio 的
# 官方可再分发 CRT，不从 System32 或 PATH 收集 DLL，也不在用户电脑上执行安装。
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$crt = $null
if (Test-Path -LiteralPath $vswhere) {
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if ($vs) {
        $versionFile = Join-Path $vs 'VC/Auxiliary/Build/Microsoft.VCRedistVersion.default.txt'
        if (Test-Path -LiteralPath $versionFile) {
            $runtimeVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
            if ($runtimeVersion -match '^14\.\d+\.\d+$' -and [version]$runtimeVersion -ge [version]'14.44.0') {
                $crt = Join-Path $vs "VC/Redist/MSVC/$runtimeVersion/x64/Microsoft.VC143.CRT"
            }
        }
    }
}
$crtFiles = @('msvcp140.dll', 'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')
if ($crt -and -not ($crtFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $crt $_)) })) {
    foreach ($name in $crtFiles) {
        Copy-Item -LiteralPath (Join-Path $crt $name) -Destination $publish -Force
    }
} else {
    Write-Warning 'VC143 x64 redistributable files unavailable. Portable users need the Microsoft Visual C++ v14 x64 Redistributable.'
}
foreach ($doc in @('LICENSE.txt', 'NEXTUTAU-AI.md')) {
    Copy-Item -LiteralPath (Join-Path $repo $doc) -Destination $publish -Force
}
$profiles = Get-Content -LiteralPath (Join-Path $repo 'OpenUtau.Core/Assistant/Agents/ModelProfiles.json') -Raw -Encoding UTF8 | ConvertFrom-Json
[IO.File]::WriteAllLines((Join-Path $publish 'models.dev-LICENSE.txt'), [string[]]$profiles.License, $utf8NoBom)
foreach ($plugin in @('OpenUtau.Plugin.Arabic.dll', 'OpenUtau.Plugin.Icelandic.dll')) {
    $file = Join-Path $publish "Plugins/$plugin"
    if (-not (Test-Path -LiteralPath $file)) {
        $source = Join-Path $repo "OpenUtau/bin/Release/net10.0-windows/win-x64/Plugins/$plugin"
        Copy-Item -LiteralPath $source -Destination $file
    }
}
# Weight-bearing G2P archives and the Polish phonemizer are fetched by ModelAssets.
# Refuse stale build outputs as well as loose model files before either artifact is packed.
$bundledModels = @(Get-ChildItem -LiteralPath $publish -Recurse -File | Where-Object {
    $_.Name -match '(?i)\.(onnx|onnx\.data|gguf|ckpt|pt|pth|safetensors|tflite|oudep)$|^g2p-.*\.zip$|^DIFF_PL_phonemiser\.dll$' `
        -or $_.FullName -match '[\\/](ModelFixtures|model-assets)[\\/]'
})
if ($bundledModels.Count) { throw "The release contains downloadable model resources: $($bundledModels.Name -join ', ')" }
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
& $VpkPath pack --skip-updates --packId NEXTUTAU.Local --packVersion $packVersion --packDir $publish --mainExe NEXTUTAU.exe `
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
# A new staging directory contains one full package. Its exact filename and the
# channel-specific JSON index must both survive packaging for in-app updates.
$feed = Get-Item -LiteralPath (Join-Path $packages "releases.$channel.json")
$full = @(Get-ChildItem -LiteralPath $packages -Filter '*-full.nupkg' -File)
if ($full.Count -ne 1) { throw 'Expected exactly one Velopack full update package.' }
$index = Get-Content -LiteralPath $feed.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
$entry = @($index.Assets | Where-Object { $_.FileName -ceq $full[0].Name -and $_.PackageId -eq 'NEXTUTAU.Local' })
if ($entry.Count -ne 1 -or $entry[0].Version -ne $packVersion -or $entry[0].Size -ne $full[0].Length -or
    $entry[0].SHA256 -ne (Get-FileHash -LiteralPath $full[0].FullName -Algorithm SHA256).Hash) {
    throw 'Velopack update feed does not match the full package.'
}
New-Item -ItemType Directory -Path $releaseDir | Out-Null
$artifacts = @((Join-Path $releaseDir "NEXTUTAU-$label-win-x64-Setup.exe"))
Copy-Item -LiteralPath $setup[0].FullName -Destination $artifacts[0]
if (-not $SkipPortableOutput) {
    $artifacts += Join-Path $releaseDir "NEXTUTAU-$label-win-x64-Portable.zip"
    Copy-Item -LiteralPath $portable[0].FullName -Destination $artifacts[1]
}
foreach ($asset in @($feed, $full[0])) {
    $destination = Join-Path $releaseDir $asset.Name
    Copy-Item -LiteralPath $asset.FullName -Destination $destination
    $artifacts += $destination
}
$checksums = foreach ($file in $artifacts) {
    "$((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($file))"
}
$checksumText = ($checksums -join [Environment]::NewLine) + [Environment]::NewLine
[System.IO.File]::WriteAllText((Join-Path $releaseDir 'SHA256SUMS.txt'), $checksumText, $utf8NoBom)
Get-Item -LiteralPath $artifacts | Select-Object FullName, Length

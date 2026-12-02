param(
    [string]$Version,
    [string]$VpkPath,
    [switch]$SkipPortableOutput
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'OpenUtau/OpenUtau.csproj'
$params = @()
if ($Version) { $params += "-p:NextUtauReleaseVersion=$Version" }
$parsed = dotnet msbuild $project -nologo @params -getProperty:NextUtauReleaseVersion,NextUtauPackageVersion,NextUtauPrerelease,NextUtauVersionValid
if ($LASTEXITCODE -ne 0) { throw 'Unable to resolve the version.' }
$release = ($parsed | ConvertFrom-Json).Properties
if ($release.NextUtauVersionValid -ne 'true') { throw 'Use YY.N-AlphaVn, YY.N-BetaVn, YY.N-RCVn, or YY.N-Release.' }
$label = $release.NextUtauReleaseVersion
$packVersion = $release.NextUtauPackageVersion
$preview = $release.NextUtauPrerelease -eq 'true'
$channel = if ($preview) { 'win-x64-beta' } else { 'win-x64' }
$releaseDir = Join-Path $repo "dist/NEXTUTAU-$label-win-x64"
if (Test-Path -LiteralPath $releaseDir) { throw "The output folder already exists: $releaseDir" }
if (-not $VpkPath) {
    $localVpk = Join-Path $repo '.tools/vpk/vpk.exe'
    $VpkPath = if (Test-Path -LiteralPath $localVpk) { $localVpk } else { 'vpk' }
}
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
    Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/$directVersion/microsoft.ai.directml.$directVersion.nupkg" -OutFile $archive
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
@{ Beta = $preview } | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $publish 'prefs-default.json') -Encoding utf8NoBOM
$notes = Join-Path $stage 'release-notes.md'
"# NEXTUTAU $label" | Set-Content -LiteralPath $notes -Encoding utf8NoBOM
& $VpkPath pack --packId NEXTUTAU.Local --packVersion $packVersion --packDir $publish --mainExe NEXTUTAU.exe `
    --packTitle NEXTUTAU --icon (Join-Path $repo 'OpenUtau/Assets/open-utau.ico') --channel $channel --runtime win-x64 `
    --framework vcredist143-x64 --releaseNotes $notes --outputDir $packages
if ($LASTEXITCODE -ne 0) { throw 'Velopack packing failed.' }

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
$checksums | Set-Content -LiteralPath (Join-Path $releaseDir 'SHA256SUMS.txt') -Encoding utf8NoBOM
Get-Item -LiteralPath $artifacts | Select-Object FullName, Length

#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$OutputDirectory,
    [string]$TestChannelKey,
    [string]$GitHubUrl,
    [string]$UpdatePublicKey
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Build the installer on Windows x64.' }
if ($GitHubUrl -or $UpdatePublicKey) {
    if ($TestChannelKey -or $GitHubUrl -cnotmatch '^https://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+$' -or $GitHubUrl -match '/\.{1,2}$' -or !$UpdatePublicKey) {
        throw 'Supply a GitHub repository URL and a release verification key, without a test key.'
    }
    $verifier = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $encoded = [Convert]::FromBase64String($UpdatePublicKey)
        $read = 0
        $verifier.ImportSubjectPublicKeyInfo($encoded, [ref]$read)
        if ($encoded.Length -ne $read -or $verifier.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7') {
            throw 'Expected an ECDSA P-256 verification key.'
        }
    } finally { $verifier.Dispose() }
}
$root = (Resolve-Path "$PSScriptRoot/../..").Path
if (!$Version) {
    $project = [xml](Get-Content -Raw -LiteralPath (Join-Path $root 'src/Daunloader.Desktop/Daunloader.Desktop.csproj'))
    $Version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part app version.' }
}
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root "artifacts/windows-$Version" }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw "Choose a new output directory. Already exists: $output" }
$publish = Join-Path $output 'publish'

Push-Location $root
try {
    dotnet publish src/Daunloader.Desktop -c Release -r win-x64 --self-contained true -o $publish "-p:DesktopVersion=$Version" "-p:TestChannelKey=$TestChannelKey" "-p:GitHubUrl=$GitHubUrl" "-p:UpdatePublicKey=$UpdatePublicKey"
    if ($LASTEXITCODE) { throw 'Windows publish failed.' }
    $assembly = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $publish 'Daunloader.dll'))
    if ($assembly.Version.ToString(3) -ne $Version -or !(Test-Path -LiteralPath "$publish/coreclr.dll")) {
        throw 'Unexpected application version or missing bundled runtime.'
    }
    foreach ($file in 'Daunloader.PluginHost.exe','Daunloader.PluginHost.dll','coreclr.dll') {
        if (!(Test-Path -LiteralPath "$publish/PluginHost/$file")) { throw 'Incomplete PluginHost package.' }
    }
    foreach ($file in 'Microsoft.Web.WebView2.Core.dll','WebView2Loader.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $publish $file))) { throw 'Missing WebView2 SDK files.' }
    }
    if (Get-ChildItem -LiteralPath $publish -File -Filter 'Daunloader.PluginHost.*') {
        throw 'Worker launch files must only be packaged under PluginHost.'
    }
    $binaries = Get-ChildItem -LiteralPath $publish -File -Recurse -Filter 'Daunloader*'
    & "$PSScriptRoot/../verification/Test-BuildPrivacy.ps1" -Files $binaries.FullName
    Copy-Item -LiteralPath LICENSE,NOTICE.md -Destination $publish
    $packages = dotnet msbuild src/Daunloader.Desktop/Daunloader.Desktop.csproj -getProperty:NuGetPackageRoot
    if ($LASTEXITCODE -or !$packages) { throw 'Could not locate the package cache.' }
    $notices = [IO.Directory]::CreateDirectory("$publish/Notices")
    Copy-Item -LiteralPath build/Apache-2.0.txt -Destination $notices.FullName
    $deps = Get-Content "$publish/Daunloader.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($item in $deps.libraries.GetEnumerator()) {
        $package, $revision = ($item.Key -replace '^runtimepack\.', '') -split '/'
        # WebView2 is a direct assembly reference backed by its SDK package.
        if ($package -eq 'Microsoft.Web.WebView2.Core') { $package = 'Microsoft.Web.WebView2' }
        elseif ($item.Value.type -notin 'package','runtimepack') { continue }
        $folder = Join-Path $packages "$($package.ToLowerInvariant())/$revision"
        if (!(Test-Path -LiteralPath $folder)) { continue }
        foreach ($file in Get-ChildItem -LiteralPath $folder -File) {
            if ($file.Name -in 'license','license.txt','license.md','notice.txt','third-party-notices.txt') {
                Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $notices.FullName "$package.$($file.Name)")
            }
        }
    }
    foreach ($file in 'Microsoft.NETCore.App.Runtime.win-x64.THIRD-PARTY-NOTICES.TXT',
            'Microsoft.Web.WebView2.NOTICE.txt','Microsoft.Web.WebView2.LICENSE.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $notices.FullName $file))) { throw "Missing dependency notice $file." }
    }
    $compiler = dotnet msbuild src/Daunloader.Desktop/Daunloader.Desktop.csproj -getProperty:InnoSetupCompiler
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $compiler)) { throw 'Inno Setup compiler unavailable.' }
    $options = @('/Qp', "/O$output", "/DAppVersion=$Version", "/DPublishDir=$publish")
    if ($TestChannelKey) { $options += '/DReviewChannel' }
    & $compiler @options "$PSScriptRoot/Installer.iss"
    if ($LASTEXITCODE) { throw 'Inno Setup compilation failed.' }
    $setup = Get-Item -LiteralPath "$output/Daunloader-$Version-Setup.exe"
    if ($setup.VersionInfo.FileVersion -notlike "$Version*") { throw 'Invalid installer version.' }
    & "$PSScriptRoot/../verification/Test-BuildPrivacy.ps1" -Files $setup.FullName
    Get-FileHash -LiteralPath $setup.FullName | Select-Object Hash, Path
} finally {
    Pop-Location
}

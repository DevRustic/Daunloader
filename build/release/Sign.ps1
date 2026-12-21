#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$PublicKey
)
$ErrorActionPreference = 'Stop'
if (!$env:UPDATE_PRIVATE_KEY) { throw 'Configure the production signing secret.' }
$asset = Get-Item -LiteralPath (Join-Path $Directory "Daunloader-$Version-Setup.exe")
if ($asset.Length -le 0 -or $asset.Length -gt 512MB -or $asset.VersionInfo.FileVersion.Trim() -notin @($Version, "$Version.0")) {
    throw 'Installer version or size is invalid.'
}
$notes = & "$PSScriptRoot/Get-Changelog.ps1" -Version $Version
$packages = @(
    @{ Id = 'Daunloader'; File = $asset.Name; Manifest = 'app.json' }
    @{ Id = 'Daunloader.Linux.AppImage'; File = "Daunloader-$Version-x86_64.AppImage"; Manifest = 'app-linux-x64-appimage.json' }
    @{ Id = 'Daunloader.Linux.Debian'; File = "daunloader_${Version}_amd64.deb"; Manifest = 'app-linux-x64-deb.json' }
)
$key = [Security.Cryptography.ECDsa]::Create()
$verifier = [Security.Cryptography.ECDsa]::Create()
try {
    $read = 0
    $privateBytes = [Convert]::FromBase64String($env:UPDATE_PRIVATE_KEY)
    try {
        $key.ImportPkcs8PrivateKey($privateBytes, [ref]$read)
        if ($read -ne $privateBytes.Length -or $key.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7') {
            throw 'Use an ECDSA P-256 signing key.'
        }
    } finally {
        [Array]::Clear($privateBytes)
    }
    $encoded = [Convert]::FromBase64String($PublicKey)
    $verifier.ImportSubjectPublicKeyInfo($encoded, [ref]$read)
    $checksums = foreach ($package in $packages) {
        $file = Get-Item -LiteralPath (Join-Path $Directory $package.File)
        if ($file.Length -le 0 -or $file.Length -gt 512MB) { throw "Unexpected size for $($file.Name)." }
        $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash
        $metadata = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject ([ordered]@{
            id = $package.Id; version = $Version; notes = $notes; size = $file.Length; sha256 = $sha
        })))
        $signature = $key.SignData($metadata, 'SHA256')
        if ($read -ne $encoded.Length -or !$verifier.VerifyData($metadata, $signature, 'SHA256')) {
            throw 'The configured release keys do not match.'
        }
        $path = Join-Path $Directory $package.Manifest
        [IO.File]::WriteAllBytes($path, $metadata)
        [IO.File]::WriteAllBytes("$path.sig", $signature)
        "$sha  $($file.Name)"
    }
    $checksums | Set-Content -LiteralPath (Join-Path $Directory 'SHA256SUMS.txt') -Encoding utf8NoBOM
    $notes | Set-Content -LiteralPath (Join-Path $Directory 'draft.md') -Encoding utf8NoBOM -NoNewline
} finally {
    $key.Dispose()
    $verifier.Dispose()
}

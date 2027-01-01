#requires -Version 7.0
# Package versioned provider ZIPs and sign the catalog used by the in-app browser.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(ParameterSetName='Review', Mandatory)][Security.Cryptography.ECDsa]$TestSigner,
    [Parameter(ParameterSetName='Review')][string[]]$ReviewProjects,
    [Parameter(ParameterSetName='Release', Mandatory)][string]$PublicKey
)
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
$index = Join-Path $output 'plugins.json'
$prior = @{}
if ($TestSigner -and (Test-Path -LiteralPath $index)) {
    $data = [IO.File]::ReadAllBytes($index)
    if (!$TestSigner.VerifyData($data, [IO.File]::ReadAllBytes("$index.sig"), 'SHA256')) {
        throw 'The previous plugin catalog signature is invalid.'
    }
    foreach ($row in ([Text.Encoding]::UTF8.GetString($data) | ConvertFrom-Json)) {
        $prior.Add($row.id, $row)
    }
}
$providers = @(Get-Content "$PSScriptRoot/catalog.json" -Raw | ConvertFrom-Json)
if ($ReviewProjects) {
    $providers = @($providers | Where-Object { $_.project -cin $ReviewProjects })
    if ($providers.Count -ne $ReviewProjects.Count) { throw 'Unknown or duplicate review project.' }
}
$seen = [Collections.Generic.HashSet[string]]::new()
$changed = $prior.Count -ne $providers.Count
$catalog = foreach ($provider in $providers) {
    $name = $provider.project
    if ($name -cnotmatch '^[a-zA-Z0-9_-]+$' -or !$provider.name) { throw 'Invalid catalog entry.' }
    $project = Join-Path $PSScriptRoot "../../plugins/src/$name"
    $manifest = Get-Content "$project/manifest.json" -Raw | ConvertFrom-Json
    if ($manifest.id -cnotmatch '^[a-z0-9_-]+(\.[a-z0-9_-]+)+$' -or !$seen.Add($manifest.id) -or
        $manifest.entryAssembly -cne "$name.dll" -or $manifest.apiVersion -notin 1, 2, 3, 4, 5, 6, 7, 8, 9 -or
        $manifest.version -notmatch '^\d+\.\d+\.\d+$') {
        throw "Check the $name manifest."
    }
    $archive = Join-Path $output "$($manifest.id)-$($manifest.version).zip"
    $old = $prior[$manifest.id]
    if ($old -and [version]$manifest.version -lt [version]$old.version) { throw "Cannot downgrade $name." }
    if ($old -and $manifest.version -ceq $old.version) {
        # Keep each published version immutable, including the original ZIP timestamps.
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -cne $old.sha256) {
            throw "The existing package for $name does not match the signed catalog."
        }
        Write-Verbose "Keeping $name $($old.version). Increase the plugin version to rebuild it."
        $old
        continue
    }
    $changed = $true
    if ([string]::IsNullOrWhiteSpace($manifest.description) -or $manifest.description.Length -gt 180 -or
        [string]::IsNullOrWhiteSpace($manifest.help) -or $manifest.help.Length -gt 800 -or
        !$manifest.changelog -or $manifest.changelog[0].version -cne $manifest.version) {
        throw "Check the description, help and latest changelog entry for $name."
    }
    $previous = $null
    $history = foreach ($change in $manifest.changelog) {
        if ($change.version -notmatch '^\d+\.\d+\.\d+$' -or ($previous -and [version]$change.version -ge $previous) -or
            [string]::IsNullOrWhiteSpace($change.changes)) { throw "Check the changelog for $name." }
        $previous = [version]$change.version
        "v$($change.version)`n$($change.changes)"
    }
    dotnet build "$project/$name.csproj" -c Release -v:q | Out-Host
    if ($LASTEXITCODE) { throw "Could not build $name." }
    $assembly = "$project/bin/Release/net10.0/$name.dll"
    if ($manifest.version -cne [Reflection.AssemblyName]::GetAssemblyName($assembly).Version.ToString(3)) {
        throw "Check the $name manifest and project version."
    }
    $files = @("$project/manifest.json", $assembly)
    foreach ($dependency in $manifest.dependencies) {
        if ($dependency -cnotmatch '^[A-Za-z0-9_][A-Za-z0-9_.-]*\.dll$') { throw "Invalid dependency for $name." }
        $files += Join-Path (Split-Path -Parent $assembly) $dependency
    }
    & "$PSScriptRoot/../verification/Test-BuildPrivacy.ps1" -Files $files
    $temporary = Join-Path $output "$([guid]::NewGuid()).zip"
    Compress-Archive -LiteralPath $files -DestinationPath $temporary
    [IO.File]::Move($temporary, $archive, $true)
    $entry = [ordered]@{
        id = $manifest.id
        name = $provider.name
        publisher = $manifest.publisher
        version = $manifest.version
        apiVersion = $manifest.apiVersion
        access = $manifest.access
        source = 'Daunloader plugins'
        description = $manifest.description
        help = $manifest.help
        changelog = $history -join "`n`n"
        notes = $manifest.changelog[0].changes
        sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    }
    $icon = Join-Path $project 'Icon.png'
    if (Test-Path -LiteralPath $icon) {
        if ((Get-Item -LiteralPath $icon).Length -gt 16384) { throw "Icon too large for $name" }
        $entry.iconPng = [Convert]::ToBase64String([IO.File]::ReadAllBytes($icon))
    }
    $entry
}
if (!$changed) { return }
$bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Depth 10 -InputObject @($catalog)))
$signer = $TestSigner
if (!$signer) { $signer = [Security.Cryptography.ECDsa]::Create() }
try {
    if (!$TestSigner) {
        $private = [Convert]::FromBase64String($env:UPDATE_PRIVATE_KEY)
        try {
            $read = 0
            $signer.ImportPkcs8PrivateKey($private, [ref]$read)
            if ($read -ne $private.Length -or [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $PublicKey) {
                throw 'Release key mismatch.'
            }
        } finally { [Array]::Clear($private) }
    }
    $signature = $signer.SignData($bytes, 'SHA256')
    if (!$signer.VerifyData($bytes, $signature, 'SHA256')) { throw 'Catalog signing failed.' }
    [IO.File]::WriteAllBytes("$index.next", $bytes)
    [IO.File]::WriteAllBytes("$index.sig.next", $signature)
    [IO.File]::Move("$index.sig.next", "$index.sig", $true)
    [IO.File]::Move("$index.next", $index, $true)
} finally {
    if (!$TestSigner) { $signer.Dispose() }
}

#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory, ParameterSetName='Catalog')][string]$Directory,
    [Parameter(Mandatory, ParameterSetName='Catalog')][string]$PublicKey,
    [Parameter(Mandatory, ParameterSetName='Empty')][switch]$Empty,
    [string]$Readme = "$PSScriptRoot/../../README.md"
)
$ErrorActionPreference = 'Stop'

function Format-PluginCell([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { throw 'Missing plugin name or description.' }
    [Net.WebUtility]::HtmlEncode(($Text -replace '\s+', ' ').Trim()) -replace '([\\|`*_\[\]])', '\$1'
}

$list = 'No plugins have been published yet.'
if (!$Empty) {
    $path = Join-Path $Directory 'plugins.json'
    $data = [IO.File]::ReadAllBytes($path)
    $signature = [IO.File]::ReadAllBytes("$path.sig")
    $key = [Security.Cryptography.ECDsa]::Create()
    try {
        $read = 0
        $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($PublicKey), [ref]$read)
        if (!$key.VerifyData($data, $signature, 'SHA256')) { throw 'Invalid plugin catalog signature.' }
    } finally { $key.Dispose() }

    $plugins = [Text.Encoding]::UTF8.GetString($data) | ConvertFrom-Json
    if ($plugins) {
        $rows = foreach ($plugin in $plugins | Sort-Object name) {
            "| $(Format-PluginCell $plugin.name) | $(Format-PluginCell $plugin.version) | $(Format-PluginCell $plugin.description) |"
        }
        $list = (@('| Plugin | Version | Description |', '| --- | --- | --- |') + $rows) -join "`n"
    }
}

$start = '<!-- published-plugins:start -->'
$end = '<!-- published-plugins:end -->'
$text = [IO.File]::ReadAllText($Readme)
$from = $text.IndexOf($start, [StringComparison]::Ordinal)
$to = $text.IndexOf($end, [StringComparison]::Ordinal)
if ($from -lt 0 -or $to -le $from) { throw 'Missing README plugin markers.' }
$updated = $text.Substring(0, $from + $start.Length) + "`n$list`n" + $text.Substring($to)
if ($updated -cne $text) { [IO.File]::WriteAllText($Readme, $updated) }

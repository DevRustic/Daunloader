#requires -Version 7.0
param([Parameter(Mandatory)][string[]]$Files)

# Inspect both .NET string heaps and native metadata. Never print the matched value.
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$paths = @($root, $HOME, $env:USERPROFILE, $env:TEMP, $env:RUNNER_WORKSPACE) |
    Where-Object { $_ -and $_.Length -gt 5 } | ForEach-Object { $_; $_.Replace('\', '/') } | Sort-Object -Unique
foreach ($file in $Files) {
    $bytes = [IO.File]::ReadAllBytes($file)
    if ($bytes.Length -lt 2) { continue }
    foreach ($offset in -1,0,1) {
        $content = if ($offset -eq -1) { [Text.Encoding]::Latin1.GetString($bytes) }
                   else { [Text.Encoding]::Unicode.GetString($bytes, $offset, $bytes.Length - $offset) }
        foreach ($path in $paths) {
            if ($content.Contains($path, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Build machine path found in $([IO.Path]::GetFileName($file))."
            }
        }
        if ($content -match '-----BEGIN (?:RSA |EC |ENCRYPTED )?PRIVATE KEY-----') {
            throw "Private key material in $([IO.Path]::GetFileName($file))."
        }
    }
}

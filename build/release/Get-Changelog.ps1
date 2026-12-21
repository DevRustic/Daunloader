#requires -Version 7.0
# Extract a complete section. Generated patch versions may use the pending notes.
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$Path = "$PSScriptRoot/../../CHANGELOG.md"
)
$ErrorActionPreference = 'Stop'
$sections = @{}
$section = ''
foreach ($line in Get-Content -LiteralPath $Path) {
    if ($line -cmatch '^## (.+)$') {
        $section = $Matches[1].Trim()
        $sections.Add($section, [Collections.Generic.List[string]]::new())
    } elseif ($section) { $sections[$section].Add($line) }
}
$notes = ($sections[$Version] -join [Environment]::NewLine).Trim()
if (!$notes) { $notes = ($sections['Unreleased'] -join [Environment]::NewLine).Trim() }
if (!$notes -or $notes.Length -gt 16000) { throw "Add release notes for $Version to CHANGELOG.md." }
$notes

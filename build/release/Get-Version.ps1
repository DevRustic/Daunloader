#requires -Version 7.0
param([string[]]$Tags = @())
$ErrorActionPreference = 'Stop'
$project = [xml](Get-Content -Raw -LiteralPath "$PSScriptRoot/../../src/Daunloader.Desktop/Daunloader.Desktop.csproj")
$version = [version]$project.SelectSingleNode('/Project/PropertyGroup/Version[1]').InnerText
if ($version.Build -lt 0 -or $version.Revision -ge 0) { throw 'Use a three-part desktop version.' }
foreach ($tag in $Tags) {
    if ($tag -cnotmatch '^app-v[0-9]+\.[0-9]+\.[0-9]+$') { continue }
    $used = [version]$tag.Substring(5)
    if ($used -ge $version) {
        if ($used.Major -ne $version.Major -or $used.Minor -ne $version.Minor) {
            throw 'The project version is behind an existing release series.'
        }
        $version = [version]::new($version.Major, $version.Minor, $used.Build + 1)
    }
}
$version.ToString(3)

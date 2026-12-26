#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Release')]
param(
    [Parameter(Mandatory)]
    [string]$Manifest,
    [Parameter(Mandatory, ParameterSetName = 'PullRequest')]
    [ValidatePattern('^[a-f0-9]{40}$')]
    [string]$Base,
    [Parameter(ParameterSetName = 'Release')]
    [string]$Tag
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$path = Join-Path $root $Manifest
$xml = [xml](Get-Content -LiteralPath $path -Raw)
$msix = [string]$xml.Package.Identity.Version
if ($msix -cnotmatch '^((?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4}))\.0$') {
    throw "Expected major.minor.patch.0 in the MSIX manifest. Found '$msix'."
}
$semver = $Matches[1]
if (@($semver.Split('.') | Where-Object { [int]$_ -gt 65535 }).Count) {
    throw "MSIX version components must fit in 16 bits. Found '$msix'."
}
$expectedTag = "v$semver"

if ($Base) {
    $original = git -C $root show "${Base}:$Manifest"
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the base package manifest.' }
    $baseManifest = [xml]($original -join "`n")
    $previous = [version]$baseManifest.Package.Identity.Version
    if ([version]$msix -lt $previous) { throw 'The release cannot decrease the MSIX version.' }
} elseif ($Tag -and $Tag -cne $expectedTag) {
    throw "Release tag '$Tag' must be '$expectedTag' for MSIX version $msix."
}

python (Join-Path $PSScriptRoot 'release-changelog.py') check --tag $expectedTag --changelog (Join-Path $root 'CHANGELOG.md')
if ($LASTEXITCODE -ne 0) { throw "The changelog does not contain a valid $expectedTag release entry." }

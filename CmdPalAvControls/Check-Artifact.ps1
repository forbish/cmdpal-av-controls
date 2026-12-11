[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Directory
)

$ErrorActionPreference = 'Stop'
$packages = @(Get-ChildItem -LiteralPath $Directory -Recurse -File -Filter '*_x64.msix')
if ($packages.Count -ne 1) {
    throw "Expected one downloaded x64 MSIX, found $($packages.Count)."
}

$package = $packages[0]
$checksum = (Get-Content -LiteralPath "$($package.FullName).sha256" -Raw).TrimEnd()
$actualHash = (Get-FileHash -LiteralPath $package.FullName).Hash.ToLowerInvariant()
if ($checksum -cne "$actualHash *$($package.Name)") {
    throw "Downloaded MSIX checksum mismatch: $($package.Name)"
}

Write-Output "Verified downloaded artifact $($package.Name)."

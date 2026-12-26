[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[A-Za-z0-9.-]{3,50}\z')]
    [string]$PackageName,
    [Parameter(Mandatory)]
    [ValidatePattern('\S')]
    [string]$Publisher,
    [Parameter(Mandatory)]
    [ValidatePattern('\S')]
    [string]$PublisherDisplayName,
    [switch]$Trial
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Could not identify the candidate source commit.' }
$workingChanges = git -C $root status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0) { throw 'Could not verify the candidate source checkout.' }
if (!$Trial) {
    if ($workingChanges) { throw 'A submission candidate requires a clean checkout.' }
    & (Join-Path $root '.github/scripts/check-msix-release.ps1') -Manifest 'CmdPalAvControls/CmdPalAvControls/Package.appxmanifest'
    $listing = python (Join-Path $root 'scripts/store-listing.py')
    if ($LASTEXITCODE -ne 0) { throw 'Invalid Store listing.' }
}
$project = Join-Path $PSScriptRoot 'CmdPalAvControls'
[xml]$manifest = Get-Content -LiteralPath (Join-Path $project 'Package.appxmanifest') -Raw
if ($Publisher -eq $manifest.Package.Identity.Publisher) {
    throw 'Supply the publisher from Partner Center Product identity.'
}

$sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
$makeAppx = Get-ChildItem -Path "$sdkRoot/*/x64/makeappx.exe" -File |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$makeAppx) {
    throw 'Install the Windows SDK to build an MSIX bundle.'
}

$output = Join-Path $project 'AppPackages/Store'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$output = (Resolve-Path -LiteralPath $output).ProviderPath
$staging = Join-Path $output '.staging'
$candidate = Join-Path $output 'Candidate'
$previous = Join-Path $output '.previous-candidate'
$lock = [IO.File]::Open((Join-Path $output '.build.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$ownsStaging = $false
try {
    foreach ($path in $staging, $previous) {
        if (Test-Path -LiteralPath $path) {
            throw "Review the interrupted Store build at $path before retrying."
        }
    }

    function Remove-BuildDirectory([string]$Path) {
        $directory = Get-Item -LiteralPath $Path
        if ($directory.Parent.FullName -ne $output -or
            ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected Store build directory: $Path"
        }
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force
    }

    New-Item -ItemType Directory -Path $staging | Out-Null
    $ownsStaging = $true
    $manifestPath = Join-Path $staging 'Store.appxmanifest'
    $manifest.Package.Identity.Name = $PackageName
    $manifest.Package.Identity.Publisher = $Publisher
    $manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
    $manifest.Save($manifestPath)
    $version = $manifest.Package.Identity.Version

    $packages = foreach ($platform in 'x64', 'ARM64') {
        $architecture = $platform.ToLowerInvariant()
        $packageDirectory = Join-Path $staging $architecture
        dotnet build "$project/CmdPalAvControls.csproj" -c Release -p:Platform=$platform -p:RestoreLockedMode=true `
            -p:AppxPackageSigningEnabled=false -p:GenerateAppxPackageOnBuild=true -p:AppxBundle=Never `
            "-p:StoreAppxManifest=$manifestPath" "-p:AppxPackageDir=$packageDirectory/" | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "Store package build failed for $platform."
        }

        & (Join-Path $PSScriptRoot 'Check-Package.ps1') -Platform $platform -PackageDirectory $packageDirectory `
            -ManifestPath $manifestPath -PassThru
    }

    $mapping = Join-Path $staging 'bundle-mapping.txt'
    $mappingEntries = foreach ($package in $packages) {
        '"{0}" "{1}"' -f $package.FullName, $package.Name
    }
    @('[Files]') + $mappingEntries | Set-Content -LiteralPath $mapping -Encoding utf8BOM
    $name = if ($Trial) { 'CmdPalAvControls-trial.msixbundle' } else { 'CmdPalAvControls-store.msixbundle' }
    $bundle = Join-Path $staging $name
    & $makeAppx.FullName bundle /bv $version /f $mapping /p $bundle
    if ($LASTEXITCODE -ne 0) {
        throw 'MakeAppx could not create the Store bundle.'
    }

    $archive = [IO.Compression.ZipFile]::OpenRead($bundle)
    try {
        foreach ($package in $packages) {
            $entry = $archive.GetEntry($package.Name)
            if (!$entry) {
                throw "The bundle is missing $($package.Name)."
            }
            $stream = $entry.Open()
            try {
                $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
            } finally {
                $stream.Dispose()
            }
            if ($hash -ne (Get-FileHash -LiteralPath $package.FullName).Hash) {
                throw "The bundled copy of $($package.Name) differs from the verified MSIX."
            }
        }
    } finally {
        $archive.Dispose()
    }

    if (!$Trial) {
        $listing | Set-Content -LiteralPath "$bundle.listing.json" -Encoding utf8
    }
    $bundleHash = (Get-FileHash -LiteralPath $bundle).Hash.ToLowerInvariant()
    "$bundleHash *$([IO.Path]::GetFileName($bundle))" | Set-Content -LiteralPath "$bundle.sha256" -Encoding ascii
    [ordered]@{
        commit = $commit
        version = $version
        file = $name
        sha256 = $bundleHash
        trial = $Trial.IsPresent
        dirty = [bool]$workingChanges
    } | ConvertTo-Json | Set-Content -LiteralPath "$bundle.json" -Encoding utf8

    if (Test-Path -LiteralPath $candidate) {
        $current = Get-Item -LiteralPath $candidate
        if (!$current.PSIsContainer -or ($current.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected Store candidate path: $candidate"
        }
        Rename-Item -LiteralPath $candidate -NewName (Split-Path -Leaf $previous)
    }
    try {
        Rename-Item -LiteralPath $staging -NewName (Split-Path -Leaf $candidate)
    } catch {
        if (Test-Path -LiteralPath $previous) {
            Rename-Item -LiteralPath $previous -NewName (Split-Path -Leaf $candidate)
        }
        throw
    }
    if (Test-Path -LiteralPath $previous) {
        Remove-BuildDirectory $previous
    }
    Write-Output "Verified Store candidate $(Join-Path $candidate (Split-Path -Leaf $bundle))"
} finally {
    try {
        if ($ownsStaging -and (Test-Path -LiteralPath $staging)) {
            Remove-BuildDirectory $staging
        }
    } finally {
        $lock.Dispose()
    }
}

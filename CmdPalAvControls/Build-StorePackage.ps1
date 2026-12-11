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
    [string]$PublisherDisplayName
)

$ErrorActionPreference = 'Stop'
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
$manifestPath = Join-Path $output 'Store.appxmanifest'
$manifest.Package.Identity.Name = $PackageName
$manifest.Package.Identity.Publisher = $Publisher
$manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
$manifest.Save($manifestPath)
$version = $manifest.Package.Identity.Version

$packages = foreach ($platform in 'x64', 'ARM64') {
    $architecture = $platform.ToLowerInvariant()
    $packageDirectory = Join-Path $output $architecture
    dotnet build "$project/CmdPalAvControls.csproj" -c Release -p:Platform=$platform -p:RestoreLockedMode=true `
        -p:AppxPackageSigningEnabled=false -p:GenerateAppxPackageOnBuild=true -p:AppxBundle=Never `
        "-p:StoreAppxManifest=$manifestPath" "-p:AppxPackageDir=$packageDirectory/" | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Store package build failed for $platform."
    }

    & (Join-Path $PSScriptRoot 'Check-Package.ps1') -Platform $platform -PackageDirectory $packageDirectory `
        -ManifestPath $manifestPath -PassThru
}

$mapping = Join-Path $output 'bundle-mapping.txt'
$mappingEntries = foreach ($package in $packages) {
    '"{0}" "{1}"' -f $package.FullName, $package.Name
}
@('[Files]') + $mappingEntries | Set-Content -LiteralPath $mapping -Encoding utf8BOM
$bundle = Join-Path $output 'CmdPalAvControls-store.msixbundle'
& $makeAppx.FullName bundle /o /bv $version /f $mapping /p $bundle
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

$bundleHash = (Get-FileHash -LiteralPath $bundle).Hash.ToLowerInvariant()
"$bundleHash *$([IO.Path]::GetFileName($bundle))" | Set-Content -LiteralPath "$bundle.sha256" -Encoding ascii
Write-Output "Verified Store candidate $bundle"

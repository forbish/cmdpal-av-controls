[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',
    [string]$PackageDirectory = (Join-Path $PSScriptRoot 'CmdPalAvControls/AppPackages'),
    [string]$ManifestPath = (Join-Path $PSScriptRoot 'CmdPalAvControls/Package.appxmanifest'),
    [switch]$PassThru
)

$ErrorActionPreference = 'Stop'
function Assert-FileHash($path, $expectedHash) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-FileHash -LiteralPath $path).Hash -ne $expectedHash) {
        throw "Missing or mismatched build file: $path"
    }
}

function Assert-PackageFile($archive, $entryName, $referencePath) {
    $entry = $archive.GetEntry($entryName)
    if ($null -eq $entry) {
        throw "Missing package entry $entryName"
    }

    $stream = $entry.Open()
    try {
        $packedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
    } finally {
        $stream.Dispose()
    }

    Assert-FileHash $referencePath $packedHash
    return $packedHash
}

$project = Join-Path $PSScriptRoot 'CmdPalAvControls'
[xml]$source = Get-Content -LiteralPath $ManifestPath -Raw
$extensionSource = Get-Content -LiteralPath (Join-Path $project 'CmdPalAvControls.cs') -Raw
$managedClass = [regex]::Match($extensionSource, '(?m)^\s*\[Guid\("(?<id>[0-9a-fA-F-]{36})"\)\]\s+public sealed partial class CmdPalAvControls\b')
if (!$managedClass.Success) {
    throw 'Could not find the managed Command Palette extension CLSID.'
}
$expectedClassId = [guid]$managedClass.Groups['id'].Value
$identity = $source.Package.Identity
$architecture = $Platform.ToLowerInvariant()
$suffix = if ($Configuration -eq 'Debug') { "_${architecture}_Debug.msix" } else { "_${architecture}.msix" }
$name = "CmdPalAvControls_$($identity.Version)$suffix"
$packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Recurse -File -Filter $name)
if ($packages.Count -ne 1) {
    throw "Expected one $Configuration $Platform MSIX, found $($packages.Count)."
}

$package = $packages[0]
[xml]$projectFile = Get-Content -Raw -LiteralPath (Join-Path $project 'CmdPalAvControls.csproj')
$framework = $projectFile.Project.PropertyGroup.TargetFramework | Where-Object { $_ }
$buildPath = "$Platform/$Configuration/$framework/win-$architecture"
$layout = Join-Path $project "bin/$buildPath"
[xml]$profile = Get-Content -Raw -LiteralPath (Join-Path $project "Properties/PublishProfiles/win-$architecture.pubxml")
$assembly = if ($profile.Project.PropertyGroup.PublishReadyToRun -eq 'True') {
    Join-Path $project "obj/$buildPath/R2R/CmdPalAvControls.dll"
} else {
    Join-Path $layout 'CmdPalAvControls.dll'
}
$artwork = Get-ChildItem -LiteralPath (Join-Path $project 'Assets') -Recurse -File |
    Where-Object Extension -in '.png', '.svg'
$archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
try {
    $repoArtwork = 'ExtensionIcon.svg', 'ExtensionIcon.png', 'social-preview.png', 'social-backdrop.jpg',
        'dock-controls.png', 'microphone-flyout.png', 'store-hero-headphones.png', 'store-box-art.png',
        'store-tile-71.png', 'store-tile-150.png', 'store-tile-300.png'
    $extraArtwork = $archive.Entries | Where-Object { $_.Name -in $repoArtwork }
    if ($extraArtwork) {
        throw "Unexpected repository artwork in the MSIX: $($extraArtwork.FullName -join ', ')"
    }

    $required = @('AppxManifest.xml', 'CmdPalAvControls.exe', 'CmdPalAvControls.dll',
        'Microsoft.CommandPalette.Extensions.winmd', 'Microsoft.CommandPalette.Extensions.dll', 'Microsoft.CommandPalette.Extensions.Toolkit.dll',
        'LICENSE', 'THIRD-PARTY-NOTICES.md', 'Assets/Controls/FluentIcons-LICENSE.txt',
        $source.Package.Properties.Logo.Replace('\', '/'))
    $dockIcons = @(
        foreach ($device in 'Mic', 'Camera', 'Speaker') {
            foreach ($state in 'Clear', 'Blocked', 'Unknown') { "$device$state" }
        }
        'SpeakerZero', 'SpeakerLow', 'SpeakerBlockedZero', 'SpeakerBlockedLow'
    )
    $flyoutIcons = 'CameraRow', 'FlyoutSettings', 'FlyoutSelected', 'FlyoutUnselected', 'FlyoutAdd',
        'FlyoutSubtract', 'FlyoutMicBlocked', 'FlyoutMutePressed', 'FlyoutSpeakerBlocked',
        'FlyoutSpeakerBlockedLow', 'FlyoutSpeakerBlockedZero'
    foreach ($theme in 'Light', 'Dark') {
        $required += foreach ($icon in $dockIcons) { "Assets/Controls/$icon.$theme.svg" }
        $required += foreach ($icon in $flyoutIcons) { "Assets/Controls/$icon.$theme.png" }
    }

    foreach ($entry in $required) {
        if ($null -eq $archive.GetEntry($entry)) {
            throw "Missing package entry $entry"
        }
    }

    $null = Assert-PackageFile $archive 'CmdPalAvControls.exe' (Join-Path $layout 'CmdPalAvControls.exe')
    $null = Assert-PackageFile $archive 'CmdPalAvControls.dll' $assembly

    foreach ($asset in $artwork) {
        $assetPath = [IO.Path]::GetRelativePath($project, $asset.FullName).Replace('\', '/')
        $assetHash = Assert-PackageFile $archive $assetPath $asset.FullName
        Assert-FileHash (Join-Path $layout $assetPath) $assetHash
    }

    $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
    try {
        [xml]$manifest = $reader.ReadToEnd()
    } finally {
        $reader.Dispose()
    }

    if ($manifest.Package.Identity.Name -ne $identity.Name -or
        $manifest.Package.Identity.Publisher -ne $identity.Publisher -or
        $manifest.Package.Identity.Version -ne $identity.Version -or
        $manifest.Package.Identity.ProcessorArchitecture -ne $architecture) {
        throw 'The package identity or architecture differs from the expected build.'
    }
    if ($manifest.Package.Properties.DisplayName -cne $source.Package.Properties.DisplayName -or
        $manifest.Package.Properties.PublisherDisplayName -cne $source.Package.Properties.PublisherDisplayName) {
        throw 'The packaged display name or publisher differs from the source manifest.'
    }

    $expectedTarget = $source.Package.Dependencies.TargetDeviceFamily
    $actualTarget = $manifest.Package.Dependencies.TargetDeviceFamily
    if ($expectedTarget -isnot [Xml.XmlElement] -or $actualTarget -isnot [Xml.XmlElement] -or
        $actualTarget.GetAttribute('Name') -cne $expectedTarget.GetAttribute('Name') -or
        $actualTarget.GetAttribute('MinVersion') -cne $expectedTarget.GetAttribute('MinVersion') -or
        $actualTarget.GetAttribute('MaxVersionTested') -cne $expectedTarget.GetAttribute('MaxVersionTested')) {
        throw 'The packaged Windows device family or version range differs from the source manifest.'
    }

    $namespaces = [Xml.XmlNamespaceManager]::new($manifest.NameTable)
    $namespaces.AddNamespace('appx', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $namespaces.AddNamespace('uap3', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/3')
    $namespaces.AddNamespace('com', 'http://schemas.microsoft.com/appx/manifest/com/windows10')
    $applications = $manifest.SelectNodes('/appx:Package/appx:Applications/appx:Application[appx:Extensions/uap3:Extension[@Category="windows.appExtension"]/uap3:AppExtension[@Name="com.microsoft.commandpalette"]]', $namespaces)
    if ($applications.Count -ne 1) {
        throw 'Expected one application advertising the Command Palette extension.'
    }
    $app = $applications[0]
    $extensions = $app.SelectNodes('appx:Extensions/uap3:Extension[@Category="windows.appExtension"]/uap3:AppExtension[@Name="com.microsoft.commandpalette"]', $namespaces)
    if ($extensions.Count -ne 1) {
        throw 'Expected one Command Palette app extension registration.'
    }
    $activations = $extensions[0].SelectNodes('uap3:Properties/appx:CmdPalProvider[appx:SupportedInterfaces/appx:Commands]/appx:Activation/appx:CreateInstance', $namespaces)
    $classId = [guid]::Empty
    if ($activations.Count -ne 1 -or ![guid]::TryParse($activations[0].GetAttribute('ClassId'), [ref]$classId) -or
        $classId -ne $expectedClassId) {
        throw 'The packaged Command Palette commands activation must reference the managed extension CLSID.'
    }
    $classes = @($app.SelectNodes('appx:Extensions/com:Extension[@Category="windows.comServer"]/com:ComServer/com:ExeServer/com:Class', $namespaces) |
        Where-Object { $_.GetAttribute('Id').Trim('{}') -eq $expectedClassId.ToString() })
    if ($classes.Count -ne 1 -or $classes[0].ParentNode.GetAttribute('Executable') -cne 'CmdPalAvControls.exe' -or
        $classes[0].ParentNode.GetAttribute('Arguments') -cne '-RegisterProcessAsComServer') {
        throw 'The Command Palette CLSID must map to CmdPalAvControls.exe -RegisterProcessAsComServer in the packaged COM registration.'
    }
} finally {
    $archive.Dispose()
}

$hash = (Get-FileHash -LiteralPath $package.FullName).Hash.ToLowerInvariant()
"$hash *$($package.Name)" | Set-Content -LiteralPath "$($package.FullName).sha256" -Encoding ascii
if ($PassThru) {
    $package
} else {
    Write-Output "Verified $($package.Name) and wrote its SHA-256 checksum."
}

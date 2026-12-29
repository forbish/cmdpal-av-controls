[CmdletBinding()]
param([switch]$StorePreviewOnly)

$ErrorActionPreference = 'Stop'
$magick = (Get-Command magick.exe -ErrorAction Stop).Source
$source = Join-Path $PSScriptRoot 'masters/icon.png'
$packageAssets = Join-Path $PSScriptRoot '../CmdPalAvControls/CmdPalAvControls/Assets'

function Export-Banner($master, $name, $size) {
    $path = Join-Path $PSScriptRoot "$name.png"
    & $magick (Join-Path $PSScriptRoot "masters/$master.png") -resize "$size^" -gravity center -extent $size -strip "PNG24:$path"
    if ($LASTEXITCODE) { throw "Could not render $path" }
}

Export-Banner preview store-preview 1536x768
if ($StorePreviewOnly) { return }

Export-Banner preview social-preview 1280x640
Export-Banner hero store-hero 1920x1080
Export-Banner poster store-poster 1440x2160
& (Join-Path $PSScriptRoot 'Export-Flyouts.ps1')

function Export-Icon($path, $width, $height = $width, $iconSize = [Math]::Min($width, $height)) {
    & $magick $source -background none -resize "${iconSize}x${iconSize}" `
        -gravity center -extent "${width}x${height}" -strip "PNG32:$path"
    if ($LASTEXITCODE) { throw "Could not render $path" }
}

Export-Icon (Join-Path $PSScriptRoot 'store-box-art.png') 1080
Export-Icon (Join-Path $PSScriptRoot 'store-tile-71.png') 71

Export-Icon (Join-Path $packageAssets 'StoreLogo.png') 50
Export-Icon (Join-Path $packageAssets 'StoreLogo.scale-200.png') 100
Export-Icon (Join-Path $packageAssets 'SplashScreen.scale-200.png') 1240 600 406
Export-Icon (Join-Path $packageAssets 'Wide310x150Logo.scale-200.png') 620 300 202

foreach ($scale in 100, 200, 400) {
    Export-Icon (Join-Path $packageAssets "Square44x44Logo.scale-$scale.png") (44 * $scale / 100)
    Export-Icon (Join-Path $packageAssets "Square150x150Logo.scale-$scale.png") (150 * $scale / 100)
}

foreach ($size in 16, 24, 32, 48, 256) {
    Export-Icon (Join-Path $packageAssets "Square44x44Logo.targetsize-${size}_altform-unplated.png") $size
}

# Keep upload filenames convenient without rendering the same icon twice.
Copy-Item -LiteralPath (Join-Path $packageAssets 'Square44x44Logo.targetsize-256_altform-unplated.png') -Destination (Join-Path $PSScriptRoot 'ExtensionIcon.png')
Copy-Item -LiteralPath (Join-Path $packageAssets 'Square150x150Logo.scale-100.png') -Destination (Join-Path $PSScriptRoot 'store-tile-150.png')
Copy-Item -LiteralPath (Join-Path $packageAssets 'Square150x150Logo.scale-200.png') -Destination (Join-Path $PSScriptRoot 'store-tile-300.png')

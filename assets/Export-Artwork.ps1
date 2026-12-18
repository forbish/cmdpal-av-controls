[CmdletBinding()]
param([switch]$StorePreviewOnly)

$ErrorActionPreference = 'Stop'
$magick = (Get-Command magick.exe -ErrorAction Stop).Source
$source = Join-Path $PSScriptRoot 'ExtensionIcon.svg'
$packageAssets = Join-Path $PSScriptRoot '../CmdPalAvControls/CmdPalAvControls/Assets'

function Export-StorePreview {
    # Preserve the 2:1 composition while meeting the Store desktop height requirement.
    $storePreview = Join-Path $PSScriptRoot 'store-preview.png'
    & $magick (Join-Path $PSScriptRoot 'social-preview.png') -resize 1536x768 -strip "PNG24:$storePreview"
    if ($LASTEXITCODE) { throw "Could not render $storePreview" }
}

if ($StorePreviewOnly) {
    Export-StorePreview
    return
}

& (Join-Path $PSScriptRoot 'Export-Flyouts.ps1')

function Export-Icon($path, $width, $height = $width, $iconSize = [Math]::Min($width, $height)) {
    $density = [Math]::Max(384, [Math]::Ceiling($iconSize * 96 / 256))
    & $magick -background none -density $density "RSVG:$source" -resize "${iconSize}x${iconSize}" `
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

$ui = Join-Path $PSScriptRoot 'dock-controls.png'
# CC0 photo by Jesiane, cropped from https://commons.wikimedia.org/wiki/File:Ile_des_pins_new_caledonia.jpg
$backdrop = Join-Path $PSScriptRoot 'social-backdrop.jpg'
$preview = Join-Path $PSScriptRoot 'social-preview.png'
$regular = (Join-Path $env:WINDIR 'Fonts/segoeui.ttf').Replace('\', '/')
$bold = (Join-Path $env:WINDIR 'Fonts/segoeuib.ttf').Replace('\', '/')
& $magick $backdrop -fill '#101b2a' -colorize 72% `
    -fill '#000000' -draw 'roundrectangle 90,155 420,485 48,48' `
    '(' -background none -density 200 "RSVG:$source" -resize 270x270 ')' -geometry +120+185 -composite `
    -density 72 -font $bold -fill '#f6f8fa' -pointsize 72 -annotate +493+287 'Audio and' -annotate +493+371 'Video Controls' `
    -font $regular -fill '#becbd7' -pointsize 30 -annotate +497+210 'POWERTOYS COMMAND PALETTE DOCK' `
    '(' $ui -colorspace Gray -colorspace sRGB -level '20%,100%' -resize '420x48!' `
        '(' -size 420x48 xc:black -fill white -draw 'roundrectangle 0,0 419,47 8,8' ')' `
        -alpha off -compose CopyOpacity -composite ')' -geometry +498+416 -compose Over -composite -depth 8 -strip $preview
if ($LASTEXITCODE) { throw "Could not render $preview" }
Export-StorePreview

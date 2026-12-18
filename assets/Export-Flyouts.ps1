# Rasterize at twice the card size. Keep shared glyphs in the Dock's themed SVGs.
$ErrorActionPreference = 'Stop'
$controls = Join-Path $PSScriptRoot '../CmdPalAvControls/CmdPalAvControls/Assets/Controls'
$glyphs = @{
    FlyoutAdd = 'ic_fluent_add_24_regular'
    FlyoutSubtract = 'ic_fluent_subtract_24_regular'
    FlyoutSettings = 'ic_fluent_settings_24_regular'
    FlyoutSelected = 'ic_fluent_radio_button_24_filled'
    FlyoutUnselected = 'ic_fluent_radio_button_24_regular'
    FlyoutMutePressed = 'mute-pressed'
}
$shared = @{
    CameraRow = 'CameraClear'
    FlyoutMicBlocked = 'MicBlocked'
    FlyoutSpeakerBlocked = 'SpeakerBlocked'
    FlyoutSpeakerBlockedLow = 'SpeakerBlockedLow'
    FlyoutSpeakerBlockedZero = 'SpeakerBlockedZero'
}

foreach ($theme in 'Dark', 'Light') {
    foreach ($name in ($glyphs + $shared).Keys) {
        if ($shared.ContainsKey($name)) {
            $svg = Get-Content -Raw -LiteralPath (Join-Path $controls "$($shared[$name]).$theme.svg")
        } else {
            $svg = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot "flyout/$($glyphs[$name]).svg")
            if ($theme -eq 'Dark') { $svg = $svg.Replace('#000000', '#ffffff') }
            if ($name -eq 'FlyoutMutePressed') {
                $opacity = if ($theme -eq 'Dark') { '0.114' } else { '0.07' }
                $svg = $svg.Replace('<rect ', "<rect fill-opacity=`"$opacity`" ")
            }
        }
        # Dock light icons use charcoal. Flyouts use full black for contrast.
        if ($theme -eq 'Light') { $svg = $svg.Replace('#212121', '#000000') }
        $path = Join-Path $controls "$name.$theme.png"
        $svg | magick.exe -background none -density 192 RSVG:- -depth 8 -strip $path
        if ($LASTEXITCODE) { throw "Could not render $path" }
    }
}

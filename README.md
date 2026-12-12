# Audio and Video Controls for Command Palette's Dock

[![Build](https://github.com/forbish/cmdpal-av-controls/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/forbish/cmdpal-av-controls/actions/workflows/build.yml)
[![Windows 11](https://img.shields.io/badge/Windows-11-0078D4)](https://learn.microsoft.com/en-us/windows/powertoys/command-palette/dock)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](global.json)
[![License MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

This extension adds separate speaker, microphone, and webcam controls to the Dock. It requires Microsoft PowerToys with Command Palette and its Dock enabled.

![Dock pins showing speaker volume at 40%, microphone volume at 50%, and the camera off](assets/dock-controls.png)

## Controls

### Speaker and Microphone

Shows the current default device's volume and mute state. Open it for controls to adjust volume, mute, or switch output/input device.

![Microphone flyout showing volume and mute controls, the selected input, and per-device Settings buttons](assets/microphone-flyout.png)

### Camera

Shows the highest reported state across available webcams. Open it to see each camera's state and open its Windows settings.

## Get started

On Windows 11, follow the [development install instructions](DEVELOPERS.md#build-and-register-locally), then pin **Speaker**, **Microphone**, or **Camera** individually in Dock edit mode. For an icon-only pin, right-click it in edit mode and turn off **Show Titles**.

Each device row has a Settings cog. A slash indicates audio mute or that all listed cameras are blocked or disabled. A question mark indicates an unavailable reading.

[Developer guide](DEVELOPERS.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

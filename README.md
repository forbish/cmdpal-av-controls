# Audio and Video Controls for Command Palette's Dock

[![Build](https://github.com/forbish/cmdpal-av-controls/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/forbish/cmdpal-av-controls/actions/workflows/build.yml)
[![Windows 11](https://img.shields.io/badge/Windows-11-0078D4)](https://learn.microsoft.com/en-us/windows/powertoys/command-palette/dock)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](global.json)
[![License MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

This extension adds separate speaker, microphone, and webcam controls to the Dock. It requires Microsoft PowerToys with Command Palette and its Dock enabled.

![Audio and Video Controls on the PowerToys Command Palette Dock](assets/social-preview.png)

## Controls

### Speaker and Microphone

The Speaker pin shows the default output's volume and mute state. The Microphone pin shows the same information for the default communications input. Select a device in the flyout to assign it both Windows defaults or just the communications role. The selected radio marks the default device. When the defaults are split, each device shows its role and has separate volume and mute controls.

![Microphone flyout with separate controls for the default and communications inputs](assets/microphone-flyout.png)

### Camera

Shows the highest reported state across available webcams. Open it to see each camera's state and open its Windows settings.

![Camera flyout showing an inactive integrated camera](assets/camera-flyout.png)

## Get started

On Windows 11, [install from the Microsoft Store](https://apps.microsoft.com/detail/9NJTL6N31851), then pin **Speaker**, **Microphone**, or **Camera** individually in Dock edit mode. For an icon-only pin, right-click it in edit mode and turn off **Show Titles**.

Each device row has a **Properties** cog. A slash indicates audio mute or that all listed cameras are blocked or disabled. A question mark indicates an unavailable reading.

[Developer guide](DEVELOPERS.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

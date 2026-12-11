# Command Palette Extension – Copilot Instructions

Concise guidance for AI-assisted development of this Command Palette extension.

## Project Structure

| Folder           | Purpose                                                              |
| ---------------- | -------------------------------------------------------------------- |
| `Pages/`         | Dock flyout cards and theme selection                                |
| `Devices/`       | Windows device readers, audio controls, and state models             |
| `Assets/`        | Icons and images (StoreLogo.png, etc.)                               |
| `Properties/`    | Launch settings and publish profiles                                 |
| Root `.cs` files | Extension entry point, COM server (Program.cs), and CommandsProvider |

## Key Conventions

- Extensions run **out-of-process** via COM server registration
- `Program.cs` hosts the COM server — do not modify the hosting pattern
- The `CommandProvider` subclass is the entry point for all commands
- Pages are **ICommand** implementations — they can be used anywhere commands are used
- Each control has its own Dock band and flyout
- Preserve package identity and Dock IDs during routine development so existing pins remain usable

## Build & Deploy

Follow the [developer guide](../../DEVELOPERS.md#build-and-register-locally) for the PowerShell build, verification, and registration commands. Use the [contributor smoke test](../../CONTRIBUTING.md) for Dock and device changes.

## Available Skills

This project includes Copilot skills for common workflows:

- **add-adaptive-card-form** — Create form-based UI with Adaptive Cards
- **add-extension-settings** — Add a settings page to your extension
- **add-dock-band** — Add persistent toolbar widgets
- **add-fallback-commands** — Add catch-all search commands
- **publish-extension** — Publish to Microsoft Store or WinGet

## Documentation

- [Creating an extension](https://learn.microsoft.com/windows/powertoys/command-palette/creating-an-extension)
- [Extension samples](https://learn.microsoft.com/windows/powertoys/command-palette/samples)
- [Extensibility overview](https://learn.microsoft.com/windows/powertoys/command-palette/extensibility-overview)

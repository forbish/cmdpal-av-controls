# Contributing

Run the checks in [the developer guide](DEVELOPERS.md#build-and-register-locally). For changes to device selection, Windows interop, icons, or the Dock provider, also smoke-test on a compatible PC.

- Pin Speaker, Microphone, and Camera individually. Check icon-only mode, the three flyouts, and per-device Settings cogs. Reload Command Palette and confirm the pins still open and update.
- Switch inputs and outputs from their flyouts. Confirm that Windows assigns both default roles for that direction to the selected device, and that volume, mute, and the Dock indicator follow it.
- If the machine has a microphone mute key or camera shutter, toggle each independently in both directions and confirm the pins update. Repeat the shutter check after disabling and re-enabling the camera in Windows Settings and after sleep when testing changes to monitoring.
- Verify camera activity with a preview and check the individual flyout row when disabling a camera in Windows Settings. With one camera present, verify that the Dock also shows **Disabled**.

Restore the starting devices, levels, mute, and camera states after the test. For a Command Palette SDK update, run the same checks in the supported host.

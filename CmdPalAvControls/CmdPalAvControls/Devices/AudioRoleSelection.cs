using System;
using static CmdPalAvControls.DeviceInventory;

namespace CmdPalAvControls;

internal static class AudioRoleSelection
{
    internal static AudioSelectionResult Select(string id,
        Func<WindowsInterop.EndpointRole, string?> read, Func<string, WindowsInterop.EndpointRole, bool> write,
        bool communicationsOnly = false)
    {
        const WindowsInterop.EndpointRole multimedia = WindowsInterop.EndpointRole.Multimedia;
        const WindowsInterop.EndpointRole communications = WindowsInterop.EndpointRole.Communications;
        var oldDefault = communicationsOnly ? null : read(multimedia);
        var oldCommunications = read(communications);
        // Null means the lookup failed. An empty ID is a confirmed unassigned role.
        if (oldCommunications == null || (!communicationsOnly && oldDefault == null))
        {
            return AudioSelectionResult.Failed;
        }

        bool attemptedDefault = !communicationsOnly && !SameId(id, oldDefault);
        bool defaultReady = !attemptedDefault || TryWrite(id, multimedia);
        // A headset connection or another app can move the calls role during the first write.
        var currentCommunications = attemptedDefault && defaultReady ? read(communications) : oldCommunications;
        bool attemptCommunications = defaultReady && !SameId(id, oldCommunications) &&
            SameId(oldCommunications, currentCommunications);

        if (defaultReady && (!attemptCommunications || TryWrite(id, communications)) &&
            (communicationsOnly || SameId(id, read(multimedia))) && SameId(id, read(communications)))
        {
            return AudioSelectionResult.Selected;
        }

        bool restoredCommunications = !attemptCommunications || Restore(oldCommunications, communications);
        bool restoredDefault = !attemptedDefault || Restore(oldDefault, multimedia);
        return restoredCommunications && restoredDefault ? AudioSelectionResult.Failed : AudioSelectionResult.Partial;

        bool Restore(string? original, WindowsInterop.EndpointRole role)
        {
            var current = read(role);
            // Avoid overwriting another app's intervening selection.
            if (!string.IsNullOrEmpty(original) && SameId(id, current))
            {
                _ = TryWrite(original, role);
                current = read(role);
            }

            return current != null && string.Equals(original, current, StringComparison.OrdinalIgnoreCase);
        }

        bool TryWrite(string device, WindowsInterop.EndpointRole role)
        {
            try
            {
                return write(device, role);
            }
            catch (Exception ex) when (IsDeviceError(ex))
            {
                return false;
            }
        }
    }
}

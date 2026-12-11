using System;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;

namespace CmdPalAvControls;

// A single refresh loop owns each inventory.
internal sealed class DeviceInventory
{
    internal const string InstanceIdProperty = "System.Devices.DeviceInstanceId";

    private DeviceInformationCollection? _devices;

    internal async Task<DeviceInformationCollection?> ReadAsync(
        Func<Task<DeviceInformationCollection?>> enumerate, bool force)
    {
        if (force || _devices == null)
        {
            try
            {
                _devices = await enumerate().ConfigureAwait(false);
            }
            catch (Exception ex) when (IsDeviceError(ex))
            {
                // Leave the cache empty so the next normal read enumerates again.
                _devices = null;
            }
        }

        return _devices;
    }

    internal static bool SameId(string id, string? other) => id.Equals(other, StringComparison.OrdinalIgnoreCase);

    internal static DeviceInformation? SingleMatch(DeviceInformationCollection? devices, Func<DeviceInformation, bool> match)
    {
        if (devices == null)
        {
            return null;
        }

        DeviceInformation? result = null;
        foreach (var device in devices)
        {
            if (!device.IsEnabled || !match(device))
            {
                continue;
            }

            if (result != null)
            {
                return null;
            }

            result = device;
        }

        return result;
    }

    internal static bool IsDeviceError(Exception ex) =>
        ex is System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException;
}

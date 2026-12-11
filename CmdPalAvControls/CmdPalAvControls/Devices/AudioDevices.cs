using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using static CmdPalAvControls.DeviceInventory;

namespace CmdPalAvControls;

internal sealed class AudioDevices
{
    private static readonly Lock AudioChangeLock = new();
    private readonly DeviceInventory _capture = new();
    private readonly DeviceInventory _render = new();

    internal async Task<(AudioReading Selected, AudioDeviceEntry[] Devices)>
        ReadAsync(bool input, bool refreshInventory, CancellationToken cancellationToken)
    {
        try
        {
            var selectedId = DefaultAudioId(input);
            var devices = await (input ? _capture : _render).ReadAsync(
                () => FindAudioDevicesAsync(input, cancellationToken), refreshInventory).ConfigureAwait(false);
            var selected = ReadAudioAsync(selectedId, includeVolume: true, cancellationToken,
                SingleMatch(devices, device => SameId(device.Id, selectedId)));
            var entries = devices?.Where(device => device.IsEnabled)
                .Select(device => new AudioDeviceEntry(device.Name, device.Id, SameId(device.Id, selectedId)))
                .OrderBy(device => device.InterfaceId, StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [];
            return (await selected.ConfigureAwait(false), entries);
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return (default, []);
        }
    }

    private static async Task<DeviceInformationCollection?> FindAudioDevicesAsync(
        bool input, CancellationToken cancellationToken)
    {
        var selector = input ? MediaDevice.GetAudioCaptureSelector() : MediaDevice.GetAudioRenderSelector();
        return await DeviceInformation.FindAllAsync(selector, [InstanceIdProperty])
            .AsTask(cancellationToken).ConfigureAwait(false);
    }

    internal static bool TrySetMute(bool input, AudioReading device, bool mute) =>
        device.CanMute && TryChangeAudio(input, device, endpoint => WindowsInterop.SetMute(endpoint, mute));

    internal static bool TryStepVolume(bool input, AudioReading device, int points) =>
        device.CanSetVolume && TryChangeAudio(input, device, endpoint => WindowsInterop.StepVolume(endpoint, points));

    internal static AudioSelectionResult TrySelectAudio(bool input, string id)
    {
        try
        {
            var devices = FindAudioDevicesAsync(input, default).GetAwaiter().GetResult();
            string? ResolveEndpoint(string deviceId) =>
                EndpointId(SingleMatch(devices, candidate => SameId(candidate.Id, deviceId)));
            if (ResolveEndpoint(id) is not { } target)
            {
                return AudioSelectionResult.Failed;
            }

            lock (AudioChangeLock)
            {
                return SelectAudioRoles(id,
                    role => DefaultAudioId(input, role == WindowsInterop.EndpointRole.Communications
                        ? AudioDeviceRole.Communications : AudioDeviceRole.Default),
                    (deviceId, role) => (SameId(deviceId, id) ? target : ResolveEndpoint(deviceId)) is { } endpoint &&
                        WindowsInterop.SetDefaultAudio(endpoint, role));
            }
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return AudioSelectionResult.Failed;
        }
    }

    internal static AudioSelectionResult SelectAudioRoles(string id,
        Func<WindowsInterop.EndpointRole, string?> read, Func<string, WindowsInterop.EndpointRole, bool> write)
    {
        const WindowsInterop.EndpointRole multimedia = WindowsInterop.EndpointRole.Multimedia;
        const WindowsInterop.EndpointRole communications = WindowsInterop.EndpointRole.Communications;
        var oldDefault = read(multimedia);
        var oldCommunications = read(communications);
        bool attemptedDefault = !SameId(id, oldDefault);
        bool defaultReady = !attemptedDefault || TryWrite(id, multimedia);
        bool attemptCommunications = defaultReady && !SameId(id, oldCommunications);

        if (defaultReady && (!attemptCommunications || TryWrite(id, communications)) &&
            SameId(id, read(multimedia)) && SameId(id, read(communications)))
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
            if (original != null && SameId(id, current))
            {
                _ = TryWrite(original, role);
                current = read(role);
            }

            return string.Equals(original, current, StringComparison.OrdinalIgnoreCase);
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

    private static bool TryChangeAudio(bool input, AudioReading device, Func<string, bool> change)
    {
        try
        {
            // Keep the default check and endpoint write together with other flyout actions.
            lock (AudioChangeLock)
            {
                return device.EndpointId is { } endpoint && device.IsCurrent(DefaultAudioId(input)) &&
                    change(endpoint);
            }
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return false;
        }
    }

    internal static string? DefaultAudioId(bool input, AudioDeviceRole role = AudioDeviceRole.Default)
    {
        try
        {
            return input ? MediaDevice.GetDefaultAudioCaptureId(role) : MediaDevice.GetDefaultAudioRenderId(role);
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return null;
        }
    }

    internal static async Task<AudioReading> ReadAudioAsync(string? id, bool includeVolume,
        CancellationToken cancellationToken, DeviceInformation? device = null)
    {
        if (string.IsNullOrEmpty(id))
        {
            return default;
        }

        try
        {
            var endpointId = EndpointId(device);
            if (endpointId == null)
            {
                device = await DeviceInformation.CreateFromIdAsync(id, [InstanceIdProperty])
                    .AsTask(cancellationToken).ConfigureAwait(false);
                endpointId = EndpointId(device);
            }

            if (device is not { IsEnabled: true })
            {
                return default;
            }

            var audio = endpointId == null ? default : WindowsInterop.ReadAudio(endpointId, includeVolume);
            return new(AvDeviceSnapshot.FromFlag(audio.Muted), device.Name, id, endpointId, audio.Percent);
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return default;
        }
    }

    private static string? EndpointId(DeviceInformation? device)
    {
        const string prefix = @"SWD\MMDEVAPI\";
        return device != null && device.Properties.TryGetValue(InstanceIdProperty, out var instance) &&
            instance is string id && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? id[prefix.Length..] : null;
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using static CmdPalAvControls.DeviceInventory;

namespace CmdPalAvControls;

internal sealed class AudioDevices(bool input)
{
    private static readonly Lock AudioChangeLock = new();
    private readonly DeviceInventory _inventory = new();
    private int _retryCount;
    internal long NextRetry { get; private set; } = long.MaxValue;

    internal async Task<AudioSnapshot> ReadAsync(AudioSnapshot previous, bool refreshInventory, CancellationToken cancellationToken)
    {
        try
        {
            var devices = await _inventory.ReadAsync(
                () => FindAudioDevicesAsync(input, cancellationToken), refreshInventory).ConfigureAwait(false);
            var selectedId = DefaultAudioId(input);
            var communicationsId = DefaultAudioId(input, AudioDeviceRole.Communications);
            var selected = ReadAudioAsync(selectedId, cancellationToken,
                SingleMatch(devices, device => SameId(device.Id, selectedId)));
            var entries = devices?.Where(device => device.IsEnabled)
                .Select(device => new AudioDeviceEntry(device.Name, device.Id, SameId(device.Id, selectedId), SameId(device.Id, communicationsId)))
                .OrderBy(device => device.InterfaceId, StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [];
            bool shared = selectedId != null && SameId(selectedId, communicationsId);
            AudioReading? communications = !string.IsNullOrEmpty(communicationsId) && !shared
                ? await ReadAudioAsync(communicationsId, cancellationToken,
                    SingleMatch(devices, device => SameId(device.Id, communicationsId))).ConfigureAwait(false) : null;
            var primary = await selected.ConfigureAwait(false);
            // A failed lookup must not redirect the mic pin to the ordinary input.
            if (communicationsId == null)
            {
                communications = new AudioReading();
            }

            var snapshot = CreateSnapshot(primary, entries, communications, shared);
            return CompleteRead(previous, snapshot, devices != null, selectedId, Environment.TickCount64);
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return OnReadFailure(previous, Environment.TickCount64);
        }
    }

    internal AudioSnapshot CompleteRead(AudioSnapshot previous, AudioSnapshot snapshot,
        bool inventoryAvailable, string? selectedId, long now)
    {
        // Windows can still resolve both defaults when enumeration failed.
        if (!inventoryAvailable || selectedId == null || (selectedId.Length > 0 && !snapshot.Default.IsReadable) ||
            snapshot.Communications is { IsReadable: false })
        {
            return OnReadFailure(previous, now, snapshot);
        }

        _retryCount = 0;
        NextRetry = long.MaxValue;
        return snapshot;
    }

    internal AudioSnapshot OnReadFailure(AudioSnapshot previous, long now, AudioSnapshot partial = default)
    {
        // Unrelated callbacks must neither consume nor postpone a scheduled retry.
        if (NextRetry == long.MaxValue || now >= NextRetry)
        {
            NextRetry = _retryCount switch
            {
                0 => now + 250,
                1 => now + 1000,
                _ => long.MaxValue,
            };
            _retryCount = Math.Min(_retryCount + 1, 2);
        }

        if (NextRetry == long.MaxValue || previous == default)
        {
            return partial;
        }

        // Keep the confirmed role mapping, but accept fresh readings for its endpoints.
        return previous with
        {
            Default = Refresh(previous.Default),
            Communications = previous.Communications is { } calls ? Refresh(calls) : null,
        };

        AudioReading Refresh(AudioReading last)
        {
            if (Usable(partial.Default))
            {
                return partial.Default;
            }

            return partial.Communications is { } other && Usable(other) ? other : last;

            bool Usable(AudioReading candidate) =>
                candidate.IsReadable && candidate.IsCurrent(last.InterfaceId);
        }
    }

    internal static AudioSnapshot CreateSnapshot(AudioReading selected, AudioDeviceEntry[] entries,
        AudioReading? communications, bool shared)
    {
        // A role can resolve by ID before enumeration catches up after a device change.
        Include(selected, true, shared);
        if (communications is { } other)
        {
            Include(other, false, true);
        }

        return new(selected, entries, communications);

        void Include(AudioReading reading, bool primary, bool comms)
        {
            if (reading is { InterfaceId: { } id, Name: { } name } &&
                !Array.Exists(entries, entry => SameId(entry.InterfaceId, id)))
            {
                entries = [.. entries, new(name, id, primary, comms)];
            }
        }
    }

    private static async Task<DeviceInformationCollection?> FindAudioDevicesAsync(
        bool input, CancellationToken cancellationToken)
    {
        var selector = input ? MediaDevice.GetAudioCaptureSelector() : MediaDevice.GetAudioRenderSelector();
        return await DeviceInformation.FindAllAsync(selector, [InstanceIdProperty])
            .AsTask(cancellationToken).ConfigureAwait(false);
    }

    internal static bool TrySetMute(bool input, AudioReading device, bool mute, AudioDeviceRole role) =>
        device.CanMute && TryChangeAudio(device, role, r => DefaultAudioId(input, r), endpoint => WindowsInterop.SetMute(endpoint, mute));

    internal static bool TryStepVolume(bool input, AudioReading device, int points, AudioDeviceRole role) =>
        device.CanSetVolume && TryChangeAudio(device, role, r => DefaultAudioId(input, r), endpoint => WindowsInterop.StepVolume(endpoint, points));

    internal static AudioSelectionResult TrySelectAudio(bool input, string id, bool communicationsOnly = false)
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
                return AudioRoleSelection.Select(id,
                    role => DefaultAudioId(input, role == WindowsInterop.EndpointRole.Communications
                        ? AudioDeviceRole.Communications : AudioDeviceRole.Default),
                    (deviceId, role) => (SameId(deviceId, id) ? target : ResolveEndpoint(deviceId)) is { } endpoint &&
                        WindowsInterop.SetDefaultAudio(endpoint, role), communicationsOnly);
            }
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return AudioSelectionResult.Failed;
        }
    }

    internal static bool TryChangeAudio(AudioReading device, AudioDeviceRole role,
        Func<AudioDeviceRole, string?> resolve, Func<string, bool> change)
    {
        try
        {
            // Keep the default check and endpoint write together with other flyout actions.
            lock (AudioChangeLock)
            {
                return device.EndpointId is { } endpoint && device.IsCurrent(resolve(role)) &&
                    change(endpoint);
            }
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return false;
        }
    }

    private static string? DefaultAudioId(bool input, AudioDeviceRole role = AudioDeviceRole.Default)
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

    internal static async Task<AudioReading> ReadAudioAsync(string? id,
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

            var audio = endpointId == null ? default : WindowsInterop.ReadAudio(endpointId);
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

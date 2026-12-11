using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

using static CmdPalAvControls.DeviceInventory;

namespace CmdPalAvControls;

internal sealed class CameraDevices(Action<bool?, bool?>? reportCameraFlags,
    Func<string, bool?>? isCameraStreaming,
    WindowsInterop.CameraShutterMonitor? shutter)
{
    private const string SensorCameraFilter = """
        System.Devices.InterfaceClassGuid:="{24E552D7-6523-47F7-A647-D3465BF1F5CA}" AND System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True
        """;
    private const string ModuleColor = "VID_3277&PID_0059&MI_00";
    private const string ModuleInfrared = "VID_3277&PID_0059&MI_02";
    internal const string CameraDeviceFilter = """
        System.Devices.ClassGuid:="{CA3E7AB9-B4C3-4AE6-8251-579EF933890F}" AND System.Devices.Present:=System.StructuredQueryType.Boolean#True
        """;
    internal const string ProblemCodeProperty = "{4340A6C5-93FA-4706-972C-7B648008A5A7} 3";

    private readonly DeviceInventory _video = new();
    private readonly DeviceInventory _infrared = new();
    private readonly DeviceInventory _cameraDevices = new();
    private readonly CameraInterfaceRecovery _interfaceRecovery = new();
    private CameraEntry[] _disabledCameras = [];
    private long _nextCameraRecovery;
    private bool? _lastColorFlag;
    private long _confirmShutterUntil;

    internal bool ShutterSettling => Environment.TickCount64 < _confirmShutterUntil;

    internal static string? PairedColorPath(CameraEntry[]? cameras) => cameras == null ? null :
        Array.Find(cameras, static camera => camera.IsPairedColorInterface && !camera.IsDisabled).InterfaceId;

    internal bool ShutterChanged(CameraEntry[]? cameras)
    {
        if (PairedColorPath(cameras) is not { } colorPath)
        {
            return false;
        }

        if (ShutterSettling)
        {
            return true;
        }

        // Re-read both interfaces before publishing a changed shutter state.
        if (ReadColorFlag(colorPath) == _lastColorFlag)
        {
            return false;
        }

        _confirmShutterUntil = Environment.TickCount64 + 1000;
        return true;
    }

    internal async Task<(CameraEntry[] Cameras, bool Incomplete)> ReadAsync(
        bool refreshInventory, CancellationToken cancellationToken)
    {
        try
        {
            var now = Environment.TickCount64;
            bool retryPending = _interfaceRecovery.TakeRetry(now);
            var cameraDevices = await _cameraDevices.ReadAsync(() => CameraDevicesAsync(cancellationToken),
                refreshInventory || retryPending).ConfigureAwait(false);
            var statuses = cameraDevices?.Where(device => !IsUsbFunction(device.Id, ModuleInfrared))
                .Select(device => (device.Name, device.Id, WindowsInterop.IsDeviceDisabled(device.Id)));
            var (disabledCameras, reenabled, disabledChanged, statusIncomplete) = UpdateDisabledCameras(statuses);
            if (cameraDevices != null)
            {
                _interfaceRecovery.Track(reenabled, id => cameraDevices.Any(device => SameId(device.Id, id)) &&
                    !IsDisabled(id), now);
            }
            bool captureRefreshed = refreshInventory || disabledChanged || retryPending;
            var (cameras, color, colorFlag, infraredFlag) = await ReadInterfacesAsync(captureRefreshed)
                .ConfigureAwait(false);

            // A driver can replace a link before it delivers the inventory notification.
            if (!captureRefreshed && color != null && (colorFlag == null || infraredFlag == null) &&
                reenabled.Length == 0 && Environment.TickCount64 >= _nextCameraRecovery)
            {
                _nextCameraRecovery = Environment.TickCount64 + 5000;
                (cameras, color, colorFlag, infraredFlag) =
                    await ReadInterfacesAsync(force: true).ConfigureAwait(false);
            }

            // The device can be enabled before its capture interface and privacy property are ready.
            for (int retry = 0; retry < 4 && reenabled.Length > 0; retry++)
            {
                bool missingInterface = reenabled.Any(id => !HasCaptureInterface(id));
                bool onboardSettling = reenabled.Any(id => IsUsbFunction(id, ModuleColor)) &&
                    AvDeviceSnapshot.CameraPair(colorFlag, infraredFlag) == DeviceState.Unknown;
                if (!missingInterface && !onboardSettling)
                {
                    break;
                }

                await Task.Delay(50 * (retry + 1), cancellationToken).ConfigureAwait(false);
                (cameras, color, colorFlag, infraredFlag) =
                    await ReadInterfacesAsync(force: true).ConfigureAwait(false);
            }

            _interfaceRecovery.ConfirmVisible(HasCaptureInterface);

            if (colorFlag.HasValue && colorFlag == infraredFlag)
            {
                _confirmShutterUntil = 0;
            }
            else if (_lastColorFlag != colorFlag)
            {
                _confirmShutterUntil = Environment.TickCount64 + 1000;
            }

            _lastColorFlag = colorFlag;

            reportCameraFlags?.Invoke(colorFlag, infraredFlag);
            var onboardState = AvDeviceSnapshot.CameraPair(colorFlag, infraredFlag);
            var entries = (cameras?.AsEnumerable() ?? []).Where(camera => camera.IsEnabled && !IsDisabled(CaptureDeviceId(camera)))
                .Select(camera =>
                {
                    var onboard = SameId(camera.Id, color?.Id);
                    return new CameraEntry(camera.Name, camera.Id,
                        onboard ? onboardState : AvDeviceSnapshot.FromFlag(WindowsInterop.ReadCamera(camera.Id, out _)), onboard,
                        isCameraStreaming?.Invoke(camera.Id));
                })
                .Concat(disabledCameras)
                .OrderBy(camera => camera.InterfaceId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return (entries, statusIncomplete || cameras == null);

            bool IsDisabled(string? id) => disabledCameras.Any(camera => SameId(camera.InterfaceId, id));

            bool HasCaptureInterface(string id) => cameras?.Any(camera =>
                camera.IsEnabled && SameId(id, CaptureDeviceId(camera))) == true;

            async Task<(DeviceInformationCollection? Cameras, DeviceInformation? Color, bool? ColorFlag,
                bool? InfraredFlag)> ReadInterfacesAsync(bool force)
            {
                var capture = await _video.ReadAsync(async () => await DeviceInformation.FindAllAsync(
                    MediaDevice.GetVideoCaptureSelector(), [InstanceIdProperty]).AsTask(cancellationToken).ConfigureAwait(false),
                    force).ConfigureAwait(false);
                var colorDevice = SingleMatch(capture, static camera => IsUsbFunction(camera.Id, ModuleColor));
                if (colorDevice == null)
                {
                    return (capture, null, null, null);
                }

                var sensors = await _infrared.ReadAsync(() => CameraInterfacesAsync(cancellationToken),
                    force).ConfigureAwait(false);
                var colorInstance = CaptureDeviceId(colorDevice);
                var infraredDevice = SingleMatch(sensors, camera => IsUsbFunction(camera.Id, ModuleInfrared) &&
                    WindowsInterop.HaveSameDeviceParent(colorInstance, CaptureDeviceId(camera)));
                return (capture, colorDevice, ReadColorFlag(colorDevice.Id),
                    infraredDevice == null ? null : WindowsInterop.ReadCamera(infraredDevice.Id, out _));
            }
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return (_disabledCameras, true);
        }
    }

    internal (CameraEntry[] Cameras, string[] Reenabled, bool Changed, bool Incomplete) UpdateDisabledCameras(
        IEnumerable<(string Name, string Id, bool? Disabled)>? devices)
    {
        if (devices == null)
        {
            return (_disabledCameras, [], false, true);
        }

        var previous = _disabledCameras;
        List<CameraEntry> disabled = [];
        List<string> reenabled = [];
        bool incomplete = false;
        foreach (var (name, id, isDisabled) in devices.OrderBy(device => device.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (isDisabled == true)
            {
                disabled.Add(new CameraEntry(name, id, DeviceState.Unknown, false, IsDisabled: true));
                continue;
            }

            var known = Array.Find(previous, camera => SameId(camera.InterfaceId, id));
            if (isDisabled == null)
            {
                incomplete = true;
                if (known.IsDisabled)
                {
                    disabled.Add(known);
                }
            }
            else if (known.IsDisabled)
            {
                reenabled.Add(id);
            }
        }

        var current = disabled.ToArray();
        _disabledCameras = current;
        return (current, reenabled.ToArray(), !previous.AsSpan().SequenceEqual(current), incomplete);
    }

    private bool? ReadColorFlag(string path) =>
        shutter == null ? WindowsInterop.ReadCamera(path, out _) : shutter.ReadColor(path);

    private static string? CaptureDeviceId(DeviceInformation camera) =>
        camera.Properties.TryGetValue(InstanceIdProperty, out var parent) ? parent as string : null;

    private static async Task<DeviceInformationCollection?> CameraDevicesAsync(CancellationToken cancellationToken) =>
        await DeviceInformation.FindAllAsync(CameraDeviceFilter, [], DeviceInformationKind.Device)
            .AsTask(cancellationToken).ConfigureAwait(false);

    private static async Task<DeviceInformationCollection?> CameraInterfacesAsync(CancellationToken cancellationToken) =>
        await DeviceInformation.FindAllAsync(SensorCameraFilter, [InstanceIdProperty])
            .AsTask(cancellationToken).ConfigureAwait(false);

    internal static bool IsUsbFunction(string id, string hardwareId) =>
        id.Contains(@"USB\" + hardwareId + "\\", StringComparison.OrdinalIgnoreCase) ||
        id.Contains("USB#" + hardwareId + "#", StringComparison.OrdinalIgnoreCase);

    internal CameraEntry[] RefreshActivity(CameraEntry[] entries)
    {
        var updated = entries.Select(entry => entry.IsDisabled ? entry
            : entry with { Streaming = isCameraStreaming?.Invoke(entry.InterfaceId) }).ToArray();
        return entries.AsSpan().SequenceEqual(updated) ? entries : updated;
    }
}

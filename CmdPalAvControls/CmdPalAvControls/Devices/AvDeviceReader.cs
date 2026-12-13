using System;
using System.Threading;
using System.Threading.Tasks;

namespace CmdPalAvControls;

internal sealed class AvDeviceReader(Action<bool?, bool?>? reportCameraFlags = null,
    Func<string, bool?>? isCameraStreaming = null,
    WindowsInterop.CameraShutterMonitor? shutter = null)
{
    private readonly CameraDevices _camera = new(reportCameraFlags, isCameraStreaming, shutter);
    private readonly AudioDevices _audio = new();

    internal bool ShutterSettling => _camera.ShutterSettling;

    internal long NextCameraRetry => _camera.NextCameraRetry;

    internal Task<AvDeviceSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        ReadAsync(default, DeviceChange.All, cancellationToken);

    internal async Task<AvDeviceSnapshot> ReadAsync(AvDeviceSnapshot previous, DeviceChange changes, CancellationToken cancellationToken)
    {
        bool readCamera = (changes & (DeviceChange.Camera | DeviceChange.CameraInventory | DeviceChange.ShutterEvent)) != 0 ||
            ((changes & DeviceChange.ShutterFallback) != 0 && _camera.ShutterChanged(previous.Cameras));
        var camera = readCamera
            ? _camera.ReadAsync((changes & DeviceChange.CameraInventory) != 0, cancellationToken) : null;
        var mic = (changes & (DeviceChange.Input | DeviceChange.InputInventory)) != 0
            ? _audio.ReadAsync(input: true, (changes & DeviceChange.InputInventory) != 0, cancellationToken) : null;
        var output = (changes & (DeviceChange.Output | DeviceChange.OutputInventory)) != 0
            ? _audio.ReadAsync(input: false, (changes & DeviceChange.OutputInventory) != 0, cancellationToken) : null;

        var (cameras, cameraInventoryIncomplete) = camera != null ? await camera.ConfigureAwait(false)
            : (previous.Cameras, previous.CameraInventoryIncomplete);
        if (camera == null && (changes & DeviceChange.CameraActivity) != 0 && cameras != null)
        {
            cameras = _camera.RefreshActivity(cameras);
        }

        var (input, inputs) = mic != null ? await mic.ConfigureAwait(false) : (previous.Input, previous.Inputs);
        var (speaker, outputs) = output != null ? await output.ConfigureAwait(false) : (previous.Output, previous.Outputs);
        return new(input, speaker, inputs, outputs, cameras, cameraInventoryIncomplete);
    }
}

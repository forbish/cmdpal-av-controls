// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System.Linq;

namespace CmdPalAvControls;

internal static class DockStatus
{
    internal enum CameraDisplayState { Disabled, Off, Unknown, Inactive, Active }

    internal static CameraDisplayState CameraStatus(CameraEntry camera) => camera.IsDisabled
        ? CameraDisplayState.Disabled
        : (camera.State, camera.Streaming) switch
        {
            (DeviceState.Blocked, _) => CameraDisplayState.Off,
            (_, true) => CameraDisplayState.Active,
            (DeviceState.Clear, _) or (DeviceState.Unknown, false) => CameraDisplayState.Inactive,
            _ => CameraDisplayState.Unknown,
        };

    internal static string VolumeTitle(int? percent) => percent is int value ? $"{value}%" : "Unknown";

    internal static string SpeakerAsset(AudioReading reading) => (reading.State, reading.Percent) switch
    {
        (DeviceState.Clear, 0) => "SpeakerZero",
        (DeviceState.Clear, > 0 and < 50) => "SpeakerLow",
        (DeviceState.Blocked, 0) => "SpeakerBlockedZero",
        (DeviceState.Blocked, > 0 and < 50) => "SpeakerBlockedLow",
        _ => $"Speaker{reading.State}",
    };

    internal static CameraDisplayState HighestCameraState(AvDeviceSnapshot snapshot)
    {
        var state = (snapshot.Cameras ?? []).Select(CameraStatus).DefaultIfEmpty(CameraDisplayState.Unknown).Max();
        return snapshot.CameraInventoryIncomplete && state != CameraDisplayState.Active ? CameraDisplayState.Unknown : state;
    }

    internal static string CameraAsset(CameraDisplayState state) => state switch
    {
        CameraDisplayState.Off or CameraDisplayState.Disabled => "CameraBlocked",
        CameraDisplayState.Unknown => "CameraUnknown",
        _ => "CameraClear",
    };

}

namespace CmdPalAvControls;

internal enum DeviceState
{
    Unknown,
    Clear,
    Blocked,
}

internal enum AudioSelectionResult { Selected, Failed, Partial }

internal readonly record struct AudioReading(
    DeviceState State, string? Name, string? InterfaceId = null, string? EndpointId = null, int? Percent = null)
{
    private bool HasEndpoint => InterfaceId != null && EndpointId != null;
    internal bool CanMute => HasEndpoint && State != DeviceState.Unknown;
    internal bool CanSetVolume => HasEndpoint && Percent.HasValue;
    internal bool IsReadable => CanMute || CanSetVolume;

    internal bool IsCurrent(string? interfaceId) =>
        HasEndpoint && string.Equals(InterfaceId, interfaceId, System.StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct AudioSnapshot(
    AudioReading Default, AudioDeviceEntry[]? Devices = null, AudioReading? Communications = null)
{
    internal bool SameEndpoints(AudioSnapshot other) =>
        string.Equals(Default.EndpointId, other.Default.EndpointId, System.StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Communications?.EndpointId, other.Communications?.EndpointId, System.StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct AvDeviceSnapshot(
    AudioSnapshot Input = default, AudioSnapshot Output = default,
    CameraEntry[]? Cameras = null, bool CameraInventoryIncomplete = false)
{
    internal static DeviceState FromFlag(bool? flag) => flag switch
    {
        true => DeviceState.Blocked,
        false => DeviceState.Clear,
        null => DeviceState.Unknown,
    };

    internal static DeviceState CameraPair(bool? color, bool? infrared) => (color, infrared) switch
    {
        (false, _) or (_, false) => DeviceState.Clear,
        (true, true) => DeviceState.Blocked,
        _ => DeviceState.Unknown,
    };
}

internal readonly record struct AudioDeviceEntry(string Name, string InterfaceId, bool IsDefault, bool IsCommunications = false);

internal readonly record struct CameraEntry(string Name, string InterfaceId, DeviceState State, bool IsPairedColorInterface, bool? Streaming = null, bool IsDisabled = false);

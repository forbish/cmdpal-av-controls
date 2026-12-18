using System.Text.Json;
using CmdPalAvControls;
using Microsoft.CommandPalette.Extensions;

internal static partial class Checks
{
    private static void CheckStatusMappings(CmdPalAvControlsCommandsProvider provider, AvDeviceSnapshot sample,
        IListPage speakerPin, IListPage cameraPin, IContentPage camera)
    {
        foreach (var (state, percent, asset) in new (DeviceState, int?, string)[]
        {
            (DeviceState.Clear, 0, "SpeakerZero"),
            (DeviceState.Clear, 1, "SpeakerLow"),
            (DeviceState.Clear, 49, "SpeakerLow"),
            (DeviceState.Clear, 50, "SpeakerClear"),
            (DeviceState.Clear, 100, "SpeakerClear"),
            (DeviceState.Clear, null, "SpeakerClear"),
            (DeviceState.Blocked, 0, "SpeakerBlockedZero"),
            (DeviceState.Blocked, 1, "SpeakerBlockedLow"),
            (DeviceState.Blocked, 49, "SpeakerBlockedLow"),
            (DeviceState.Blocked, 50, "SpeakerBlocked"),
            (DeviceState.Blocked, 100, "SpeakerBlocked"),
            (DeviceState.Blocked, null, "SpeakerBlocked"),
            (DeviceState.Unknown, null, "SpeakerUnknown"),
        })
        {
            provider.Apply(sample with { Output = sample.Output with { Default = sample.Output.Default with { State = state, Percent = percent } } });
            var icon = speakerPin.GetItems()[0].Icon;
            Check(icon?.Light.Icon.Contains(asset + ".Light.svg") == true &&
                icon.Dark.Icon.Contains(asset + ".Dark.svg"), $"Speaker icon for {state} at {percent}%");
            Check(speakerPin.GetItems()[0].Title == (percent is int level ? $"{level}%" : "Unknown"),
                "The audio label shows volume even when muted");
        }

        foreach (var (onboard, external, activity, status, iconAsset) in new (DeviceState, DeviceState, bool?, string, string)[]
        {
            (DeviceState.Blocked, DeviceState.Clear, false, "Inactive", "CameraClear"),
            (DeviceState.Clear, DeviceState.Unknown, true, "Active", "CameraClear"),
            (DeviceState.Blocked, DeviceState.Unknown, true, "Active", "CameraClear"),
            (DeviceState.Blocked, DeviceState.Unknown, false, "Inactive", "CameraClear"),
            (DeviceState.Blocked, DeviceState.Blocked, true, "Off", "CameraBlocked"),
            (DeviceState.Blocked, DeviceState.Unknown, null, "Unknown", "CameraUnknown"),
        })
        {
            provider.Apply(sample with
            {
                Cameras = [sample.Cameras![0] with { State = onboard },
                    sample.Cameras[1] with { State = external, Streaming = activity }],
            });
            var dockCamera = cameraPin.GetItems()[0];
            Check(dockCamera.Title == status && dockCamera.Icon?.Light.Icon.Contains(iconAsset + ".Light.svg") == true,
                $"Camera Dock chooses {status} across both cameras");
        }

        foreach (var (state, activity, status) in new (DeviceState, bool?, string)[]
        {
            (DeviceState.Clear, true, "Active"),
            (DeviceState.Clear, false, "Inactive"),
            (DeviceState.Clear, null, "Inactive"),
            (DeviceState.Blocked, true, "Off"),
            (DeviceState.Unknown, false, "Inactive"),
            (DeviceState.Unknown, null, "Unknown"),
        })
        {
            var onboard = sample.Cameras![0] with { State = state, Streaming = activity };
            provider.Apply(sample with { Cameras = [onboard, sample.Cameras[1]] });
            using var card = JsonDocument.Parse(Card(camera));
            var row = card.RootElement.GetProperty("body")[1];
            Check(ReadLabel(RowLabels(row)[1]) == status, $"Camera flyout subtitle for {state} and {activity}");
            CheckSettings(row, "ms-settings:camera?cameraId=Onboard_ID");
        }
    }
}

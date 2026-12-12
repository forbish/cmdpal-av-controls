// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using static CmdPalAvControls.CmdPalAvControlsPage;
using static CmdPalAvControls.DockStatus;

namespace CmdPalAvControls;

internal static class DockFlyouts
{
    private const int VolumeStep = 2;
    private const string IconButtonWidth = "36px";
    private const string DeviceRowHeight = "40px";
    private const string TwoLineDeviceRowHeight = "48px";

    private static readonly StringComparer DeviceNameOrder = StringComparer.Create(
        CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    internal static void UpdateCameraPage(CmdPalAvControlsPage page, CameraEntry[]? cameras, bool inventoryIncomplete, bool dark)
    {
        List<object> body = [Heading("Device", "none")];
        if (cameras is not { Length: > 0 })
        {
            var message = inventoryIncomplete ? "Camera availability unknown" : "No monitored camera";
            body.Add(new { type = "TextBlock", text = message, wrap = true, size = "Large", weight = "Bolder" });
        }

        foreach (var camera in (cameras ?? []).OrderBy(device => device.Name, DeviceNameOrder)
            .ThenBy(device => device.InterfaceId, StringComparer.OrdinalIgnoreCase))
        {
            var url = camera.IsDisabled ? "ms-settings:camera" : "ms-settings:camera?cameraId=" + Uri.EscapeDataString(camera.InterfaceId);
            body.Add(DeviceRow(camera.Name, CameraStatus(camera).ToString(), IconImage("CameraRow", dark), url, dark));
        }

        page.SetCard(body);
    }

    internal static void UpdateAudioPage(CmdPalAvControlsPage page, AudioReading reading,
        AudioDeviceEntry[]? devices, AudioDeviceRows deviceRows, bool input, bool dark)
    {
        Dictionary<string, Func<ICommandResult>> actions = [];
        List<object> controls =
        [
            Column("66px",
            [
                new { type = "TextBlock", text = reading.Percent is int volume ? $"{volume}%" : "—",
                    size = "ExtraLarge", weight = "Bolder" },
            ], IconButtonWidth),
        ];
        if (reading.CanSetVolume)
        {
            AddVolumeControl(VolumeStep, "Volume up", "FlyoutAdd");
            AddVolumeControl(-VolumeStep, "Volume down", "FlyoutSubtract");
        }

        if (reading.CanMute)
        {
            var mute = reading.State == DeviceState.Clear;
            var id = $"mute:{reading.State}:{reading.InterfaceId}";
            actions.Add(id, () => ApplyAudioAction(AudioDevices.TrySetMute(input, reading, mute),
                "The selected device changed or its mute state could not be set."));
            var asset = input ? "MicBlocked" : SpeakerAsset(reading with { State = DeviceState.Blocked });
            var label = mute ? "Mute" : "Unmute";
            AddToolbarButton("Flyout" + asset, label, id, pressed: !mute);
        }

        List<object> body =
        [
            new
            {
                type = "Container",
                items = new object[]
                {
                    Heading("Volume", "none"),
                    new { type = "ColumnSet", spacing = "Small", columns = controls },
                    Heading("Device", "Default"),
                },
            },
        ];
        foreach (var (device, deviceName, deviceType) in deviceRows.Get(devices, reading))
        {
            var id = "audio:" + device.InterfaceId;
            bool canSelect = !string.IsNullOrEmpty(device.InterfaceId);
            if (canSelect)
            {
                actions.Add(id, () =>
                {
                    var result = AudioDevices.TrySelectAudio(input, device.InterfaceId);
                    return ApplyAudioAction(result == AudioSelectionResult.Selected, result == AudioSelectionResult.Partial
                        ? "Only part of the selection could be applied. Check your defaults in Windows Sound settings."
                        : "Could not select the device. Open Windows Sound settings to try again.");
                });
            }

            var url = canSelect ? "ms-settings:sound-properties?interfaceId=" + Uri.EscapeDataString(device.InterfaceId)
                : "ms-settings:sound";
            body.Add(DeviceRow(deviceType ?? deviceName, deviceType == null ? null : deviceName,
                IconImage(device.IsDefault ? "FlyoutSelected" : "FlyoutUnselected", dark,
                    device.IsDefault ? "Selected" : "Available"), url, dark,
                canSelect ? Submit(id, $"Select {device.Name}") : null));
        }

        page.SetCard(body, actions);

        ICommandResult ApplyAudioAction(bool succeeded, string failureMessage)
        {
            page.RequestRefresh();
            return succeeded ? CommandResult.KeepOpen() : CommandResult.ShowToast(failureMessage);
        }

        void AddVolumeControl(int points, string label, string asset)
        {
            var id = $"volume:{points}:{reading.InterfaceId}";
            actions.Add(id, () => ApplyAudioAction(AudioDevices.TryStepVolume(input, reading, points),
                "The selected device changed or its volume could not be set."));
            AddToolbarButton(asset, label, id);
        }

        void AddToolbarButton(string asset, string label, string id, bool pressed = false)
        {
            controls.Add(Column(controls.Count == 1 ? "8px" : "4px", [], spacing: "none"));
            controls.Add(IconButton(asset, dark, Submit(id, label), IconButtonWidth, pressed));
        }
    }

    private static object Heading(string text, string spacing) =>
        new { type = "TextBlock", text, spacing, size = "Medium", isSubtle = true, style = "heading" };

    internal sealed class AudioDeviceRows
    {
        private AudioDeviceEntry[] _inventory = [];
        private AudioDeviceEntry? _fallback;
        private bool _hasDefault;
        private (AudioDeviceEntry Device, string Name, string? Type)[] _ordered = [];

        internal (AudioDeviceEntry Device, string Name, string? Type)[] Get(AudioDeviceEntry[]? devices, AudioReading reading)
        {
            var inventory = devices ?? [];
            bool inventoryChanged = !_inventory.AsSpan().SequenceEqual(inventory);
            if (inventoryChanged)
            {
                _inventory = inventory;
                _hasDefault = Array.Exists(inventory, static device => device.IsDefault);
            }

            AudioDeviceEntry? fallback = !_hasDefault && reading.Name is { } name
                ? new AudioDeviceEntry(name, reading.InterfaceId ?? string.Empty, true) : null;
            if (inventoryChanged || _fallback != fallback)
            {
                _fallback = fallback;
                var entries = fallback is { } extra ? [.. inventory, extra] : inventory;
                var rows = entries.Select(device =>
                {
                    var label = AudioDeviceLabel(device.Name);
                    return (Device: device, Label: label, Unnumbered: WithoutInstancePrefix(label.Name));
                }).ToArray();
                var nameCounts = rows.CountBy(row => row.Unnumbered, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(StringComparer.OrdinalIgnoreCase);
                _ordered = rows
                    .Select(row => (row.Device, Name: nameCounts[row.Unnumbered] == 1 ? row.Unnumbered : row.Label.Name,
                        row.Label.Type))
                    .OrderBy(row => row.Name, DeviceNameOrder)
                    .ThenBy(row => row.Type, DeviceNameOrder)
                    .ThenBy(row => row.Device.InterfaceId, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }

            return _ordered;
        }
    }

    private static (string Name, string? Type) AudioDeviceLabel(string name)
    {
        if (!name.EndsWith(')'))
        {
            return (name, null);
        }

        // The final parenthesized group is the adapter name. Either name can contain parentheses.
        int depth = 0;
        for (int index = name.Length - 1; index > 1; index--)
        {
            if (name[index] == ')')
            {
                depth++;
            }
            else if (name[index] == '(' && --depth == 0)
            {
                if (name[index - 1] == ' ' && index < name.Length - 2)
                {
                    return (name[(index + 1)..^1], name[..(index - 1)]);
                }

                break;
            }
        }

        return (name, null);
    }

    private static string WithoutInstancePrefix(string name)
    {
        var end = name.IndexOf("- ", StringComparison.Ordinal);
        return end > 0 && end + 2 < name.Length && name.AsSpan(0, end).IndexOfAnyExceptInRange('0', '9') < 0
            ? name[(end + 2)..]
            : name;
    }

    // Unlike a Container selectAction, a Column selectAction does not add horizontal card padding.
    private static object IconButton(string asset, bool dark, object action, string height, bool pressed = false) =>
        Column(IconButtonWidth, [IconImage(asset, dark)], height, spacing: "none", selectAction: action,
            // The pressed artwork uses roughly twice the opacity of WinUI's hover fill.
            backgroundImage: pressed ? new { url = IconUrl("FlyoutMutePressed", dark) } : null);

    private static object DeviceRow(string name, string? subtitle, object icon, string settingsUrl, bool dark, object? action = null)
    {
        var height = subtitle == null ? DeviceRowHeight : TwoLineDeviceRowHeight;
        // FactSet uses display text that does not intercept the surrounding action's clicks.
        var labels = new
        {
            type = "FactSet",
            facts = subtitle == null
                ? new[] { new { title = "", value = name } }
                : new[] { new { title = "", value = name }, new { title = "", value = subtitle } },
        };
        object[] content =
        [
            Column("32px", [icon], height),
            Column("stretch", [labels], height),
        ];
        return new
        {
            type = "ColumnSet",
            minHeight = height,
            spacing = "Small",
            columns = new[]
            {
                // Keep the selection hitbox clear of the Settings button.
                Column("stretch", [new { type = "ColumnSet", columns = content }], height, selectAction: action),
                Column("12px", [], height, spacing: "none"),
                IconButton("FlyoutSettings", dark,
                    new { type = "Action.OpenUrl", title = "Settings", url = settingsUrl }, height),
            },
        };
    }
}

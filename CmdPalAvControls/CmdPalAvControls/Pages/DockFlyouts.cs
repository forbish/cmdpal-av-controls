// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static CmdPalAvControls.CmdPalAvControlsPage;
using static CmdPalAvControls.DockStatus;

namespace CmdPalAvControls;

internal static class DockFlyouts
{
    internal const string IconButtonWidth = "36px";
    private const string DeviceRowHeight = "64px";
    private const string RoleChoiceHeight = "40px";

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

    internal static object Heading(string text, string spacing) =>
        new { type = "TextBlock", text, spacing, size = "Medium", isSubtle = true, style = "heading" };

    internal sealed class AudioDeviceRows
    {
        private AudioDeviceEntry[] _inventory = [];
        private (AudioDeviceEntry Device, string Name, string? Type)[] _ordered = [];

        internal (AudioDeviceEntry Device, string Name, string? Type)[] Get(AudioDeviceEntry[]? devices)
        {
            var entries = devices ?? [];
            if (!_inventory.AsSpan().SequenceEqual(entries))
            {
                _inventory = entries;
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
    internal static object IconButton(string asset, bool dark, object action, string height, bool pressed = false) =>
        Column(IconButtonWidth, [IconImage(asset, dark)], height, spacing: "none", selectAction: action,
            // The pressed artwork uses roughly twice the opacity of WinUI's hover fill.
            backgroundImage: pressed ? new { url = IconUrl("FlyoutMutePressed", dark) } : null);

    internal static object DeviceRow(string name, string? subtitle, object icon, string? settingsUrl, bool dark, object? action = null,
        string? status = null)
    {
        // Keep a single action on the row. Nested text actions can prevent the entire card from rendering.
        var lines = new[] { name, subtitle, status }.OfType<string>();
        object[] labels = action != null
            ? [new
            {
                type = "FactSet",
                facts = lines.Select((text, index) => new
                {
                    title = "",
                    value = index == 0 && settingsUrl != null ? $"**{text}**" : text,
                }).ToArray(),
            }]
            : lines.Select((text, index) => new
            {
                type = "RichTextBlock",
                spacing = "none",
                inlines = new[]
                {
                    new
                    {
                        type = "TextRun",
                        text,
                        size = index == 0 ? "Default" : "Small",
                        weight = index == 0 ? "Bolder" : "Default",
                        isSubtle = index > 0,
                    },
                },
            }).ToArray();

        var height = settingsUrl == null ? RoleChoiceHeight : DeviceRowHeight;
        object[] content =
        [
            Column("32px", [icon], height),
            Column("stretch", labels, height),
        ];
        // Keep the full icon and label clickable, with an independent Settings action when present.
        var command = Column("stretch", [new { type = "ColumnSet", columns = content }], height, selectAction: action);
        object[] columns = settingsUrl == null ? [command] :
        [
            command,
            Column("12px", [], height, spacing: "none"),
            IconButton("FlyoutSettings", dark,
                new { type = "Action.OpenUrl", title = "Properties", url = settingsUrl }, height),
        ];
        return new { type = "ColumnSet", minHeight = height, spacing = "Small", columns };
    }
}

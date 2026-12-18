// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Threading;
using Windows.Media.Devices;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using static CmdPalAvControls.CmdPalAvControlsPage;
using static CmdPalAvControls.DockFlyouts;
using static CmdPalAvControls.DockStatus;

namespace CmdPalAvControls;

internal sealed class AudioFlyout
{
    private const int VolumeStep = 2;
    private readonly Lock _gate = new();
    private readonly AudioDeviceRows _rows = new();
    private AudioSnapshot _audio;
    private bool _dark;
    private string? _menuId;
    private string? _menuName;

    internal CmdPalAvControlsPage Page { get; }
    internal bool Input { get; }

    internal AudioFlyout(bool input, Action refresh, IconInfo icon)
    {
        Input = input;
        Page = new(input ? "CmdPalAvControls.mic" : "CmdPalAvControls.speaker",
            input ? "Microphone" : "Speaker", refresh, ResetMenu) { Icon = icon };
    }

    internal void Update(AudioSnapshot audio, bool dark)
    {
        lock (_gate)
        {
            _audio = audio;
            var themeChanged = _dark != dark;
            _dark = dark;
            Render(_menuId, themeChanged);
        }
    }

    private void ResetMenu()
    {
        lock (_gate)
        {
            if (_menuId != null)
            {
                Render(null);
            }
        }
    }

    private CommandResult Navigate(string? id)
    {
        lock (_gate)
        {
            Render(id);
        }

        return CommandResult.KeepOpen();
    }

    private void Render(string? id, bool themeChanged = false)
    {
        var entries = _rows.Get(_audio.Devices);
        if (id != null && Array.Find(entries, row => DeviceInventory.SameId(row.Device.InterfaceId, id)).Name is { } name)
        {
            if (themeChanged || _menuId != id || _menuName != name)
            {
                RenderMenu(id, name, _dark);
                (_menuId, _menuName) = (id, name);
            }

            return;
        }

        _menuId = _menuName = null;
        RenderDevices(entries);
    }

    private void RenderMenu(string menuId, string deviceName, bool dark)
    {
        Dictionary<string, Func<ICommandResult>> actions = [];
        const string back = "back";
        actions.Add(back, () => Navigate(null));
        List<object> menu =
        [
            new { type = "ColumnSet", columns = new[] { IconButton("FlyoutBack", dark, Submit(back, "Back"), IconButtonWidth) } },
            new { type = "TextBlock", text = deviceName, size = "Medium", weight = "Bolder", style = "heading", wrap = true },
        ];
        AddChoice("Set as default device", false);
        AddChoice("Set as default communications device", true);
        Page.SetAudioFooter(PropertiesUrl(menuId));
        Page.SetCard(menu, actions);

        void AddChoice(string label, bool communicationsOnly)
        {
            var id = $"set:{communicationsOnly}:{menuId}";
            actions.Add(id, () =>
            {
                var result = AudioDevices.TrySelectAudio(Input, menuId, communicationsOnly);
                if (result == AudioSelectionResult.Selected)
                {
                    Navigate(null);
                }

                return ApplyAudioAction(Page, result == AudioSelectionResult.Selected, result == AudioSelectionResult.Partial
                    ? "Could not verify both defaults. Check Windows Sound settings."
                    : "Could not set the default device. Check Windows Sound settings.");
            });
            var icon = communicationsOnly ? "FlyoutCommunications" : "FlyoutDefault";
            menu.Add(DeviceRow(label, null, IconImage(icon, dark, label), null, dark, Submit(id)));
        }
    }

    private void RenderDevices((AudioDeviceEntry Device, string Name, string? Type)[] entries)
    {
        Dictionary<string, Func<ICommandResult>> actions = [];
        Page.SetAudioFooter(null);
        var primary = VolumeControls(Page, _audio.Default, AudioDeviceRole.Default, Input, _dark, actions);
        object[] header = _audio.Communications is { } other
            ? [new { type = "ColumnSet", columns = new object[] {
                Section([Heading("Volume", "none"), primary]),
                Column("86px", [], spacing: "none"),
                Section([Heading("Communications Volume", "none"),
                    VolumeControls(Page, other, AudioDeviceRole.Communications, Input, _dark, actions)]) } },
                Heading("Device", "Default")]
            : [Heading("Volume", "none"), primary, Heading("Device", "Default")];
        List<object> body = [new { type = "Container", items = header }];
        foreach (var (entry, name, type) in entries)
        {
            var id = "audio:" + entry.InterfaceId;
            actions.Add(id, () => Navigate(entry.InterfaceId));
            var icon = entry.IsDefault ? "FlyoutSelected" : "FlyoutUnselected";
            var status = entry.IsDefault ? "Default device" : entry.IsCommunications ? "Default communications device" : null;
            var role = entry.IsDefault && entry.IsCommunications
                ? "Default device and default communications device" : status ?? "Available";
            var url = PropertiesUrl(entry.InterfaceId);
            body.Add(DeviceRow(type ?? name, type == null ? null : name, IconImage(icon, _dark, $"{entry.Name} · {role}"), url, _dark,
                Submit(id), status));
        }

        Page.SetCard(body, actions);

        static object Section(object[] items) =>
            new { type = "Column", width = "auto", spacing = "none", verticalContentAlignment = "Bottom", items };
    }

    private static string PropertiesUrl(string interfaceId) =>
        "ms-settings:sound-properties?interfaceId=" + Uri.EscapeDataString(interfaceId);

    private static CommandResult ApplyAudioAction(CmdPalAvControlsPage page, bool succeeded, string failureMessage)
    {
        page.RequestRefresh();
        return succeeded ? CommandResult.KeepOpen() : CommandResult.ShowToast(failureMessage);
    }

    private static object VolumeControls(CmdPalAvControlsPage page, AudioReading reading, AudioDeviceRole role,
        bool input, bool dark, Dictionary<string, Func<ICommandResult>> actions)
    {
        var prefix = role == AudioDeviceRole.Communications ? "communications:" : "";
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
            var id = prefix + $"mute:{reading.State}:{reading.InterfaceId}";
            actions.Add(id, () => ApplyAudioAction(page, AudioDevices.TrySetMute(input, reading, mute, role),
                "The selected device changed or its mute state could not be set."));
            var asset = input ? "MicBlocked" : SpeakerAsset(reading with { State = DeviceState.Blocked });
            var label = mute ? "Mute" : "Unmute";
            AddToolbarButton("Flyout" + asset, label, id, pressed: !mute);
        }

        return new { type = "ColumnSet", spacing = "Small", columns = controls };

        void AddVolumeControl(int points, string label, string asset)
        {
            var id = prefix + $"volume:{points}:{reading.InterfaceId}";
            actions.Add(id, () => ApplyAudioAction(page, AudioDevices.TryStepVolume(input, reading, points, role),
                "The selected device changed or its volume could not be set."));
            AddToolbarButton(asset, label, id);
        }

        void AddToolbarButton(string asset, string label, string id, bool pressed = false)
        {
            controls.Add(Column(controls.Count == 1 ? "8px" : "4px", [], spacing: "none"));
            controls.Add(IconButton(asset, dark, Submit(id, label), IconButtonWidth, pressed));
        }
    }
}

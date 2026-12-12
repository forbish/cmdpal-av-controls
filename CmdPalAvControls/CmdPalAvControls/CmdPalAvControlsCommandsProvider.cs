// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using static CmdPalAvControls.DockStatus;

namespace CmdPalAvControls;

public partial class CmdPalAvControlsCommandsProvider : CommandProvider
{
    private readonly ICommandItem[] _commands;
    private readonly ICommandItem[] _bands;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _refresh;
    private readonly DeviceChangeQueue? _refreshRequests;
    private readonly CmdPalAvControlsPage _cameraPage;
    private readonly CmdPalAvControlsPage _micPage;
    private readonly CmdPalAvControlsPage _speakerPage;
    private readonly ListItem _camera;
    private readonly ListItem _mic;
    private readonly ListItem _speaker;
    private readonly DockFlyouts.AudioDeviceRows _micRows = new();
    private readonly DockFlyouts.AudioDeviceRows _speakerRows = new();
    private AvDeviceSnapshot? _state;
    private bool _dark;
    private bool _renderedDark;
    private int _stopped;

    public CmdPalAvControlsCommandsProvider()
        : this(startMonitoring: true)
    {
    }

    internal CmdPalAvControlsCommandsProvider(bool startMonitoring, Action<string>? trace = null)
    {
        Id = "CmdPalAvControls";
        DisplayName = "Audio and Video Controls";
        Icon = IconHelpers.FromRelativePath(@"Assets\StoreLogo.scale-200.png");

        _refreshRequests = startMonitoring ? new DeviceChangeQueue() : null;
        _cameraPage = new CmdPalAvControlsPage("CmdPalAvControls.camera", "Camera",
            () => _refreshRequests?.Signal(DeviceChange.Camera))
        { Icon = StatusIcon("CameraClear") };
        _micPage = new CmdPalAvControlsPage("CmdPalAvControls.mic", "Microphone",
            () => _refreshRequests?.Signal(DeviceChange.Input))
        { Icon = StatusIcon("MicClear") };
        _speakerPage = new CmdPalAvControlsPage("CmdPalAvControls.speaker", "Speaker",
            () => _refreshRequests?.Signal(DeviceChange.Output))
        { Icon = StatusIcon("SpeakerClear") };
        _micPage.Commands = [SettingsCommand("Open Sound Settings", "ms-settings:sound")];
        _speakerPage.Commands = [SettingsCommand("Open Sound Settings", "ms-settings:sound")];
        _cameraPage.Commands =
        [
            SettingsCommand("Manage cameras in Windows", "ms-settings:camera"),
            SettingsCommand("Camera app permissions", "ms-settings:privacy-webcam"),
        ];
        _camera = new ListItem(_cameraPage);
        _mic = new ListItem(_micPage);
        _speaker = new ListItem(_speakerPage);

        _commands = [new CommandItem(_cameraPage) { Title = DisplayName, Icon = Icon }];
        _bands =
        [
            DockBand(_speaker, _speakerPage),
            DockBand(_mic, _micPage),
            DockBand(_camera, _cameraPage),
        ];
        Apply(default);
        _refresh = startMonitoring ? Task.Run(() => DeviceMonitoring.RunAsync(_refreshRequests!, PublishSnapshot, trace, _stop.Token)) : Task.CompletedTask;
    }

    public override ICommandItem[] TopLevelCommands() => _commands;

    public override ICommandItem[] GetDockBands() => _bands;

    internal void Apply(AvDeviceSnapshot current, bool? dark = null)
    {
        _dark = dark ?? _dark;
        bool appearanceChanged = _dark != _renderedDark;
        var previous = _state;
        bool camerasChanged = !SameEntries(current.Cameras, previous?.Cameras);
        bool inventoryChanged = current.CameraInventoryIncomplete != previous?.CameraInventoryIncomplete;
        if (camerasChanged || inventoryChanged || appearanceChanged)
        {
            DockFlyouts.UpdateCameraPage(_cameraPage, current.Cameras, current.CameraInventoryIncomplete, _dark);
        }

        UpdateAudio(_speakerPage, _speaker, _speakerRows, current.Output, previous?.Output, current.Outputs, previous?.Outputs, input: false);
        UpdateAudio(_micPage, _mic, _micRows, current.Input, previous?.Input, current.Inputs, previous?.Inputs, input: true);

        if (camerasChanged || inventoryChanged)
        {
            var camera = HighestCameraState(current);
            UpdateDockItem(_camera, CameraAsset(camera),
                previous is { } old ? CameraAsset(HighestCameraState(old)) : null, camera.ToString());
        }

        _state = current;
        _renderedDark = _dark;

        void UpdateAudio(CmdPalAvControlsPage page, ListItem item, DockFlyouts.AudioDeviceRows rows,
            AudioReading reading, AudioReading? oldReading, AudioDeviceEntry[]? devices, AudioDeviceEntry[]? oldDevices, bool input)
        {
            if (reading != oldReading || !SameEntries(devices, oldDevices) || appearanceChanged)
            {
                DockFlyouts.UpdateAudioPage(page, reading, devices, rows, input, _dark);
            }

            if (reading.State != oldReading?.State || reading.Percent != oldReading?.Percent)
            {
                UpdateDockItem(item, Asset(reading), oldReading is { } old ? Asset(old) : null, VolumeTitle(reading.Percent));
            }

            string Asset(AudioReading audio) => input ? $"Mic{audio.State}" : SpeakerAsset(audio);
        }
    }

    private static WrappedDockItem DockBand(ListItem item, CmdPalAvControlsPage page) =>
        new([item], page.Id + ".dock", page.Name) { Icon = page.Icon };

    private static bool SameEntries<T>(T[]? current, T[]? previous) where T : struct, IEquatable<T> =>
        (current ?? []).AsSpan().SequenceEqual(previous ?? []);

    internal Task Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _stop.Cancel();
            _ = _refresh.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        }

        return _refresh;
    }

    internal void PublishSnapshot(AvDeviceSnapshot current, bool? dark = null)
    {
        try
        {
            Apply(current, dark);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            Debug.WriteLine(ex);
        }
    }

    private static void UpdateDockItem(ListItem item, string asset, string? previousAsset, string title)
    {
        if (asset != previousAsset)
        {
            item.Icon = StatusIcon(asset);
        }

        item.Title = title;
    }

    private static IconInfo StatusIcon(string asset)
    {
        string stem = $@"Assets\Controls\{asset}";
        return IconHelpers.FromRelativePaths($"{stem}.Light.svg", $"{stem}.Dark.svg");
    }

    private static CommandContextItem SettingsCommand(string label, string uri) =>
        new(new OpenUrlCommand(uri) { Name = label }) { Title = label };
}

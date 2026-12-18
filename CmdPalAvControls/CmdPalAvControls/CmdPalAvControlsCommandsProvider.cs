// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using static CmdPalAvControls.DockStatus;
using static CmdPalAvControls.CmdPalAvControlsPage;

namespace CmdPalAvControls;

public partial class CmdPalAvControlsCommandsProvider : CommandProvider
{
    private readonly ICommandItem[] _commands;
    private readonly ICommandItem[] _bands;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _refresh;
    private readonly DeviceChangeQueue? _refreshRequests;
    private readonly CmdPalAvControlsPage _cameraPage;
    private readonly AudioFlyout _micFlyout;
    private readonly AudioFlyout _speakerFlyout;
    private readonly ListItem _camera;
    private readonly ListItem _mic;
    private readonly ListItem _speaker;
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
        _micFlyout = new(true, () => _refreshRequests?.Signal(DeviceChange.Input), StatusIcon("MicClear"));
        _speakerFlyout = new(false, () => _refreshRequests?.Signal(DeviceChange.Output), StatusIcon("SpeakerClear"));
        _cameraPage.Commands = [SettingsCommand("Open Camera Settings", "ms-settings:camera")];
        _camera = new ListItem(_cameraPage);
        _mic = new ListItem(_micFlyout.Page);
        _speaker = new ListItem(_speakerFlyout.Page);

        _commands = [new CommandItem(_cameraPage) { Title = DisplayName, Icon = Icon }];
        _bands =
        [
            DockBand(_speaker, _speakerFlyout.Page),
            DockBand(_mic, _micFlyout.Page),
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

        UpdateAudio(_speakerFlyout, _speaker, current.Output, previous?.Output);
        UpdateAudio(_micFlyout, _mic, current.Input, previous?.Input);

        if (camerasChanged || inventoryChanged)
        {
            var camera = HighestCameraState(current);
            UpdateDockItem(_camera, CameraAsset(camera),
                previous is { } old ? CameraAsset(HighestCameraState(old)) : null, camera.ToString());
        }

        _state = current;
        _renderedDark = _dark;

        void UpdateAudio(AudioFlyout flyout, ListItem item, AudioSnapshot audio, AudioSnapshot? oldAudio)
        {
            if (audio.Default != oldAudio?.Default || audio.Communications != oldAudio?.Communications ||
                !SameEntries(audio.Devices, oldAudio?.Devices) || appearanceChanged)
            {
                flyout.Update(audio, _dark);
            }

            AudioReading PinReading(AudioSnapshot snapshot) =>
                flyout.Input ? snapshot.Communications ?? snapshot.Default : snapshot.Default;

            var reading = PinReading(audio);
            AudioReading? oldReading = oldAudio is { } prior ? PinReading(prior) : null;
            if (reading.State != oldReading?.State || reading.Percent != oldReading?.Percent)
            {
                UpdateDockItem(item, Asset(reading), oldReading is { } old ? Asset(old) : null, VolumeTitle(reading.Percent));
            }

            string Asset(AudioReading audio) => flyout.Input ? $"Mic{audio.State}" : SpeakerAsset(audio);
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

}

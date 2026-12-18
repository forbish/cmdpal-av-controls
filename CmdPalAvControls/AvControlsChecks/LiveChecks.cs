using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CmdPalAvControls;
using Microsoft.CommandPalette.Extensions;
using Windows.Media.Devices;

internal static partial class Checks
{
    internal static async Task WatchDockAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var live = new CmdPalAvControlsCommandsProvider(startMonitoring: true,
            trace: message => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {message}"));
        try
        {
            var pins = live.GetDockBands();
            Watch((IListPage)pins[0].Command!, "Speaker");
            Watch((IListPage)pins[1].Command!, "Microphone");
            Watch((IListPage)pins[2].Command!, "Camera");
            await Task.Delay(Timeout.Infinite, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            await live.Stop();
        }

        static void Watch(IListPage band, string name)
        {
            void Print()
            {
                var item = band.GetItems()[0];
                Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {name}: {item.Title} {item.Icon?.Light.Icon}");
            }

            var current = band.GetItems()[0];
            current.PropChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(IListItem.Icon) or nameof(IListItem.Title))
                {
                    Print();
                }
            };
            band.ItemsChanged += (_, _) => Print();
            Print();
        }
    }

    internal static async Task VerifyMicSwitchAsync(string alternateName)
    {
        const Windows.Media.Devices.AudioDeviceRole defaultRole = Windows.Media.Devices.AudioDeviceRole.Default;
        const Windows.Media.Devices.AudioDeviceRole captureCommunicationsRole = Windows.Media.Devices.AudioDeviceRole.Communications;
        var original = Windows.Media.Devices.MediaDevice.GetDefaultAudioCaptureId(defaultRole);
        Check(!string.IsNullOrEmpty(original) && BothInputRolesAre(original),
            "Start the live switch check with both Windows input roles on the same device");
        var devices = new AvDeviceReader();
        var before = await devices.ReadAsync(default);
        var matches = Array.FindAll(before.Input.Devices ?? [], row =>
            row.Name.Contains(alternateName, StringComparison.OrdinalIgnoreCase) && !row.IsDefault);
        Check(matches.Length == 1, "The alternate input name must match one enabled, non-default input");
        try
        {
            Check(AudioDevices.TrySelectAudio(input: true, matches[0].InterfaceId) == AudioSelectionResult.Selected &&
                BothInputRolesAre(matches[0].InterfaceId), "Switching the mic changes both Windows input roles");
            var changed = await devices.ReadAsync(default);
            Check(changed.Input.Default.IsCurrent(matches[0].InterfaceId) &&
                Array.Exists(changed.Input.Devices ?? [], row => row.IsDefault && row.InterfaceId == matches[0].InterfaceId),
                "The flyout selection and pinned mic use the same endpoint after a switch");
            Console.WriteLine($"Both input roles switched to {changed.Input.Default.Name}, mute state {changed.Input.Default.State}.");
        }
        finally
        {
            Check(AudioDevices.TrySelectAudio(input: true, original) == AudioSelectionResult.Selected &&
                BothInputRolesAre(original), "The starting input defaults were restored");
            Console.WriteLine($"Restored both input roles to {before.Input.Default.Name}.");
        }

        static bool BothInputRolesAre(string id) =>
            string.Equals(Windows.Media.Devices.MediaDevice.GetDefaultAudioCaptureId(defaultRole), id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Windows.Media.Devices.MediaDevice.GetDefaultAudioCaptureId(captureCommunicationsRole), id, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task ProbeAsync(bool detailed, bool repeat)
    {
        (bool? Color, bool? Infrared) flags = default;
        using var monitor = WindowsInterop.CameraActivityMonitor.Start();
        AvDeviceReader devices = new((color, infrared) => flags = (color, infrared), path => monitor?.IsStreaming(path));
        (AvDeviceSnapshot State, DeviceState Camera, bool? Streaming,
            bool? Color, bool? Infrared, int Inputs, int Outputs, int Cameras)? previous = null;
        string? previousDetails = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var sample = await devices.ReadAsync(default);
            var cameras = sample.Cameras ?? [];
            var camera = cameras is [var only] ? only : Array.Find(cameras, entry => entry.IsPairedColorInterface);
            var reading = (sample with { Input = sample.Input with { Devices = null },
                Output = sample.Output with { Devices = null }, Cameras = null },
                camera.State, camera.Streaming, flags.Color, flags.Infrared,
                Inputs: sample.Input.Devices?.Length ?? 0, Outputs: sample.Output.Devices?.Length ?? 0, Cameras: sample.Cameras?.Length ?? 0);
            var details = detailed ? await DeviceDetails(sample) : null;
            if (reading != previous || details != previousDetails)
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  Camera: {camera.State} (colour={flags.Color?.ToString() ?? "?"}, IR={flags.Infrared?.ToString() ?? "?"})  Input: {FormatAudio(sample.Input)}  Output: {FormatAudio(sample.Output)}");
                Console.WriteLine($"Available devices: {reading.Inputs} input(s), {reading.Outputs} output(s), {reading.Cameras} camera(s)");
                Console.WriteLine($"Camera streaming: {camera.Streaming?.ToString() ?? "unknown"}");
                if (details != null)
                {
                    Console.Write(details);
                }

                previous = reading;
                previousDetails = details;
            }
        }
        while (repeat && await timer.WaitForNextTickAsync());
    }

    static async Task<string> DeviceDetails(AvDeviceSnapshot state)
    {
        List<string> lines = [];
        foreach (var camera in state.Cameras ?? [])
        {
            if (camera.IsDisabled)
            {
                lines.Add($"  Camera {camera.Name}: disabled in Windows");
                continue;
            }

            var privacy = WindowsInterop.ReadCamera(camera.InterfaceId, out var error);
            lines.Add($"  Camera {camera.Name}: privacy={privacy?.ToString() ?? "unknown"}, Win32={error}, streaming={camera.Streaming?.ToString() ?? "unknown"}");
        }

        foreach (var (direction, audio) in new[] { ("Input", state.Input), ("Output", state.Output) })
        {
            foreach (var device in audio.Devices ?? [])
            {
                var reading = await AudioDevices.ReadAudioAsync(device.InterfaceId, default);
                lines.Add($"  {direction} {device.Name}: {reading.State}, {FormatPercent(reading.Percent)}");
            }
        }

        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static string FormatAudio(AudioSnapshot audio)
    {
        static string Describe(AudioReading reading) => $"{reading.State} ({reading.Name}, {FormatPercent(reading.Percent)})";
        return audio.Communications is { } other
            ? $"{Describe(audio.Default)}  Communications: {Describe(other)}" : Describe(audio.Default);
    }

    static string FormatPercent(int? value) => value is int percent
        ? percent.ToString(CultureInfo.InvariantCulture) + "%" : "unknown volume";
}

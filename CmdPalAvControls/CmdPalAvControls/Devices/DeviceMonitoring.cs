// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CmdPalAvControls;

internal static class DeviceMonitoring
{
    internal static async Task RunAsync(DeviceChangeQueue requests, Action<AvDeviceSnapshot, bool?> publish,
        Action<string>? trace, CancellationToken cancellationToken)
    {
        const int shutterPollMs = 500;
        int cameraHealthPollMs = 1000;
        const int audioRecheckMs = 10000;
        const int cameraActivityRetryMs = 5000;
        using var queue = requests;
        using var shutter = new WindowsInterop.CameraShutterMonitor(queue, trace);
        using var notifications = new DeviceNotifications(queue);
        using var theme = new FlyoutTheme(() => queue.Signal(DeviceChange.Appearance));
        WindowsInterop.CameraActivityMonitor? cameraActivity = null;
        long nextActivityRetry = 0;
        using var input = new WindowsInterop.EndpointSubscription(() => queue.Signal(DeviceChange.Input));
        using var output = new WindowsInterop.EndpointSubscription(() => queue.Signal(DeviceChange.Output));
        var devices = new AvDeviceReader(isCameraStreaming: path => cameraActivity?.IsStreaming(path), shutter: shutter);
        AvDeviceSnapshot current = default;
        var changes = DeviceChange.All;
        long nextShutterPoll = Environment.TickCount64 + shutterPollMs;
        long nextCameraHealth = Environment.TickCount64 + cameraHealthPollMs;
        long sleepTime = WindowsInterop.SleepTimeMilliseconds();
        long nextAudioRecheck = Environment.TickCount64 + audioRecheckMs;
        DeviceChange rechecked = DeviceChange.None;
        try
        {
            while (true)
            {
                if (changes != DeviceChange.None)
                {
                    bool resuming = (changes & DeviceChange.Resume) != 0;
                    if (resuming)
                    {
                        shutter.Resume();
                        cameraActivity?.Dispose();
                        cameraActivity = null;
                        nextActivityRetry = 0;
                        changes |= DeviceChange.CameraInventory | DeviceChange.InputInventory | DeviceChange.OutputInventory;
                        trace?.Invoke("Refreshing camera and audio devices after resume");
                    }

                    if (cameraActivity == null && Environment.TickCount64 >= nextActivityRetry)
                    {
                        nextActivityRetry = Environment.TickCount64 + cameraActivityRetryMs;
                        cameraActivity = WindowsInterop.CameraActivityMonitor.Start(() => queue.Signal(DeviceChange.CameraActivity));
                        if (cameraActivity != null)
                        {
                            changes |= DeviceChange.CameraActivity;
                        }
                    }

                    if ((changes & DeviceChange.ShutterEvent) != 0)
                    {
                        trace?.Invoke("Camera shutter event received");
                    }

                    var previous = current;
                    try
                    {
                        bool readCamera = (changes & (DeviceChange.Camera | DeviceChange.CameraInventory | DeviceChange.ShutterFallback | DeviceChange.ShutterEvent)) != 0;
                        if (readCamera)
                        {
                            shutter.IgnoreReadSignals();
                        }

                        current = await devices.ReadAsync(current, changes, cancellationToken).ConfigureAwait(false);
                        if (readCamera)
                        {
                            shutter.IgnoreReadSignals();
                            var colorPath = CameraDevices.PairedColorPath(current.Cameras);
                            shutter.Bind(colorPath);
                            var interval = colorPath != null ? 2000 : 1000;
                            if (cameraHealthPollMs != interval)
                            {
                                cameraHealthPollMs = interval;
                                nextCameraHealth = Environment.TickCount64 + interval;
                            }
                        }

                        var rebound =
                            RebindAudio(DeviceChange.Input, DeviceChange.InputInventory, input, previous.Input, current.Input) |
                            RebindAudio(DeviceChange.Output, DeviceChange.OutputInventory, output, previous.Output, current.Output);

                        if (rebound != DeviceChange.None)
                        {
                            // Close the read/subscribe gap before the new endpoint is published.
                            var bound = current;
                            current = await devices.ReadAsync(current, rebound, cancellationToken).ConfigureAwait(false);
                            // If the default switched again during registration, follow it on the next pass.
                            if (!string.Equals(bound.Input.EndpointId, current.Input.EndpointId, StringComparison.OrdinalIgnoreCase))
                            {
                                queue.Signal(DeviceChange.Input);
                            }

                            if (!string.Equals(bound.Output.EndpointId, current.Output.EndpointId, StringComparison.OrdinalIgnoreCase))
                            {
                                queue.Signal(DeviceChange.Output);
                            }
                        }

                        DeviceChange RebindAudio(DeviceChange audio, DeviceChange inventory,
                            WindowsInterop.EndpointSubscription subscription, AudioReading before, AudioReading after) =>
                            (changes & (audio | inventory)) != 0 &&
                            subscription.Bind(after.EndpointId, resuming ||
                                ((rechecked & audio) != 0 && NeedsAudioRebind(before, after)))
                                ? audio : DeviceChange.None;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Debug.WriteLine(ex);
                        changes = DeviceChange.All;
                        await Task.Delay(shutterPollMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    publish(current, (changes & DeviceChange.Appearance) != 0 ? theme.IsDark() : null);
                }

                bool fastFallback = CameraDevices.PairedColorPath(current.Cameras) != null &&
                    (devices.ShutterSettling || !shutter.IsListening);
                long nextCamera = fastFallback ? Math.Min(nextShutterPoll, nextCameraHealth) : nextCameraHealth;
                nextCamera = Math.Min(nextCamera, devices.NextCameraRetry);
                int timeout = (int)Math.Clamp(Math.Min(nextCamera, nextAudioRecheck) - Environment.TickCount64, 0, cameraHealthPollMs);
                changes = await queue.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                long now = Environment.TickCount64;
                long elapsedAsleep = WindowsInterop.SleepTimeMilliseconds();
                if (elapsedAsleep - sleepTime > 1000)
                {
                    sleepTime = elapsedAsleep;
                    changes |= DeviceChange.Resume | DeviceChange.CameraInventory;
                }

                rechecked = DeviceChange.None;
                if (now >= nextAudioRecheck)
                {
                    rechecked = (DeviceChange.Input | DeviceChange.Output) & ~changes;
                    changes |= DeviceChange.Input | DeviceChange.Output;
                    nextAudioRecheck = now + audioRecheckMs;
                }

                if (now >= nextCameraHealth)
                {
                    changes |= DeviceChange.Camera | notifications.UnwatchedChanges;
                    if (input.NeedsRetry)
                    {
                        changes |= DeviceChange.Input;
                    }

                    if (output.NeedsRetry)
                    {
                        changes |= DeviceChange.Output;
                    }

                    nextCameraHealth = now + cameraHealthPollMs;
                    nextShutterPoll = now + shutterPollMs;
                }
                else if (fastFallback && now >= nextShutterPoll)
                {
                    changes |= DeviceChange.ShutterFallback;
                    nextShutterPoll = now + shutterPollMs;
                }

                if (now >= devices.NextCameraRetry)
                {
                    changes |= DeviceChange.Camera;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            cameraActivity?.Dispose();
        }
    }

    internal static bool NeedsAudioRebind(AudioReading previous, AudioReading current) =>
        current.EndpointId != null && string.Equals(previous.EndpointId, current.EndpointId, StringComparison.OrdinalIgnoreCase) &&
        (previous.State != current.State || previous.Percent != current.Percent);
}

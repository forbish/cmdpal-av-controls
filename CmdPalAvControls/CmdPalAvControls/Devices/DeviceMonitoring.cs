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
        var signals = new ShutterSignals();
        using var notifications = new DeviceNotifications(queue);
        using var theme = new FlyoutTheme(() => queue.Signal(DeviceChange.Appearance));
        WindowsInterop.CameraActivityMonitor? cameraActivity = null;
        long nextActivityRetry = 0;
        using var input = new AudioSubscriptions(() => queue.Signal(DeviceChange.Input));
        using var output = new AudioSubscriptions(() => queue.Signal(DeviceChange.Output));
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
                var confirmation = signals.Process(ref changes, Environment.TickCount64);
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

                    if (confirmation || (changes & DeviceChange.ShutterEvent) != 0)
                    {
                        trace?.Invoke(confirmation ? "Confirming shutter after a read" : "Camera shutter event received");
                    }

                    var previous = current;
                    try
                    {
                        bool readCamera = (changes & (DeviceChange.Camera | DeviceChange.CameraInventory | DeviceChange.ShutterFallback | DeviceChange.ShutterEvent)) != 0;
                        current = await devices.ReadAsync(current, changes, cancellationToken).ConfigureAwait(false);
                        if (readCamera)
                        {
                            signals.ReadCompleted(Environment.TickCount64, confirmation);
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
                            if (!bound.Input.SameEndpoints(current.Input))
                            {
                                queue.Signal(DeviceChange.Input);
                            }

                            if (!bound.Output.SameEndpoints(current.Output))
                            {
                                queue.Signal(DeviceChange.Output);
                            }
                        }

                        DeviceChange RebindAudio(DeviceChange audio, DeviceChange inventory,
                            AudioSubscriptions subscriptions, AudioSnapshot before, AudioSnapshot after) =>
                            (changes & (audio | inventory)) != 0 &&
                            subscriptions.Bind(before, after, resuming, (rechecked & audio) != 0)
                                ? audio : DeviceChange.None;
                    }
                    // A device operation may be cancelled independently during hot unplug.
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested || ex is not OperationCanceledException)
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
                nextCamera = Math.Min(nextCamera, Math.Min(devices.NextCameraRetry, signals.ConfirmationAt));
                long nextAudio = Math.Min(devices.NextAudioRetry, nextAudioRecheck);
                int timeout = (int)Math.Clamp(Math.Min(nextCamera, nextAudio) - Environment.TickCount64, 0, cameraHealthPollMs);
                changes = await queue.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                long now = Environment.TickCount64;
                changes |= devices.AudioRetries(now);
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

    // The refresh loop owns all timing. Drivers can echo a shutter notification on every read.
    internal sealed class ShutterSignals
    {
        private long _quietUntil;
        private bool _confirming;
        internal long ConfirmationAt { get; private set; } = long.MaxValue;

        internal bool Process(ref DeviceChange changes, long now)
        {
            if ((changes & DeviceChange.ShutterEvent) != 0 && now < _quietUntil)
            {
                changes &= ~DeviceChange.ShutterEvent;
                if (!_confirming)
                {
                    ConfirmationAt = _quietUntil;
                }
            }

            if (now < ConfirmationAt || (changes & DeviceChange.ShutterEvent) != 0)
            {
                return false;
            }

            changes |= DeviceChange.Camera;
            return true;
        }

        internal void ReadCompleted(long now, bool confirmation)
        {
            _quietUntil = now + 100;
            _confirming = confirmation;
            ConfirmationAt = long.MaxValue;
        }
    }

    private sealed class AudioSubscriptions(Action signal) : IDisposable
    {
        private readonly WindowsInterop.EndpointSubscription _primary = new(signal);
        private readonly WindowsInterop.EndpointSubscription _communications = new(signal);

        internal bool NeedsRetry => _primary.NeedsRetry || _communications.NeedsRetry;

        internal bool Bind(AudioSnapshot before, AudioSnapshot after, bool resume, bool recheck)
        {
            // Both bindings must run, including when the roles reunite.
            return BindRole(_primary, before.Default, after.Default) |
                BindRole(_communications, before.Communications.GetValueOrDefault(), after.Communications.GetValueOrDefault());

            bool BindRole(WindowsInterop.EndpointSubscription subscription, AudioReading old, AudioReading current) =>
                subscription.Bind(current.EndpointId, resume || (recheck && NeedsAudioRebind(old, current)));
        }

        public void Dispose()
        {
            _primary.Dispose();
            _communications.Dispose();
        }
    }

    internal static bool NeedsAudioRebind(AudioReading previous, AudioReading current) =>
        current.EndpointId != null && string.Equals(previous.EndpointId, current.EndpointId, StringComparison.OrdinalIgnoreCase) &&
        (previous.State != current.State || previous.Percent != current.Percent);
}

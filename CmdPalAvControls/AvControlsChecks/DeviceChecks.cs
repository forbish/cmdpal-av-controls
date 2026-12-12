using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CmdPalAvControls;

internal static partial class Checks
{
    internal static async Task RunDeviceChecksAsync()
    {
        using (var events = new DeviceChangeQueue())
        {
            events.Signal(DeviceChange.Input);
            events.Signal(DeviceChange.CameraInventory);
            events.Signal(DeviceChange.Input);
            Check(await events.WaitAsync(0, default) == (DeviceChange.Input | DeviceChange.CameraInventory) &&
                await events.WaitAsync(0, default) == DeviceChange.None, "Device changes coalesce without a stale wake-up");
            events.Signal(DeviceChange.Output);
            Check(await events.WaitAsync(0, default) == DeviceChange.Output, "The queue rearms after consuming a batch");
        }

        var inventory = new DeviceInventory();
        Check(await inventory.ReadAsync(() => throw new InvalidOperationException("Enumeration failed"), force: true) == null,
            "A failed enumeration returns an unavailable inventory");
        var retried = false;
        _ = await inventory.ReadAsync(() =>
        {
            retried = true;
            return Task.FromResult<Windows.Devices.Enumeration.DeviceInformationCollection?>(null);
        }, force: false);
        Check(retried, "A normal read retries a failed inventory without a new device event");

        var mutedEndpoint = new AudioReading(DeviceState.Blocked, "Mic", EndpointId: "Capture", Percent: 50);
        Check(DeviceMonitoring.NeedsAudioRebind(mutedEndpoint, mutedEndpoint with { State = DeviceState.Clear }) &&
            !DeviceMonitoring.NeedsAudioRebind(mutedEndpoint, mutedEndpoint) &&
            !DeviceMonitoring.NeedsAudioRebind(mutedEndpoint, mutedEndpoint with { EndpointId = "Other" }),
            "A reconciliation rebinds an unchanged endpoint when its published state has drifted");
        var pageOpens = 0;
        _ = new CmdPalAvControlsPage("open-check", "Open check", () => pageOpens++).GetContent();
        Check(pageOpens == 1, "Opening the flyout can schedule an immediate state refresh");

        var existing = new AvDeviceSnapshot(new AudioReading(DeviceState.Blocked, "Existing input"),
            Output: new AudioReading(DeviceState.Clear, "Existing output"), CameraInventoryIncomplete: true);
        Check(await new AvDeviceReader().ReadAsync(existing, DeviceChange.None, default) == existing &&
            await new AvDeviceReader().ReadAsync(existing, DeviceChange.CameraActivity, default) == existing,
            "An activity refresh does not discard any device readings");

        foreach (var (setting, isDark) in new (string, bool?)[] { ("Dark", true), ("Light", false), ("Default", null) })
        {
            using var host = System.Text.Json.JsonDocument.Parse(
                $$"""{"DockSettings":{"Theme":"{{setting}}"} }""");
            Check(FlyoutTheme.DockOverride(host.RootElement) == isDark, $"Dock theme override {setting}");
        }

        Check(CameraDevices.PairedColorPath([
                new("USB camera", "External", DeviceState.Clear, false),
                new("Onboard camera", "Onboard", DeviceState.Clear, true)]) == "Onboard" &&
            CameraDevices.PairedColorPath([new("Disabled camera", "Disabled", DeviceState.Unknown, true, IsDisabled: true)]) == null,
            "Only the enabled onboard colour camera is eligible for a shutter subscription");

        var recovery = new CameraInterfaceRecovery();
        recovery.Track(["Camera"], _ => true, 0);
        recovery.ConfirmReady(_ => false);
        Check(recovery.NextRetry == 50 && !recovery.TakeRetry(49) && recovery.TakeRetry(50) &&
            recovery.NextRetry == 150 && recovery.TakeRetry(150) && recovery.TakeRetry(300) && recovery.TakeRetry(500),
            "The shared refresh loop can schedule each fast camera retry independently");
        Check(!recovery.FastRetryPending && recovery.NextRetry == 2500 &&
            !recovery.TakeRetry(2499) && recovery.TakeRetry(2500), "A missing camera keeps retrying at a slower cadence");
        recovery.ConfirmReady(_ => true);
        Check(recovery.NextRetry == long.MaxValue, "Camera retries stop when the interface is ready");
        recovery.Track(["Camera"], _ => true, 6000);
        recovery.Track([], _ => false, 6500);
        Check(recovery.NextRetry == long.MaxValue, "A device that disappears is dropped from camera recovery");

        var cameraDevices = new CameraDevices(null, null, null);
        _ = cameraDevices.UpdateDisabledCameras([("Camera", "Device ID", true)]);
        var unavailable = cameraDevices.UpdateDisabledCameras(null);
        Check(unavailable.Cameras is [{ IsDisabled: true, InterfaceId: "Device ID" }] &&
            unavailable.Reenabled.Length == 0 && !unavailable.Changed && unavailable.Incomplete,
            "Failed camera enumeration preserves the disabled row without starting re-enable recovery");
        var missingStatus = cameraDevices.UpdateDisabledCameras([("Camera", "device id", null)]);
        Check(missingStatus.Cameras is [{ IsDisabled: true }] && missingStatus.Reenabled.Length == 0 &&
            !missingStatus.Changed && missingStatus.Incomplete,
            "A failed status lookup retains the same device's confirmed disabled state");
        var enabled = cameraDevices.UpdateDisabledCameras([("Camera", "Device ID", false)]);
        Check(enabled.Cameras.Length == 0 && enabled.Reenabled is ["Device ID"] && enabled.Changed && !enabled.Incomplete,
            "A confirmed enable clears the disabled row and reports the device for recovery");
        _ = cameraDevices.UpdateDisabledCameras([("Camera", "Device ID", true)]);
        Check(cameraDevices.UpdateDisabledCameras([]) is { Cameras.Length: 0, Reenabled.Length: 0, Incomplete: false },
            "An unplugged disabled camera disappears without triggering re-enable retries");

        const string colorFunction = "VID_3277&PID_0059&MI_00";
        Check(CameraDevices.IsUsbFunction(@"USB\vid_3277&pid_0059&mi_00\instance", colorFunction) &&
            CameraDevices.IsUsbFunction(@"\\?\USB#VID_3277&PID_0059&MI_00#instance#{interface}", colorFunction) &&
            !CameraDevices.IsUsbFunction(@"USB\VID_3277&PID_0059&MI_02\instance", colorFunction) &&
            !CameraDevices.IsUsbFunction(@"USB\VID_3277&PID_0059&MI_001\instance", colorFunction),
            "The camera function matches both Windows path formats without matching another USB function");

        Check(AvDeviceSnapshot.CameraPair(true, true) == DeviceState.Blocked, "Both cameras blocked");
        Check(AvDeviceSnapshot.CameraPair(true, false) == DeviceState.Clear, "One camera clear");
        Check(AvDeviceSnapshot.CameraPair(null, false) == DeviceState.Clear, "One known clear camera");
        Check(AvDeviceSnapshot.CameraPair(true, null) == DeviceState.Unknown, "One camera unknown");
        Check(AvDeviceSnapshot.CameraPair(null, null) == DeviceState.Unknown, "Both cameras unknown");
        Check(AvDeviceSnapshot.FromFlag(null) == DeviceState.Unknown, "Unknown device state");
        Check(AvDeviceSnapshot.FromFlag(true) == DeviceState.Blocked, "Blocked device");
        Check(AvDeviceSnapshot.FromFlag(false) == DeviceState.Clear, "Clear device");

        const WindowsInterop.EndpointRole multimedia = WindowsInterop.EndpointRole.Multimedia;
        const WindowsInterop.EndpointRole communicationsRole = WindowsInterop.EndpointRole.Communications;
        string communicationsAfterFailure = "Old communications";
        var failedSelection = AudioDevices.SelectAudioRoles("Selected device",
            role => role == multimedia ? "Old default" : communicationsAfterFailure,
            (device, role) =>
            {
                // Another app chose the target as communications default while the multimedia write failed.
                communicationsAfterFailure = role == multimedia ? "Selected device" : device;
                return role != multimedia;
            });
        Check(failedSelection == AudioSelectionResult.Failed && communicationsAfterFailure == "Selected device",
            "Rollback leaves a communications role alone when its write was never attempted");

        foreach (var mode in new[] { "success", "failure", "exception", "failed rollback", "reselect" })
        {
            const string selected = "Selected device";
            const string previousDefault = "Old default";
            var defaults = new Dictionary<WindowsInterop.EndpointRole, string>
            {
                [multimedia] = mode == "reselect" ? selected : previousDefault,
                [communicationsRole] = "Old communications",
            };
            int multimediaWrites = 0;
            bool Write(string endpoint, WindowsInterop.EndpointRole role)
            {
                if (role == multimedia)
                {
                    multimediaWrites++;
                }

                if (role == communicationsRole && mode == "exception")
                {
                    throw new InvalidOperationException("Failed communications write");
                }

                if ((role == communicationsRole && mode is "failure" or "failed rollback") ||
                    (endpoint == previousDefault && mode == "failed rollback"))
                {
                    return false;
                }

                defaults[role] = endpoint;
                return true;
            }

            var result = AudioDevices.SelectAudioRoles(selected, role => defaults[role], Write);
            var expected = mode switch
            {
                "success" or "reselect" => AudioSelectionResult.Selected,
                "failed rollback" => AudioSelectionResult.Partial,
                _ => AudioSelectionResult.Failed,
            };
            Check(result == expected &&
                defaults[multimedia] == (mode is "failure" or "exception" ? previousDefault : selected) &&
                defaults[communicationsRole] == (expected == AudioSelectionResult.Selected ? selected : "Old communications") &&
                (mode != "reselect" || multimediaWrites == 0),
                $"Windows audio role selection handles {mode}");
        }

        var activityChanges = 0;
        var activityCallback = new WindowsInterop.ActivityCallback(() => activityChanges++);
        activityCallback.ReadReport(new CameraActivityReport(@"First\GLOBAL", null, "", "Last"));
        Check(activityCallback.IsStreaming("first") == true && activityCallback.IsStreaming("last") == true &&
            activityCallback.IsStreaming("unreported") == null, "Partial camera reports keep valid readings and leave gaps unknown");
        activityCallback.ReadReport(new CameraActivityReport("Last"));
        activityCallback.ReadReport(new CameraActivityReport("Last"));
        Check(activityChanges == 2, "Equivalent camera activity reports do not schedule another refresh");
        Check(activityCallback.IsStreaming("first") == false && activityCallback.IsStreaming("last") == true,
            "A complete report replaces stale camera activity");
        activityCallback.ReadReport(new CameraActivityReport("Last", "\0"));
        Check(activityCallback.IsStreaming("last") == true && activityCallback.IsStreaming("unreported") == null,
            "A NUL-only symbolic link cannot turn an incomplete activity report into a definitive idle reading");
        activityCallback.ReadReport(null);
        Check(activityCallback.IsStreaming("last") == null, "An unavailable report clears stale activity");
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

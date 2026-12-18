using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CmdPalAvControls;
using Windows.Media.Devices;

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

        var signals = new DeviceMonitoring.ShutterSignals();
        var changes = DeviceChange.ShutterEvent;
        Check(!signals.Process(ref changes, 1) && changes == DeviceChange.ShutterEvent, "Idle shutter events read immediately");
        signals.ReadCompleted(5, false);
        changes = DeviceChange.ShutterEvent | DeviceChange.Input;
        Check(!signals.Process(ref changes, 10) && changes == DeviceChange.Input && signals.ConfirmationAt == 105,
            "An overlapping shutter event schedules confirmation without delaying audio");
        changes = DeviceChange.ShutterEvent;
        Check(!signals.Process(ref changes, 95) && changes == DeviceChange.None && signals.ConfirmationAt == 105,
            "Burst notifications share one deadline");
        changes = DeviceChange.Camera;
        Check(signals.Process(ref changes, 105), "A confirmation runs at the end of the quiet window");
        signals.ReadCompleted(110, true);
        changes = DeviceChange.ShutterEvent;
        Check(!signals.Process(ref changes, 120) && changes == DeviceChange.None && signals.ConfirmationAt == long.MaxValue,
            "The confirmation's own echo cannot create a read loop");
        changes = DeviceChange.ShutterEvent;
        Check(!signals.Process(ref changes, 210) && changes == DeviceChange.ShutterEvent, "The next independent signal is immediate");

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

        var existing = new AvDeviceSnapshot(new(new(DeviceState.Blocked, "Existing input")),
            Output: new(new(DeviceState.Clear, "Existing output")), CameraInventoryIncomplete: true);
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
        CameraEntry remaining = new("Other", "Other", DeviceState.Blocked, false);
        DockStatus.CameraDisplayState DuringRecovery(CameraEntry other) =>
            DockStatus.HighestCameraState(new(Cameras: [other], CameraInventoryIncomplete: recovery.Pending));
        Check(DuringRecovery(remaining) == DockStatus.CameraDisplayState.Unknown &&
            DuringRecovery(remaining with { IsDisabled = true }) == DockStatus.CameraDisplayState.Unknown &&
            DuringRecovery(remaining with { State = DeviceState.Clear, Streaming = true }) == DockStatus.CameraDisplayState.Active,
            "Another inactive camera cannot hide recovery, but a live stream still takes priority");
        recovery.ConfirmReady(_ => true);
        Check(DuringRecovery(remaining) == DockStatus.CameraDisplayState.Off, "Recovery restores the known status");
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
        foreach (var missing in new[] { multimedia, communicationsRole })
        {
            int attempts = 0;
            var failed = AudioRoleSelection.Select("New", role => role == missing ? null : "Old",
                (_, _) => ++attempts > 0);
            Check(failed == AudioSelectionResult.Failed && attempts == 0, "No writes after an unreadable initial role");
        }

        int reads = 0;
        Check(AudioRoleSelection.Select("New", _ => ++reads == 1 ? "Old" : null,
            (_, _) => true, communicationsOnly: true) == AudioSelectionResult.Partial,
            "An unverified rollback is reported as partial");
        string unassigned = string.Empty;
        Check(AudioRoleSelection.Select("New", _ => unassigned, (id, _) => (unassigned = id) == id,
            communicationsOnly: true) == AudioSelectionResult.Selected, "A known empty role can be assigned");

        var calls = mutedEndpoint with { InterfaceId = "Calls" };
        var ordinary = calls with { InterfaceId = "Array", EndpointId = "Primary" };
        var activeCalls = calls with { State = DeviceState.Clear };
        var splitInput = new AudioSnapshot(ordinary, Communications: calls);
        var scanning = new AudioDevices(true);
        var priorInventory = splitInput with { Devices = [new("Other", "Other", false)] };
        var defaultsOnly = splitInput with { Communications = activeCalls };
        Check(scanning.CompleteRead(priorInventory, defaultsOnly, false, "Array", 0) ==
            (priorInventory with { Communications = activeCalls }) && scanning.NextRetry == 250,
            "A failed inventory scan retains other devices while updating the communications mic");
        var missingLevels = calls with { State = DeviceState.Unknown, Percent = null };
        Check(scanning.CompleteRead(priorInventory, priorInventory with { Communications = missingLevels }, true, "Array", 250) ==
            priorInventory && scanning.NextRetry == 1250, "An endpoint ID alone does not prove audio is readable");
        Check(scanning.CompleteRead(priorInventory, defaultsOnly, true, "Array", 300) == defaultsOnly &&
            scanning.NextRetry == long.MaxValue, "A successful rescan accepts removals and cancels retries");
        var recovering = new AudioDevices(true);
        Check(recovering.OnReadFailure(splitInput, 0, new(default, Communications: activeCalls)) ==
            splitInput with { Communications = activeCalls }, "A failed ordinary lookup must not mask an F9 change");
        Check(recovering.OnReadFailure(splitInput, 20, new(ordinary with { Percent = 22 })) ==
            splitInput with { Default = ordinary with { Percent = 22 } }, "An unreadable communications role must not freeze ordinary volume");
        Check(recovering.OnReadFailure(new(ordinary), 30, new(default, Communications: ordinary with { Percent = 33 }))
            is { Default.Percent: 33, Communications: null }, "A shared endpoint can refresh through either role without duplicating controls");

        var microphone = new AudioDevices(true);
        var prior = new AudioSnapshot(new(DeviceState.Clear, "Array"), Communications: mutedEndpoint);
        Check(microphone.OnReadFailure(prior, 0) == prior && microphone.NextRetry == 250 &&
            microphone.OnReadFailure(prior, 50) == prior && microphone.NextRetry == 250 &&
            microphone.OnReadFailure(prior, 250) == prior && microphone.NextRetry == 1250 &&
            microphone.OnReadFailure(prior, 1250) == default && microphone.NextRetry == long.MaxValue,
            "Transient errors preserve the communications mic, then expire to unknown after two retries");

        var partial = prior with { Communications = new AudioReading() };
        Check(microphone.OnReadFailure(prior, 1500, partial) == partial,
            "A persistent communications failure keeps the ordinary device available without using it for the mic pin");

        string communications = "Old communications";
        var split = AudioRoleSelection.Select("Headset",
            role => role == communicationsRole ? communications : throw new InvalidOperationException("Read unrelated role"),
            (device, role) => role == communicationsRole && (communications = device) == device, communicationsOnly: true);
        Check(split == AudioSelectionResult.Selected && communications == "Headset",
            "Choosing the communications device touches only that role");
        var rollback = AudioRoleSelection.Select("New", _ => communications,
            (device, role) =>
            {
                Check(role == communicationsRole, "Communications rollback never writes multimedia");
                communications = device;
                return device != "New";
            }, communicationsOnly: true);
        Check(rollback == AudioSelectionResult.Failed && communications == "Headset",
            "A failed communications write that took effect is rolled back");

        foreach (var role in new[] { AudioDeviceRole.Default, AudioDeviceRole.Communications })
        {
            var target = new AudioReading(DeviceState.Clear, "Test", role.ToString(), "Endpoint", 50);
            var writes = 0;
            bool WriteEndpoint(string endpoint) => ++writes == 1 && endpoint == "Endpoint";
            Check(AudioDevices.TryChangeAudio(target, role, current => current.ToString(), WriteEndpoint) &&
                !AudioDevices.TryChangeAudio(target, role, _ => "Replacement", WriteEndpoint) && writes == 1,
                $"Only the current {role} endpoint accepts a volume or mute write");
        }

        string communicationsAfterFailure = "Old communications";
        var failedSelection = AudioRoleSelection.Select("Selected device",
            role => role == multimedia ? "Old default" : communicationsAfterFailure,
            (device, role) =>
            {
                // Another app chose the target as communications default while the multimedia write failed.
                communicationsAfterFailure = role == multimedia ? "Selected device" : device;
                return role != multimedia;
            });
        Check(failedSelection == AudioSelectionResult.Failed && communicationsAfterFailure == "Selected device",
            "Rollback leaves a communications role alone when its write was never attempted");

        var primaryId = "Original";
        var callsId = "Original calls";
        var interrupted = AudioRoleSelection.Select("Target", role => role == multimedia ? primaryId : callsId,
            (device, role) =>
            {
                Check(role == multimedia, "A concurrent communications change must not be overwritten");
                primaryId = device;
                callsId = "New headset";
                return true;
            });
        Check(interrupted == AudioSelectionResult.Failed && primaryId == "Original" && callsId == "New headset",
            "An intervening headset change rolls back only our multimedia write");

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

            var result = AudioRoleSelection.Select(selected, role => defaults[role], Write);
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

using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CmdPalAvControls;
using Microsoft.CommandPalette.Extensions;

internal static partial class Checks
{
    internal static async Task RunDockChecksAsync()
    {
        CheckFormSubmissions();

        var provider = new CmdPalAvControlsCommandsProvider(startMonitoring: false);
        try
        {
            var bands = provider.GetDockBands();
            if (bands is not [{ Command: IListPage speakerPin }, { Command: IListPage micPin }, { Command: IListPage cameraPin }] ||
                speakerPin.GetItems() is not [{ Command: IContentPage speaker }] ||
                micPin.GetItems() is not [{ Command: IContentPage mic }] ||
                cameraPin.GetItems() is not [{ Command: IContentPage camera }])
            {
                throw new InvalidOperationException("Expected three independent Dock pins with one flyout each.");
            }

            IListItem[] CurrentItems() => [speakerPin.GetItems()[0], micPin.GetItems()[0], cameraPin.GetItems()[0]];
            for (int index = 0; index < bands.Length; index++)
            {
                Check(bands[index].Icon?.Light.Icon is { Length: > 0 }, "Picker icon");
            }

            Check(speakerPin.Id == "CmdPalAvControls.speaker.dock" && micPin.Id == "CmdPalAvControls.mic.dock" &&
                cameraPin.Id == "CmdPalAvControls.camera.dock" &&
                bands[0].Title == "Speaker" && bands[1].Title == "Microphone" && bands[2].Title == "Camera",
                "Each control has its own discoverable dock band and stable ID");
            Check(mic.Id == "CmdPalAvControls.mic" &&
                camera.Id == "CmdPalAvControls.camera" && speaker.Id == "CmdPalAvControls.speaker",
                "Stable flyout command IDs");
            foreach (var (page, glyph) in new[] { (speaker, "SpeakerClear"), (mic, "MicClear"), (camera, "CameraClear") })
            {
                Check(page.Icon?.Light.Icon.EndsWith(glyph + ".Light.svg", StringComparison.Ordinal) == true &&
                    page.Icon.Dark.Icon.EndsWith(glyph + ".Dark.svg", StringComparison.Ordinal),
                    "Each flyout supplies its theme-aware header glyph through the native page icon");
            }
            Check(mic.Commands.Length == 2 && speaker.Commands.Length == 2, "Unknown audio cannot be changed");

            AudioReading input = new(DeviceState.Clear, "Built-in array (AMD Audio Device)", "Input_ID", "InputEndpoint", 50);
            AudioReading output = new(DeviceState.Clear, "Speakers (Soundwire Speakers)", "Output_ID", "OutputEndpoint", 42);
            AvDeviceSnapshot sample = new(new(input,
                [new("Built-in array (AMD Audio Device)", "Input_ID", true, true),
                    new("Microphone (USB Audio (Dock))", "Comm#ID", false)]),
                new(output, [new("Default speakers", "Output_ID", true, true), new("USB output", "USB_ID", false)]),
                [new("Onboard webcam", "Onboard_ID", DeviceState.Blocked, true),
                    new("USB webcam", "USB_Camera_ID", DeviceState.Blocked, false)]);

            Check(input.IsCurrent("input_id") && !input.IsCurrent("Other_ID") && !input.IsCurrent(null),
                "Audio controls must target only the displayed endpoint");

            int audioRebuilds = 0;
            int cameraRebuilds = 0;
            int cameraIconChanges = 0;
            int micIconChanges = 0;
            int speakerIconChanges = 0;
            string? inputCardAtPublish = null;
            var originalAudioItems = CurrentItems();
            speakerPin.ItemsChanged += (_, _) => audioRebuilds++;
            micPin.ItemsChanged += (_, _) => audioRebuilds++;
            cameraPin.ItemsChanged += (_, _) => cameraRebuilds++;
            originalAudioItems[2].PropChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(IListItem.Icon))
                {
                    cameraIconChanges++;
                }
            };
            originalAudioItems[0].PropChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(IListItem.Icon))
                {
                    speakerIconChanges++;
                }
            };
            originalAudioItems[1].PropChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(IListItem.Icon))
                {
                    micIconChanges++;
                    inputCardAtPublish = Card(mic);
                }
            };

            provider.Apply(sample);
            Check(ReferenceEquals(originalAudioItems[0], CurrentItems()[0]) && ReferenceEquals(originalAudioItems[1], CurrentItems()[1]) &&
                audioRebuilds == 0 && cameraRebuilds == 0 && cameraIconChanges == 1 && speakerIconChanges == 1 && micIconChanges == 1 &&
                inputCardAtPublish?.Contains("Built-in array") == true, "Details update before the existing pinned audio items are notified");
            var items = CurrentItems();
            Check(items[0].Title == "42%" &&
                items[1].Title == "50%" &&
                items[1].Icon?.Light.Icon.Contains("MicClear.Light") == true &&
                items[2].Title == "Off", "Dock labels show only volume or camera state");
            var muteId = CheckFlyoutLayout(mic, speaker, camera);

            var outputCard = Card(speaker);
            provider.Apply(sample with { Output = sample.Output with { Devices = [.. sample.Output.Devices!] } });
            Check(outputCard == Card(speaker) && audioRebuilds == 0 && cameraRebuilds == 0 && cameraIconChanges == 1 && micIconChanges == 1 && speakerIconChanges == 1, "An equivalent inventory does not update the Dock");
            provider.Apply(sample with {
                Cameras = [sample.Cameras![0] with { State = DeviceState.Unknown }, sample.Cameras[1]] });
            Check(audioRebuilds == 0 && cameraRebuilds == 0 && cameraIconChanges == 2 && CurrentItems()[2].Title == "Unknown" &&
                ReferenceEquals(items[0], CurrentItems()[0]) && ReferenceEquals(items[1], CurrentItems()[1]),
                "Replacing a stale camera reading leaves audio items alone");

            provider.Apply(sample with { Cameras = [] });
            Check(Card(camera).Contains("No monitored camera") && audioRebuilds == 0 && cameraRebuilds == 0 && cameraIconChanges == 2,
                "An empty camera list falls back to the current monitor status without replacing the Dock icon");

            provider.Apply(sample with { Cameras = [], CameraInventoryIncomplete = true });
            Check(Card(camera).Contains("Camera availability unknown") && CurrentItems()[2].Title == "Unknown",
                "An empty inventory during camera recovery shows unknown availability");
            provider.Apply(sample with { Cameras = [] });
            Check(Card(camera).Contains("No monitored camera"),
                "Completing inventory refreshes the flyout even when the camera list is still empty");

            provider.Apply(sample with
            {
                Cameras = [],
                Input = sample.Input with { Default = input with { State = DeviceState.Blocked } },
                Output = sample.Output with { Default = output with { State = DeviceState.Blocked } },
            });
            Check(audioRebuilds == 0 && cameraRebuilds == 0 && cameraIconChanges == 2 && micIconChanges == 2 && speakerIconChanges == 2 &&
                CurrentItems()[1].Title == "50%" &&
                CurrentItems()[1].Icon?.Light.Icon.Contains("MicBlocked.Light") == true &&
                CurrentItems()[0].Title == "42%" &&
                CurrentItems()[0].Icon?.Light.Icon.Contains("SpeakerBlockedLow.Light") == true,
                "Selected mic and speaker publish mute changes at unchanged volumes");
            Check(Card(mic).Contains("\"title\":\"Unmute\""), "Muted input offers Unmute");
            var disabled = sample with
            {
                Cameras = [new("Disabled camera", "Disabled_ID", DeviceState.Unknown, false, IsDisabled: true)],
            };
            provider.Apply(disabled);
            Check(CurrentItems()[2].Title == "Disabled" && Card(camera).Contains("Disabled camera") &&
                CurrentItems()[2].Icon?.Light.Icon.Contains("CameraBlocked.Light") == true,
                "Windows-disabled cameras have a distinct row and Dock label");
            provider.Apply(disabled with { CameraInventoryIncomplete = true });
            Check(CurrentItems()[2].Title == "Unknown" && Card(camera).Contains("Disabled camera") &&
                CurrentItems()[2].Icon?.Light.Icon.Contains("CameraUnknown.Light") == true,
                "A failed inventory preserves known rows without claiming all cameras are disabled");
            provider.Apply(disabled);
            Check(CurrentItems()[2].Title == "Disabled", "Inventory recovery updates the pin even when its rows are unchanged");
            provider.Apply(disabled with
            {
                Cameras = [.. disabled.Cameras!, new("Active camera", "Active_ID", DeviceState.Clear, false, Streaming: true)],
                CameraInventoryIncomplete = true,
            });
            Check(CurrentItems()[2].Title == "Active", "A confirmed active camera remains the highest state during partial inventory");
            provider.Apply(disabled);
            var cameraItem = CurrentItems()[2];
            var cleared = sample with { Cameras = [sample.Cameras![0] with { State = DeviceState.Clear, Streaming = false }] };
            cameraItem.PropChanged += FailOnce;
            provider.PublishSnapshot(cleared);
            provider.PublishSnapshot(cleared);
            Check(CurrentItems()[2].Title == "Inactive" && ReferenceEquals(cameraItem, CurrentItems()[2]),
                "A failed host notification is recoverable on the same pinned camera item");
            provider.Apply(sample);
            Check(CurrentItems()[2].Title == "Off" && ReferenceEquals(cameraItem, CurrentItems()[2]) &&
                cameraItem.Icon?.Light.Icon.Contains("CameraBlocked.Light") == true,
                "The shutter updates the existing camera pin and selects the slashed icon");
            void FailOnce(object sender, IPropChangedEventArgs args)
            {
                cameraItem.PropChanged -= FailOnce;
                throw new InvalidOperationException("Simulated host notification failure");
            }

            // A volume-only update within the current artwork bucket must not refresh the icon.
            var micChanges = micIconChanges;
            var speakerChanges = speakerIconChanges;
            provider.Apply(sample with { Input = sample.Input with { Default = input with { Percent = 51 } }, Output = sample.Output with { Default = output with { Percent = 43 } } });
            Check(micIconChanges == micChanges && speakerIconChanges == speakerChanges &&
                CurrentItems()[0].Title == "43%" && CurrentItems()[1].Title == "51%",
                "Volume-only updates preserve unchanged audio artwork");

            provider.Apply(sample with { Input = sample.Input with { Default = input with { State = DeviceState.Blocked } } });
            using var mutedCard = JsonDocument.Parse(Card(mic));
            var unmute = AudioControls(mutedCard.RootElement.GetProperty("body"))[6];
            var unmuteId = ButtonAction(unmute).GetProperty("id").GetString();
            Check(ButtonHasIcon(unmute, "FlyoutMicBlocked") &&
                unmute.GetProperty("backgroundImage").GetProperty("url").GetString() == CmdPalAvControlsPage.IconUrl("FlyoutMutePressed", false) &&
                ButtonAction(unmute).GetProperty("title").GetString() == "Unmute",
                "The muted microphone keeps its mute glyph and gets a pressed background and an Unmute action");

            Check(muteId != unmuteId && !Card(mic).Contains(muteId!),
                "A stale Mute action cannot invoke Unmute after an endpoint update");

            provider.Apply(sample with
            {
                Input = new(input,
                    [new("Array (Input 10)", "Input_ID", true, true), new("Headset (input 2)", "OtherInput_ID", false)]),
                Output = new(output,
                    [new("Output 10", "Output_ID", true, true), new("output 2", "OtherOutput_ID", false)]),
                Cameras = [new("Camera 10", "Onboard_ID", DeviceState.Blocked, true),
                    new("camera 2", "OtherCamera_ID", DeviceState.Clear, false)],
            });
            Check(RowNames(mic, hasVolume: true) is ["input 2", "Input 10"] &&
                RowNames(speaker, hasVolume: true) is ["output 2", "Output 10"] &&
                RowNames(camera, hasVolume: false) is ["camera 2", "Camera 10"] &&
                Card(camera).Contains("\"text\":\"Inactive\""),
                "All three flyouts sort by name and number independently of roles");

            provider.Apply(sample with
            {
                Input = new(input with { Name = "input 2", InterfaceId = "OtherInput_ID" },
                    [new("Headset (input 2)", "OtherInput_ID", true), new("Array (Input 10)", "Input_ID", false)]),
                Output = new(output with { Name = "output 2", InterfaceId = "OtherOutput_ID" },
                    [new("output 2", "OtherOutput_ID", true), new("Output 10", "Output_ID", false)]),
                Cameras = [new("camera 2", "OtherCamera_ID", DeviceState.Blocked, true),
                    new("Camera 10", "Onboard_ID", DeviceState.Clear, false)],
            });
            Check(RowNames(mic, hasVolume: true) is ["input 2", "Input 10"] &&
                RowNames(speaker, hasVolume: true) is ["output 2", "Output 10"] &&
                RowNames(camera, hasVolume: false) is ["camera 2", "Camera 10"],
                "Changing the selected or monitored device leaves every row in place");

            CheckStatusMappings(provider, sample, speakerPin, cameraPin, camera);
            CheckSplitRoles(provider, sample, mic, speaker);

            var calls = new AudioReading(DeviceState.Blocked, "Headset", "Comm#ID", "OtherMic", 28);
            var split = sample with
            {
                Input = sample.Input with { Communications = calls },
                Output = sample.Output with { Communications = calls with { InterfaceId = "USB_ID", EndpointId = "OtherSpeaker" } },
            };
            provider.Apply(split);
            Check(micPin.GetItems()[0].Title == "28%" && micPin.GetItems()[0].Icon?.Light.Icon.Contains("MicBlocked.Light") == true &&
                speakerPin.GetItems()[0].Title == "42%" && speakerPin.GetItems()[0].Icon?.Light.Icon.Contains("SpeakerLow.Light") == true,
                "Split pins follow the communications microphone and ordinary speaker");
            provider.Apply(split with { Input = split.Input with { Communications = calls with { State = DeviceState.Clear } } });
            Check(micPin.GetItems()[0].Icon?.Light.Icon.Contains("MicClear.Light") == true,
                "A communications mute event alone updates the microphone slash");
            provider.Apply(sample);
            Check(micPin.GetItems()[0].Title == "50%" && micPin.GetItems()[0].Icon?.Light.Icon.Contains("MicClear.Light") == true,
                "Rejoining input roles restores the shared reading");
            provider.Apply(sample with { Input = sample.Input with { Communications = new AudioReading() } });
            Check(micPin.GetItems()[0].Title == "Unknown" && Card(mic).Contains("50%"),
                "An unavailable communications microphone never displays the ordinary level on the pin");
            CheckFlyoutVariants(provider, sample, micPin, mic, speaker);
        }
        finally
        {
            await provider.Stop();
        }
    }
}

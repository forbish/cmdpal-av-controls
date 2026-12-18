using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using CmdPalAvControls;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

internal static partial class Checks
{
    private static void CheckFormSubmissions()
    {
        var actionPage = new CmdPalAvControlsPage("test", "Test");
        var form = (IFormContent)actionPage.GetContent()[0];
        int submissions = 0;
        var actionResult = CommandResult.KeepOpen();
        ICommandResult HandleSubmission()
        {
            submissions++;
            return actionResult;
        }

        actionPage.SetCard([], new Dictionary<string, Func<ICommandResult>> { ["current"] = HandleSubmission });
        Check(ReferenceEquals(form.SubmitForm("{}", """{"action":"current"}"""), actionResult),
            "A current submit action reaches its handler");
        actionPage.SetCard([], new Dictionary<string, Func<ICommandResult>> { ["replacement"] = HandleSubmission });
        _ = form.SubmitForm("{}", """{"action":"current"}""");
        _ = form.SubmitForm("{}", "{malformed");
        Check(submissions == 1, "Stale actions and malformed payloads are ignored");
    }

    private static string? CheckFlyoutLayout(IContentPage mic, IContentPage speaker, IContentPage camera)
    {
        var rows = new DockFlyouts.AudioDeviceRows();
        AudioDeviceEntry[] inventory = [new("Speakers (Adapter)", "speakers", true)];
        var reading = new AudioReading(DeviceState.Clear, "Speakers (Adapter)", "speakers", Percent: 20);
        var original = rows.Get(inventory);
        Check(ReferenceEquals(original, rows.Get([.. inventory])),
            "Volume refreshes reuse the parsed and sorted device rows");
        AudioDeviceEntry[] withoutDefault = [new("Headphones (Dock)", "headphones", false)];
        var fallback = AudioDevices.CreateSnapshot(reading, withoutDefault, null, shared: true);
        Check(rows.Get(fallback.Devices) is [{ Device: { IsDefault: true, IsCommunications: true } }, _],
            "A shared role missing from inventory is displayed once");
        var other = reading with { Name = "Headset", InterfaceId = "other" };
        var missing = AudioDevices.CreateSnapshot(reading, [], other, shared: false);
        Check(missing.Devices is [{ IsDefault: true }, { IsDefault: false, IsCommunications: true }] &&
            AudioDevices.CreateSnapshot(reading, inventory, other, shared: false).Devices?.Length == 2,
            "Both split defaults survive unavailable or partial enumeration without duplicate rows");

        using var micCard = JsonDocument.Parse(Card(mic));
        var body = micCard.RootElement.GetProperty("body");
        var controls = AudioControls(body);
        var volumeSection = body[0].GetProperty("items");
        Check(controls.GetArrayLength() == 7 && controls[0].GetProperty("width").GetString() == "66px" &&
            controls[0].GetProperty("items")[0].GetProperty("text").GetString() == "50%" &&
            !controls[6].TryGetProperty("backgroundImage", out _) &&
            ButtonAction(controls[2]).GetProperty("title").GetString() == "Volume up" &&
            ButtonAction(controls[4]).GetProperty("title").GetString() == "Volume down" &&
            ButtonAction(controls[6]).GetProperty("title").GetString() == "Mute" &&
            ButtonAction(controls[2]).GetProperty("id").GetString() == "volume:2:Input_ID" &&
            ButtonAction(controls[4]).GetProperty("id").GetString() == "volume:-2:Input_ID" &&
            ButtonHasIcon(controls[2], "FlyoutAdd") && ButtonHasIcon(controls[4], "FlyoutSubtract") &&
            ButtonHasIcon(controls[6], "FlyoutMicBlocked"),
            "The volume row shows plus, minus, and the mute action in that order");

        var muteId = ButtonAction(controls[6]).GetProperty("id").GetString();
        Check(IsSpacer(controls[1], "8px") && IsSpacer(controls[3], "4px") && IsSpacer(controls[5], "4px") &&
            new[] { controls[2], controls[4], controls[6] }.All(button =>
                button.GetProperty("width").GetString() == "36px" &&
                button.GetProperty("minHeight").GetString() == controls[0].GetProperty("minHeight").GetString() &&
                button.GetProperty("spacing").GetString() == "none" &&
                !button.TryGetProperty("style", out _)) &&
            body[1].GetProperty("minHeight").GetString() == "64px",
            "The equal-width icon buttons are separated from the volume readout");
        Check(HasIcon(RowContent(body[1]).GetProperty("columns")[0].GetProperty("items")[0], "FlyoutSelected") &&
            HasIcon(RowContent(body[2]).GetProperty("columns")[0].GetProperty("items")[0], "FlyoutUnselected") &&
            RowCommand(body[2]).GetProperty("selectAction").GetProperty("type").GetString() == "Action.Submit" &&
            !ButtonAction(RowCommand(body[2])).TryGetProperty("title", out _) &&
            !ButtonAction(RowCommand(body[1])).TryGetProperty("title", out _) &&
            !body[2].TryGetProperty("selectAction", out _),
            "Fluent radio marks show selection without covering the Settings button");
        Check(RowCommand(body[1]).GetProperty("selectAction").GetProperty("type").GetString() == "Action.Submit",
            "The selected mic can be reselected to align Windows input roles");
        CheckSettings(body[1], "ms-settings:sound-properties?interfaceId=Input_ID");
        CheckSettings(body[2], "ms-settings:sound-properties?interfaceId=Comm%23ID");
        using var speakerCard = JsonDocument.Parse(Card(speaker));
        Check(RowCommand(speakerCard.RootElement.GetProperty("body")[1]).GetProperty("selectAction").GetProperty("type").GetString() == "Action.Submit",
            "The selected speaker can be reselected to align Windows output roles");
        CheckSettings(speakerCard.RootElement.GetProperty("body")[1], "ms-settings:sound-properties?interfaceId=Output_ID");
        CheckSettings(speakerCard.RootElement.GetProperty("body")[2], "ms-settings:sound-properties?interfaceId=USB_ID");
        foreach (var column in body[1].GetProperty("columns").EnumerateArray())
        {
            Check(column.GetProperty("verticalContentAlignment").GetString() == "Center" &&
                column.GetProperty("minHeight").GetString() == "64px", "Audio columns center within the taller row");
        }
        var selectedLabels = RowLabels(body[1]);
        var availableLabels = RowLabels(body[2]);
        Check(selectedLabels.GetArrayLength() == 3 && ReadLabel(selectedLabels[2]) == "Default device" &&
            ReadLabel(selectedLabels[0]) == "**Built-in array**" &&
            ReadLabel(selectedLabels[1]) == "AMD Audio Device" &&
            ReadLabel(availableLabels[0]) == "**Microphone**" &&
            ReadLabel(availableLabels[1]) == "USB Audio (Dock)",
            "Device rows put the device type above the device name inside the row action");
        using var cameraCard = JsonDocument.Parse(Card(camera));
        var cameraBody = cameraCard.RootElement.GetProperty("body");
        var speakerHeadings = speakerCard.RootElement.GetProperty("body")[0].GetProperty("items");
        var volumeHeading = volumeSection[0];
        var headingStyle = HeadingStyle(volumeHeading);
        Check(volumeHeading.GetProperty("text").GetString() == "Volume" &&
            speakerHeadings[0].GetProperty("text").GetString() == "Volume" &&
            headingStyle.SequenceEqual(HeadingStyle(speakerHeadings[0])) &&
            new[] { volumeSection[2], speakerHeadings[2], cameraBody[0] }.All(deviceHeading =>
                deviceHeading.GetProperty("text").GetString() == "Device" &&
                headingStyle.SequenceEqual(HeadingStyle(deviceHeading))),
            "Volume and Device use the same text styling across all flyouts");
        var cameraRows = cameraBody.EnumerateArray().Skip(1).ToArray();
        var onboardColumns = RowContent(cameraRows[0]).GetProperty("columns");
        var externalColumns = RowContent(cameraRows[1]).GetProperty("columns");
        Check(cameraRows.Length == 2 &&
            onboardColumns[0].GetProperty("items")[0].GetProperty("type").GetString() == "Image" &&
            externalColumns[0].GetProperty("items")[0].GetProperty("url").GetString()?.StartsWith("data:image/png;base64,", StringComparison.Ordinal) == true &&
            !RowCommand(cameraRows[0]).TryGetProperty("selectAction", out _) &&
            RowLabels(cameraRows[0])[0].GetProperty("inlines")[0].GetProperty("weight").GetString() == "Bolder" &&
            ReadLabel(RowLabels(cameraRows[0])[0]) == "Onboard webcam" &&
            ReadLabel(RowLabels(cameraRows[0])[1]) == "Off",
            "Camera rows show the camera name above the current status");
        Check(camera.Commands is [ICommandContextItem { Title: "Open Camera Settings", Command.Name: "Open Camera Settings" }],
            "The camera footer offers only Open Camera Settings");
        CheckSettings(cameraRows[0], "ms-settings:camera?cameraId=Onboard_ID");
        CheckSettings(cameraRows[1], "ms-settings:camera?cameraId=USB_Camera_ID");
        foreach (var column in cameraRows[0].GetProperty("columns").EnumerateArray())
        {
            Check(column.GetProperty("verticalContentAlignment").GetString() == "Center" &&
                column.GetProperty("minHeight").GetString() == "64px", "Camera columns match the device row height");
        }
        Check(speaker.Commands is [ICommandContextItem { Title: "Open Sound Settings", Command.Name: "Open Sound Settings" }, ICommandContextItem { Title: "Open Volume Mixer" }] &&
            mic.Commands is [ICommandContextItem { Title: "Open Sound Settings", Command.Name: "Open Sound Settings" }, ICommandContextItem { Title: "Open Volume Mixer" }] &&
            ButtonHasIcon(AudioControls(speakerCard.RootElement.GetProperty("body"))[6], "FlyoutSpeakerBlockedLow"),
            "The speaker mute action preserves the wave count, and the footer keeps Sound settings");
        return muteId;
    }

    private static void CheckFlyoutVariants(CmdPalAvControlsCommandsProvider provider, AvDeviceSnapshot sample,
        IListPage micPin, IContentPage mic, IContentPage speaker)
    {
        const string jack = "Microphone on SoundWire Device (3- Realtek Audio Jack)";
        var jackSample = sample with
        {
            Input = new(sample.Input.Default with { Name = jack }, [new(jack, "Input_ID", true)]),
        };
        provider.Apply(jackSample);
        using var jackCard = JsonDocument.Parse(Card(mic));
        var jackName = RowLabels(jackCard.RootElement.GetProperty("body")[1])[1];
        Check(ReadLabel(jackName) == "Realtek Audio Jack" &&
            micPin.GetItems()[0].Title == "50%",
            "A unique jack omits the Windows instance prefix in the row");
        provider.Apply(jackSample with
        {
            Input = jackSample.Input with { Devices = [new(jack, "Input_ID", true), new("Microphone (2- Realtek audio jack)", "Duplicate_ID", false)] },
        });
        Check(RowNames(mic, hasVolume: true) is ["2- Realtek audio jack", "3- Realtek Audio Jack"] &&
            micPin.GetItems()[0].Title == "50%",
            "Instance prefixes remain when names differ only in casing");

        provider.Apply(jackSample with
        {
            Input = jackSample.Input with { Devices = [new("Headset (USB) (Adapter (Dock))", "Input_ID", true)] },
        });
        using var namedCard = JsonDocument.Parse(Card(mic));
        var namedLabels = RowLabels(namedCard.RootElement.GetProperty("body")[1]);
        Check(ReadLabel(namedLabels[0]) == "**Headset (USB)**" && ReadLabel(namedLabels[1]) == "Adapter (Dock)",
            "Device and adapter labels both preserve their own parentheses");

        var unknownMute = jackSample.Input.Default with { State = DeviceState.Unknown };
        provider.Apply(jackSample with { Input = jackSample.Input with { Default = unknownMute } });
        Check(!Card(mic).Contains("\"title\":\"Mute\"") && Card(mic).Contains("\"title\":\"Volume up\""),
            "A failed mute read hides mute but preserves working volume controls");
        provider.Apply(jackSample with { Input = jackSample.Input with { Default = jackSample.Input.Default with { Percent = null } } });
        Check(Card(mic).Contains("\"title\":\"Mute\"") && !Card(mic).Contains("\"title\":\"Volume up\""),
            "A failed volume read hides volume controls but preserves mute");

        var volumeId = ReadVolumeActionId(speaker);
        provider.Apply(jackSample with { Output = jackSample.Output with { Default = jackSample.Output.Default with { Percent = 49 } } });
        Check(volumeId == ReadVolumeActionId(speaker),
            "A level change on the same endpoint keeps the volume action ID");
        provider.Apply(jackSample with
        {
            Output = new(jackSample.Output.Default with { InterfaceId = "Other_ID", EndpointId = "OtherEndpoint", Percent = 49 },
                [new("Other speakers", "Other_ID", true)]),
        });
        Check(volumeId != ReadVolumeActionId(speaker),
            "A default device change replaces the volume action ID even when its percentage is the same");

        provider.Apply(sample, dark: true);
        using var darkMic = JsonDocument.Parse(Card(mic));
        var darkRows = darkMic.RootElement.GetProperty("body");
        Check(ButtonHasIcon(AudioControls(darkRows)[2], "FlyoutAdd", dark: true) &&
            HasIcon(RowContent(darkRows[1]).GetProperty("columns")[0].GetProperty("items")[0], "FlyoutSelected", dark: true) &&
            ButtonHasIcon(darkRows[1].GetProperty("columns")[2], "FlyoutSettings", dark: true),
            "A theme change uses the white icon variants for all flyout controls");
        provider.Apply(sample, dark: false);
        using var lightMic = JsonDocument.Parse(Card(mic));
        Check(ButtonHasIcon(AudioControls(lightMic.RootElement.GetProperty("body"))[2], "FlyoutAdd"),
            "Switching back to light mode uses the black icon variants");
    }

    private static void CheckSplitRoles(CmdPalAvControlsCommandsProvider provider, AvDeviceSnapshot sample,
        IContentPage mic, IContentPage speaker)
    {
        foreach (bool input in new[] { true, false })
        {
            var page = input ? mic : speaker;
            var audio = input ? sample.Input : sample.Output;
            AvDeviceSnapshot WithAudio(AudioSnapshot value) =>
                input ? sample with { Input = value } : sample with { Output = value };
            var devices = audio.Devices!.ToArray();
            devices[0] = devices[0] with { IsCommunications = false };
            devices[1] = devices[1] with { IsCommunications = true };
            var secondary = new AudioReading(DeviceState.Blocked, devices[1].Name, devices[1].InterfaceId, "Secondary", 28);
            var split = new AudioSnapshot(audio.Default, devices, secondary);
            provider.Apply(WithAudio(split));
            using var card = JsonDocument.Parse(Card(page));
            var body = card.RootElement.GetProperty("body");
            var sections = body[0].GetProperty("items")[0].GetProperty("columns");
            var secondaryItems = sections[2].GetProperty("items");
            Check(secondaryItems.GetArrayLength() == 2 &&
                secondaryItems[0].GetProperty("text").GetString() == "Communications Volume",
                "The communications controls have a single-line heading");
            var secondaryControls = secondaryItems[1].GetProperty("columns");
            Check(IsSpacer(sections[1], "86px") && sections[0].GetProperty("verticalContentAlignment").GetString() == "Bottom" &&
                secondaryControls[0].GetProperty("items")[0].GetProperty("text").GetString() == "28%" &&
                ButtonAction(secondaryControls[2]).GetProperty("id").GetString() == $"communications:volume:2:{secondary.InterfaceId}" &&
                ButtonAction(secondaryControls[6]).GetProperty("title").GetString() == "Unmute",
                "Split endpoints get independent controls under aligned headings");
            Check(HasIcon(RowContent(body[1]).GetProperty("columns")[0].GetProperty("items")[0], "FlyoutSelected") &&
                HasIcon(RowContent(body[2]).GetProperty("columns")[0].GetProperty("items")[0], "FlyoutUnselected"),
                "Only the ordinary default has a selected radio when roles are split");
            Check(ReadLabel(RowLabels(body[1])[input ? 2 : 1]) == "Default device" &&
                ReadLabel(RowLabels(body[2])[input ? 2 : 1]) == "Default communications device", "Each split default shows its own role");
            var form = (IFormContent)page.GetContent()[0];
            var open = RowCommand(body[2]).GetProperty("selectAction").GetProperty("data").GetRawText();
            _ = form.SubmitForm("{}", open);
            using var menu = JsonDocument.Parse(form.TemplateJson);
            Check(page.Commands is [ICommandContextItem { Title: "Open Device Properties" }], "The role menu targets device properties");
            var choices = menu.RootElement.GetProperty("body");
            Check(choices[1].GetProperty("text").GetString() == (input ? "USB Audio (Dock)" : "USB output") &&
                choices[1].GetProperty("weight").GetString() == "Bolder", "The submenu heading uses the device name alone");
            CheckRoleChoice(choices[2], "FlyoutDefault", "Set as default device");
            CheckRoleChoice(choices[3], "FlyoutCommunications", "Set as default communications device");
            var originalMenu = form.TemplateJson;
            provider.Apply(WithAudio(split with { Communications = secondary with { Percent = 30 } }));
            Check(ReferenceEquals(originalMenu, form.TemplateJson), "Volume changes reuse the open submenu");
            var renamed = devices[1] with { Name = "Renamed" };
            provider.Apply(WithAudio(split with { Devices = [devices[0], renamed], Communications = secondary with { Percent = 30 } }));
            Check(form.TemplateJson.Contains("Renamed") && form.TemplateJson.Contains("Set as default device"),
                "A renamed target updates its open submenu");
            _ = form.SubmitForm("{}", """{"action":"back"}""");
            Check(form.TemplateJson.Contains("30%") && page.Commands.Length == 2, "Back displays the latest endpoint state");
            _ = form.SubmitForm("{}", open);
            Check(Card(page).Contains("30%") && page.Commands.Length == 2, "Reopening resets the submenu and footer");
            _ = form.SubmitForm("{}", open);
            provider.Apply(WithAudio(audio with { Devices = [audio.Devices![0]] }));
            Check(!form.TemplateJson.Contains("Set as default device") && !form.TemplateJson.Contains("communications:volume"),
                "Removing the target closes its role menu and rejoining the defaults removes secondary controls");
            provider.Apply(sample);
        }
    }

    private static void CheckRoleChoice(JsonElement row, string asset, string label) =>
        Check(row.GetProperty("columns").GetArrayLength() == 1 &&
            HasIcon(RowContent(row).GetProperty("columns")[0].GetProperty("items")[0], asset) &&
            ReadLabel(RowLabels(row)[0]) == label &&
            !ButtonAction(RowCommand(row)).TryGetProperty("title", out _),
            $"The {label} action covers its icon and label");

    static string Card(IContentPage page) => ((IFormContent)page.GetContent()[0]).TemplateJson;

    private static IEnumerable<(string Name, string Value)> HeadingStyle(JsonElement heading) =>
        heading.EnumerateObject()
            .Where(property => property.Name is not ("text" or "spacing"))
            .Select(property => (property.Name, property.Value.GetRawText()));

    static JsonElement RowCommand(JsonElement row) =>
        row.GetProperty("columns")[0];

    static JsonElement RowContent(JsonElement row) =>
        RowCommand(row).GetProperty("items")[0];

    static JsonElement RowLabels(JsonElement row)
    {
        var labels = RowContent(row).GetProperty("columns")[1].GetProperty("items");
        if (RowCommand(row).TryGetProperty("selectAction", out _))
        {
            Check(labels.GetArrayLength() == 1 && labels[0].GetProperty("type").GetString() == "FactSet" &&
                !labels[0].TryGetProperty("selectAction", out _),
                "Clickable rows use one non-selectable FactSet without nested actions");
            return labels[0].GetProperty("facts");
        }

        return labels;
    }

    static string? ReadLabel(JsonElement label) =>
        label.TryGetProperty("value", out var value) ? value.GetString() : label.GetProperty("inlines")[0].GetProperty("text").GetString();

    static JsonElement AudioControls(JsonElement body) =>
        body[0].GetProperty("items")[1].GetProperty("columns");

    static JsonElement ButtonAction(JsonElement column) =>
        column.GetProperty("selectAction");

    static bool ButtonHasIcon(JsonElement column, string asset, bool dark = false) =>
        HasIcon(column.GetProperty("items")[0], asset, dark);

    static bool HasIcon(JsonElement image, string asset, bool dark = false) =>
        image.GetProperty("type").GetString() == "Image" &&
        image.GetProperty("url").GetString() == "data:image/png;base64," + Convert.ToBase64String(
            System.IO.File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Controls", asset + (dark ? ".Dark.png" : ".Light.png"))));

    static string? ReadVolumeActionId(IContentPage page)
    {
        using var card = JsonDocument.Parse(Card(page));
        return ButtonAction(AudioControls(card.RootElement.GetProperty("body"))[2]).GetProperty("id").GetString();
    }

    static bool IsSpacer(JsonElement column, string width) =>
        column.GetProperty("width").GetString() == width &&
        column.GetProperty("spacing").GetString() == "none" &&
        column.GetProperty("items").GetArrayLength() == 0 &&
        !column.TryGetProperty("selectAction", out _);

    static void CheckSettings(JsonElement row, string url)
    {
        var columns = row.GetProperty("columns");
        Check(columns.GetArrayLength() == 3 && IsSpacer(columns[1], "12px"), "Settings has a non-interactive gap before it");
        var column = columns[2];
        var action = ButtonAction(column);
        Check(row.GetProperty("minHeight").GetString() == "64px" &&
            RowCommand(row).GetProperty("minHeight").GetString() == "64px" &&
            column.GetProperty("width").GetString() == "36px" &&
            column.GetProperty("minHeight").GetString() == row.GetProperty("minHeight").GetString() &&
            column.GetProperty("spacing").GetString() == "none" &&
            action.GetProperty("type").GetString() == "Action.OpenUrl" &&
            action.GetProperty("title").GetString() == "Properties" &&
            action.GetProperty("url").GetString() == url &&
            ButtonHasIcon(column, "FlyoutSettings"), $"Settings button targets {url}");
    }

    static string?[] RowNames(IContentPage page, bool hasVolume)
    {
        using var card = JsonDocument.Parse(Card(page));
        var body = card.RootElement.GetProperty("body");
        const int start = 1;
        var names = new string?[body.GetArrayLength() - start];
        for (int index = 0; index < names.Length; index++)
        {
            var labels = RowLabels(body[index + start]);
            var last = ReadLabel(labels[labels.GetArrayLength() - 1]);
            var nameIndex = labels.GetArrayLength() - (last is "Default device" or "Default communications device" ? 2 : 1);
            var name = ReadLabel(labels[hasVolume ? nameIndex : 0]);
            names[index] = hasVolume && nameIndex == 0 ? name![2..^2] : name;
        }

        return names;
    }
}

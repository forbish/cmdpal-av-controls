using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace CmdPalAvControls;

internal sealed partial class CmdPalAvControlsPage : ContentPage
{
    private static readonly ConcurrentDictionary<string, string> IconUrls = new();

    private readonly Action? _refresh;
    private readonly Action? _onOpen;
    private string? _propertiesUrl;
    private readonly CardContent _card = new() { DataJson = "{}" };

    internal CmdPalAvControlsPage(string id, string title, Action? refresh = null, Action? onOpen = null)
    {
        (Id, Name, _refresh, _onOpen) = (id, title, refresh, onOpen);
        if (onOpen != null)
        {
            Commands = AudioCommands();
        }
    }

    internal static CommandContextItem SettingsCommand(string label, string uri) =>
        new(new OpenUrlCommand(uri) { Name = label }) { Title = label };

    private static IContextItem[] AudioCommands() =>
    [
        SettingsCommand("Open Sound Settings", "ms-settings:sound"),
        SettingsCommand("Open Volume Mixer", "ms-settings:apps-volume"),
    ];

    internal void SetAudioFooter(string? propertiesUrl)
    {
        if (_propertiesUrl == propertiesUrl)
        {
            return;
        }

        Commands = propertiesUrl == null ? AudioCommands() : [SettingsCommand("Open Device Properties", propertiesUrl)];
        _propertiesUrl = propertiesUrl;
    }

    public override IContent[] GetContent()
    {
        _onOpen?.Invoke();
        RequestRefresh();
        return [_card];
    }

    internal void RequestRefresh() => _refresh?.Invoke();

    internal void SetCard(List<object> body, Dictionary<string, Func<ICommandResult>>? actions = null) =>
        _card.Update(body, actions);

    internal static object IconImage(string asset, bool dark, string? altText = null) => new
    {
        type = "Image",
        url = IconUrl(asset, dark),
        width = "24px",
        height = "24px",
        horizontalAlignment = "Center",
        altText,
    };

    internal static string IconUrl(string asset, bool dark) =>
        IconUrls.GetOrAdd(asset + (dark ? ".Dark" : ".Light"), static name => "data:image/png;base64," + Convert.ToBase64String(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "Controls", name + ".png"))));

    internal static object Column(string width, object[] items, string? minHeight = null, string? spacing = null,
        object? selectAction = null, object? backgroundImage = null) =>
        new { type = "Column", width, minHeight, spacing, verticalContentAlignment = "Center", items, selectAction, backgroundImage };

    internal static object Submit(string id, string? title = null) =>
        new { type = "Action.Submit", id, title, data = new { action = id } };

    private sealed partial class CardContent : FormContent
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        private Dictionary<string, Func<ICommandResult>>? _actions;

        internal void Update(List<object> body, Dictionary<string, Func<ICommandResult>>? actions)
        {
            var template = JsonSerializer.Serialize(new { type = "AdaptiveCard", version = "1.5", body }, Options);
            System.Threading.Volatile.Write(ref _actions, actions);
            TemplateJson = template;
        }

        public override ICommandResult SubmitForm(string inputs, string data) => SubmitForm(data);

        public override ICommandResult SubmitForm(string inputs)
        {
            var actions = System.Threading.Volatile.Read(ref _actions);
            if (actions == null || string.IsNullOrEmpty(inputs))
            {
                return CommandResult.KeepOpen();
            }

            try
            {
                using var payload = JsonDocument.Parse(inputs);
                if (payload.RootElement.ValueKind == JsonValueKind.Object &&
                    payload.RootElement.TryGetProperty("action", out var id) && id.ValueKind == JsonValueKind.String &&
                    actions.TryGetValue(id.GetString()!, out var action))
                {
                    return action();
                }
            }
            catch (JsonException)
            {
            }

            return CommandResult.KeepOpen();
        }
    }
}

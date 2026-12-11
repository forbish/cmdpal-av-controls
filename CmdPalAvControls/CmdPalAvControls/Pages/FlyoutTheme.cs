using System;
using System.IO;
using System.Text.Json;
using Windows.UI.ViewManagement;

namespace CmdPalAvControls;

internal sealed class FlyoutTheme : IDisposable
{
    private readonly UISettings _system = new();
    private readonly FileSystemWatcher? _watcher;
    private readonly Action _changed;
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Packages", "Microsoft.CommandPalette_8wekyb3d8bbwe", "LocalState", "settings.json");
    private bool? _dockDark;

    internal FlyoutTheme(Action changed)
    {
        _changed = changed;
        _system.ColorValuesChanged += SystemChanged;
        var directory = Path.GetDirectoryName(_settingsPath)!;
        if (!Directory.Exists(directory))
        {
            return;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory, "settings.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            watcher.Changed += SettingsChanged;
            watcher.Created += SettingsChanged;
            watcher.Deleted += SettingsChanged;
            watcher.Renamed += SettingsChanged;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            watcher?.Dispose();
        }
    }

    internal bool IsDark()
    {
        try
        {
            using var stream = File.Open(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var settings = JsonDocument.Parse(stream);
            _dockDark = DockOverride(settings.RootElement);
        }
        catch (FileNotFoundException)
        {
            _dockDark = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Keep the last usable preference through an in-progress settings write.
        }

        if (_dockDark is bool dockDark)
        {
            return dockDark;
        }

        var foreground = _system.GetColorValue(UIColorType.Foreground);
        return 5 * foreground.G + 2 * foreground.R + foreground.B > 8 * 128;
    }

    internal static bool? DockOverride(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("DockSettings", out var dock) ||
            dock.ValueKind != JsonValueKind.Object || !dock.TryGetProperty("Theme", out var theme) ||
            theme.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return theme.GetString() switch
        {
            "Dark" => true,
            "Light" => false,
            _ => null,
        };
    }

    private void SystemChanged(UISettings sender, object args) => _changed();
    private void SettingsChanged(object sender, FileSystemEventArgs args) => _changed();

    public void Dispose()
    {
        _system.ColorValuesChanged -= SystemChanged;
        _watcher?.Dispose();
    }
}

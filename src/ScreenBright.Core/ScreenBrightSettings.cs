using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBright.Core;

/// <summary>Settings in %APPDATA%\ScreenBright\settings.json (camelCase). Edited in the settings window or by hand.</summary>
public sealed class ScreenBrightSettings
{
    public const int MinContrastCeiling = 50;
    public const int MaxContrastCeiling = 100;

    /// <summary>The slider's top contrast step maps to this percentage of the monitor's real contrast.</summary>
    public int ContrastCeilingPercent { get; set; } = 70;

    public BrightnessHotkeys Hotkeys { get; set; } = new();

    /// <summary>Camera-based automatic brightness, restored at start.</summary>
    public bool AutoBrightness { get; set; }

    public bool LaunchAtStartup { get; set; }

    /// <summary>Check for a newer release shortly after start and every few hours; install it while idle.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>GitHub repository ("owner/name") whose latest release is installed.</summary>
    public string UpdateRepository { get; set; } = "KusBeoms/screenbright";

    /// <summary>"system", "dark" or "light".</summary>
    public string Theme { get; set; } = "system";

    public static string Directory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenBright");
    public static string DefaultPath => Path.Combine(Directory, "settings.json");

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Loads settings, writing defaults if the file does not exist. A broken file falls back to defaults without overwriting it.</summary>
    public static ScreenBrightSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<ScreenBrightSettings>(File.ReadAllText(path), JsonOptions) ?? new();
                loaded.ContrastCeilingPercent = Math.Clamp(loaded.ContrastCeilingPercent, MinContrastCeiling, MaxContrastCeiling);
                if (loaded.Hotkeys?.IsValid() != true) loaded.Hotkeys = new();
                return loaded;
            }
            var s = new ScreenBrightSettings();
            s.Save(path);
            return s;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("settings load failed", ex);
            return new ScreenBrightSettings();
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}

using ScreenBright.Core;

namespace ScreenBright.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ScreenBrightTests-" + Guid.NewGuid().ToString("N"));
    private string PathIn(string name) => Path.Combine(_dir, name);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Missing_file_gets_written_with_defaults()
    {
        var path = PathIn("settings.json");
        var s = ScreenBrightSettings.Load(path);

        Assert.Equal(70, s.ContrastCeilingPercent);
        Assert.True(s.AutoUpdate);
        Assert.False(s.LaunchAtStartup);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Saved_values_round_trip()
    {
        var path = PathIn("settings.json");
        new ScreenBrightSettings { ContrastCeilingPercent = 90, AutoBrightness = true, Theme = "dark", AutoUpdate = false }.Save(path);

        var s = ScreenBrightSettings.Load(path);
        Assert.Equal(90, s.ContrastCeilingPercent);
        Assert.True(s.AutoBrightness);
        Assert.Equal("dark", s.Theme);
        Assert.False(s.AutoUpdate);
    }

    [Fact]
    public void Out_of_range_contrast_ceiling_is_clamped()
    {
        Directory.CreateDirectory(_dir);
        var path = PathIn("settings.json");
        File.WriteAllText(path, """{ "contrastCeilingPercent": 5 } // hand edited""");

        Assert.Equal(ScreenBrightSettings.MinContrastCeiling, ScreenBrightSettings.Load(path).ContrastCeilingPercent);
    }

    [Fact]
    public void Broken_file_falls_back_to_defaults_without_being_overwritten()
    {
        Directory.CreateDirectory(_dir);
        var path = PathIn("settings.json");
        File.WriteAllText(path, "{ not json");

        Assert.Equal(70, ScreenBrightSettings.Load(path).ContrastCeilingPercent);
        Assert.Equal("{ not json", File.ReadAllText(path));
    }
}

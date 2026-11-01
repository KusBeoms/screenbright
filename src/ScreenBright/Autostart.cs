using Microsoft.Win32;
using ScreenBright.Core;

namespace ScreenBright;

/// <summary>HKCU Run entry, so ScreenBright starts with Windows.</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ScreenBright";

    public static void Sync(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) k.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
            else if (k.GetValue(ValueName) is not null) k.DeleteValue(ValueName);
        }
        catch (Exception ex) { Log.Error("autostart update failed", ex); }
    }
}

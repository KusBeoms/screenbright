using System.Diagnostics;
using System.Windows;
using ScreenBright.Core;
using Forms = System.Windows.Forms;

namespace ScreenBright;

internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _autoBrightness;
    private readonly Forms.ToolStripMenuItem _autostart;
    private readonly ScreenBrightSettings _settings;

    public TrayIcon(ScreenBrightSettings settings, Action openSettings, Action wake, Action rescan,
        Action toggleAutoBrightness, Action checkUpdate, Action exit)
    {
        _settings = settings;
        var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"))!.Stream;
        _icon = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize),
            Text = DefaultText,
            Visible = true,
        };

        var menu = new Forms.ContextMenuStrip();
        var open = menu.Items.Add("설정…", null, (_, _) => openSettings());
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("화면 켜기 (절전 해제)", null, (_, _) => wake());
        menu.Items.Add("모니터 다시 검색", null, (_, _) => rescan());
        _autoBrightness = new Forms.ToolStripMenuItem("카메라 자동 밝기 조절", null, (_, _) => toggleAutoBrightness());
        menu.Items.Add(_autoBrightness);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("업데이트 확인", null, (_, _) => checkUpdate());
        menu.Items.Add("로그 보기", null, (_, _) => OpenFile(Log.FilePath));
        _autostart = new Forms.ToolStripMenuItem("Windows 시작 시 실행") { Checked = settings.LaunchAtStartup, CheckOnClick = true };
        _autostart.CheckedChanged += (_, _) =>
        {
            _settings.LaunchAtStartup = _autostart.Checked;
            Save(_settings);
            Autostart.Sync(_autostart.Checked);
        };
        menu.Items.Add(_autostart);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add($"ScreenBright v{BuildInfo.Version} ({BuildInfo.BuildTime} 빌드)").Enabled = false;
        menu.Items.Add("종료", null, (_, _) => exit());
        _icon.ContextMenuStrip = menu;
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) openSettings(); };
        _ = PromoteAsync();
    }

    public string DefaultText => $"ScreenBright v{BuildInfo.Version} ({_settings.Hotkeys.Decrease} 어둡게 / {_settings.Hotkeys.Increase} 밝게)";

    public string Text
    {
        set => _icon.Text = value.Length > 127 ? value[..127] : value;
    }

    public bool AutoBrightnessChecked
    {
        set => _autoBrightness.Checked = value;
    }

    /// <summary>Shows the "start with Windows" check as the settings now say (the settings window changes it too).</summary>
    public void SyncStartup() => _autostart.Checked = _settings.LaunchAtStartup;

    public void Notify(string text, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info, int ms = 2000) =>
        _icon.ShowBalloonTip(ms, "ScreenBright", text, icon);

    private static void Save(ScreenBrightSettings settings)
    {
        try { settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("settings save failed", ex); }
    }

    /// <summary>
    /// Windows 11 puts new tray icons in the hidden overflow. Explorer records each icon under
    /// HKCU\Control Panel\NotifyIconSettings; setting IsPromoted shows it on the taskbar. Only done while
    /// the user has not chosen (no IsPromoted value yet), so hiding it later sticks.
    /// </summary>
    private static async Task PromoteAsync()
    {
        const string root = @"Control Panel\NotifyIconSettings";
        for (int attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(1500); // Explorer writes the entry shortly after the icon appears
            try
            {
                using var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root);
                if (settings is null) return; // not Windows 11
                foreach (var name in settings.GetSubKeyNames())
                {
                    using var entry = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{root}\{name}", writable: true);
                    if (entry?.GetValue("ExecutablePath") is not string exe ||
                        !string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.GetValue("IsPromoted") is null) entry.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    return;
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                Log.Error("tray promotion failed", ex);
                return;
            }
        }
    }

    public static void OpenFile(string path)
    {
        try
        {
            if (!File.Exists(path)) File.WriteAllText(path, "");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Log.Error("open " + path, ex); }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using ScreenBright.Core;

namespace ScreenBright;

/// <summary>Settings as a window (tray icon click or menu). Saving writes settings.json and applies it.</summary>
public partial class SettingsWindow : Window
{
    private static SettingsWindow? _open;

    private readonly ScreenBrightSettings _settings;
    private readonly Action _apply;

    public static void Open(ScreenBrightSettings settings, Action apply)
    {
        _open ??= new SettingsWindow(settings, apply);
        _open.Show();
        if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
        _open.Activate();
    }

    private SettingsWindow(ScreenBrightSettings settings, Action apply)
    {
        _settings = settings;
        _apply = apply;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeUi.SetDarkTitleBar(new WindowInteropHelper(this).Handle, Theme.IsDark);
        Closed += (_, _) => _open = null;

        (settings.Theme switch { "dark" => ThemeDark, "light" => ThemeLight, _ => ThemeSystem }).IsChecked = true;
        LaunchAtStartup.IsChecked = settings.LaunchAtStartup;
        AutoUpdate.IsChecked = settings.AutoUpdate;
        AutoBrightness.IsChecked = settings.AutoBrightness;
        DecreaseKey.ItemsSource = IncreaseKey.ItemsSource = BrightnessHotkeys.FunctionKeys.Keys;
        FnKey.ItemsSource = BrightnessHotkeys.FnKeys.Keys.ToDictionary(key => key, key => key switch
        {
            "None" => "사용 안 함",
            "Menu" => "메뉴 키",
            "Right Shift" => "오른쪽 Shift",
            "Right Ctrl" => "오른쪽 Ctrl",
            _ => key,
        });
        DecreaseKey.SelectedItem = settings.Hotkeys.Decrease;
        IncreaseKey.SelectedItem = settings.Hotkeys.Increase;
        FnKey.SelectedValue = settings.Hotkeys.Fn;
        // A hand-edited value between the steps selects the nearest one.
        var nearest = Ceilings().MinBy(r => Math.Abs(int.Parse((string)r.Tag) - settings.ContrastCeilingPercent));
        if (nearest is not null) nearest.IsChecked = true;
        VersionText.Text = $"ScreenBright v{BuildInfo.Version} ({BuildInfo.BuildTime} 빌드)";
    }

    private IEnumerable<RadioButton> Ceilings() => ((Panel)CeilingChoices.Child).Children.OfType<RadioButton>();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var hotkeys = new BrightnessHotkeys((string)DecreaseKey.SelectedItem, (string)IncreaseKey.SelectedItem,
            (string)FnKey.SelectedValue);
        if (!hotkeys.IsValid())
        {
            MessageBox.Show(this, "어둡게, 밝게, 대체 Fn 키는 서로 다른 키로 지정해 주세요.", "ScreenBright",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var s = _settings;
        s.Hotkeys = hotkeys;
        s.Theme = ThemeDark.IsChecked == true ? "dark" : ThemeLight.IsChecked == true ? "light" : "system";
        s.LaunchAtStartup = LaunchAtStartup.IsChecked == true;
        s.AutoUpdate = AutoUpdate.IsChecked == true;
        s.AutoBrightness = AutoBrightness.IsChecked == true;
        if (Ceilings().FirstOrDefault(r => r.IsChecked == true) is { } ceiling)
            s.ContrastCeilingPercent = int.Parse((string)ceiling.Tag);

        try { s.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("settings save failed", ex);
            MessageBox.Show(this, "설정을 저장하지 못했습니다.\n" + ex.Message, "ScreenBright", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _apply();
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(ScreenBrightSettings.DefaultPath)) _settings.Save();
        TrayIcon.OpenFile(ScreenBrightSettings.DefaultPath);
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e) => TrayIcon.OpenFile(Log.FilePath);
}

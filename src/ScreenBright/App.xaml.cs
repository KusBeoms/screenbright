using System.Windows;
using Microsoft.Win32;
using ScreenBright.Core;
using ScreenBright.Core.Update;

namespace ScreenBright;

public partial class App : Application
{
    private const string MutexName = @"Local\ScreenBright.SingleInstance";

    private Mutex? _mutex;
    private ScreenBrightSettings _settings = new();
    private TrayIcon? _tray;
    private BrightnessController? _controller;
    private UpdateService? _updates;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Right after an update the previous version is still shutting down: wait for it instead of giving up.
        var updatedFrom = e.Args is ["--updated", var old] ? old : null;
        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first && !(updatedFrom is not null && _mutex.WaitOne(TimeSpan.FromSeconds(20))))
        {
            MessageBox.Show("ScreenBright가 이미 실행 중입니다. 트레이 아이콘을 확인하세요.", "ScreenBright",
                MessageBoxButton.OK, MessageBoxImage.Information);
            _mutex.Dispose();
            _mutex = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("unhandled UI exception", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("unhandled exception", args.ExceptionObject as Exception);

        if (updatedFrom is not null) Updater.Cleanup(updatedFrom);

        _settings = ScreenBrightSettings.Load();
        Theme.Apply(Resources, _settings.Theme);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Autostart.Sync(_settings.LaunchAtStartup);

        _tray = new TrayIcon(_settings, OpenSettings,
            wake: () => _controller?.WakeMonitors(),
            rescan: () => _controller?.RefreshMonitors(),
            toggleAutoBrightness: () => _controller?.ToggleAutoBrightness(),
            checkUpdate: () => _ = _updates?.CheckAsync(manual: true),
            exit: Shutdown);
        _controller = new BrightnessController(_settings, _tray);
        _updates = new UpdateService(_settings, _tray, () => _controller.MsSinceBrightnessKey);
    }

    private void OpenSettings() => SettingsWindow.Open(_settings, ApplySettings);

    private void ApplySettings()
    {
        Theme.Apply(Resources, _settings.Theme);
        Autostart.Sync(_settings.LaunchAtStartup);
        _tray?.SyncStartup();
        _controller?.ApplySettings();
    }

    // Follow a Windows light/dark or accent change while running (SystemEvents may raise on its own thread).
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General)
            Dispatcher.BeginInvoke(() => Theme.Apply(Resources, _settings.Theme));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _updates?.Dispose();
        _controller?.Dispose();
        _tray?.Dispose();
        // Released last, so a new version started by the updater never runs side by side with this one.
        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { /* not owned */ }
            _mutex.Dispose();
        }
        base.OnExit(e);
    }
}

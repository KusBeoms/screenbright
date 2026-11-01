using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenBright.Core;
using ScreenBright.Core.Ddc;
using Forms = System.Windows.Forms;

namespace ScreenBright;

/// <summary>
/// The F3/F4 brightness state machine: brightness, then contrast, then screen off, applied to every DDC/CI monitor in the
/// background and mirrored on one <see cref="BrightnessOsd"/> per screen. Also owns the camera auto mode and the
/// monitor rescans (start-up retry, watchdog, resume from sleep, first key after idle).
/// </summary>
internal sealed class BrightnessController : IDisposable
{
    private const int VkF3 = 0x72;
    private const int VkF4 = 0x73;
    private const int ContrastFloorHoldMs = 200;
    private const int MonitorWatchdogIntervalMs = 10_000;
    private const int StartupRetryIntervalMs = 1500;
    private const int StartupRetryMaxAttempts = 5;
    private const long BrightnessKeyIdleRescanMs = 10_000;
    private const int RecoveryIntervalMs = 500;
    private const int RecoveryMaxAttempts = 30;
    private const long RecoveryCooldownMs = 5000;
    private const int CameraLevelDiffThreshold = 2;
    private const int CameraPendingToleranceBand = 1;
    private const long CameraHoldDurationMs = 3000;
    private const int CameraTransitionIntervalMs = 60;

    private readonly ScreenBrightSettings _settings;
    private readonly TrayIcon _tray;
    private readonly DdcMonitorController _controller = new();
    private readonly SemaphoreSlim _brightnessLock = new(1, 1);
    private readonly SemaphoreSlim _contrastLock = new(1, 1);
    private readonly AcceleratingHotkeyManager? _hotkeyManager;

    private readonly CameraBrightnessSensor _cameraSensor = new();
    private readonly DispatcherTimer _monitorWatchdogTimer;
    private readonly DispatcherTimer _cameraTransitionTimer;
    private DispatcherTimer? _startupRetryTimer;
    private int _startupRetryAttempts;
    private bool _autoBrightnessEnabled;
    private int? _cameraPendingLevel;
    private long _cameraPendingSinceMs;
    private int? _cameraTransitionTarget;

    private List<DdcMonitorController.MonitorHandle> _monitors;
    private List<BrightnessOsd> _osdWindows = new();

    private int _brightnessLevel;
    private int _pendingBrightnessLevel;

    private bool _contrastActive;
    private int _contrastLevel;
    private int _pendingContrastLevel;
    private Stopwatch? _contrastFloorStopwatch;
    private bool _standbyTriggered;
    private bool _monitorsAsleep;
    private long _lastBrightnessKeyMs;
    private bool _monitorRescanInProgress;
    private bool _recovering;
    private long _lastRecoveryMs;

    public BrightnessController(ScreenBrightSettings settings, TrayIcon tray)
    {
        _settings = settings;
        _tray = tray;

        _monitors = _controller.GetPhysicalMonitors();
        _brightnessLevel = ReadInitialLevel(_monitors);
        RecreateOsdWindows();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _cameraSensor.BrightnessSampled += OnCameraBrightnessSampled;
        _cameraSensor.CameraUnavailable += OnCameraUnavailable;

        _monitorWatchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(MonitorWatchdogIntervalMs) };
        _monitorWatchdogTimer.Tick += (_, _) => CheckMonitorHealth();
        _monitorWatchdogTimer.Start();

        _cameraTransitionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CameraTransitionIntervalMs) };
        _cameraTransitionTimer.Tick += (_, _) => StepCameraTransition();

        try
        {
            _hotkeyManager = new AcceleratingHotkeyManager(new (int VirtualKey, Action<int> OnRepeat, Action OnReleased)[]
            {
                (VkF3, step => HandleDecrease(step), OnKeyReleased),
                (VkF4, step => HandleIncrease(step), OnKeyReleased),
            });
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("hotkey hook failed", ex);
            MessageBox.Show(ex.Message, "ScreenBright", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        if (_monitors.Count == 0)
            StartStartupRetry();

        if (_settings.AutoBrightness)
            EnableAutoBrightness(showNotice: false);
    }

    /// <summary>Milliseconds since a brightness key was last pressed (huge if never).</summary>
    public long MsSinceBrightnessKey => Environment.TickCount64 - _lastBrightnessKeyMs;

    /// <summary>Applies what the settings window changed (the contrast ceiling is read live; auto mode is switched here).</summary>
    public void ApplySettings()
    {
        if (_settings.AutoBrightness)
            EnableAutoBrightness(showNotice: false);
        else
            DisableAutoBrightness(showNotice: false);

        if (_monitors.Count > 0)
            ApplyContrastToHardware();
    }

    // Right after boot/login, external monitors can take a moment to respond over DDC/CI,
    // so retry a few times at a short interval before falling back to the slower watchdog cadence.
    private void StartStartupRetry()
    {
        _startupRetryAttempts = 0;
        _startupRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(StartupRetryIntervalMs) };
        _startupRetryTimer.Tick += (_, _) => StepStartupRetry();
        _startupRetryTimer.Start();
    }

    private void StepStartupRetry()
    {
        _startupRetryAttempts++;
        RefreshMonitorsQuiet();

        if (_monitors.Count > 0 || _startupRetryAttempts >= StartupRetryMaxAttempts)
        {
            _startupRetryTimer?.Stop();
            _startupRetryTimer = null;

            if (_monitors.Count == 0)
                _tray.Notify("DDC/CI를 지원하는 모니터를 찾지 못했습니다. 외부 모니터의 OSD 메뉴에서 DDC/CI 옵션이 켜져 있는지 확인하세요.", Forms.ToolTipIcon.Warning, 4000);
        }
    }

    // SystemEvents may raise on its own thread; everything below touches UI state.
    private static void OnUi(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        Log.Info($"power mode changed: {e.Mode}");
        if (e.Mode == PowerModes.Resume)
            OnUi(() =>
            {
                _monitorsAsleep = false; // Windows wakes the displays itself on resume
                RefreshMonitorsQuiet();
            });
    }

    // A monitor (or the KVM in front of it) dropping and re-asserting its connection shows up here.
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Log.Info($"display settings changed: {string.Join(", ", Forms.Screen.AllScreens.Select(s => $"{s.Bounds.Width}x{s.Bounds.Height}@{s.Bounds.X},{s.Bounds.Y}"))}; asleep={_monitorsAsleep}");
        OnUi(RecreateOsdWindows);
    }

    public void ToggleAutoBrightness()
    {
        _settings.AutoBrightness = !_autoBrightnessEnabled;
        SaveSettings();
        if (_settings.AutoBrightness)
            EnableAutoBrightness(showNotice: true);
        else
            DisableAutoBrightness(showNotice: true);
    }

    private void SaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("settings save failed", ex); }
    }

    private void EnableAutoBrightness(bool showNotice)
    {
        if (_autoBrightnessEnabled)
            return;

        _autoBrightnessEnabled = true;
        _tray.AutoBrightnessChecked = true;
        _cameraSensor.Start();

        if (showNotice && _autoBrightnessEnabled)
            _tray.Notify("카메라 자동 밝기 조절을 켰습니다.");
    }

    private void DisableAutoBrightness(bool showNotice = true)
    {
        if (!_autoBrightnessEnabled)
            return;

        _autoBrightnessEnabled = false;
        _tray.AutoBrightnessChecked = false;

        _cameraSensor.Stop();
        StopCameraTransition();
        _cameraPendingLevel = null;

        if (showNotice)
            _tray.Notify("카메라 자동 밝기 조절을 껐습니다.");
    }

    private int GetCombinedLevel() => BrightnessLevels.Combined(_contrastActive, _contrastLevel, _brightnessLevel);

    private void ApplyCombinedLevel(int combinedLevel)
    {
        (_contrastActive, _brightnessLevel, _contrastLevel) = BrightnessLevels.Split(combinedLevel);

        // Applied directly to hardware, like manual control, but without popping up the OSD sliders.
        ApplyBrightnessToHardware();
        ApplyContrastToHardware();
    }

    private void OnCameraBrightnessSampled(double normalizedBrightness)
    {
        if (!_autoBrightnessEnabled)
            return;

        int candidateLevel = BrightnessLevels.FromAmbient(normalizedBrightness);

        // Compare against where we're already headed (if a transition is in flight), not the
        // momentarily-moving current level, so a step in progress doesn't get judged "close enough"
        // and cancelled early while it's still smoothly animating toward its target.
        int baselineLevel = _cameraTransitionTarget ?? GetCombinedLevel();
        long nowMs = Environment.TickCount64;

        if (Math.Abs(candidateLevel - baselineLevel) < CameraLevelDiffThreshold)
        {
            _cameraPendingLevel = null;
            return;
        }

        if (_cameraPendingLevel is null || Math.Abs(candidateLevel - _cameraPendingLevel.Value) > CameraPendingToleranceBand)
        {
            _cameraPendingLevel = candidateLevel;
            _cameraPendingSinceMs = nowMs;
            return;
        }

        if (nowMs - _cameraPendingSinceMs < CameraHoldDurationMs)
            return;

        StartCameraTransition(candidateLevel);
        _cameraPendingLevel = null;
    }

    private void StartCameraTransition(int targetLevel)
    {
        _cameraTransitionTarget = targetLevel;
        _cameraTransitionTimer.Start();
    }

    private void StepCameraTransition()
    {
        if (_cameraTransitionTarget is not int target)
        {
            _cameraTransitionTimer.Stop();
            return;
        }

        int current = GetCombinedLevel();

        if (current == target)
        {
            _cameraTransitionTimer.Stop();
            _cameraTransitionTarget = null;
            return;
        }

        ApplyCombinedLevel(current + Math.Sign(target - current));
    }

    private void StopCameraTransition()
    {
        _cameraTransitionTimer.Stop();
        _cameraTransitionTarget = null;
    }

    private void OnCameraUnavailable()
    {
        if (!_autoBrightnessEnabled)
            return;

        _settings.AutoBrightness = false;
        SaveSettings();
        DisableAutoBrightness(showNotice: false);
        _tray.Notify("카메라를 찾을 수 없어 자동 밝기 조절을 껐습니다.", Forms.ToolTipIcon.Warning, 4000);
    }

    private void CheckMonitorHealth()
    {
        if (_monitorsAsleep)
            return;

        if (_monitors.Count == 0 || !AnyMonitorResponding())
        {
            Log.Info($"watchdog: {_monitors.Count} monitors, none responding; rescanning");
            RefreshMonitorsQuiet();
            return;
        }

        // Brightness may have been changed from outside (the monitor's own buttons, the MCP server): while the keys
        // are idle, follow the hardware so the next key press continues from the real value.
        if (!_contrastActive && MsSinceBrightnessKey >= BrightnessKeyIdleRescanMs)
        {
            var monitors = _monitors;
            Task.Run(() => ReadInitialLevel(monitors)).ContinueWith(task =>
            {
                if (!task.IsFaulted && !_contrastActive && !_monitorsAsleep && MsSinceBrightnessKey >= BrightnessKeyIdleRescanMs && ReferenceEquals(monitors, _monitors))
                    _brightnessLevel = task.Result;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
    }

    private bool AnyMonitorResponding()
    {
        foreach (var monitor in _monitors)
        {
            if (_controller.TryGetBrightness(monitor.Handle, out _, out _, out _))
                return true;
        }

        return false;
    }

    // GetPhysicalMonitors() does a DDC/CI (I2C) round trip per monitor, which can take tens to
    // hundreds of ms. Callers may run inside the low-level keyboard hook, where the OS
    // requires the hook proc to return quickly, so the enumeration itself runs on a background
    // thread and only the resulting state update is marshalled back to the UI thread.
    private void RefreshMonitorsQuiet()
    {
        // Any DDC/CI traffic (even a read) can wake a monitor that was just sent to standby, and a sleeping
        // monitor does not answer anyway. So no probing until F4 / "화면 켜기" / resume says they are awake.
        if (_monitorRescanInProgress || _monitorsAsleep)
            return;

        _monitorRescanInProgress = true;
        var previousMonitors = _monitors;

        // The DDC/CI reads (monitor list and current brightness) all happen off the UI thread.
        Task.Run(() =>
        {
            var found = _controller.GetPhysicalMonitors();
            return (Monitors: found, Level: ReadInitialLevel(found));
        }).ContinueWith(task =>
        {
            _monitorRescanInProgress = false;

            if (task.IsFaulted || task.Result.Monitors.Count == 0)
                return; // still nothing to find; stay quiet and let the watchdog try again next tick

            var (newMonitors, level) = task.Result;
            bool sameMonitors = previousMonitors.Count == newMonitors.Count
                && previousMonitors.Select(m => m.Handle).SequenceEqual(newMonitors.Select(m => m.Handle));

            if (sameMonitors)
            {
                // Nothing actually changed (e.g. this rescan raced the watchdog); release the
                // freshly-opened duplicate handles instead of the ones still in use and leave
                // in-progress brightness/contrast state untouched.
                _controller.ReleaseMonitors(newMonitors);
                return;
            }

            Log.Info($"monitors changed: {previousMonitors.Count} -> {newMonitors.Count}");
            _controller.ReleaseMonitors(previousMonitors);
            _monitors = newMonitors;
            _brightnessLevel = level;
            _contrastActive = false;

            if (previousMonitors.Count == 0)
                _tray.Notify($"모니터 {_monitors.Count}개를 다시 찾았습니다.");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void RecreateOsdWindows()
    {
        foreach (var osd in _osdWindows)
            osd.Close();

        _osdWindows = Forms.Screen.AllScreens.Select(screen => new BrightnessOsd(screen.Bounds)).ToList();
    }

    private int ReadInitialLevel(List<DdcMonitorController.MonitorHandle> monitors)
    {
        foreach (var monitor in monitors)
        {
            if (monitor.BrightnessMax > monitor.BrightnessMin && _controller.TryGetBrightness(monitor.Handle, out _, out var current, out _))
                return BrightnessLevels.FromRawBrightness(current, monitor.BrightnessMin, monitor.BrightnessMax);
        }

        return BrightnessLevels.Max / 2;
    }

    public void RefreshMonitors()
    {
        _controller.ReleaseMonitors(_monitors);
        _monitors = _controller.GetPhysicalMonitors();
        _brightnessLevel = ReadInitialLevel(_monitors);
        _contrastActive = false;
        _tray.Notify($"모니터 {_monitors.Count}개를 찾았습니다.");
    }

    private void OnKeyReleased()
    {
        _contrastFloorStopwatch = null;
        _standbyTriggered = false;
    }

    // If it's been a while since the last brightness key press, the monitor may have been
    // powered off and back on in the meantime (DDC/CI gives no interrupt for that), so
    // rescan before acting on the new press instead of waiting for the watchdog to catch up.
    private void RescanIfBrightnessKeyIdle()
    {
        long nowMs = Environment.TickCount64;

        if (nowMs - _lastBrightnessKeyMs >= BrightnessKeyIdleRescanMs)
        {
            Log.Info($"key after {(nowMs - _lastBrightnessKeyMs) / 1000}s idle; rescanning (asleep={_monitorsAsleep})");
            RefreshMonitorsQuiet();
        }

        _lastBrightnessKeyMs = nowMs;
    }

    private void HandleDecrease(int step)
    {
        RescanIfBrightnessKeyIdle();

        if (_autoBrightnessEnabled)
            StopAutoBrightnessByUser();

        if (_contrastActive)
        {
            AdjustContrast(-step);
            return;
        }

        if (_brightnessLevel <= 0)
        {
            ActivateContrastMode();
            return;
        }

        AdjustBrightness(-step);
    }

    private void HandleIncrease(int step)
    {
        RescanIfBrightnessKeyIdle();

        if (_autoBrightnessEnabled)
            StopAutoBrightnessByUser();

        if (_monitorsAsleep)
            WakeMonitors("F4 key");

        if (_contrastActive)
        {
            AdjustContrast(step);
            return;
        }

        AdjustBrightness(step);
    }

    // Pressing F3/F4 by hand turns the automatic mode off, and it stays off.
    private void StopAutoBrightnessByUser()
    {
        _settings.AutoBrightness = false;
        SaveSettings();
        DisableAutoBrightness();
    }

    private void ActivateContrastMode()
    {
        _contrastActive = true;
        _contrastLevel = BrightnessLevels.Max;
        _brightnessLevel = 0;
        ShowAndApply();
    }

    private void AdjustContrast(int delta)
    {
        if (delta < 0)
        {
            int flooredLevel = Math.Max(1, _contrastLevel + delta);

            if (flooredLevel == 1 && _contrastLevel == 1)
            {
                // Already sitting at the floor from a previous tick while still held: count hold time
                // toward the "hold to turn off the screen" gesture instead of moving further.
                _contrastFloorStopwatch ??= Stopwatch.StartNew();

                if (!_standbyTriggered && _contrastFloorStopwatch.ElapsedMilliseconds >= ContrastFloorHoldMs)
                {
                    _standbyTriggered = true;
                    TriggerMonitorStandby();
                }

                return;
            }

            // Moving, or just arrived at the floor this tick: land there without starting the hold countdown yet.
            _contrastFloorStopwatch = null;
            _standbyTriggered = false;
            _contrastLevel = flooredLevel;
            _brightnessLevel = 0;
            ShowAndApply();
            return;
        }

        _contrastFloorStopwatch = null;
        _standbyTriggered = false;

        _contrastLevel = Math.Clamp(_contrastLevel + delta, 0, BrightnessLevels.Max);
        _brightnessLevel = 0;
        ShowAndApply();

        if (_contrastLevel >= BrightnessLevels.Max)
            _contrastActive = false; // contrast fully restored; hand control back to brightness
    }

    private void AdjustBrightness(int levelDelta)
    {
        _brightnessLevel = Math.Clamp(_brightnessLevel + levelDelta, 0, BrightnessLevels.Max);
        _contrastLevel = BrightnessLevels.Max;
        ShowAndApply();
    }

    private void ShowAndApply()
    {
        UpdateOsds();
        ApplyBrightnessToHardware();
        ApplyContrastToHardware();
    }

    private void UpdateOsds()
    {
        _tray.Text = _contrastActive
            ? $"ScreenBright - 밝기 0% / 대비 {(int)Math.Round(_contrastLevel / (double)BrightnessLevels.Max * _settings.ContrastCeilingPercent)}%"
            : $"ScreenBright - 밝기 {_brightnessLevel * 2}%";

        foreach (var osd in _osdWindows)
        {
            osd.ShowBrightness(_brightnessLevel);

            if (_contrastActive)
                osd.ShowContrast(_contrastLevel);
            else
                osd.HideContrast();
        }

        if (_monitors.Count == 0)
            _tray.Notify("조절할 모니터가 없습니다. 트레이 메뉴에서 다시 검색해보세요.", Forms.ToolTipIcon.Warning);
    }

    private void ApplyBrightnessToHardware()
    {
        if (_monitors.Count == 0)
            return;

        _pendingBrightnessLevel = _brightnessLevel;
        _ = ApplyBrightnessLoopAsync();
    }

    private async Task ApplyBrightnessLoopAsync()
    {
        if (!await _brightnessLock.WaitAsync(0))
            return; // an apply is already running; it will pick up the latest _pendingBrightnessLevel below

        try
        {
            bool failed = false;
            while (true)
            {
                int level = _pendingBrightnessLevel;

                failed |= !await Task.Run(() =>
                {
                    bool allAccepted = true;
                    foreach (var monitor in _monitors)
                        allAccepted &= _controller.TrySetBrightness(monitor.Handle,
                            BrightnessLevels.ToRawBrightness(level, monitor.BrightnessMin, monitor.BrightnessMax));
                    return allAccepted;
                });

                if (_pendingBrightnessLevel == level)
                    break;
            }

            // Brightness is supported by every DDC/CI monitor, so a refusal means the handle or the monitor is not usable (any more).
            if (failed)
                StartRecovery("brightness command refused");
        }
        finally
        {
            _brightnessLock.Release();
        }
    }

    private void ApplyContrastToHardware()
    {
        if (_monitors.Count == 0)
            return;

        _pendingContrastLevel = _contrastLevel;
        _ = ApplyContrastLoopAsync();
    }

    private async Task ApplyContrastLoopAsync()
    {
        if (!await _contrastLock.WaitAsync(0))
            return; // an apply is already running; it will pick up the latest _pendingContrastLevel below

        try
        {
            while (true)
            {
                int level = _pendingContrastLevel;
                int ceilingPercent = _settings.ContrastCeilingPercent;

                await Task.Run(() =>
                {
                    foreach (var monitor in _monitors)
                        _controller.TrySetContrast(monitor.Handle,
                            BrightnessLevels.ToRawContrast(level, monitor.ContrastMax, ceilingPercent));
                });

                if (_pendingContrastLevel == level)
                    break;
            }
        }
        finally
        {
            _contrastLock.Release();
        }
    }

    // A monitor that was hard-off comes back with new DDC/CI handles: commands sent through the old ones are dropped, and
    // for the first ~2 s nothing answers at all (the monitors do answer ~2 s after "on" when searched for again).
    // So search again until every monitor answers, then send the current levels once more.
    private void StartRecovery(string reason, bool force = false)
    {
        long now = Environment.TickCount64;
        if (_recovering || _monitorsAsleep || (!force && now - _lastRecoveryMs < RecoveryCooldownMs))
            return;

        _recovering = true;
        _lastRecoveryMs = now;
        Log.Info($"monitor recovery started: {reason}");
        _ = RecoverAsync();
    }

    private async Task RecoverAsync()
    {
        try
        {
            int expected = _monitors.Count;
            for (int attempt = 1; attempt <= RecoveryMaxAttempts; attempt++)
            {
                var (found, ready) = await Task.Run(() =>
                {
                    var list = _controller.GetPhysicalMonitors();
                    bool allAnswer = list.Count > 0 && list.Count >= expected
                        && list.All(m => _controller.TryGetBrightness(m.Handle, out _, out _, out _));
                    return (list, allAnswer);
                });

                if (_monitorsAsleep)
                {
                    _controller.ReleaseMonitors(found); // turned off again meanwhile
                    return;
                }

                if (ready || attempt == RecoveryMaxAttempts)
                {
                    if (found.Count > 0)
                    {
                        var old = _monitors;
                        _monitors = found;
                        _controller.ReleaseMonitors(old);
                        ApplyBrightnessToHardware();
                        ApplyContrastToHardware();
                    }
                    else
                    {
                        _controller.ReleaseMonitors(found);
                    }
                    Log.Info($"monitor recovery done after {attempt} attempt(s): {found.Count} monitors, answering={ready}");
                    return;
                }

                _controller.ReleaseMonitors(found);
                await Task.Delay(RecoveryIntervalMs);
            }
        }
        finally { _recovering = false; }
    }

    private void TriggerMonitorStandby()
    {
        Log.Info("standby requested by F3 hold");
        _monitorsAsleep = true;
        var monitorsSnapshot = _monitors;
        _tray.Notify("모니터를 절전 모드로 전환합니다. 다시 켜려면 F4를 누르거나 트레이 메뉴의 '화면 켜기'를 사용하세요.", ms: 4000);

        _ = Task.Run(() =>
        {
            foreach (var monitor in monitorsSnapshot)
                Log.Info($"standby '{monitor.Description}': {(_controller.TrySetMonitorStandby(monitor.Handle) ? "sent" : "failed")}");
        });
    }

    public void WakeMonitors(string source = "tray menu")
    {
        Log.Info($"wake requested by {source}");
        _monitorsAsleep = false;
        var monitorsSnapshot = _monitors;
        _tray.Notify("모니터 절전 해제 명령을 보냈습니다.");

        _ = Task.Run(() =>
        {
            foreach (var monitor in monitorsSnapshot)
                Log.Info($"wake '{monitor.Description}': {(_controller.TrySetMonitorOn(monitor.Handle) ? "sent" : "failed")}");
        }).ContinueWith(_ => StartRecovery("after wake", force: true), TaskScheduler.FromCurrentSynchronizationContext());
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _monitorWatchdogTimer.Stop();
        _startupRetryTimer?.Stop();
        _cameraTransitionTimer.Stop();
        _cameraSensor.Dispose();
        _controller.ReleaseMonitors(_monitors);
        _hotkeyManager?.Dispose();

        foreach (var osd in _osdWindows)
            osd.Close();
    }
}

using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScreenBright;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const int ContrastFloorHoldMs = 200;
    private const int MonitorWatchdogIntervalMs = 10_000;
    private const int StartupRetryIntervalMs = 1500;
    private const int StartupRetryMaxAttempts = 5;
    private const long BrightnessKeyIdleRescanMs = 10_000;
    private const int CameraLevelDiffThreshold = 2;
    private const int CameraPendingToleranceBand = 1;
    private const long CameraHoldDurationMs = 3000;
    private const int CameraTransitionIntervalMs = 60;
    private static readonly int[] ContrastCeilingChoices = { 50, 60, 70, 80, 90, 100 };

    private readonly NotifyIcon _trayIcon;
    private readonly DdcMonitorController _controller = new();
    private readonly SemaphoreSlim _brightnessLock = new(1, 1);
    private readonly SemaphoreSlim _contrastLock = new(1, 1);
    private AcceleratingHotkeyManager? _hotkeyManager;

    private readonly CameraBrightnessSensor _cameraSensor = new();
    private readonly System.Windows.Forms.Timer _monitorWatchdogTimer;
    private readonly System.Windows.Forms.Timer _cameraTransitionTimer;
    private System.Windows.Forms.Timer? _startupRetryTimer;
    private int _startupRetryAttempts;
    private ToolStripMenuItem? _autoBrightnessMenuItem;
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
    private int _contrastCeilingPercent = 70;
    private Stopwatch? _contrastFloorStopwatch;
    private bool _standbyTriggered;
    private bool _monitorsAsleep;
    private long _lastBrightnessKeyMs;

    public TrayApplicationContext()
    {
        _monitors = _controller.GetPhysicalMonitors();
        _brightnessLevel = ReadInitialLevel(_monitors);
        RecreateOsdWindows();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _cameraSensor.BrightnessSampled += OnCameraBrightnessSampled;
        _cameraSensor.CameraUnavailable += OnCameraUnavailable;

        _autoBrightnessMenuItem = new ToolStripMenuItem("카메라 자동 밝기 조절", null, (_, _) => ToggleAutoBrightness())
        {
            CheckOnClick = false
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("화면 켜기 (절전 해제)", null, (_, _) => WakeMonitors());
        menu.Items.Add("모니터 다시 검색", null, (_, _) => RefreshMonitors());
        menu.Items.Add(_autoBrightnessMenuItem);
        menu.Items.Add(BuildContrastCeilingMenu());
        menu.Items.Add(new ToolStripSeparator());
        var versionItem = menu.Items.Add($"ScreenBright v{BuildInfo.Version} ({BuildInfo.BuildTime} 빌드)");
        versionItem.Enabled = false;
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => ExitThread());

        _trayIcon = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Visible = true,
            Text = $"ScreenBright v{BuildInfo.Version} (F3 어둡게 / F4 밝게)",
            ContextMenuStrip = menu
        };

        _monitorWatchdogTimer = new System.Windows.Forms.Timer { Interval = MonitorWatchdogIntervalMs };
        _monitorWatchdogTimer.Tick += (_, _) => CheckMonitorHealth();
        _monitorWatchdogTimer.Start();

        _cameraTransitionTimer = new System.Windows.Forms.Timer { Interval = CameraTransitionIntervalMs };
        _cameraTransitionTimer.Tick += (_, _) => StepCameraTransition();

        try
        {
            _hotkeyManager = new AcceleratingHotkeyManager(new (Keys Key, Action<int> OnRepeat, Action OnReleased)[]
            {
                (Keys.F3, step => HandleDecrease(step), OnKeyReleased),
                (Keys.F4, step => HandleIncrease(step), OnKeyReleased),
            });
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(ex.Message, "ScreenBright", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        if (_monitors.Count == 0)
        {
            StartStartupRetry();
        }
    }

    // Right after boot/login, external monitors can take a moment to respond over DDC/CI,
    // so retry a few times at a short interval before falling back to the slower watchdog cadence.
    private void StartStartupRetry()
    {
        _startupRetryAttempts = 0;
        _startupRetryTimer = new System.Windows.Forms.Timer { Interval = StartupRetryIntervalMs };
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
            _startupRetryTimer?.Dispose();
            _startupRetryTimer = null;

            if (_monitors.Count == 0)
            {
                _trayIcon.ShowBalloonTip(4000, "ScreenBright", "DDC/CI를 지원하는 모니터를 찾지 못했습니다. 외부 모니터의 OSD 메뉴에서 DDC/CI 옵션이 켜져 있는지 확인하세요.", ToolTipIcon.Warning);
            }
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            RefreshMonitorsQuiet();
    }

    private ToolStripMenuItem BuildContrastCeilingMenu()
    {
        var ceilingMenu = new ToolStripMenuItem("대비 최대값 (밝기 0 이후 적용)");

        foreach (int percent in ContrastCeilingChoices)
        {
            var item = new ToolStripMenuItem($"{percent}%") { Checked = percent == _contrastCeilingPercent };
            item.Click += (_, _) =>
            {
                _contrastCeilingPercent = percent;
                foreach (ToolStripMenuItem sibling in ceilingMenu.DropDownItems)
                    sibling.Checked = sibling == item;
            };
            ceilingMenu.DropDownItems.Add(item);
        }

        return ceilingMenu;
    }

    private static Icon LoadTrayIcon()
    {
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    private void ToggleAutoBrightness()
    {
        if (_autoBrightnessEnabled)
        {
            DisableAutoBrightness();
        }
        else
        {
            _autoBrightnessEnabled = true;
            if (_autoBrightnessMenuItem is not null)
                _autoBrightnessMenuItem.Checked = true;

            _cameraSensor.Start();
            _trayIcon.ShowBalloonTip(2000, "ScreenBright", "카메라 자동 밝기 조절을 켰습니다.", ToolTipIcon.Info);
        }
    }

    private void DisableAutoBrightness(bool showNotice = true)
    {
        if (!_autoBrightnessEnabled)
            return;

        _autoBrightnessEnabled = false;
        if (_autoBrightnessMenuItem is not null)
            _autoBrightnessMenuItem.Checked = false;

        _cameraSensor.Stop();
        StopCameraTransition();
        _cameraPendingLevel = null;

        if (showNotice)
            _trayIcon.ShowBalloonTip(2000, "ScreenBright", "카메라 자동 밝기 조절을 껐습니다.", ToolTipIcon.Info);
    }

    // Combines brightness (0..MaxLevel) and contrast (0..MaxLevel) into one continuous scale,
    // the same way a user's manual F3/F4 presses move through the two in sequence: MaxLevel..2*MaxLevel
    // is plain brightness, and below that is contrast taking over as brightness bottoms out at 0.
    private int GetCombinedLevel()
    {
        if (_contrastActive)
            return _contrastLevel;

        return BrightnessOsd.MaxLevel + _brightnessLevel;
    }

    private void ApplyCombinedLevel(int combinedLevel)
    {
        if (combinedLevel >= BrightnessOsd.MaxLevel)
        {
            _contrastActive = false;
            _brightnessLevel = combinedLevel - BrightnessOsd.MaxLevel;
            _contrastLevel = BrightnessOsd.MaxLevel;
        }
        else
        {
            _contrastActive = true;
            _brightnessLevel = 0;
            _contrastLevel = Math.Clamp(combinedLevel, 1, BrightnessOsd.MaxLevel - 1);
        }

        // Applied directly to hardware, like manual control, but without popping up the OSD sliders.
        ApplyBrightnessToHardware();
        ApplyContrastToHardware();
    }

    private void OnCameraBrightnessSampled(double normalizedBrightness)
    {
        if (!_autoBrightnessEnabled)
            return;

        int candidateLevel = Math.Clamp((int)Math.Round(normalizedBrightness * (2 * BrightnessOsd.MaxLevel - 1)) + 1, 1, 2 * BrightnessOsd.MaxLevel);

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

        int step = Math.Sign(target - current);
        ApplyCombinedLevel(current + step);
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

        DisableAutoBrightness(showNotice: false);
        _trayIcon.ShowBalloonTip(4000, "ScreenBright", "카메라를 찾을 수 없어 자동 밝기 조절을 껐습니다.", ToolTipIcon.Warning);
    }

    private void CheckMonitorHealth()
    {
        bool needsRescan = _monitors.Count == 0 || !AnyMonitorResponding();

        if (needsRescan)
            RefreshMonitorsQuiet();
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
    // hundreds of ms. Callers may run on the low-level keyboard hook thread, where the OS
    // requires the hook proc to return quickly, so the enumeration itself runs on a background
    // thread and only the resulting state update is marshalled back to the UI thread.
    private bool _monitorRescanInProgress;

    private void RefreshMonitorsQuiet()
    {
        if (_monitorRescanInProgress)
            return;

        _monitorRescanInProgress = true;
        var previousMonitors = _monitors;

        Task.Run(() => _controller.GetPhysicalMonitors()).ContinueWith(task =>
        {
            _monitorRescanInProgress = false;

            if (task.IsFaulted || task.Result.Count == 0)
                return; // still nothing to find; stay quiet and let the watchdog try again next tick

            var newMonitors = task.Result;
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

            _controller.ReleaseMonitors(previousMonitors);
            _monitors = newMonitors;
            _brightnessLevel = ReadInitialLevel(_monitors);
            _contrastActive = false;

            if (previousMonitors.Count == 0)
                _trayIcon.ShowBalloonTip(2000, "ScreenBright", $"모니터 {_monitors.Count}개를 다시 찾았습니다.", ToolTipIcon.Info);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => RecreateOsdWindows();

    private void RecreateOsdWindows()
    {
        foreach (var osd in _osdWindows)
            osd.Dispose();

        _osdWindows = Screen.AllScreens.Select(screen => new BrightnessOsd(screen.Bounds)).ToList();
    }

    private int ReadInitialLevel(List<DdcMonitorController.MonitorHandle> monitors)
    {
        foreach (var monitor in monitors)
        {
            if (monitor.BrightnessMax > monitor.BrightnessMin && _controller.TryGetBrightness(monitor.Handle, out _, out var current, out _))
            {
                return Math.Clamp(
                    (int)Math.Round((current - monitor.BrightnessMin) / (double)(monitor.BrightnessMax - monitor.BrightnessMin) * BrightnessOsd.MaxLevel),
                    0,
                    BrightnessOsd.MaxLevel);
            }
        }

        return BrightnessOsd.MaxLevel / 2;
    }

    private void RefreshMonitors()
    {
        _controller.ReleaseMonitors(_monitors);
        _monitors = _controller.GetPhysicalMonitors();
        _brightnessLevel = ReadInitialLevel(_monitors);
        _contrastActive = false;
        _trayIcon.ShowBalloonTip(2000, "ScreenBright", $"모니터 {_monitors.Count}개를 찾았습니다.", ToolTipIcon.Info);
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
            RefreshMonitorsQuiet();

        _lastBrightnessKeyMs = nowMs;
    }

    private void HandleDecrease(int step)
    {
        RescanIfBrightnessKeyIdle();

        if (_autoBrightnessEnabled)
            DisableAutoBrightness();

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
            DisableAutoBrightness();

        if (_monitorsAsleep)
            WakeMonitors();

        if (_contrastActive)
        {
            AdjustContrast(step);
            return;
        }

        AdjustBrightness(step);
    }

    private void ActivateContrastMode()
    {
        _contrastActive = true;
        _contrastLevel = BrightnessOsd.MaxLevel;
        _brightnessLevel = 0;
        UpdateOsds();
        ApplyBrightnessToHardware();
        ApplyContrastToHardware();
    }

    private void AdjustContrast(int delta)
    {
        if (delta < 0)
        {
            int flooredLevel = Math.Max(1, _contrastLevel + delta);

            if (flooredLevel == 1)
            {
                if (_contrastLevel == 1)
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

                // Just arrived at the floor this tick; land on 1 without starting the hold countdown yet.
                _contrastFloorStopwatch = null;
                _standbyTriggered = false;
                _contrastLevel = 1;
                _brightnessLevel = 0;
                UpdateOsds();
                ApplyBrightnessToHardware();
                ApplyContrastToHardware();
                return;
            }

            _contrastFloorStopwatch = null;
            _standbyTriggered = false;
            _contrastLevel = flooredLevel;
            _brightnessLevel = 0;
            UpdateOsds();
            ApplyBrightnessToHardware();
            ApplyContrastToHardware();
            return;
        }

        _contrastFloorStopwatch = null;
        _standbyTriggered = false;

        _contrastLevel = Math.Clamp(_contrastLevel + delta, 0, BrightnessOsd.MaxLevel);
        _brightnessLevel = 0;
        UpdateOsds();
        ApplyBrightnessToHardware();
        ApplyContrastToHardware();

        if (_contrastLevel >= BrightnessOsd.MaxLevel)
        {
            _contrastActive = false; // contrast fully restored; hand control back to brightness
        }
    }

    private void AdjustBrightness(int levelDelta)
    {
        _brightnessLevel = Math.Clamp(_brightnessLevel + levelDelta, 0, BrightnessOsd.MaxLevel);
        _contrastLevel = BrightnessOsd.MaxLevel;
        UpdateOsds();
        ApplyBrightnessToHardware();
        ApplyContrastToHardware();
    }

    private void UpdateOsds()
    {
        _trayIcon.Text = _contrastActive
            ? $"ScreenBright - 밝기 0% / 대비 {(int)Math.Round(_contrastLevel / (double)BrightnessOsd.MaxLevel * _contrastCeilingPercent)}%"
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
        {
            _trayIcon.ShowBalloonTip(2000, "ScreenBright", "조절할 모니터가 없습니다. 트레이 메뉴에서 다시 검색해보세요.", ToolTipIcon.Warning);
        }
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
            while (true)
            {
                int level = _pendingBrightnessLevel;

                await Task.Run(() =>
                {
                    foreach (var monitor in _monitors)
                    {
                        uint raw = monitor.BrightnessMax > monitor.BrightnessMin
                            ? (uint)Math.Round(monitor.BrightnessMin + level / (double)BrightnessOsd.MaxLevel * (monitor.BrightnessMax - monitor.BrightnessMin))
                            : monitor.BrightnessMin;

                        _controller.TrySetBrightness(monitor.Handle, raw);
                    }
                });

                if (_pendingBrightnessLevel == level)
                    break;
            }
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
                int ceilingPercent = _contrastCeilingPercent;

                await Task.Run(() =>
                {
                    foreach (var monitor in _monitors)
                    {
                        uint effectiveMax = (uint)Math.Round(monitor.ContrastMax * (ceilingPercent / 100.0));
                        uint raw = effectiveMax > 0
                            ? (uint)Math.Round(level / (double)BrightnessOsd.MaxLevel * effectiveMax)
                            : 0;

                        _controller.TrySetContrast(monitor.Handle, raw);
                    }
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

    private void TriggerMonitorStandby()
    {
        _monitorsAsleep = true;
        var monitorsSnapshot = _monitors;
        _trayIcon.ShowBalloonTip(4000, "ScreenBright", "모니터를 절전 모드로 전환합니다. 다시 켜려면 F4를 누르거나 트레이 메뉴의 '화면 켜기'를 사용하세요.", ToolTipIcon.Info);

        _ = Task.Run(() =>
        {
            foreach (var monitor in monitorsSnapshot)
                _controller.TrySetMonitorStandby(monitor.Handle);
        });
    }

    private void WakeMonitors()
    {
        _monitorsAsleep = false;
        var monitorsSnapshot = _monitors;
        _trayIcon.ShowBalloonTip(2000, "ScreenBright", "모니터 절전 해제 명령을 보냈습니다.", ToolTipIcon.Info);

        _ = Task.Run(() =>
        {
            foreach (var monitor in monitorsSnapshot)
                _controller.TrySetMonitorOn(monitor.Handle);
        });
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _monitorWatchdogTimer.Stop();
        _monitorWatchdogTimer.Dispose();
        _startupRetryTimer?.Stop();
        _startupRetryTimer?.Dispose();
        _cameraTransitionTimer.Stop();
        _cameraTransitionTimer.Dispose();
        _cameraSensor.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _controller.ReleaseMonitors(_monitors);
        _hotkeyManager?.Dispose();

        foreach (var osd in _osdWindows)
            osd.Dispose();

        base.ExitThreadCore();
    }
}

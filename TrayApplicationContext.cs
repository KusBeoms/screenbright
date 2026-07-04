using System.Diagnostics;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScreenBright;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const int ContrastFloorHoldMs = 200;
    private static readonly int[] ContrastCeilingChoices = { 50, 60, 70, 80, 90, 100 };

    private readonly NotifyIcon _trayIcon;
    private readonly DdcMonitorController _controller = new();
    private readonly SemaphoreSlim _brightnessLock = new(1, 1);
    private readonly SemaphoreSlim _contrastLock = new(1, 1);
    private AcceleratingHotkeyManager? _hotkeyManager;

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

    public TrayApplicationContext()
    {
        _monitors = _controller.GetPhysicalMonitors();
        _brightnessLevel = ReadInitialLevel(_monitors);
        RecreateOsdWindows();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        var menu = new ContextMenuStrip();
        menu.Items.Add("화면 켜기 (절전 해제)", null, (_, _) => WakeMonitors());
        menu.Items.Add("모니터 다시 검색", null, (_, _) => RefreshMonitors());
        menu.Items.Add(BuildContrastCeilingMenu());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => ExitThread());

        _trayIcon = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true,
            Text = "ScreenBright (F3 어둡게 / F4 밝게)",
            ContextMenuStrip = menu
        };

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
            _trayIcon.ShowBalloonTip(4000, "ScreenBright", "DDC/CI를 지원하는 모니터를 찾지 못했습니다. 외부 모니터의 OSD 메뉴에서 DDC/CI 옵션이 켜져 있는지 확인하세요.", ToolTipIcon.Warning);
        }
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

    private void HandleDecrease(int step)
    {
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
        UpdateOsds();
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
                UpdateOsds();
                ApplyContrastToHardware();
                return;
            }

            _contrastFloorStopwatch = null;
            _standbyTriggered = false;
            _contrastLevel = flooredLevel;
            UpdateOsds();
            ApplyContrastToHardware();
            return;
        }

        _contrastFloorStopwatch = null;
        _standbyTriggered = false;

        _contrastLevel = Math.Clamp(_contrastLevel + delta, 0, BrightnessOsd.MaxLevel);
        UpdateOsds();
        ApplyContrastToHardware();

        if (_contrastLevel >= BrightnessOsd.MaxLevel)
        {
            _contrastActive = false; // contrast fully restored; hand control back to brightness
        }
    }

    private void AdjustBrightness(int levelDelta)
    {
        _brightnessLevel = Math.Clamp(_brightnessLevel + levelDelta, 0, BrightnessOsd.MaxLevel);
        UpdateOsds();
        ApplyBrightnessToHardware();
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
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _controller.ReleaseMonitors(_monitors);
        _hotkeyManager?.Dispose();

        foreach (var osd in _osdWindows)
            osd.Dispose();

        base.ExitThreadCore();
    }
}

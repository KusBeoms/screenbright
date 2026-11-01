namespace ScreenBright.Core.Ddc;

public sealed class DdcMonitorController
{
    private const byte VcpContrast = 0x12;
    private const byte VcpPowerMode = 0xD6;
    private const uint PowerModeOn = 0x01;
    // 0x05 = hard off: the screen stays off whatever the input signal does. 0x04 (DPMS-style off) makes SKG V32Q-75 wake
    // by itself ~2 s later because the video signal is still there; 0x02 and 0x03 are ignored by it (measured with a webcam).
    private const uint PowerModeOff = 0x05;

    public sealed record MonitorHandle(IntPtr Handle, string Description, uint BrightnessMin, uint BrightnessMax, uint ContrastMax, int Left);

    /// <summary>The monitors that answer DDC/CI, left to right. Each handle must be released with <see cref="ReleaseMonitors"/>.</summary>
    public List<MonitorHandle> GetPhysicalMonitors()
    {
        var handles = new List<MonitorHandle>();

        bool Callback(IntPtr hMonitor, IntPtr hdc, ref DdcNative.RECT rect, IntPtr data)
        {
            uint count = 0;
            if (!DdcNative.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, ref count) || count == 0)
                return true;

            var physicalMonitors = new DdcNative.PHYSICAL_MONITOR[count];
            if (DdcNative.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
            {
                foreach (var pm in physicalMonitors)
                {
                    // Cache the min/max ranges once so hotkey presses only need a single Set
                    // round trip instead of a Get+Set pair, which is what made adjustments feel laggy.
                    uint brightnessMin = 0, brightnessCurrent = 0, brightnessMax = 100;
                    DdcNative.GetMonitorBrightness(pm.hPhysicalMonitor, ref brightnessMin, ref brightnessCurrent, ref brightnessMax);

                    uint contrastCurrent = 0, contrastMax = 100;
                    DdcNative.GetVCPFeatureAndVCPFeatureReply(pm.hPhysicalMonitor, VcpContrast, IntPtr.Zero, ref contrastCurrent, ref contrastMax);

                    handles.Add(new MonitorHandle(pm.hPhysicalMonitor, pm.szPhysicalMonitorDescription, brightnessMin, brightnessMax, contrastMax, rect.Left));
                }
            }

            return true;
        }

        DdcNative.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        // Left to right, so "monitor 1" means the same screen every time.
        return handles.OrderBy(h => h.Left).ToList();
    }

    public void ReleaseMonitors(IEnumerable<MonitorHandle> monitors)
    {
        foreach (var monitor in monitors)
            DdcNative.DestroyPhysicalMonitor(monitor.Handle);
    }

    public bool TryGetBrightness(IntPtr handle, out uint min, out uint current, out uint max)
    {
        min = 0;
        current = 0;
        max = 0;
        return DdcNative.GetMonitorBrightness(handle, ref min, ref current, ref max);
    }

    public bool TryGetContrast(IntPtr handle, out uint current, out uint max)
    {
        current = 0;
        max = 0;
        return DdcNative.GetVCPFeatureAndVCPFeatureReply(handle, VcpContrast, IntPtr.Zero, ref current, ref max);
    }

    public bool TrySetBrightness(IntPtr handle, uint value)
    {
        return DdcNative.SetMonitorBrightness(handle, value);
    }

    public bool TrySetContrast(IntPtr handle, uint value)
    {
        return DdcNative.SetVCPFeature(handle, VcpContrast, value);
    }

    public bool TrySetMonitorStandby(IntPtr handle)
    {
        return DdcNative.SetVCPFeature(handle, VcpPowerMode, PowerModeOff);
    }

    public bool TrySetMonitorOn(IntPtr handle)
    {
        return DdcNative.SetVCPFeature(handle, VcpPowerMode, PowerModeOn);
    }
}

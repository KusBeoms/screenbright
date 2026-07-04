namespace ScreenBright;

internal sealed class DdcMonitorController
{
    private const byte VcpContrast = 0x12;
    private const byte VcpPowerMode = 0xD6;
    private const uint PowerModeOn = 0x01;
    private const uint PowerModeOff = 0x04;

    public sealed record MonitorHandle(IntPtr Handle, string Description, uint BrightnessMin, uint BrightnessMax, uint ContrastMax);

    public List<MonitorHandle> GetPhysicalMonitors()
    {
        var handles = new List<MonitorHandle>();

        bool Callback(IntPtr hMonitor, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data)
        {
            uint count = 0;
            if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, ref count) || count == 0)
                return true;

            var physicalMonitors = new NativeMethods.PHYSICAL_MONITOR[count];
            if (NativeMethods.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
            {
                foreach (var pm in physicalMonitors)
                {
                    // Cache the min/max ranges once so hotkey presses only need a single Set
                    // round trip instead of a Get+Set pair, which is what made adjustments feel laggy.
                    uint brightnessMin = 0, brightnessCurrent = 0, brightnessMax = 100;
                    NativeMethods.GetMonitorBrightness(pm.hPhysicalMonitor, ref brightnessMin, ref brightnessCurrent, ref brightnessMax);

                    uint contrastCurrent = 0, contrastMax = 100;
                    NativeMethods.GetVCPFeatureAndVCPFeatureReply(pm.hPhysicalMonitor, VcpContrast, IntPtr.Zero, ref contrastCurrent, ref contrastMax);

                    handles.Add(new MonitorHandle(pm.hPhysicalMonitor, pm.szPhysicalMonitorDescription, brightnessMin, brightnessMax, contrastMax));
                }
            }

            return true;
        }

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        return handles;
    }

    public void ReleaseMonitors(IEnumerable<MonitorHandle> monitors)
    {
        foreach (var monitor in monitors)
            NativeMethods.DestroyPhysicalMonitor(monitor.Handle);
    }

    public bool TryGetBrightness(IntPtr handle, out uint min, out uint current, out uint max)
    {
        min = 0;
        current = 0;
        max = 0;
        return NativeMethods.GetMonitorBrightness(handle, ref min, ref current, ref max);
    }

    public bool TrySetBrightness(IntPtr handle, uint value)
    {
        return NativeMethods.SetMonitorBrightness(handle, value);
    }

    public bool TrySetContrast(IntPtr handle, uint value)
    {
        return NativeMethods.SetVCPFeature(handle, VcpContrast, value);
    }

    public bool TrySetMonitorStandby(IntPtr handle)
    {
        return NativeMethods.SetVCPFeature(handle, VcpPowerMode, PowerModeOff);
    }

    public bool TrySetMonitorOn(IntPtr handle)
    {
        return NativeMethods.SetVCPFeature(handle, VcpPowerMode, PowerModeOn);
    }
}

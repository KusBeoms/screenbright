using System.Runtime.InteropServices;

namespace ScreenBright;

internal sealed class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;
    private const int LLKHF_EXTENDED = 0x01;

    public delegate void KeyStateChanged(int vkCode, bool isDown);

    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private readonly IntPtr _hookId;
    private readonly HashSet<int> _watchedKeys;
    private readonly HashSet<int> _keysDown = new();

    public event KeyStateChanged? KeyChanged;

    public LowLevelKeyboardHook(IEnumerable<int> watchedVirtualKeyCodes)
    {
        _watchedKeys = new HashSet<int>(watchedVirtualKeyCodes);
        _proc = HookCallback;

        using var curProcess = System.Diagnostics.Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;
        _hookId = NativeMethods.SetWindowsHookEx(WH_KEYBOARD_LL, _proc, NativeMethods.GetModuleHandle(curModule.ModuleName!), 0);

        if (_hookId == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"키보드 후크 설치에 실패했습니다 (오류 코드 {error}).");
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            int vkCode = Marshal.ReadInt32(lParam);

            // Many laptops send the Fn-combo variant of an F-key with the "extended key" flag
            // set (the same bit used to distinguish e.g. right Ctrl / numpad Enter). When that
            // bit is set for a watched key, treat it as "Fn held" and let it fall through to
            // whatever the OS/keyboard driver would normally do with it, instead of intercepting it.
            int flags = Marshal.ReadInt32(lParam, 8);
            bool isExtended = (flags & LLKHF_EXTENDED) != 0;

            if (_watchedKeys.Contains(vkCode) && !isExtended)
            {
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                {
                    if (_keysDown.Add(vkCode))
                        KeyChanged?.Invoke(vkCode, true);

                    return (IntPtr)1;
                }

                if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    _keysDown.Remove(vkCode);
                    KeyChanged?.Invoke(vkCode, false);
                    return (IntPtr)1;
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        NativeMethods.UnhookWindowsHookEx(_hookId);
    }
}

using System.Runtime.InteropServices;
using ScreenBright.Core;

namespace ScreenBright;

internal sealed class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;
    private const int LLKHF_EXTENDED = 0x01;
    private const int LLKHF_LOWER_IL_INJECTED = 0x02;
    private const int LLKHF_INJECTED = 0x10;

    public delegate void KeyStateChanged(int vkCode, bool isDown);

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    private readonly LowLevelKeyboardProc _proc;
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
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(curModule.ModuleName!), 0);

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
                    {
                        LogKey(vkCode, "down", flags, lParam);
                        KeyChanged?.Invoke(vkCode, true);
                    }

                    return (IntPtr)1;
                }

                if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    _keysDown.Remove(vkCode);
                    LogKey(vkCode, "up", flags, lParam);
                    KeyChanged?.Invoke(vkCode, false);
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    // Who sent a key matters when the screen wakes without anyone pressing F4: an injected key (LLKHF_INJECTED)
    // comes from another program, a real one from a keyboard (scan code and extra info tell which device path).
    private static void LogKey(int vkCode, string state, int flags, IntPtr lParam) =>
        Log.Info($"key {state} vk=0x{vkCode:X2} scan=0x{Marshal.ReadInt32(lParam, 4):X} injected={(flags & LLKHF_INJECTED) != 0} lowerIL={(flags & LLKHF_LOWER_IL_INJECTED) != 0} extra=0x{Marshal.ReadIntPtr(lParam, 16).ToInt64():X}");

    public void Dispose()
    {
        UnhookWindowsHookEx(_hookId);
    }
}

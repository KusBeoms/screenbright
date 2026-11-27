using System.Runtime.InteropServices;
using System.Windows.Threading;
using ScreenBright.Core;

namespace ScreenBright;

/// <summary>
/// WH_KEYBOARD_LL hook for the brightness keys. It runs on its own thread with its own message loop, so the hook proc
/// answers at once even while the UI thread is busy (DDC/CI calls, OSD windows being rebuilt on display changes).
/// Windows silently removes a low-level hook whose proc misses the LowLevelHooksTimeout, and a hook installed later
/// by another program (a game) is called before ours and can swallow the key. Both look the same: our proc is never
/// called again. So the hook is re-installed every few seconds, which also keeps it first in the chain.
/// </summary>
internal sealed class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_TIMER = 0x0113;
    private const int WM_QUIT = 0x0012;
    private const int LLKHF_EXTENDED = 0x01;
    private const int LLKHF_LOWER_IL_INJECTED = 0x02;
    private const int LLKHF_INJECTED = 0x10;
    private const uint ReinstallIntervalMs = 5000;

    public delegate void KeyStateChanged(int vkCode, bool isDown);

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private readonly LowLevelKeyboardProc _proc;
    private readonly HashSet<int> _watchedKeys;
    private readonly HashSet<int> _keysDown = new(); // touched only on the hook thread
    private readonly Dispatcher _dispatcher;
    private readonly Thread _thread;
    private readonly IntPtr _module;
    private IntPtr _hookId;
    private uint _threadId;
    private int _reinstallFailures;

    /// <summary>Raised on the thread that created the hook (the UI thread).</summary>
    public event KeyStateChanged? KeyChanged;

    public LowLevelKeyboardHook(IEnumerable<int> watchedVirtualKeyCodes)
    {
        _watchedKeys = new HashSet<int>(watchedVirtualKeyCodes);
        _proc = HookCallback;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _module = GetModuleHandle(null);

        int installError = 0;
        using var installed = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ref installError, installed)) { IsBackground = true, Name = "Keyboard hook" };
        _thread.Start();
        installed.Wait();

        if (installError != 0)
            throw new InvalidOperationException($"키보드 후크 설치에 실패했습니다 (오류 코드 {installError}).");
    }

    private void Run(ref int installError, ManualResetEventSlim installed)
    {
        _threadId = GetCurrentThreadId();
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, _module, 0);
        if (_hookId == IntPtr.Zero)
        {
            installError = Marshal.GetLastWin32Error();
            installed.Set();
            return;
        }

        installed.Set();
        var timer = SetTimer(IntPtr.Zero, UIntPtr.Zero, ReinstallIntervalMs, IntPtr.Zero);

        // The hook proc is called from inside GetMessage on this thread; the thread timer arrives here as WM_TIMER.
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_TIMER && msg.hwnd == IntPtr.Zero)
                Reinstall();
        }

        KillTimer(IntPtr.Zero, timer);
        if (_hookId != IntPtr.Zero)
            UnhookWindowsHookEx(_hookId);
        _hookId = IntPtr.Zero;
    }

    // New hook first, then drop the old one, so there is never a moment without a hook.
    private void Reinstall()
    {
        var fresh = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, _module, 0);
        if (fresh == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            if (_reinstallFailures++ == 0)
                Log.Error($"keyboard hook re-install failed (error {error}); keeping the current one");
            return;
        }

        if (_reinstallFailures > 0)
            Log.Info($"keyboard hook re-installed after {_reinstallFailures} failed attempt(s)");
        _reinstallFailures = 0;

        var old = _hookId;
        _hookId = fresh;
        UnhookWindowsHookEx(old);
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
                        Raise(vkCode, true, flags, lParam);

                    return (IntPtr)1;
                }

                if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    _keysDown.Remove(vkCode);
                    Raise(vkCode, false, flags, lParam);
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    // Everything slow (the log file, brightness work, OSD) happens on the UI thread; the hook proc only queues it.
    private void Raise(int vkCode, bool isDown, int flags, IntPtr lParam)
    {
        int scan = Marshal.ReadInt32(lParam, 4);
        long extra = Marshal.ReadIntPtr(lParam, 16).ToInt64();
        _dispatcher.BeginInvoke(() =>
        {
            LogKey(vkCode, isDown ? "down" : "up", scan, flags, extra);
            KeyChanged?.Invoke(vkCode, isDown);
        });
    }

    // Who sent a key matters when the screen wakes without anyone pressing F4: an injected key (LLKHF_INJECTED)
    // comes from another program, a real one from a keyboard (scan code and extra info tell which device path).
    private static void LogKey(int vkCode, string state, int scan, int flags, long extra) =>
        Log.Info($"key {state} vk=0x{vkCode:X2} scan=0x{scan:X} injected={(flags & LLKHF_INJECTED) != 0} lowerIL={(flags & LLKHF_LOWER_IL_INJECTED) != 0} extra=0x{extra:X}");

    public void Dispose()
    {
        if (_threadId != 0)
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(2));
    }
}

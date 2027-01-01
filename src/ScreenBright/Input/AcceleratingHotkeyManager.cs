using System.Diagnostics;
using System.Windows.Threading;
using ScreenBright.Core;
using Route = ScreenBright.Core.BrightnessKeyState.Route;

namespace ScreenBright;

/// <summary>
/// Turns key down/up events from the keyboard hook into "steps": a tap is exactly one step, holding longer repeats
/// and accelerates (<see cref="BrightnessLevels.AcceleratedStep"/>).
/// </summary>
internal sealed class AcceleratingHotkeyManager : IDisposable
{
    private const int RepeatIntervalMs = 40;

    private sealed class KeyState(Action<int> onRepeat, Action onReleased)
    {
        public Action<int> OnRepeat { get; } = onRepeat;
        public Action OnReleased { get; } = onReleased;
        public DispatcherTimer? DelayTimer { get; set; }
        public DispatcherTimer? RepeatTimer { get; set; }
        public Stopwatch? HoldStopwatch { get; set; }

        public void StopTimers()
        {
            DelayTimer?.Stop();
            DelayTimer = null;
            RepeatTimer?.Stop();
            RepeatTimer = null;
        }
    }

    private readonly LowLevelKeyboardHook _hook;
    private readonly Dictionary<Route, KeyState> _keys = new();
    public BrightnessHotkeys Hotkeys { set => _hook.Hotkeys = value; }

    public AcceleratingHotkeyManager(BrightnessHotkeys hotkeys, Action<int> decrease, Action<int> increase, Action released)
    {
        _keys[Route.Decrease] = new KeyState(decrease, released);
        _keys[Route.Increase] = new KeyState(increase, released);
        _hook = new LowLevelKeyboardHook(hotkeys);
        _hook.KeyChanged += OnKeyChanged;
    }

    private void OnKeyChanged(Route route, bool isDown)
    {
        if (!_keys.TryGetValue(route, out var state))
            return;

        if (isDown)
        {
            if (state.DelayTimer is not null || state.RepeatTimer is not null)
                return; // already tracking this key as held

            state.HoldStopwatch = Stopwatch.StartNew();
            state.OnRepeat(1); // a short tap always moves exactly one step

            var delayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BrightnessLevels.InitialRepeatDelayMs) };
            delayTimer.Tick += (_, _) =>
            {
                delayTimer.Stop();
                state.DelayTimer = null;
                StartRepeating(state);
            };
            state.DelayTimer = delayTimer;
            delayTimer.Start();
        }
        else
        {
            state.StopTimers();
            state.HoldStopwatch = null;
            state.OnReleased();
        }
    }

    private static void StartRepeating(KeyState state)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RepeatIntervalMs) };
        timer.Tick += (_, _) => state.OnRepeat(BrightnessLevels.AcceleratedStep(state.HoldStopwatch!.ElapsedMilliseconds));
        state.RepeatTimer = timer;
        timer.Start();
    }

    public void Dispose()
    {
        foreach (var state in _keys.Values)
            state.StopTimers();

        _hook.Dispose();
    }
}

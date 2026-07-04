using System.Diagnostics;
using System.Windows.Forms;

namespace ScreenBright;

internal sealed class AcceleratingHotkeyManager : IDisposable
{
    private const int InitialRepeatDelayMs = 200;
    private const int RepeatIntervalMs = 40;
    private const int AccelerationWindowMs = 250;
    private const int MaxStep = 5;

    private sealed class KeyState
    {
        public KeyState(Action<int> onRepeat, Action onReleased)
        {
            OnRepeat = onRepeat;
            OnReleased = onReleased;
        }

        public Action<int> OnRepeat { get; }
        public Action OnReleased { get; }
        public System.Windows.Forms.Timer? DelayTimer { get; set; }
        public System.Windows.Forms.Timer? RepeatTimer { get; set; }
        public Stopwatch? HoldStopwatch { get; set; }
    }

    private readonly LowLevelKeyboardHook _hook;
    private readonly Dictionary<int, KeyState> _keys = new();

    public AcceleratingHotkeyManager(IEnumerable<(Keys Key, Action<int> OnRepeat, Action OnReleased)> bindings)
    {
        foreach (var binding in bindings)
            _keys[(int)binding.Key] = new KeyState(binding.OnRepeat, binding.OnReleased);

        _hook = new LowLevelKeyboardHook(_keys.Keys);
        _hook.KeyChanged += OnKeyChanged;
    }

    private void OnKeyChanged(int vkCode, bool isDown)
    {
        if (!_keys.TryGetValue(vkCode, out var state))
            return;

        if (isDown)
        {
            if (state.DelayTimer is not null || state.RepeatTimer is not null)
                return; // already tracking this key as held

            state.HoldStopwatch = Stopwatch.StartNew();
            state.OnRepeat(1); // a short tap always moves exactly one step

            var delayTimer = new System.Windows.Forms.Timer { Interval = InitialRepeatDelayMs };
            delayTimer.Tick += (_, _) =>
            {
                delayTimer.Stop();
                delayTimer.Dispose();
                state.DelayTimer = null;
                StartRepeating(state);
            };
            state.DelayTimer = delayTimer;
            delayTimer.Start();
        }
        else
        {
            state.DelayTimer?.Stop();
            state.DelayTimer?.Dispose();
            state.DelayTimer = null;

            state.RepeatTimer?.Stop();
            state.RepeatTimer?.Dispose();
            state.RepeatTimer = null;

            state.HoldStopwatch = null;
            state.OnReleased();
        }
    }

    private static void StartRepeating(KeyState state)
    {
        var timer = new System.Windows.Forms.Timer { Interval = RepeatIntervalMs };
        timer.Tick += (_, _) =>
        {
            long accelMs = Math.Max(0, state.HoldStopwatch!.ElapsedMilliseconds - InitialRepeatDelayMs);
            int step = Math.Min(MaxStep, 1 + (int)(accelMs / AccelerationWindowMs));
            state.OnRepeat(step);
        };
        state.RepeatTimer = timer;
        timer.Start();
    }

    public void Dispose()
    {
        foreach (var state in _keys.Values)
        {
            state.DelayTimer?.Stop();
            state.DelayTimer?.Dispose();
            state.RepeatTimer?.Stop();
            state.RepeatTimer?.Dispose();
        }

        _hook.Dispose();
    }
}

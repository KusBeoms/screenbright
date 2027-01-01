namespace ScreenBright.Core;

/// <summary>Routes each press, including repeats and release, to the recipient chosen on key down.</summary>
public sealed class BrightnessKeyState(BrightnessHotkeys hotkeys)
{
    public enum Route { PassThrough, Swallow, Decrease, Increase }

    private readonly Dictionary<int, Route> _held = new();
    private int? _fnDown;

    // The UI replaces the whole mapping. Only the hook thread touches held keys.
    private volatile BrightnessHotkeys _hotkeys = hotkeys;
    public BrightnessHotkeys Hotkeys { set => _hotkeys = value; }

    public Route Handle(int vk, bool isDown, bool extended)
    {
        if (!isDown)
        {
            if (_fnDown == vk) _fnDown = null;
            return _held.Remove(vk, out var route) ? route : Route.PassThrough;
        }

        if (_held.TryGetValue(vk, out var held))
            return held == Route.PassThrough ? Route.PassThrough : Route.Swallow;

        var keys = _hotkeys;
        if (vk != 0 && vk == BrightnessHotkeys.FnKeys[keys.Fn])
        {
            _fnDown = vk;
            return _held[vk] = Route.Swallow;
        }

        Route target;
        if (vk == BrightnessHotkeys.FunctionKeys[keys.Decrease]) target = Route.Decrease;
        else if (vk == BrightnessHotkeys.FunctionKeys[keys.Increase]) target = Route.Increase;
        else return Route.PassThrough;

        if (extended || _fnDown.HasValue) target = Route.PassThrough;
        // A new mapping can point to an action that is still held under its previous key.
        else if (_held.ContainsValue(target)) target = Route.Swallow;
        return _held[vk] = target;
    }
}

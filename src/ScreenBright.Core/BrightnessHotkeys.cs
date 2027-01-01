namespace ScreenBright.Core;

/// <summary>Windows virtual keys available in the shortcut settings.</summary>
public sealed record BrightnessHotkeys(string Decrease = "F3", string Increase = "F4", string Fn = "None")
{
    public static readonly IReadOnlyDictionary<string, int> FunctionKeys =
        Enumerable.Range(1, 24).ToDictionary(n => $"F{n}", n => 0x70 + n - 1);

    public static readonly IReadOnlyDictionary<string, int> FnKeys = new Dictionary<string, int>
    {
        ["None"] = 0,
        ["Scroll Lock"] = 0x91,
        ["Menu"] = 0x5D,
        ["Insert"] = 0x2D,
        ["Caps Lock"] = 0x14,
        ["Right Ctrl"] = 0xA3,
        ["Right Shift"] = 0xA1,
    }.Concat(FunctionKeys).ToDictionary();

    public bool IsValid() =>
        Decrease != null && Increase != null && Fn != null &&
        FunctionKeys.ContainsKey(Decrease) && FunctionKeys.ContainsKey(Increase) && FnKeys.ContainsKey(Fn) &&
        Decrease != Increase && Decrease != Fn && Increase != Fn;
}

namespace ScreenBright.Core;

/// <summary>
/// The 0..<see cref="Max"/> step scale the keys move along, and its mapping to DDC/CI raw values. One continuous
/// "combined" scale joins the two controls the way F3/F4 do: Max..2*Max is plain brightness, and below Max brightness
/// stays at 0 while contrast takes over.
/// </summary>
public static class BrightnessLevels
{
    public const int Max = 50;

    /// <summary>A short tap always moves one step; holding longer than this starts repeating and then accelerating.</summary>
    public const int InitialRepeatDelayMs = 200;
    public const int AccelerationWindowMs = 250;
    public const int MaxStep = 5;

    public static uint ToRawBrightness(int level, uint min, uint max) =>
        max > min ? (uint)Math.Round(min + level / (double)Max * (max - min)) : min;

    /// <summary>Requires <paramref name="max"/> &gt; <paramref name="min"/>.</summary>
    public static int FromRawBrightness(uint current, uint min, uint max) =>
        Math.Clamp((int)Math.Round((current - min) / (double)(max - min) * Max), 0, Max);

    public static uint ToRawContrast(int level, uint contrastMax, int ceilingPercent)
    {
        uint effectiveMax = (uint)Math.Round(contrastMax * (ceilingPercent / 100.0));
        return effectiveMax > 0 ? (uint)Math.Round(level / (double)Max * effectiveMax) : 0;
    }

    public static int Combined(bool contrastActive, int contrastLevel, int brightnessLevel) =>
        contrastActive ? contrastLevel : Max + brightnessLevel;

    public static (bool ContrastActive, int Brightness, int Contrast) Split(int combined) =>
        combined >= Max
            ? (false, combined - Max, Max)
            : (true, 0, Math.Clamp(combined, 1, Max - 1));

    /// <summary>Ambient light 0.0 (dark)..1.0 (bright) to a combined level 1..2*Max.</summary>
    public static int FromAmbient(double normalized) =>
        Math.Clamp((int)Math.Round(normalized * (2 * Max - 1)) + 1, 1, 2 * Max);

    /// <summary>Step size for a key held for <paramref name="heldMs"/>: 1 up to MaxStep.</summary>
    public static int AcceleratedStep(long heldMs) =>
        Math.Min(MaxStep, 1 + (int)(Math.Max(0, heldMs - InitialRepeatDelayMs) / AccelerationWindowMs));
}

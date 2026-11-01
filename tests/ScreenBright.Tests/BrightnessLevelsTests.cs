using ScreenBright.Core;

namespace ScreenBright.Tests;

public class BrightnessLevelsTests
{
    [Theory]
    [InlineData(0, 0u)]
    [InlineData(25, 50u)]
    [InlineData(50, 100u)]
    public void Brightness_maps_the_step_scale_onto_the_monitor_range(int level, uint raw)
    {
        Assert.Equal(raw, BrightnessLevels.ToRawBrightness(level, 0, 100));
        Assert.Equal(level, BrightnessLevels.FromRawBrightness(raw, 0, 100));
    }

    [Fact]
    public void Brightness_honours_a_monitor_minimum_and_a_degenerate_range()
    {
        Assert.Equal(20u, BrightnessLevels.ToRawBrightness(0, 20, 80));
        Assert.Equal(80u, BrightnessLevels.ToRawBrightness(BrightnessLevels.Max, 20, 80));
        Assert.Equal(10u, BrightnessLevels.ToRawBrightness(30, 10, 10));
    }

    [Fact]
    public void Contrast_top_step_is_the_ceiling_percentage_of_the_monitor_contrast()
    {
        Assert.Equal(70u, BrightnessLevels.ToRawContrast(BrightnessLevels.Max, 100, 70));
        Assert.Equal(100u, BrightnessLevels.ToRawContrast(BrightnessLevels.Max, 100, 100));
        Assert.Equal(0u, BrightnessLevels.ToRawContrast(BrightnessLevels.Max, 0, 70));
    }

    [Fact]
    public void Combined_scale_joins_contrast_below_brightness()
    {
        Assert.Equal(BrightnessLevels.Max + 12, BrightnessLevels.Combined(false, BrightnessLevels.Max, 12));
        Assert.Equal(7, BrightnessLevels.Combined(true, 7, 0));
    }

    [Theory]
    [InlineData(100, false, 50, 50)]
    [InlineData(50, false, 0, 50)]   // brightness bottomed out, contrast fully restored
    [InlineData(49, true, 0, 49)]
    [InlineData(1, true, 0, 1)]
    [InlineData(0, true, 0, 1)]      // contrast never goes below its floor of 1
    public void Split_is_the_inverse_of_Combined(int combined, bool contrastActive, int brightness, int contrast)
    {
        Assert.Equal((contrastActive, brightness, contrast), BrightnessLevels.Split(combined));
    }

    [Theory]
    [InlineData(0.0, 1)]
    [InlineData(1.0, 100)]
    [InlineData(-3.0, 1)]
    [InlineData(9.0, 100)]
    public void Ambient_light_maps_into_the_combined_scale(double ambient, int level)
    {
        Assert.Equal(level, BrightnessLevels.FromAmbient(ambient));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(200, 1)]
    [InlineData(450, 2)]
    [InlineData(700, 3)]
    [InlineData(60_000, BrightnessLevels.MaxStep)]
    public void Holding_a_key_accelerates_up_to_the_maximum_step(long heldMs, int step)
    {
        Assert.Equal(step, BrightnessLevels.AcceleratedStep(heldMs));
    }
}

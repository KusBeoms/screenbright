using ScreenBright.Core;
using Route = ScreenBright.Core.BrightnessKeyState.Route;

namespace ScreenBright.Tests;

public class BrightnessKeyStateTests
{
    private const int F3 = 0x72, F4 = 0x73, F8 = 0x77, F9 = 0x78, ScrollLock = 0x91;

    [Fact]
    public void Defaults_capture_plain_keys_once_and_pass_extended_keys()
    {
        var keys = new BrightnessKeyState(new());
        Assert.Equal(Route.Decrease, keys.Handle(F3, true, false));
        Assert.Equal(Route.Swallow, keys.Handle(F3, true, false));
        Assert.Equal(Route.Decrease, keys.Handle(F3, false, true));
        Assert.Equal(Route.Increase, keys.Handle(F4, true, false));
        Assert.Equal(Route.Increase, keys.Handle(F4, false, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, true, true));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, true, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, false, false));
        Assert.Equal(Route.PassThrough, keys.Handle(ScrollLock, true, false));
    }

    [Fact]
    public void Fn_F3_stays_with_the_app_even_when_Fn_is_released_first()
    {
        var keys = new BrightnessKeyState(new(Fn: "Scroll Lock"));
        Assert.Equal(Route.Swallow, keys.Handle(ScrollLock, true, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, true, false));
        Assert.Equal(Route.Swallow, keys.Handle(ScrollLock, false, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, true, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, false, false));
        Assert.Equal(Route.Decrease, keys.Handle(F3, true, false));
    }

    [Fact]
    public void Plain_F3_stops_brightness_repeat_even_when_Fn_is_pressed_later()
    {
        var keys = new BrightnessKeyState(new(Fn: "Right Ctrl"));
        Assert.Equal(Route.Decrease, keys.Handle(F3, true, false));
        Assert.Equal(Route.Swallow, keys.Handle(0xA3, true, true));
        Assert.Equal(Route.Swallow, keys.Handle(F3, true, false));
        Assert.Equal(Route.Decrease, keys.Handle(F3, false, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F4, true, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F4, false, false));
        Assert.Equal(Route.Swallow, keys.Handle(0xA3, false, true));
    }

    [Fact]
    public void Rebinding_keeps_the_old_release_and_frees_F3()
    {
        var keys = new BrightnessKeyState(new());
        Assert.Equal(Route.Decrease, keys.Handle(F3, true, false));
        keys.Hotkeys = new("F8", "F9", "F4");
        Assert.Equal(Route.Decrease, keys.Handle(F3, false, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, true, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F3, false, false));
        Assert.Equal(Route.Decrease, keys.Handle(F8, true, false));
        Assert.Equal(Route.Increase, keys.Handle(F9, true, false));
        Assert.Equal(Route.Decrease, keys.Handle(F8, false, false));
        Assert.Equal(Route.Increase, keys.Handle(F9, false, false));
        Assert.Equal(Route.Swallow, keys.Handle(F4, true, false));
        Assert.Equal(Route.PassThrough, keys.Handle(F8, true, false));
    }
}

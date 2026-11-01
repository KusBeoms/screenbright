using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ScreenBright.Core;

namespace ScreenBright;

/// <summary>The slider panel shown near the bottom of one screen while brightness (and contrast) change.</summary>
public partial class BrightnessOsd : Window
{
    private const double RowHeight = 64;
    private const double TrackWidth = 234;
    private const double TrackHeight = 10;
    private const double AnimationLerpFactor = 0.35; // per 15 ms
    private const double AnimationSnapThreshold = 0.05;
    private const double VisibleOpacity = 0.9;
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(200));

    private enum FadeState { Hidden, FadingIn, Shown, FadingOut }

    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly IntPtr _hwnd;
    private FadeState _fadeState = FadeState.Hidden;
    private int _fadeVersion;

    private double _brightnessDisplay;
    private int _brightnessTarget;
    private bool _hasBrightnessTarget;
    private double _contrastDisplay;
    private int _contrastTarget;
    private bool _hasContrastTarget;
    private bool _contrastVisible;

    private bool _animating;
    private long _lastFrame;

    /// <param name="screenBounds">The screen's bounds in physical pixels.</param>
    public BrightnessOsd(System.Drawing.Rectangle screenBounds)
    {
        InitializeComponent();
        SunRays.Data = CreateSunRays();

        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(_hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeUi.MakeGpuTransparent(_hwnd);
        NativeUi.MakeNoActivate(_hwnd);

        // Centered horizontally, two thirds down; the panel grows downward when the contrast row appears.
        double scale = NativeUi.SystemScale();
        Left = (screenBounds.X + (screenBounds.Width - Width * scale) / 2) / scale;
        Top = (screenBounds.Y + (screenBounds.Height - RowHeight * scale) * 2 / 3) / scale;

        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            _fadeState = FadeState.FadingOut;
            Fade(0, () =>
            {
                Hide();
                _fadeState = FadeState.Hidden;
            });
        };
        UpdateFills();
    }

    private static Geometry CreateSunRays()
    {
        // Eight short rays around a disc of radius 9, centered in the 36x36 icon box.
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                c.BeginFigure(new Point(18 + 13 * Math.Cos(a), 18 + 13 * Math.Sin(a)), false, false);
                c.LineTo(new Point(18 + 17 * Math.Cos(a), 18 + 17 * Math.Sin(a)), true, false);
            }
        }
        g.Freeze();
        return g;
    }

    public void ShowBrightness(int level)
    {
        _brightnessTarget = Math.Clamp(level, 0, BrightnessLevels.Max);
        if (!_hasBrightnessTarget)
        {
            _brightnessDisplay = _brightnessTarget;
            _hasBrightnessTarget = true;
        }
        RevealAndKeepAlive();
    }

    public void ShowContrast(int level)
    {
        if (!_contrastVisible)
        {
            _contrastVisible = true;
            _hasContrastTarget = false;
            ContrastRow.Visibility = Visibility.Visible;
        }

        _contrastTarget = Math.Clamp(level, 0, BrightnessLevels.Max);
        if (!_hasContrastTarget)
        {
            _contrastDisplay = _contrastTarget;
            _hasContrastTarget = true;
        }
        RevealAndKeepAlive();
    }

    public void HideContrast()
    {
        if (!_contrastVisible)
            return;

        _contrastVisible = false;
        _hasContrastTarget = false;
        ContrastRow.Visibility = Visibility.Collapsed;
    }

    private void RevealAndKeepAlive()
    {
        if (_fadeState == FadeState.Hidden)
        {
            Root.BeginAnimation(OpacityProperty, null);
            Root.Opacity = 0;
            Show();
            _fadeState = FadeState.FadingIn;
            Fade(VisibleOpacity, () => _fadeState = FadeState.Shown);
        }
        else if (_fadeState == FadeState.FadingOut)
        {
            // Reverse direction from wherever the fade-out currently is instead of snapping.
            _fadeState = FadeState.FadingIn;
            Fade(VisibleOpacity, () => _fadeState = FadeState.Shown);
        }

        NativeUi.KeepTopmost(_hwnd);
        _hideTimer.Stop();
        _hideTimer.Start();
        StartAnimating();
    }

    private void Fade(double to, Action completed)
    {
        int version = ++_fadeVersion;
        var animation = new DoubleAnimation(Root.Opacity, to, FadeDuration);
        animation.Completed += (_, _) =>
        {
            if (version == _fadeVersion) completed();
        };
        Root.BeginAnimation(OpacityProperty, animation);
    }

    private void StartAnimating()
    {
        if (_animating)
            return;

        _animating = true;
        _lastFrame = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    // Time-based so the slider glides at the same speed on 60 Hz and 144 Hz screens.
    private void OnRendering(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double ms = Math.Min(100, (now - _lastFrame) * 1000.0 / Stopwatch.Frequency);
        _lastFrame = now;
        double k = 1 - Math.Pow(1 - AnimationLerpFactor, ms / 15.0);

        bool stillAnimating = Animate(ref _brightnessDisplay, _brightnessTarget, k);
        if (_contrastVisible)
            stillAnimating |= Animate(ref _contrastDisplay, _contrastTarget, k);

        UpdateFills();

        if (!stillAnimating)
        {
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
        }
    }

    private static bool Animate(ref double display, int target, double k)
    {
        double diff = target - display;
        if (Math.Abs(diff) < AnimationSnapThreshold)
        {
            display = target;
            return false;
        }

        display += diff * k;
        return true;
    }

    private void UpdateFills()
    {
        BrightnessFill.Width = FillWidth(_brightnessDisplay);
        ContrastFill.Width = FillWidth(_contrastDisplay);
    }

    private static double FillWidth(double level) =>
        Math.Max(TrackHeight, Math.Round(TrackWidth * level / BrightnessLevels.Max));

    protected override void OnClosed(EventArgs e)
    {
        _hideTimer.Stop();
        if (_animating)
            CompositionTarget.Rendering -= OnRendering;
        base.OnClosed(e);
    }
}

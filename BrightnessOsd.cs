using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ScreenBright;

internal sealed class BrightnessOsd : Form
{
    public const int MaxLevel = 50;

    private const int PanelWidth = 320;
    private const int RowHeight = 64;
    private const int CornerRadius = 24;
    private const double AnimationLerpFactor = 0.35;
    private const double AnimationSnapThreshold = 0.05;
    private const double VisibleOpacity = 0.9;
    private const int FadeDurationMs = 200;
    private const int FadeTimerIntervalMs = 15;

    private enum FadeState { Hidden, FadingIn, Shown, FadingOut }

    private readonly System.Windows.Forms.Timer _hideTimer;
    private readonly System.Windows.Forms.Timer _animationTimer;
    private readonly System.Windows.Forms.Timer _fadeTimer;

    private FadeState _fadeState = FadeState.Hidden;
    private double _fadeFromOpacity;
    private double _fadeToOpacity;
    private int _fadeElapsedMs;
    private Action? _fadeCompleted;

    private double _brightnessDisplayLevel;
    private int _brightnessTargetLevel;
    private bool _hasBrightnessTarget;

    private double _contrastDisplayLevel;
    private int _contrastTargetLevel;
    private bool _hasContrastTarget;
    private bool _contrastVisible;

    public BrightnessOsd(Rectangle screenBounds)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(32, 32, 32);
        Opacity = 0;
        Size = new Size(PanelWidth, RowHeight);
        DoubleBuffered = true;

        ApplyRoundedRegion();

        Location = new Point(
            screenBounds.X + (screenBounds.Width - PanelWidth) / 2,
            screenBounds.Y + (screenBounds.Height - RowHeight) * 2 / 3);

        _hideTimer = new System.Windows.Forms.Timer { Interval = 900 };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            _fadeState = FadeState.FadingOut;
            BeginFade(Opacity, 0, () =>
            {
                Hide();
                _fadeState = FadeState.Hidden;
            });
        };

        _animationTimer = new System.Windows.Forms.Timer { Interval = 15 };
        _animationTimer.Tick += (_, _) =>
        {
            bool stillAnimating = Animate(ref _brightnessDisplayLevel, _brightnessTargetLevel);

            if (_contrastVisible)
                stillAnimating |= Animate(ref _contrastDisplayLevel, _contrastTargetLevel);

            Invalidate();

            if (!stillAnimating)
                _animationTimer.Stop();
        };

        _fadeTimer = new System.Windows.Forms.Timer { Interval = FadeTimerIntervalMs };
        _fadeTimer.Tick += (_, _) =>
        {
            _fadeElapsedMs += FadeTimerIntervalMs;
            double t = Math.Min(1.0, _fadeElapsedMs / (double)FadeDurationMs);
            Opacity = _fadeFromOpacity + (_fadeToOpacity - _fadeFromOpacity) * t;

            if (t >= 1.0)
            {
                _fadeTimer.Stop();
                var completed = _fadeCompleted;
                _fadeCompleted = null;
                completed?.Invoke();
            }
        };
    }

    private void BeginFade(double from, double to, Action onCompleted)
    {
        _fadeFromOpacity = from;
        _fadeToOpacity = to;
        _fadeElapsedMs = 0;
        _fadeCompleted = onCompleted;
        _fadeTimer.Stop();
        _fadeTimer.Start();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public void ShowBrightness(int level)
    {
        _brightnessTargetLevel = Math.Clamp(level, 0, MaxLevel);

        if (!_hasBrightnessTarget)
        {
            _brightnessDisplayLevel = _brightnessTargetLevel;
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
            Size = new Size(PanelWidth, RowHeight * 2);
            ApplyRoundedRegion();
        }

        _contrastTargetLevel = Math.Clamp(level, 0, MaxLevel);

        if (!_hasContrastTarget)
        {
            _contrastDisplayLevel = _contrastTargetLevel;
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
        Size = new Size(PanelWidth, RowHeight);
        ApplyRoundedRegion();
        Invalidate();
    }

    private void RevealAndKeepAlive()
    {
        if (_fadeState == FadeState.Hidden)
        {
            Opacity = 0;
            Show();
            _fadeState = FadeState.FadingIn;
            BeginFade(0, VisibleOpacity, () => _fadeState = FadeState.Shown);
        }
        else if (_fadeState == FadeState.FadingOut)
        {
            // Reverse direction from wherever the fade-out currently is instead of snapping.
            _fadeState = FadeState.FadingIn;
            BeginFade(Opacity, VisibleOpacity, () => _fadeState = FadeState.Shown);
        }

        NativeMethods.SetWindowPos(
            Handle,
            NativeMethods.HWND_TOPMOST,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        _hideTimer.Stop();
        _hideTimer.Start();

        _animationTimer.Start();
        Invalidate();
    }

    private static bool Animate(ref double display, int target)
    {
        double diff = target - display;
        if (Math.Abs(diff) < AnimationSnapThreshold)
        {
            display = target;
            return false;
        }

        display += diff * AnimationLerpFactor;
        return true;
    }

    private void ApplyRoundedRegion()
    {
        using var path = CreateRoundedRectPath(new Rectangle(0, 0, Width, Height), CornerRadius);
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        DrawRow(g, 0, _brightnessDisplayLevel, DrawSunIcon);

        if (_contrastVisible)
            DrawRow(g, 1, _contrastDisplayLevel, DrawContrastIcon);
    }

    private static void DrawRow(Graphics g, int rowIndex, double displayLevel, Action<Graphics, int, int> drawIcon)
    {
        int centerY = rowIndex * RowHeight + RowHeight / 2;

        drawIcon(g, 32, centerY);

        const int trackX = 62;
        const int trackHeight = 10;
        int trackWidth = PanelWidth - trackX - 24;
        int trackY = centerY - trackHeight / 2;
        var trackRect = new Rectangle(trackX, trackY, trackWidth, trackHeight);

        using (var trackPath = CreateRoundedRectPath(trackRect, trackHeight / 2))
        using (var trackBrush = new SolidBrush(Color.FromArgb(90, 90, 90)))
        {
            g.FillPath(trackBrush, trackPath);
        }

        double fraction = displayLevel / MaxLevel;
        int fillWidth = Math.Max(trackHeight, (int)Math.Round(trackWidth * fraction));
        var fillRect = new Rectangle(trackX, trackY, fillWidth, trackHeight);

        using (var fillPath = CreateRoundedRectPath(fillRect, trackHeight / 2))
        using (var fillBrush = new SolidBrush(Color.White))
        {
            g.FillPath(fillBrush, fillPath);
        }
    }

    private static void DrawSunIcon(Graphics g, int centerX, int centerY)
    {
        const int iconRadius = 9;

        using var sunBrush = new SolidBrush(Color.White);
        using var sunPen = new Pen(Color.White, 2f);

        g.FillEllipse(sunBrush, centerX - iconRadius, centerY - iconRadius, iconRadius * 2, iconRadius * 2);

        for (int i = 0; i < 8; i++)
        {
            double angle = i * Math.PI / 4;
            int x1 = centerX + (int)((iconRadius + 4) * Math.Cos(angle));
            int y1 = centerY + (int)((iconRadius + 4) * Math.Sin(angle));
            int x2 = centerX + (int)((iconRadius + 8) * Math.Cos(angle));
            int y2 = centerY + (int)((iconRadius + 8) * Math.Sin(angle));
            g.DrawLine(sunPen, x1, y1, x2, y2);
        }
    }

    private static void DrawContrastIcon(Graphics g, int centerX, int centerY)
    {
        const int radius = 10;

        using var whiteBrush = new SolidBrush(Color.White);
        using var whitePen = new Pen(Color.White, 1.5f);

        g.FillPie(whiteBrush, centerX - radius, centerY - radius, radius * 2, radius * 2, 90, 180);
        g.DrawEllipse(whitePen, centerX - radius, centerY - radius, radius * 2, radius * 2);
    }

    private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
    {
        int d = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hideTimer.Dispose();
            _animationTimer.Dispose();
            _fadeTimer.Dispose();
        }

        base.Dispose(disposing);
    }
}

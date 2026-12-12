using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal sealed class TitleSky : Control
{
    private const double MeteorPeriod = 4.2;
    private const double StarSpacing = 8;
    private const double MinimumSkyWidth = 36;
    private const int TwinkleIntervalMs = 65;
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private readonly Random _random = new(63);
    private readonly List<(double X, double Y, double Phase, double Speed)> _stars = [];
    private readonly Pen _ring = new(FocusTheme.Accent, .8);
    private readonly Pen _streak, _glow;
    private readonly RadialGradientBrush _halo = new()
    {
        GradientStops = new GradientStops { new(Colors.White, 0), new(Colors.Transparent, 1) }
    };
    private Window? _window;

    public TitleSky()
    {
        var trail = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = _halo.GradientStops
        };
        _streak = new Pen(trail, 1.4);
        _glow = new Pen(trail, 4);
        _timer.Interval = TimeSpan.FromMilliseconds(TwinkleIntervalMs);
        _timer.Tick += (_, _) => InvalidateVisual();
        SizeChanged += (_, e) =>
        {
            if ((e.PreviousSize.Width < MinimumSkyWidth) != (e.NewSize.Width < MinimumSkyWidth)) UpdateMotion();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null) _window.PropertyChanged += WindowChanged;
        FocusTheme.ThemeChanged += ApplyTheme;
        ApplyTheme();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FocusTheme.ThemeChanged -= ApplyTheme;
        if (_window is not null) _window.PropertyChanged -= WindowChanged;
        _window = null;
        UpdateMotion();
        base.OnDetachedFromVisualTree(e);
    }

    private void ApplyTheme()
    {
        IsVisible = FocusTheme.HasTitleSky;
        var accent = FocusTheme.AccentColor;
        _halo.GradientStops[0].Color = accent;
        _halo.GradientStops[1].Color = Color.FromArgb(0, accent.R, accent.G, accent.B);
        UpdateMotion();
    }

    private void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowBase.IsActiveProperty || e.Property == Window.WindowStateProperty
            || e.Property == IsVisibleProperty)
            UpdateMotion();
    }

    private void UpdateMotion()
    {
        _timer.IsEnabled = IsVisible && Bounds.Width >= MinimumSkyWidth
            && _window is { IsActive: true, IsVisible: true, WindowState: not WindowState.Minimized }
            && WindowsMotionSettings.AnimationsEnabled;
        if (_timer.IsEnabled) _clock.Start();
        else if (IsVisible) _clock.Stop();
        else _clock.Reset();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < MinimumSkyWidth) return;
        var seconds = _clock.Elapsed.TotalSeconds;
        var phase = seconds + MeteorPeriod - 1.2;
        var progress = phase % MeteorPeriod;
        // Twinkling needs fewer frames than a moving trail.
        _timer.Interval = TimeSpan.FromMilliseconds(progress < 1 ? 16 : TwinkleIntervalMs);
        DrawStars(context, seconds);
        if (FocusTheme.Current == AppTheme.Saturn) DrawSaturn(context);
        if (progress < 1) DrawMeteor(context, progress, Math.Floor(phase / MeteorPeriod));
    }

    private void DrawStars(DrawingContext context, double seconds)
    {
        // Keep existing stars in place when the title bar grows or shrinks.
        var count = (int)(Bounds.Width / StarSpacing);
        while (_stars.Count < count)
            _stars.Add(((_stars.Count + _random.NextDouble()) * StarSpacing, _random.NextDouble(),
                _random.NextDouble() * Math.Tau, 1.8 + _random.NextDouble() * 3));
        for (var i = 0; i < count; i++)
        {
            var (x, y, phase, speed) = _stars[i];
            var center = new Point(x, 3 + y * (Bounds.Height - 6));
            var light = .5 + .5 * Math.Sin(seconds * speed + phase);
            var sideFade = Math.Min(x, Bounds.Width - x) / 32;
            var verticalFade = Math.Min(center.Y, Bounds.Height - center.Y) / 9;
            var radius = (.22 + light * (i % 9 == 0 ? 1.08 : .48)) * Math.Min(1, Math.Min(sideFade, verticalFade));
            if (radius > .9)
            {
                using var glow = context.PushOpacity(radius - .9);
                context.DrawEllipse(_halo, null, center, 6, 6);
                context.DrawEllipse(FocusTheme.Text, null, center, .45, 4.5);
                context.DrawEllipse(FocusTheme.Text, null, center, 4.5, .45);
            }
            context.DrawEllipse(i % 3 == 0 ? FocusTheme.Text : FocusTheme.Accent, null, center, radius, radius);
        }
    }

    private void DrawSaturn(DrawingContext context)
    {
        const double orbitWidth = 124;
        var center = new Point(Bounds.Width / 2 + Math.Max(0, Bounds.Width - orbitWidth) * .18, Bounds.Height / 2);
        using var tilt = context.PushTransform(Matrix.CreateRotation(-.21, center));
        if (Bounds.Width >= orbitWidth)
        {
            using (context.PushOpacity(.35))
            {
                context.DrawEllipse(null, _ring, center, 39, 6);
                context.DrawEllipse(null, _ring, center, 59, 9);
            }
            context.DrawEllipse(FocusTheme.Accent, null, center + new Vector(39, 0), 1.6, 1.6);
            context.DrawEllipse(FocusTheme.Accent, null, center + new Vector(-52, 4.3), 1.2, 1.2);
        }
        context.DrawEllipse(FocusTheme.Accent, null, center, 7, 7);
        context.DrawEllipse(FocusTheme.Chrome, _ring, center, 17, 2.4);
        context.DrawEllipse(FocusTheme.Accent, null, center + new Vector(0, -2), 6.7, 3);
    }

    private void DrawMeteor(DrawingContext context, double progress, double pass)
    {
        var distance = Math.Min(260, (Bounds.Width - 16) * .67);
        var left = 8 + (Bounds.Width - 16 - distance) * (.5 + .4 * Math.Sin(pass * 2.4));
        var start = new Point(left + distance, 7);
        var path = new Vector(-distance, Bounds.Height - 14);
        var head = start + path * progress;
        var tail = start + path * Math.Max(0, progress - .44);
        using var fade = context.PushOpacity(Math.Sin(progress * Math.PI));
        using (context.PushOpacity(.2))
            context.DrawLine(_glow, head, tail);
        context.DrawEllipse(_halo, null, head, 6, 6);
        context.DrawLine(_streak, head, tail);
        context.DrawEllipse(Brushes.White, null, head, 1.7, 1.7);
    }
}

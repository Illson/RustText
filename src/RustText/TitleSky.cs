using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal sealed class TitleSky : Control
{
    private const double MeteorDuration = 2;
    private const double StarSpacing = 40;
    private const double MinimumSkyWidth = 36;
    private const int TwinkleIntervalMs = 200;
    private const uint WmSettingChange = 0x001A;
    private readonly Func<bool> _animationsEnabled;
    private readonly Stopwatch _clock = new();
    private (double Start, double Position) _meteor = NextMeteor(0);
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

    public TitleSky() : this(static () => WindowsMotionSettings.AnimationsEnabled) { }

    internal TitleSky(Func<bool> animationsEnabled)
    {
        _animationsEnabled = animationsEnabled;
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
        if (_window is not null)
        {
            _window.PropertyChanged += WindowChanged;
            Win32Properties.AddWndProcHookCallback(_window, WindowMessage);
        }
        FocusTheme.ThemeChanged += ApplyTheme;
        ApplyTheme();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FocusTheme.ThemeChanged -= ApplyTheme;
        if (_window is not null)
        {
            Win32Properties.RemoveWndProcHookCallback(_window, WindowMessage);
            _window.PropertyChanged -= WindowChanged;
        }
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

    private nint WindowMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        // A settings broadcast can omit the SPI action and arrive while this window stays active.
        if (message == WmSettingChange) UpdateMotion();
        return 0;
    }

    private void UpdateMotion()
    {
        _timer.IsEnabled = IsVisible && Bounds.Width >= MinimumSkyWidth
            && _window is { IsActive: true, IsVisible: true, WindowState: not WindowState.Minimized }
            && _animationsEnabled();
        if (_timer.IsEnabled) _clock.Start();
        else _clock.Stop();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < MinimumSkyWidth) return;
        var seconds = _clock.Elapsed.TotalSeconds;
        var meteor = AdvanceMeteor(seconds);
        // Twinkling needs fewer frames than a moving trail.
        _timer.Interval = TimeSpan.FromMilliseconds(meteor.HasValue ? 16 : TwinkleIntervalMs);
        DrawStars(context, seconds);
        if (FocusTheme.Current == AppTheme.Saturn) DrawSaturn(context);
        if (meteor is { } progress) DrawMeteor(context, progress);
    }

    internal int VisibleStarCount(double width)
    {
        // A star in the last partial interval can still be well inside the right edge.
        var count = (int)Math.Ceiling(width / StarSpacing);
        while (_stars.Count < count)
            _stars.Add(((_stars.Count + _random.NextDouble()) * StarSpacing, _random.NextDouble(),
                _random.NextDouble() * Math.Tau, Math.Tau / (10 + _random.NextDouble() * 15)));
        return count > 0 && _stars[count - 1].X >= width ? count - 1 : count;
    }

    private void DrawStars(DrawingContext context, double seconds)
    {
        var count = VisibleStarCount(Bounds.Width);
        for (var i = 0; i < count; i++)
        {
            var (x, y, phase, speed) = _stars[i];
            var center = new Point(x, 3 + y * (Bounds.Height - 6));
            var light = .5 + .5 * Math.Sin(seconds * speed + phase);
            var sideFade = Math.Min(x, Bounds.Width - x) / 32;
            var verticalFade = Math.Min(center.Y, Bounds.Height - center.Y) / 9;
            var radius = (.35 + light * (i % 9 == 0 ? .8 : .3)) * Math.Min(1, Math.Min(sideFade, verticalFade));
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

    private static (double Start, double Position) NextMeteor(double seconds) =>
        (seconds + Random.Shared.Next(60, 181), Random.Shared.NextDouble());

    internal double? AdvanceMeteor(double seconds)
    {
        if (seconds >= _meteor.Start + MeteorDuration) _meteor = NextMeteor(seconds);
        return seconds < _meteor.Start ? null : (seconds - _meteor.Start) / MeteorDuration;
    }

    private void DrawMeteor(DrawingContext context, double progress)
    {
        var distance = Math.Min(260, (Bounds.Width - 16) * .67);
        var left = 8 + (Bounds.Width - 16 - distance) * _meteor.Position;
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

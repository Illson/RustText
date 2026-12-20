using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal sealed class DraftTransferVisual : Control
{
    private const double DurationMs = 3000;
    private const double FadeInMs = 220;
    private const double FlowStartMs = 160;
    private const double FlowEndMs = 1700;
    private const double FadeOutMs = 2600;
    private const double StaticDurationMs = 2100;
    private const int CurveSegments = 18;
    private readonly TabItem _source;
    private readonly TabItem _draft;
    private readonly DispatcherTimer _timer = new();
    private readonly Stopwatch _clock = new();
    private readonly bool _animate = WindowsMotionSettings.AnimationsEnabled;
    private bool _finished;

    public event Action? Completed;

    public DraftTransferVisual(TabItem source, TabItem draft)
    {
        _source = source;
        _draft = draft;
        IsHitTestVisible = false;
        _timer.Tick += OnTick;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Interval = TimeSpan.FromMilliseconds(_animate ? 16 : StaticDurationMs);
        _clock.Start();
        _timer.Start();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public void Cancel() => Stop();

    private void Stop()
    {
        _finished = true;
        _timer.Stop();
        _clock.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_finished) return;
        if (_clock.Elapsed.TotalMilliseconds < (_animate ? DurationMs : StaticDurationMs))
        {
            InvalidateVisual();
            return;
        }

        _finished = true;
        _timer.Stop();
        _clock.Stop();
        Completed?.Invoke();
    }

    public override void Render(DrawingContext context)
    {
        if (_source.TranslatePoint(default, this) is not { } sourcePoint
            || _draft.TranslatePoint(default, this) is not { } draftPoint)
            return;
        var source = new Rect(sourcePoint, _source.Bounds.Size);
        var draft = new Rect(draftPoint, _draft.Bounds.Size);
        if (source.Width <= 0 || draft.Width <= 0) return;

        var elapsed = _animate ? _clock.Elapsed.TotalMilliseconds : 900;
        var alpha = _animate
            ? Math.Min(Clamp01(elapsed / FadeInMs), Clamp01((DurationMs - elapsed) / (DurationMs - FadeOutMs)))
            : 1;
        if (alpha <= 0) return;

        var pulse = _animate ? .76 + .24 * Math.Sin(elapsed / 90) : .9;
        var sourcePen = new Pen(FocusTheme.Link, 1.7);
        var sourceGlow = new Pen(FocusTheme.Link, 5);
        var draftPen = new Pen(FocusTheme.Warning, 1.7);
        var draftGlow = new Pen(FocusTheme.Warning, 5);
        var chainPen = new Pen(FocusTheme.Warning, 1.9);
        var chainGlow = new Pen(FocusTheme.Warning, 5.5);

        using var fade = context.PushOpacity(alpha);
        using (context.PushOpacity(.2 * pulse))
        {
            context.DrawRectangle(null, sourceGlow, source.Deflate(1), 6, 6);
            context.DrawRectangle(null, draftGlow, draft.Deflate(1), 6, 6);
        }
        context.DrawRectangle(null, sourcePen, source.Deflate(1), 6, 6);
        context.DrawRectangle(null, draftPen, draft.Deflate(1), 6, 6);

        var sameRow = Math.Abs(source.Top - draft.Top) < 10;
        var start = sameRow
            ? new Point(source.Center.X, source.Top + 4)
            : new Point(source.Center.X, source.Bottom - 4);
        var end = new Point(draft.Center.X, draft.Top + 4);
        var control = sameRow
            ? new Point((start.X + end.X) / 2, Math.Min(source.Bottom - 1, start.Y + 11))
            : new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);

        using (context.PushOpacity(.22 * pulse))
            DrawCurve(context, chainGlow, start, control, end);
        DrawCurve(context, chainPen, start, control, end);
        DrawArrow(context, chainPen, control, end);
        DrawNode(context, FocusTheme.Link, start, pulse);
        DrawNode(context, FocusTheme.Warning, end, pulse);

        if (!_animate)
        {
            for (var index = 0; index < 3; index++)
                DrawFlowDot(context, PointOnCurve(start, control, end, .3 + index * .2));
            return;
        }

        if (elapsed is >= FlowStartMs and <= FlowEndMs + 220)
        {
            var flow = Clamp01((elapsed - FlowStartMs) / (FlowEndMs - FlowStartMs));
            for (var index = 0; index < 3; index++)
            {
                var t = (flow * 1.12 + index / 3d) % 1;
                var dotAlpha = Math.Sin(t * Math.PI);
                if (dotAlpha <= 0) continue;
                using var dotFade = context.PushOpacity(dotAlpha);
                DrawFlowDot(context, PointOnCurve(start, control, end, t));
            }
        }
    }

    private static void DrawCurve(DrawingContext context, IPen pen, Point start, Point control, Point end)
    {
        var previous = start;
        for (var index = 1; index <= CurveSegments; index++)
        {
            var next = PointOnCurve(start, control, end, index / (double)CurveSegments);
            context.DrawLine(pen, previous, next);
            previous = next;
        }
    }

    private static Point PointOnCurve(Point start, Point control, Point end, double t)
    {
        var inverse = 1 - t;
        return new Point(
            inverse * inverse * start.X + 2 * inverse * t * control.X + t * t * end.X,
            inverse * inverse * start.Y + 2 * inverse * t * control.Y + t * t * end.Y);
    }

    private static void DrawArrow(DrawingContext context, IPen pen, Point control, Point end)
    {
        var dx = end.X - control.X;
        var dy = end.Y - control.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < .01) return;
        var ux = dx / length;
        var uy = dy / length;
        var backX = end.X - ux * 7;
        var backY = end.Y - uy * 7;
        context.DrawLine(pen, end, new Point(backX - uy * 4.5, backY + ux * 4.5));
        context.DrawLine(pen, end, new Point(backX + uy * 4.5, backY - ux * 4.5));
    }

    private static void DrawNode(DrawingContext context, IBrush brush, Point point, double pulse)
    {
        using (context.PushOpacity(.25 * pulse))
            context.DrawEllipse(brush, null, point, 6.5, 6.5);
        context.DrawEllipse(brush, null, point, 3, 3);
    }

    private static void DrawFlowDot(DrawingContext context, Point point)
    {
        using (context.PushOpacity(.3))
            context.DrawEllipse(FocusTheme.Warning, null, point, 5.5, 5.5);
        context.DrawEllipse(FocusTheme.Text, null, point, 2.2, 2.2);
    }

    private static double Clamp01(double value) => Math.Clamp(value, 0, 1);
}

internal sealed class DraftTransferNotice : Border
{
    private static readonly TimeSpan VisibleDuration = TimeSpan.FromSeconds(12);
    private readonly DispatcherTimer _timeout = new() { Interval = VisibleDuration };
    private readonly TranslateTransform _slide = new(0, -10);
    private bool _closing;

    public DraftTransferNotice(string title, string detail, string? actionLabel = null, Action? open = null)
    {
        Background = FocusTheme.Panel;
        BorderBrush = FocusTheme.Warning;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(12, 10, 8, 10);
        MaxWidth = 610;
        Opacity = 0;
        RenderTransform = _slide;
        Transitions =
        [
            new DoubleTransition
            {
                Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new QuadraticEaseOut()
            }
        ];
        _slide.Transitions =
        [
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(180),
                Easing = new QuadraticEaseOut()
            }
        ];
        _timeout.Tick += (_, _) => Dismiss();

        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = 17, Height = 17, Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M 4.8,7.2 L 7.2,4.8 M 6.3,4.1 L 8.1,2.3 A 2.1,2.1 0 0 1 11.1,5.3 L 9.3,7.1 M 5.7,7.9 L 3.9,9.7 A 2.1,2.1 0 0 1 .9,6.7 L 2.7,4.9"),
            Stroke = FocusTheme.Warning, StrokeThickness = 1.5, StrokeLineCap = PenLineCap.Round
        };
        var iconHost = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(8),
            Background = FocusTheme.Selection, BorderBrush = FocusTheme.Warning, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Child = icon
        };
        var texts = new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = FocusTheme.Text },
                new TextBlock
                {
                    Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                    Foreground = FocusTheme.Text
                }
            }
        };
        Button? openButton = null;
        if (actionLabel is not null && open is not null)
        {
            openButton = new Button
            {
                Content = actionLabel, Classes = { "focus-primary" },
                Padding = new Thickness(10, 4), MinHeight = 28, VerticalAlignment = VerticalAlignment.Center
            };
            openButton.Click += (_, _) =>
            {
                open();
                Dismiss();
            };
        }
        var close = new Button
        {
            Classes = { "focus-icon" }, Width = 26, Height = 26, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new Avalonia.Controls.Shapes.Path
            {
                Width = 11, Height = 11, Data = Geometry.Parse("M 2,2 L 9,9 M 9,2 L 2,9"),
                Stroke = FocusTheme.Muted, StrokeThickness = 1.5, StrokeLineCap = PenLineCap.Round
            }
        };
        var closeLabel = Ui.Text("Закрыть");
        AutomationProperties.SetName(close, closeLabel);
        ToolTip.SetTip(close, closeLabel);
        close.Click += (_, _) => Dismiss();
        AutomationProperties.SetName(this, detail);

        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(openButton is null ? "Auto,*,Auto" : "Auto,*,Auto,Auto"),
            ColumnSpacing = 10,
            Children = { iconHost, texts }
        };
        Grid.SetColumn(texts, 1);
        if (openButton is not null)
        {
            content.Children.Add(openButton);
            Grid.SetColumn(openButton, 2);
        }
        content.Children.Add(close);
        Grid.SetColumn(close, openButton is null ? 2 : 3);
        Child = content;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timeout.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public void Show()
    {
        if (_closing || Parent is null) return;
        Opacity = 1;
        _slide.Y = 0;
        _timeout.Start();
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _timeout.Stop();
        Opacity = 0;
        _slide.Y = -8;
        if (Parent is Panel parent) parent.Children.Remove(this);
    }
}

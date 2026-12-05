using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal sealed class WorkspaceTabs : TabControl
{
    public const double HeaderRowHeight = 35;
    private const double HeaderScrollDurationMs = 140;
    private static readonly CubicEaseOut HeaderScrollEasing = new();
    private int _maxTabRows = UserSettings.MinimumTabRows;
    private double _wheelRemainder;
    private (double From, double Target, TimeSpan? StartedAt)? _headerScroll;
    private bool _headerFrameQueued;
    private bool _advancingHeaderScroll;
    private bool _revealQueued;
    private (double RowTop, double ViewportHeight)? _visibleHeaderLayout;
    private Border? _dropMarker;
    private TabHeaderLayout? _headerLayout;

    public ScrollViewer? HeaderViewport { get; private set; }
    public Border? HeaderBar { get; private set; }

    public int MaxTabRows
    {
        get => _maxTabRows;
        set
        {
            if (_maxTabRows == value) return;
            _maxTabRows = value;
            InvalidateMeasure();
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (HeaderViewport is { } previous)
        {
            previous.RemoveHandler(PointerWheelChangedEvent, OnHeaderWheelChanged);
            previous.PropertyChanged -= OnHeaderViewportPropertyChanged;
            previous.ScrollChanged -= OnHeaderScrollChanged;
            previous.LayoutUpdated -= OnHeaderLayoutUpdated;
        }

        _wheelRemainder = 0;
        _visibleHeaderLayout = null;
        HeaderViewport = e.NameScope.Find<ScrollViewer>("TabHeaderScroll");
        HeaderBar = e.NameScope.Find<Border>("TabBar");
        _dropMarker = e.NameScope.Find<Border>("TabDropMarker");
        _headerLayout = e.NameScope.Find<TabHeaderLayout>("TabHeaderLayout");
        if (HeaderViewport is { } viewport)
        {
            viewport.AddHandler(PointerWheelChangedEvent, OnHeaderWheelChanged, RoutingStrategies.Tunnel);
            viewport.PropertyChanged += OnHeaderViewportPropertyChanged;
            viewport.ScrollChanged += OnHeaderScrollChanged;
            viewport.LayoutUpdated += OnHeaderLayoutUpdated;
        }
        QueueSelectedHeaderReveal();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FinishHeaderScroll();
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _headerLayout?.SetRowConstraints(availableSize.Height, MaxTabRows);
        return base.MeasureOverride(availableSize);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedItemProperty) return;
        _wheelRemainder = 0;
        _visibleHeaderLayout = null;
        QueueSelectedHeaderReveal();
    }

    private void OnHeaderLayoutUpdated(object? sender, EventArgs e)
    {
        if (HeaderViewport is not { } viewport || SelectedItem is not TabItem selected
            || selected.Bounds.Height == 0 || !viewport.IsVisualAncestorOf(selected)) return;

        var bounds = selected.Bounds;
        var height = viewport.Viewport.Height;
        var offset = viewport.Offset.Y;
        var visible = bounds.Top >= offset - .5 && bounds.Bottom <= offset + height + .5;
        var layout = (bounds.Top, height);
        // After reflow, keep a previously visible selection in view without undoing manual scrolling.
        if (!visible && _visibleHeaderLayout is { } previous && previous != layout)
            QueueSelectedHeaderReveal();
        _visibleHeaderLayout = visible ? layout : null;
    }

    private void OnHeaderViewportPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ScrollViewer.OffsetProperty && !_advancingHeaderScroll)
            _headerScroll = null;
    }

    private void OnHeaderScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (HeaderViewport is not { } viewport || !ReferenceEquals(e.Source, viewport)) return;
        if (e.ViewportDelta.X != 0 || e.OffsetDelta.Y != 0 && viewport.MaxHeight != HeaderRowHeight)
            _headerLayout?.InvalidateArrange();
        if (e.ViewportDelta.Y != 0)
        {
            _wheelRemainder = 0;
            var target = _headerScroll?.Target ?? viewport.Offset.Y;
            _headerScroll = null;
            if (viewport.MaxHeight == HeaderRowHeight)
            {
                SetHeaderOffset(viewport, NearestRowOffset(target));
            }
        }
    }

    private void QueueSelectedHeaderReveal()
    {
        _headerScroll = null;
        if (_revealQueued || HeaderViewport is null) return;
        _revealQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _revealQueued = false;
            if (HeaderViewport is { } viewport && SelectedItem is TabItem selected && viewport.IsVisualAncestorOf(selected))
                selected.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void OnHeaderWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (ScrollHeaderByWheel(e.Delta.Y, animate: true)) e.Handled = true;
    }

    public bool ScrollHeaderByWheel(double delta, bool animate)
    {
        if (HeaderViewport is not { } viewport || delta == 0) return false;
        var maximum = viewport.ScrollBarMaximum.Y;
        var pendingScroll = _headerScroll;
        var previousY = Math.Min(pendingScroll?.Target ?? viewport.Offset.Y, maximum);
        if (!animate) FinishHeaderScroll();

        if (delta > 0 ? previousY <= 0 : previousY >= maximum)
        {
            _wheelRemainder = 0;
            // While easing to the edge, don't let the ScrollViewer jump ahead of us.
            return pendingScroll is not null;
        }

        var singleRow = viewport.MaxHeight == HeaderRowHeight;
        var rows = -delta;
        if (singleRow)
        {
            var accumulated = _wheelRemainder + rows;
            rows = Math.Truncate(Math.Round(accumulated, 10));
            _wheelRemainder = accumulated - rows;
            if (rows == 0) return true;
            previousY = NearestRowOffset(previousY);
        }

        var y = Math.Clamp(previousY + rows * HeaderRowHeight, 0, maximum);
        if (y == 0 || y == maximum) _wheelRemainder = 0;

        if (animate && y != viewport.Offset.Y && TopLevel.GetTopLevel(this) is { } root
            && (root.TryGetPlatformHandle()?.HandleDescriptor != "HWND" || WindowsMotionSettings.AnimationsEnabled))
        {
            _headerScroll = (viewport.Offset.Y, y, null);
            if (!_headerFrameQueued)
            {
                _headerFrameQueued = true;
                root.RequestAnimationFrame(AdvanceHeaderScroll);
            }
        }
        else
        {
            _headerScroll = null;
            SetHeaderOffset(viewport, y);
        }
        return true;
    }

    public bool FinishHeaderScroll()
    {
        if (_headerScroll is not { } scroll || HeaderViewport is not { } viewport) return false;
        _headerScroll = null;
        SetHeaderOffset(viewport, scroll.Target);
        return true;
    }

    private void AdvanceHeaderScroll(TimeSpan now)
    {
        if (_headerScroll is not { } scroll || HeaderViewport is not { } viewport
            || TopLevel.GetTopLevel(this) is not { } root)
        {
            _headerFrameQueued = false;
            return;
        }

        scroll.StartedAt ??= now;
        var progress = (now - scroll.StartedAt.Value).TotalMilliseconds / HeaderScrollDurationMs;
        if (progress >= 1)
        {
            _headerFrameQueued = false;
            FinishHeaderScroll();
            return;
        }

        _headerScroll = scroll;
        var eased = HeaderScrollEasing.Ease(progress);
        _advancingHeaderScroll = true;
        try
        {
            SetHeaderOffset(viewport, scroll.From + (scroll.Target - scroll.From) * eased);
        }
        finally
        {
            _advancingHeaderScroll = false;
        }
        root.RequestAnimationFrame(AdvanceHeaderScroll);
    }

    private static void SetHeaderOffset(ScrollViewer viewport, double y) =>
        viewport.SetCurrentValue(ScrollViewer.OffsetProperty, viewport.Offset.WithY(Math.Min(y, viewport.ScrollBarMaximum.Y)));

    private static double NearestRowOffset(double offset) =>
        Math.Round(offset / HeaderRowHeight, MidpointRounding.AwayFromZero) * HeaderRowHeight;

    public void ShowTabDropMarker(Point? position)
    {
        if (_dropMarker is not { } marker) return;

        marker.IsVisible = position.HasValue;
        if (position is { } point)
        {
            Canvas.SetLeft(marker, point.X);
            Canvas.SetTop(marker, point.Y);
        }
    }

    public static readonly StyledProperty<Control?> HeaderActionsProperty =
        AvaloniaProperty.Register<WorkspaceTabs, Control?>(nameof(HeaderActions));

    public Control? HeaderActions
    {
        get => GetValue(HeaderActionsProperty);
        set => SetValue(HeaderActionsProperty, value);
    }

    public static readonly AttachedProperty<ISolidColorBrush?> TabTintProperty =
        AvaloniaProperty.RegisterAttached<WorkspaceTabs, TabItem, ISolidColorBrush?>("TabTint");

    public static ISolidColorBrush? GetTabTint(TabItem item) => item.GetValue(TabTintProperty);

    public static void SetTabTint(TabItem item, ISolidColorBrush? brush) =>
        item.SetValue(TabTintProperty, brush);
}

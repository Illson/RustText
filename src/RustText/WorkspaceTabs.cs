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
    private const double HorizontalWheelStep = 96;
    private const double HeaderScrollDurationMs = 140;
    private static readonly CubicEaseOut HeaderScrollEasing = new();
    private int _maxTabRows = UserSettings.MinimumTabRows;
    private (Vector From, Vector Target, TimeSpan? StartedAt, TimeSpan? LastFrameAt)? _headerScroll;
    private bool _headerFrameQueued;
    private bool _advancingHeaderScroll;
    private bool _revealQueued;
    private (Rect Bounds, Size Viewport)? _visibleHeaderLayout;
    private Border? _dropMarker;
    private Panel? _overlay;
    private DraftTransferVisual? _transferVisual;
    private TabHeaderLayout? _headerLayout;

    public ScrollViewer? HeaderViewport { get; private set; }
    public Border? HeaderBar { get; private set; }
    public event Action? HeaderHeightChanged;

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
            previous.RemoveHandler(Thumb.DragStartedEvent, OnHeaderThumbDragStarted);
            previous.PropertyChanged -= OnHeaderViewportPropertyChanged;
            previous.ScrollChanged -= OnHeaderScrollChanged;
            previous.LayoutUpdated -= OnHeaderLayoutUpdated;
        }

        CancelDraftTransfer();
        _visibleHeaderLayout = null;
        HeaderViewport = e.NameScope.Find<ScrollViewer>("TabHeaderScroll");
        if (HeaderBar is not null) HeaderBar.SizeChanged -= OnHeaderSizeChanged;
        HeaderBar = e.NameScope.Find<Border>("TabBar");
        if (HeaderBar is not null) HeaderBar.SizeChanged += OnHeaderSizeChanged;
        _overlay = e.NameScope.Find<Panel>("TabOverlay");
        _dropMarker = e.NameScope.Find<Border>("TabDropMarker");
        _headerLayout = e.NameScope.Find<TabHeaderLayout>("TabHeaderLayout");
        if (HeaderViewport is { } viewport)
        {
            viewport.AddHandler(PointerWheelChangedEvent, OnHeaderWheelChanged, RoutingStrategies.Tunnel);
            viewport.AddHandler(Thumb.DragStartedEvent, OnHeaderThumbDragStarted, RoutingStrategies.Bubble, handledEventsToo: true);
            viewport.PropertyChanged += OnHeaderViewportPropertyChanged;
            viewport.ScrollChanged += OnHeaderScrollChanged;
            viewport.LayoutUpdated += OnHeaderLayoutUpdated;
        }
        QueueSelectedHeaderReveal();
    }

    private void OnHeaderSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged) HeaderHeightChanged?.Invoke();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelDraftTransfer();
        FinishHeaderScroll();
        base.OnDetachedFromVisualTree(e);
    }

    public void ShowDraftTransfer(TabItem source, TabItem draft, Action? finished = null)
    {
        CancelDraftTransfer();
        if (_overlay is null) return;
        var visual = new DraftTransferVisual(source, draft);
        visual.Completed += () =>
        {
            if (!ReferenceEquals(_transferVisual, visual)) return;
            _transferVisual = null;
            _overlay.Children.Remove(visual);
            finished?.Invoke();
        };
        _transferVisual = visual;
        _overlay.Children.Add(visual);
        RevealTab(draft);
    }

    public void RevealTab(TabItem item)
    {
        if (HeaderViewport is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (HeaderViewport is { } viewport && viewport.IsVisualAncestorOf(item) && item.Bounds.Width > 0)
                item.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void CancelDraftTransfer()
    {
        if (_transferVisual is not { } visual) return;
        _transferVisual = null;
        visual.Cancel();
        _overlay?.Children.Remove(visual);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Measure the actions for this pass, not the last arranged height. Otherwise
        // search can alternate between reserving a one-row and a two-row header.
        if (HeaderActions is WrapPanel tools && tools.Classes.Contains("tab-actions"))
        {
            var compact = availableSize.Height < 160; // up to 95 DIP of header plus a 65 DIP editor line
            tools.Classes.Set("compact-tab-actions", compact);
            // Give up the tab strip's side insets before wrapping the five compact buttons.
            if (HeaderBar is { } bar)
            {
                if (compact && availableSize.Width < 120) bar.Padding = new Thickness(0, 2, 0, 0);
                else bar.ClearValue(Border.PaddingProperty);
            }
        }
        _headerLayout?.SetRowConstraints(availableSize.Height, MaxTabRows);
        return base.MeasureOverride(availableSize);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedItemProperty) return;
        _visibleHeaderLayout = null;
        QueueSelectedHeaderReveal();
    }

    private void OnHeaderLayoutUpdated(object? sender, EventArgs e)
    {
        if (HeaderViewport is not { } viewport || SelectedItem is not TabItem selected
            || selected.Bounds.Height == 0 || !viewport.IsVisualAncestorOf(selected)) return;

        var bounds = selected.Bounds;
        var offset = viewport.Offset;
        var visible = new Rect(new Point(offset.X, offset.Y), viewport.Viewport).Inflate(.5).Contains(bounds);
        var layout = (bounds, viewport.Viewport);
        // After reflow, keep a previously visible selection in view without undoing manual scrolling.
        if (!visible && _visibleHeaderLayout is { } previous && previous != layout)
            QueueSelectedHeaderReveal();
        _visibleHeaderLayout = visible ? layout : null;
    }

    private void OnHeaderViewportPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ScrollViewer.HorizontalScrollBarVisibilityProperty && sender is ScrollViewer viewport)
        {
            _visibleHeaderLayout = null;
            SetHeaderOffset(viewport, default);
            QueueSelectedHeaderReveal();
        }
        else if (change.Property == ScrollViewer.OffsetProperty && !_advancingHeaderScroll)
            _headerScroll = null;
    }

    private void OnHeaderScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (HeaderViewport is not { } viewport || !ReferenceEquals(e.Source, viewport)) return;
        if (e.ViewportDelta.X != 0 || e.OffsetDelta.Y != 0)
            _headerLayout?.InvalidateArrange();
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
        if (ScrollHeaderByWheel(e.Delta, animate: true)) e.Handled = true;
    }

    private void OnHeaderThumbDragStarted(object? sender, VectorEventArgs e) => _headerScroll = null;

    public bool ScrollHeaderByWheel(Vector delta, bool animate)
    {
        if (HeaderViewport is not { } viewport) return false;
        var step = viewport.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled
            ? new Vector(-(delta.X == 0 ? delta.Y : delta.X) * HorizontalWheelStep, 0)
            : new Vector(0, -delta.Y * HeaderRowHeight);
        if (step == default) return false;

        var pendingScroll = _headerScroll;
        if (!animate) FinishHeaderScroll();
        var previous = ClampHeaderOffset(viewport, pendingScroll?.Target ?? viewport.Offset);
        var target = ClampHeaderOffset(viewport, previous + step);
        // While easing to the edge, don't let the ScrollViewer jump ahead of us.
        if (target == previous) return pendingScroll is not null;

        if (animate && target != viewport.Offset && TopLevel.GetTopLevel(this) is { } root
            && (root.TryGetPlatformHandle()?.HandleDescriptor != "HWND" || WindowsMotionSettings.AnimationsEnabled))
        {
            // Start the new segment at the last frame so successive input cannot postpone movement.
            var lastFrameAt = pendingScroll?.LastFrameAt;
            _headerScroll = (viewport.Offset, target, lastFrameAt, lastFrameAt);
            if (!_headerFrameQueued)
            {
                _headerFrameQueued = true;
                root.RequestAnimationFrame(AdvanceHeaderScroll);
            }
        }
        else
        {
            _headerScroll = null;
            SetHeaderOffset(viewport, target);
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

        scroll.LastFrameAt = now;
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

    private static void SetHeaderOffset(ScrollViewer viewport, Vector offset) =>
        viewport.SetCurrentValue(ScrollViewer.OffsetProperty, ClampHeaderOffset(viewport, offset));

    private static Vector ClampHeaderOffset(ScrollViewer viewport, Vector offset)
    {
        var maximum = viewport.ScrollBarMaximum;
        return new Vector(Math.Clamp(offset.X, 0, maximum.X), Math.Clamp(offset.Y, 0, maximum.Y));
    }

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

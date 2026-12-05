using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RustText.Demo;

internal sealed class WorkspaceTabs : TabControl
{
    public const double HeaderRowHeight = 35;
    private int _maxTabRows = UserSettings.MinimumTabRows;
    private double _wheelRemainder;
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
            viewport.ScrollChanged += OnHeaderScrollChanged;
            viewport.LayoutUpdated += OnHeaderLayoutUpdated;
        }
        QueueSelectedHeaderReveal();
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

    private void OnHeaderScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (HeaderViewport is not { } viewport || !ReferenceEquals(e.Source, viewport)) return;
        if (e.OffsetDelta.Y != 0 || e.ViewportDelta.X != 0) _headerLayout?.InvalidateArrange();
        if (e.ViewportDelta.Y != 0)
        {
            _wheelRemainder = 0;
            if (viewport.MaxHeight == HeaderRowHeight)
            {
                var aligned = Math.Min(NearestRowOffset(viewport.Offset.Y), viewport.ScrollBarMaximum.Y);
                viewport.SetCurrentValue(ScrollViewer.OffsetProperty, viewport.Offset.WithY(aligned));
            }
        }
    }

    private void QueueSelectedHeaderReveal()
    {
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
        if (ScrollHeaderByWheel(e.Delta.Y)) e.Handled = true;
    }

    public bool ScrollHeaderByWheel(double delta)
    {
        if (HeaderViewport is not { } viewport || delta == 0) return false;
        var offset = viewport.Offset;
        var maximum = viewport.ScrollBarMaximum.Y;
        if (delta > 0 ? offset.Y <= 0 : offset.Y >= maximum)
        {
            _wheelRemainder = 0;
            return false;
        }

        var previousY = offset.Y;
        var rows = -delta;
        if (viewport.MaxHeight == HeaderRowHeight)
        {
            var accumulated = _wheelRemainder + rows;
            rows = Math.Truncate(Math.Round(accumulated, 10));
            _wheelRemainder = accumulated - rows;
            if (rows == 0) return true;
            previousY = NearestRowOffset(previousY);
        }

        var y = Math.Clamp(previousY + rows * HeaderRowHeight, 0, maximum);
        if (y == 0 || y == maximum) _wheelRemainder = 0;
        viewport.SetCurrentValue(ScrollViewer.OffsetProperty, offset.WithY(y));
        return true;
    }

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

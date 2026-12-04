using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RustText.Demo;

internal sealed class WorkspaceTabs : TabControl
{
    public const double HeaderRowHeight = 35;
    private const double MinimumContentHeight = 140;

    private int _maxTabRows = UserSettings.MinimumTabRows;
    private bool _revealQueued;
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
            QueueSelectedHeaderReveal();
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (HeaderViewport is { } previous)
        {
            previous.RemoveHandler(PointerWheelChangedEvent, OnHeaderWheelChanged);
            previous.ScrollChanged -= OnHeaderScrollChanged;
        }

        HeaderViewport = e.NameScope.Find<ScrollViewer>("TabHeaderScroll");
        HeaderBar = e.NameScope.Find<Border>("TabBar");
        _dropMarker = e.NameScope.Find<Border>("TabDropMarker");
        _headerLayout = e.NameScope.Find<TabHeaderLayout>("TabHeaderLayout");
        if (HeaderViewport is { } viewport)
        {
            viewport.AddHandler(PointerWheelChangedEvent, OnHeaderWheelChanged, RoutingStrategies.Tunnel);
            viewport.ScrollChanged += OnHeaderScrollChanged;
        }
        QueueSelectedHeaderReveal();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (HeaderViewport is { } viewport)
        {
            // Reserve room for the editor even when the profile allows unlimited rows.
            var rowsThatFit = Math.Max(1, Math.Floor((availableSize.Height - MinimumContentHeight) / HeaderRowHeight));
            var rows = MaxTabRows == 0 ? rowsThatFit : Math.Min(MaxTabRows, rowsThatFit);
            viewport.MaxHeight = rows * HeaderRowHeight;
            var singleRow = rows == 1;
            viewport.VerticalScrollBarVisibility = singleRow ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
            if (_headerLayout is { } layout) layout.KeepActionsFixed = singleRow;
        }
        return base.MeasureOverride(availableSize);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedItemProperty) return;
        if (change.OldValue is TabItem previous) previous.PropertyChanged -= OnSelectedHeaderChanged;
        if (change.NewValue is TabItem selected) selected.PropertyChanged += OnSelectedHeaderChanged;
        QueueSelectedHeaderReveal();
    }

    private void OnSelectedHeaderChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty) QueueSelectedHeaderReveal();
    }

    private void OnHeaderScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta.Y != 0 || e.ViewportDelta.X != 0) _headerLayout?.InvalidateArrange();
        if (e.ExtentDelta != default || e.ViewportDelta != default) QueueSelectedHeaderReveal();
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

    private static void OnHeaderWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewport || e.Delta.Y == 0) return;
        var offset = viewport.Offset;
        var y = Math.Clamp(offset.Y - e.Delta.Y * HeaderRowHeight, 0, viewport.ScrollBarMaximum.Y);
        if (y == offset.Y) return;

        viewport.SetCurrentValue(ScrollViewer.OffsetProperty, offset.WithY(y));
        e.Handled = true;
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
}

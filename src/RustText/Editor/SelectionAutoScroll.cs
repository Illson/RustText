using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Editing;

namespace RustText.Demo.Editor;

internal sealed class SelectionAutoScroll
{
    private readonly Control _surface;
    private readonly Func<ScrollViewer?> _scrollViewer;
    private readonly Action<bool, Func<bool>>? _continueAtEdge;
    private readonly Func<bool>? _pageIsLoading;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private PointerEventArgs? _drag;
    private int _gesture;
    private bool _replayingMove;

    internal SelectionAutoScroll(Control surface, Func<ScrollViewer?> scrollViewer,
        Action<bool, Func<bool>>? continueAtEdge = null, Func<bool>? pageIsLoading = null)
    {
        _surface = surface;
        _scrollViewer = scrollViewer;
        _continueAtEdge = continueAtEdge;
        _pageIsLoading = pageIsLoading;
        surface.AddHandler(InputElement.PointerPressedEvent, TrackPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerMovedEvent, TrackPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerReleasedEvent, TrackPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer == _drag?.Pointer) Cancel();
        };
        surface.DetachedFromVisualTree += (_, _) => Cancel();
        _timer.Tick += Scroll;
    }

    internal static void Attach(TextArea area) => _ = new SelectionAutoScroll(area, () => area.FindAncestorOfType<ScrollViewer>());

    private Control? Capture => _drag?.Pointer.Captured switch
    {
        TextArea area when ReferenceEquals(area, _surface) => area,
        TextPresenter presenter when _surface.IsVisualAncestorOf(presenter) => presenter,
        _ => null
    };

    internal bool IsDragging => Capture is not null && _surface.IsEffectivelyVisible && _surface.IsEffectivelyEnabled;
    internal event Action? PointerChanged;

    internal void Cancel()
    {
        _timer.Stop();
        _drag = null;
        PointerChanged?.Invoke();
    }

    private void TrackPointer(object? sender, PointerEventArgs e)
    {
        if (_replayingMove || e.Pointer.Type != PointerType.Mouse) return;
        if (e is PointerPressedEventArgs
            && e.GetCurrentPoint(null).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
        {
            Cancel();
            _gesture++;
            _drag = e;
        }
        else if (e.Pointer == _drag?.Pointer)
        {
            if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) Cancel();
            else if (e.RoutedEvent == InputElement.PointerMovedEvent)
            {
                _drag = e;
                PointerChanged?.Invoke();
                UpdateTimer();
            }
        }
    }

    internal void TrackWheel(PointerWheelEventArgs e, bool loading)
    {
        if (!IsDragging || e.Pointer != _drag?.Pointer) return;
        _drag = e;
        PointerChanged?.Invoke();
        if (!loading) QueueSelectionUpdate();
    }

    private int GetScrollDirection(ScrollViewer? scroll)
    {
        if (!IsDragging || scroll?.Presenter is not { Bounds.Height: > 0 } viewport) return 0;
        var y = _drag!.GetPosition(viewport).Y;
        return y < 0 ? -1 : y >= viewport.Bounds.Height ? 1 : 0;
    }

    private void UpdateTimer()
    {
        if (GetScrollDirection(_scrollViewer()) != 0) _timer.Start();
        else _timer.Stop();
    }

    private void Scroll(object? sender, EventArgs e)
    {
        var scroll = _scrollViewer();
        var direction = GetScrollDirection(scroll);
        if (scroll is null || direction == 0)
        {
            _timer.Stop();
            return;
        }
        var offset = scroll.Offset;
        var y = Math.Clamp(offset.Y + direction * Math.Max(1, scroll.SmallChange.Height), 0, scroll.ScrollBarMaximum.Y);
        if (y == offset.Y)
        {
            if (_pageIsLoading?.Invoke() == true) return;
            // Resume after a page is applied. At EOF or the selection limit there is nothing to retry.
            _timer.Stop();
            var gesture = _gesture;
            _continueAtEdge?.Invoke(direction > 0, () => gesture == _gesture && GetScrollDirection(scroll) == direction);
            return;
        }
        scroll.SetCurrentValue(ScrollViewer.OffsetProperty, offset.WithY(y));
        QueueSelectionUpdate();
    }

    internal void QueueSelectionUpdate()
    {
        if (!IsDragging) return;
        var gesture = _gesture;
        Dispatcher.UIThread.Post(() =>
        {
            if (gesture != _gesture || !IsDragging || Capture is not { } target || _drag is not { } drag
                || _scrollViewer()?.Presenter is not { } viewport || TopLevel.GetTopLevel(_surface) is not { } root) return;
            var point = drag.GetPosition(viewport);
            var visiblePoint = point.WithY(Math.Clamp(point.Y, 0, Math.Max(0, viewport.Bounds.Height - 1)));
            if (viewport.TranslatePoint(visiblePoint, root) is not { } position) return;
            // Reuse the control's live selection, including word and column selection, after the layout moves.
            _replayingMove = true;
            try
            {
                target.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, target, drag.Pointer,
                    root, position, drag.Timestamp, drag.GetCurrentPoint(null).Properties, drag.KeyModifiers));
            }
            finally { _replayingMove = false; }
            UpdateTimer();
        }, DispatcherPriority.Loaded);
    }
}

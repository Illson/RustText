using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace RustText.Demo;

internal sealed class TabHeaderLayout : Panel
{
    private const double MinimumContentHeight = 140;
    // Leave room for the close button, tab padding and a possible vertical scrollbar.
    private const double MinimumTabSlotWidth = 64;

    private double _groupHeight = double.PositiveInfinity;
    private int _maxTabRows = UserSettings.MinimumTabRows;
    private double _separateActionsHeight;
    private bool _keepActionsFixed;

    private ScrollViewer Viewport => (ScrollViewer)Children[0];
    private Control DropMarkerLayer => Children[1];
    private ContentPresenter Actions => (ContentPresenter)Children[2];

    public void SetRowConstraints(double groupHeight, int maxTabRows)
    {
        if (_groupHeight == groupHeight && _maxTabRows == maxTabRows) return;
        _groupHeight = groupHeight;
        _maxTabRows = maxTabRows;
        InvalidateMeasure();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!_keepActionsFixed && Viewport.Offset.Y > 0 && e.NewFocusedElement is Visual source
            && Actions.IsVisualAncestorOf(source))
        {
            Viewport.SetCurrentValue(ScrollViewer.OffsetProperty, Viewport.Offset.WithY(0));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Actions.Measure(availableSize);
        var actions = Actions.DesiredSize;
        var separateActions = actions.Height > WorkspaceTabs.HeaderRowHeight
            || actions.Width > 0 && availableSize.Width - actions.Width < MinimumTabSlotWidth;
        _separateActionsHeight = separateActions ? actions.Height : 0;

        var viewport = Viewport;
        const double rowHeight = WorkspaceTabs.HeaderRowHeight;
        var rowsThatFit = Math.Max(1, Math.Floor((_groupHeight - _separateActionsHeight - MinimumContentHeight) / rowHeight));
        var maxRows = _maxTabRows == 0 ? rowsThatFit : Math.Min(_maxTabRows, rowsThatFit);
        viewport.MaxHeight = maxRows * rowHeight;
        viewport.VerticalScrollBarVisibility = maxRows == 1 ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        _keepActionsFixed = maxRows == 1 || separateActions;

        var presenter = (ItemsPresenter)viewport.Content!;
        presenter.ApplyTemplate();
        if (presenter.Panel is TabHeaderRows rows)
            rows.SetActionsWidth(separateActions ? 0 : actions.Width, _keepActionsFixed);

        viewport.Measure(availableSize.WithHeight(Math.Max(0, availableSize.Height - _separateActionsHeight)));
        return new Size(Math.Max(viewport.DesiredSize.Width, actions.Width),
            Math.Max(viewport.DesiredSize.Height + _separateActionsHeight, actions.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var viewportBounds = new Rect(0, _separateActionsHeight, finalSize.Width, Math.Max(0, finalSize.Height - _separateActionsHeight));
        Viewport.Arrange(viewportBounds);
        DropMarkerLayer.Arrange(viewportBounds);

        var separateActions = _separateActionsHeight > 0;
        var right = separateActions ? finalSize.Width : Viewport.Viewport.Width;
        var width = Math.Min(Actions.DesiredSize.Width, right);
        var top = _keepActionsFixed ? 0 : -Viewport.Offset.Y;
        Actions.Arrange(new Rect(right - width, top, width, separateActions ? _separateActionsHeight : WorkspaceTabs.HeaderRowHeight));
        return finalSize;
    }
}

internal sealed class TabHeaderRows : StackPanel
{
    // Keep the usual tab width (including its right margin) without forcing it in a narrow slot.
    private const double PreferredMinimumWidth = 119;
    private double _actionsWidth;
    private bool _reserveActionsOnEveryRow;

    public void SetActionsWidth(double width, bool reserveOnEveryRow)
    {
        if (_actionsWidth == width && _reserveActionsOnEveryRow == reserveOnEveryRow) return;

        _actionsWidth = width;
        _reserveActionsOnEveryRow = reserveOnEveryRow;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(new Size(availableSize.Width, WorkspaceTabs.HeaderRowHeight));

        return LayoutRows(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size LayoutRows(double availableWidth, bool arrange)
    {
        const double rowHeight = WorkspaceTabs.HeaderRowHeight;
        var rowStart = 0;
        var rowTop = 0d;
        var usedWidth = 0d;
        var widestRow = 0d;
        var reservedWidth = Math.Min(_actionsWidth, availableWidth);
        var rowWidth = availableWidth - reservedWidth;

        for (var index = 0; index < Children.Count; index++)
        {
            var tabWidth = PreferredWidth(Children[index]);
            if (index > rowStart && usedWidth + tabWidth > rowWidth)
            {
                FinishRow(index, fill: true);
                if (!_reserveActionsOnEveryRow)
                {
                    reservedWidth = 0;
                    rowWidth = availableWidth;
                }
            }

            usedWidth += Math.Min(tabWidth, rowWidth);
        }

        if (rowStart < Children.Count) FinishRow(Children.Count, fill: false);

        return new Size(widestRow, rowTop);

        void FinishRow(int end, bool fill)
        {
            widestRow = Math.Max(widestRow, usedWidth + reservedWidth);
            if (arrange)
            {
                var extraPerTab = fill ? (rowWidth - usedWidth) / (end - rowStart) : 0;
                var left = 0d;
                for (var index = rowStart; index < end; index++)
                {
                    var tab = Children[index];
                    var width = Math.Min(PreferredWidth(tab), rowWidth) + extraPerTab;
                    tab.Arrange(new Rect(left, rowTop, width, rowHeight));
                    left += width;
                }
            }

            rowStart = end;
            usedWidth = 0;
            rowTop += rowHeight;
        }
    }

    private static double PreferredWidth(Control tab) => Math.Max(PreferredMinimumWidth, tab.DesiredSize.Width);
}

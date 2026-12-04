using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace RustText.Demo;

internal sealed class TabHeaderLayout : Panel
{
    private ScrollViewer Viewport => (ScrollViewer)Children[0];
    private Control DropMarkerLayer => Children[1];
    private ContentPresenter Actions => (ContentPresenter)Children[2];

    public bool KeepActionsFixed { get; set; }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!KeepActionsFixed && Viewport.Offset.Y > 0 && e.NewFocusedElement is Visual source
            && Actions.IsVisualAncestorOf(source))
        {
            Viewport.SetCurrentValue(ScrollViewer.OffsetProperty, Viewport.Offset.WithY(0));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Actions.Measure(availableSize);
        var presenter = (ItemsPresenter)Viewport.Content!;
        presenter.ApplyTemplate();
        if (presenter.Panel is TabHeaderRows rows)
            rows.SetActionsWidth(Actions.DesiredSize.Width, KeepActionsFixed);

        Viewport.Measure(availableSize);
        return new Size(Math.Max(Viewport.DesiredSize.Width, Actions.DesiredSize.Width),
            Math.Max(Viewport.DesiredSize.Height, Actions.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Viewport.Arrange(new Rect(finalSize));
        DropMarkerLayer.Arrange(new Rect(finalSize));

        var width = Math.Min(Actions.DesiredSize.Width, Viewport.Viewport.Width);
        var top = KeepActionsFixed ? 0 : -Viewport.Offset.Y;
        Actions.Arrange(new Rect(Viewport.Viewport.Width - width, top, width, WorkspaceTabs.HeaderRowHeight));
        return finalSize;
    }
}

internal sealed class TabHeaderRows : Panel
{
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
            var tabWidth = Children[index].DesiredSize.Width;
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
                    var width = Math.Min(tab.DesiredSize.Width, rowWidth) + extraPerTab;
                    tab.Arrange(new Rect(left, rowTop, width, rowHeight));
                    left += width;
                }
            }

            rowStart = end;
            usedWidth = 0;
            rowTop += rowHeight;
        }
    }
}

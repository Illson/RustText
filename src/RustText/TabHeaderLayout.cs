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
        var viewport = Viewport;
        var presenter = (ItemsPresenter)viewport.Content!;
        presenter.ApplyTemplate();
        var rows = presenter.Panel as TabHeaderRows;
        const double rowHeight = WorkspaceTabs.HeaderRowHeight;
        var maxRows = VisibleRowLimit(0);
        var inlineWidth = availableSize.Width - actions.Width;
        if (maxRows > 1 && viewport.FindResource("ScrollBarSize") is double scrollBarWidth)
            inlineWidth -= scrollBarWidth;
        // With multiple visible rows, tabs after the first can wrap below the toolbar.
        var separateActions = actions.Height > rowHeight || actions.Width > 0 && rows is not null
            && inlineWidth < rows.MeasureTabs(availableSize.Width, firstOnly: maxRows > 1);
        _separateActionsHeight = separateActions ? actions.Height : 0;
        if (separateActions) maxRows = VisibleRowLimit(actions.Height);
        var horizontal = maxRows == 1;
        var actionsWidth = separateActions ? 0 : actions.Width;
        var viewportWidth = Math.Max(0, availableSize.Width - (horizontal ? actionsWidth : 0));
        viewport.MaxHeight = horizontal ? double.PositiveInfinity : maxRows * rowHeight;
        viewport.HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        viewport.VerticalScrollBarVisibility = horizontal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _keepActionsFixed = horizontal || separateActions;
        rows?.SetLayout(horizontal ? viewportWidth : null, horizontal ? 0 : actionsWidth);

        viewport.Measure(new Size(viewportWidth, Math.Max(0, availableSize.Height - _separateActionsHeight)));
        var desiredWidth = viewport.DesiredSize.Width + (horizontal ? actionsWidth : 0);
        return new Size(Math.Max(desiredWidth, actions.Width),
            Math.Max(viewport.DesiredSize.Height + _separateActionsHeight, actions.Height));
    }

    private double VisibleRowLimit(double actionsHeight)
    {
        var fit = Math.Max(1, Math.Floor((_groupHeight - actionsHeight - MinimumContentHeight) / WorkspaceTabs.HeaderRowHeight));
        return _maxTabRows == 0 ? fit : Math.Min(_maxTabRows, fit);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var horizontal = Viewport.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled;
        var separateActions = _separateActionsHeight > 0;
        var viewportWidth = horizontal && !separateActions
            ? Math.Max(0, finalSize.Width - Actions.DesiredSize.Width)
            : finalSize.Width;
        var viewportBounds = new Rect(0, _separateActionsHeight, viewportWidth,
            Math.Max(0, finalSize.Height - _separateActionsHeight));
        Viewport.Arrange(viewportBounds);
        DropMarkerLayer.Arrange(viewportBounds);

        var right = separateActions || horizontal ? finalSize.Width : Viewport.Viewport.Width;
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
    private double? _singleRowWidth;

    public void SetLayout(double? singleRowWidth, double actionsWidth)
    {
        if (_singleRowWidth == singleRowWidth && _actionsWidth == actionsWidth) return;

        _singleRowWidth = singleRowWidth;
        _actionsWidth = actionsWidth;
        InvalidateMeasure();
    }

    public double MeasureTabs(double availableWidth, bool firstOnly = false)
    {
        var widest = 0d;
        var constraint = new Size(availableWidth, WorkspaceTabs.HeaderRowHeight);
        foreach (var child in Children)
        {
            child.Measure(constraint);
            widest = Math.Max(widest, PreferredWidth(child));
            if (firstOnly) break;
        }
        return widest;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        MeasureTabs(_singleRowWidth ?? availableSize.Width);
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
        var rowWidth = _singleRowWidth ?? availableWidth - reservedWidth;

        for (var index = 0; index < Children.Count; index++)
        {
            var tabWidth = PreferredWidth(Children[index]);
            if (_singleRowWidth is null && index > rowStart && usedWidth + tabWidth > rowWidth)
            {
                FinishRow(index, fill: true);
                reservedWidth = 0;
                rowWidth = availableWidth;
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

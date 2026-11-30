using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

internal sealed class EditorSelection : Control
{
    private readonly TextArea _area;
    private readonly TextView _view;

    private EditorSelection(TextArea area)
    {
        _area = area;
        _view = area.TextView;
        IsHitTestVisible = false;
        // AvaloniaEdit appends replaced layer visuals; the selection must stay behind the text.
        ZIndex = -1;
        _view.VisualLinesChanged += (_, _) => InvalidateVisual();
        _view.ScrollOffsetChanged += (_, _) => InvalidateVisual();
    }

    public static void Attach(TextArea area)
    {
        var view = area.TextView;
        if (!view.Layers.Any(layer => layer is EditorSelection))
            view.InsertLayer(new EditorSelection(area), KnownLayer.Selection, LayerInsertionPosition.Replace);
    }

    public override void Render(DrawingContext drawingContext)
    {
        if (!_view.VisualLinesValid) return;
        foreach (var renderer in _view.BackgroundRenderers)
            if (renderer.Layer == KnownLayer.Selection)
                renderer.Draw(_view, drawingContext);

        if (CreateGeometry() is { } geometry)
            drawingContext.DrawGeometry(_area.SelectionBrush, _area.SelectionBorder, geometry);
    }

    private Geometry? CreateGeometry()
    {
        var selection = _area.Selection;
        var multipleCarets = MultiCaretEditing.Count(_area) > 1;
        var path = BuildPath(selection.Segments, selection, multipleCarets, out var branched);
        if (!branched || path is null) return path;
        if (!multipleCarets) return UniteFigures(path);

        // Keep independent selections outlined separately, even if their edges touch.
        var group = new GeometryGroup();
        foreach (var segment in selection.Segments)
        {
            var part = BuildPath([segment], selection, multipleCarets, out var join);
            if (part is not null) group.Children.Add(join ? UniteFigures(part) : part);
        }
        return group;
    }

    private static Geometry UniteFigures(PathGeometry path)
    {
        var figures = path.Figures!;
        Geometry result = new PathGeometry { Figures = [figures[0]] };
        for (var index = 1; index < figures.Count; index++)
            result = new CombinedGeometry(GeometryCombineMode.Union, result, new PathGeometry { Figures = [figures[index]] });
        return result;
    }

    private PathGeometry? BuildPath(IEnumerable<SelectionSegment> segments, Selection selection, bool multipleCarets, out bool branched)
    {
        var pixel = PixelSnapHelpers.GetPixelSize(_view).Height;
        var halfBorder = (_area.SelectionBorder?.Thickness ?? 0) / 2;
        BackgroundGeometryBuilder? builder = null;
        Rect previous = default;
        double previousBottom = 0;

        List<Rect>? currentRow = null;
        List<Rect>? rowAbove = null;
        var splitRow = false;
        var adjacentRows = false;
        branched = false;
        foreach (var segment in segments)
        {
            // The caret renderer already paints collapsed ranges. They have no selected text.
            if (multipleCarets && segment.Length == 0) continue;
            Rect pending = default;
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(_view, segment, selection.EnableVirtualSpace))
            {
                if (rect.Height <= 0) continue;
                // The wrapped text and its trailing selection padding can arrive as touching rectangles.
                if (pending.Height > 0 && pending.Top == rect.Top
                    && rect.Left <= pending.Right + ExtensionMethods.Epsilon
                    && pending.Left <= rect.Right + ExtensionMethods.Epsilon)
                {
                    pending = pending.Union(rect);
                }
                else
                {
                    AddRectangle(pending);
                    pending = rect;
                }
            }
            AddRectangle(pending);
            if (selection is not RectangleSelection)
            {
                branched |= splitRow && adjacentRows;
                splitRow = adjacentRows = false;
                builder?.CloseFigure();
                previous = default;
                rowAbove = currentRow = null;
            }
        }
        branched |= splitRow && adjacentRows;
        return (PathGeometry?)builder?.CreateGeometry();

        void AddRectangle(Rect rect)
        {
            if (rect.Height == 0) return;
            builder ??= new BackgroundGeometryBuilder { CornerRadius = _area.SelectionCornerRadius };
            // A shared edge needs one snapped coordinate regardless of which row it belongs to.
            var top = Snap(rect.Top, halfBorder);
            var bottom = Snap(rect.Bottom, -halfBorder);
            if (previous.Height > 0)
            {
                if (rect.Top.IsClose(previous.Top))
                {
                    splitRow = true;
                    (currentRow ??= [previous]).Add(rect);
                }
                else
                {
                    rowAbove = splitRow && rect.Top.IsClose(previous.Bottom) ? currentRow ?? [previous] : null;
                    currentRow = null;
                }
                adjacentRows |= rect.Top.IsClose(previous.Bottom);
            }
            if (previous.Height > 0 && rect.Top.IsClose(previous.Bottom)
                && rect.Left < previous.Right && previous.Left < rect.Right)
                top = previousBottom;
            else
            {
                builder.CloseFigure();
                // A disjoint run drawn earlier may share an edge with this row.
                if (rowAbove is not null)
                {
                    foreach (var above in rowAbove)
                    {
                        if (rect.Left >= above.Right || above.Left >= rect.Right) continue;
                        top = Snap(above.Bottom, -halfBorder);
                        break;
                    }
                }
            }

            builder.AddRectangle(Snap(rect.Left, halfBorder), top, Snap(rect.Right, -halfBorder), bottom);
            previous = rect;
            previousBottom = bottom;
        }

        double Snap(double position, double offset) => PixelSnapHelpers.Round(position - offset, pixel) + offset;
    }
}

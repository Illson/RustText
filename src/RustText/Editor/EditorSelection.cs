using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

internal sealed class EditorSelection : Control
{
    private const int LongWrappedLineThreshold = 128;
    private readonly TextArea _area;
    private readonly TextView _view;

    private EditorSelection(TextArea area)
    {
        _area = area;
        _view = area.TextView;
        IsHitTestVisible = false;
        // AvaloniaEdit appends replaced layer visuals; the selection must stay behind the text.
        ZIndex = -1;
        _view.HasSelectionOverlay = true;
        area.AddHandler(KeyDownEvent, SelectWordRight, RoutingStrategies.Tunnel);
        _area.SelectionChanged += (_, _) => InvalidateVisual();
        _area.PropertyChanged += (_, e) =>
        {
            if (e.Property == WhitespaceMarkers.ModeProperty) InvalidateVisual();
        };
        _view.VisualLinesChanged += (_, _) => InvalidateVisual();
        _view.ScrollOffsetChanged += (_, _) => InvalidateVisual();
    }

    private void SelectWordRight(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Right || e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift)
            || !_area.IsFocused || _area.Selection is RectangleSelection || MultiCaretEditing.Count(_area) > 1
            || _area.Document is null) return;

        var caret = _area.Caret;
        var offset = caret.Offset;
        var lineEnd = _area.Document.GetLineByOffset(offset).EndOffset;
        if (offset == lineEnd) return;
        var start = caret.Position;
        var scan = new WordEndScan(_area.Document, _view.GetService(typeof(FoldingManager)) as FoldingManager);
        caret.Offset = scan.Next(offset, lineEnd);
        _area.Selection = _area.Selection.StartSelectionOrSetEndpoint(start, caret.Position);
        caret.BringCaretToView();
        e.Handled = true;
    }

    internal struct WordEndScan(ITextSource document, FoldingManager? folding)
    {
        private int _lineEnd = -1;
        private int _wordStart;
        private int _wordEnd;

        // Caret offsets arrive in document order, so the skipped whitespace is already known.
        public int Next(int offset, int lineEnd)
        {
            if (lineEnd == _lineEnd && offset <= _wordStart)
                offset = _wordStart;
            else
                while (offset < lineEnd && char.IsWhiteSpace(document.GetCharAt(offset))) offset++;

            var end = -1;
            if (offset < lineEnd)
                end = lineEnd == _lineEnd && (_wordEnd < 0 || offset < _wordEnd) ? _wordEnd
                    : TextUtilities.GetNextCaretPosition(document, offset, LogicalDirection.Forward, CaretPositioningMode.WordBorder);
            (_lineEnd, _wordStart, _wordEnd) = (lineEnd, offset, end);
            if (end < 0) return lineEnd;
            // The same punctuation boundary can land on either side of a fold depending on the caret.
            if (JsonFolding.FindCollapsed(folding, end) is { } folded)
                return offset < folded.StartOffset ? folded.StartOffset : folded.EndOffset;
            return end;
        }
    }

    public static void Attach(TextArea area)
    {
        var view = area.TextView;
        if (!view.Layers.Any(layer => layer is EditorSelection))
            view.InsertLayer(new EditorSelection(area), KnownLayer.Selection, LayerInsertionPosition.Replace);
    }

    internal static void InvalidateHighlights(TextView view)
    {
        // TextView.InvalidateLayer in AvaloniaEdit 12 invalidates measure, including the visual lines.
        foreach (var layer in view.Layers)
            if (layer is EditorSelection selection) selection.InvalidateVisual();
    }

    public override void Render(DrawingContext drawingContext)
    {
        if (!_view.VisualLinesValid) return;
        foreach (var renderer in _view.BackgroundRenderers)
            if (renderer.Layer == KnownLayer.Selection)
                renderer.Draw(_view, drawingContext);

        if (CreateGeometry() is { } geometry)
            drawingContext.DrawGeometry(_area.SelectionBrush, _area.SelectionBorder, geometry);
        WhitespaceMarkers.DrawEditor(drawingContext, _area);
    }

    private Geometry? CreateGeometry()
    {
        var selection = _area.Selection;
        var multipleCarets = MultiCaretEditing.Count(_area) > 1;
        var segments = MultiCaretEditing.VisibleSelectionSegments(selection, _view);
        var firstRow = multipleCarets && _view.VisualLines.Count > 0
            && _view.VisualLines[0].TextLines.Count > LongWrappedLineThreshold ? FirstWrappedRow(_view) : null;
        var path = BuildPath(segments, selection, multipleCarets, firstRow, out var branched);
        if (!branched || path is null) return path;
        if (!multipleCarets) return UniteFigures(path);

        // Keep independent selections outlined separately, even if their edges touch.
        var group = new GeometryGroup();
        foreach (var segment in segments)
        {
            var part = BuildPath([segment], selection, multipleCarets, firstRow, out var join);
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

    private PathGeometry? BuildPath(IEnumerable<SelectionSegment> segments, Selection selection, bool multipleCarets,
        WrappedRow? firstRow, out bool branched)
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
        bool? limitToViewport = null;
        branched = false;
        foreach (var segment in segments)
        {
            // The caret renderer already paints collapsed ranges. They have no selected text.
            if (multipleCarets && segment.Length == 0) continue;
            limitToViewport ??= _view.VisualLines.Any(line => line.TextLines.Count > LongWrappedLineThreshold);
            var rectangles = limitToViewport.Value
                ? GetViewportSelectionRectangles(_view, segment, selection.EnableVirtualSpace, firstRow)
                : BackgroundGeometryBuilder.GetRectsForSegment(_view, segment, selection.EnableVirtualSpace);
            Rect pending = default;
            foreach (var rect in rectangles)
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

    internal readonly record struct WrappedRow(VisualLine Line, int Index, int Column, double Top);

    // Only the first visual line can have wrapped rows above the viewport. Locate the
    // first row needed for the outline once per paint, even with thousands of matches.
    internal static WrappedRow? FirstWrappedRow(TextView view)
    {
        if (view.VisualLines.Count == 0) return null;
        var line = view.VisualLines[0];
        var rows = line.TextLines;
        if (rows.Count <= 1) return null;
        var scrollTop = view.ScrollOffset.Y;
        var defaultHeight = view.DefaultLineHeight;
        var top = line.VisualTop;
        var column = 0;
        var index = 0;
        while (index < rows.Count)
        {
            var row = rows[index];
            var height = Math.Max(row.Height, defaultHeight);
            if (top - scrollTop + height >= -defaultHeight) break;
            top += height;
            column += row.Length;
            index++;
        }
        return new WrappedRow(line, index, column, top);
    }

    internal static IEnumerable<Rect> GetViewportSelectionRectangles(TextView view, SelectionSegment segment,
        bool extendToFullWidth, WrappedRow? firstRow = null)
    {
        foreach (var line in view.VisualLines)
        {
            var startOffset = line.FirstDocumentLine.Offset;
            var endOffset = line.LastDocumentLine.EndOffset;
            if (startOffset > segment.EndOffset) yield break;
            if (endOffset < segment.StartOffset) continue;

            var start = segment.StartOffset < startOffset ? 0
                : line.ValidateVisualColumn(segment.StartOffset, segment.StartVisualColumn, extendToFullWidth);
            var end = segment.EndOffset > endOffset ? (extendToFullWidth ? int.MaxValue : line.VisualLengthWithEndOfLineMarker)
                : line.ValidateVisualColumn(segment.EndOffset, segment.EndVisualColumn, extendToFullWidth);
            var rectangles = line.TextLines.Count > LongWrappedLineThreshold
                ? GetWrappedLineRectangles(view, line, start, end, firstRow)
                : BackgroundGeometryBuilder.GetRectsFromVisualSegment(view, line, start, end);
            foreach (var rect in rectangles) yield return rect;
        }
    }

    // Rectangle calculations adapted from AvaloniaEdit's BackgroundGeometryBuilder.
    // Copyright (c) 2014 AlphaSierraPapa for the SharpDevelop Team
    //
    // Permission is hereby granted, free of charge, to any person obtaining a copy of this
    // software and associated documentation files (the "Software"), to deal in the Software
    // without restriction, including without limitation the rights to use, copy, modify, merge,
    // publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
    // to whom the Software is furnished to do so, subject to the following conditions:
    //
    // The above copyright notice and this permission notice shall be included in all copies or
    // substantial portions of the Software.
    //
    // THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
    // INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
    // PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
    // FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
    // OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
    // DEALINGS IN THE SOFTWARE.
    private static IEnumerable<Rect> GetWrappedLineRectangles(TextView view, VisualLine line, int selectionStart,
        int selectionEnd, WrappedRow? firstRow)
    {
        // AvaloniaEdit recomputes both row coordinates from the start of the line for each rectangle.
        // Advance the coordinates together and retain adjacent offscreen rows for the selection outline.
        var rows = line.TextLines;
        var scrollOffset = view.ScrollOffset;
        var defaultHeight = view.DefaultLineHeight;
        var viewportEnd = view.Bounds.Height + defaultHeight;
        var scrollable = (ILogicalScrollable)view;
        var rightEdge = Math.Max(scrollable.Extent.Width, scrollable.Viewport.Width);
        var first = firstRow is { } cached && cached.Line == line ? cached : new WrappedRow(line, 0, 0, line.VisualTop);
        var rowTop = first.Top;
        var rowStart = first.Column;
        for (var index = first.Index; index < rows.Count; index++)
        {
            var row = rows[index];
            var height = Math.Max(row.Height, defaultHeight);
            var top = rowTop - scrollOffset.Y;
            if (top > viewportEnd || selectionEnd < rowStart) yield break;

            var isLast = index == rows.Count - 1;
            var contentStart = rowStart;
            rowStart += row.Length;
            var contentEnd = rowStart - (isLast ? 1 : row.TrailingWhitespaceLength);
            var start = Math.Max(selectionStart, contentStart);
            var end = Math.Min(selectionEnd, contentEnd);
            rowTop += height;
            if (top + height < -defaultHeight || (!isLast && selectionStart > contentEnd)) continue;

            Rect last = default;
            if (start == end)
            {
                // A wrap boundary can map to both rows. Keep only the rectangle on the selected side.
                if (!isLast && end == contentEnd && selectionEnd > end && row.TrailingWhitespaceLength == 0) continue;
                if (index > 0 && start == contentStart && selectionStart < start && rows[index - 1].TrailingWhitespaceLength == 0) continue;
                last = new Rect(line.GetTextLineVisualXPosition(row, start) - scrollOffset.X, top,
                    view.EmptyLineSelectionWidth, height);
            }
            else if (start <= contentEnd)
            {
                foreach (var bounds in row.GetTextBounds(start, end - start))
                {
                    if (last != default) yield return last;
                    last = HorizontalBounds(bounds.Rectangle.Left, bounds.Rectangle.Right, top, height);
                }
            }

            if (selectionEnd > contentEnd)
            {
                var left = selectionStart > line.VisualLengthWithEndOfLineMarker
                    ? line.GetTextLineVisualXPosition(rows[^1], selectionStart)
                    : isLast ? row.WidthIncludingTrailingWhitespace : row.Width;
                var right = !isLast || selectionEnd == int.MaxValue ? rightEdge : line.GetTextLineVisualXPosition(row, selectionEnd);
                var padding = HorizontalBounds(left, right, top, height);
                if (last != default && last.Intersects(padding)) last = last.Union(padding);
                else
                {
                    if (last != default) yield return last;
                    last = padding;
                }
            }
            if (last != default) yield return last;
        }

        Rect HorizontalBounds(double left, double right, double top, double height) =>
            new(Math.Min(left, right) - scrollOffset.X, top, Math.Abs(right - left), height);
    }
}

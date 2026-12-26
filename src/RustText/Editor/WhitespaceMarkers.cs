using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Media.TextFormatting.Unicode;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace RustText.Demo.Editor;

internal enum WhitespaceMode { Hidden, All, Selection }

// Draw on the existing overlay instead of replacing text runs. In particular, a
// selection must not change tab stops, line breaks or the long-line layout path.
internal sealed class WhitespaceMarkers
{
    internal static readonly AttachedProperty<WhitespaceMode> ModeProperty =
        AvaloniaProperty.RegisterAttached<WhitespaceMarkers, Control, WhitespaceMode>("WhitespaceMode", inherits: true);

    internal static void DrawEditor(DrawingContext context, TextArea area)
    {
        var mode = area.GetValue(ModeProperty);
        if (mode == WhitespaceMode.Hidden) return;
        var view = area.TextView;
        using var ranges = mode == WhitespaceMode.Selection
            ? MultiCaretEditing.VisibleSelectionSegments(area.Selection, view).GetEnumerator() : null;
        if (ranges is not null && !ranges.MoveNext()) return;

        foreach (var visual in view.VisualLines)
        {
            var top = visual.VisualTop - view.ScrollOffset.Y;
            var elementIndex = 0;
            foreach (var row in visual.TextLines)
            {
                if (top >= view.Bounds.Height) return;
                var height = Math.Max(row.Height, view.DefaultLineHeight);
                var middle = top + height / 2;
                top += height;
                if (top <= 0) continue;
                var (left, right) = VisibleColumns(row, view.ScrollOffset.X, view.Bounds.Width);
                // Folded regions and inline objects are not visible document text.
                while (elementIndex < visual.Elements.Count)
                {
                    var element = visual.Elements[elementIndex];
                    if (element.VisualColumn >= right) break;
                    var limit = element.VisualColumn + element.VisualLength;
                    if (element is VisualLineText && limit > left)
                    {
                        var delta = visual.FirstDocumentLine.Offset + element.RelativeTextOffset - element.VisualColumn;
                        if (!DrawVisibleText(row, middle, delta, Math.Max(left, element.VisualColumn), Math.Min(right, limit))) return;
                    }
                    if (limit > right) break;
                    elementIndex++;
                }
            }
        }

        // Walk visible selections once, in document order. Stop after the last range.
        bool DrawVisibleText(TextLine row, double middle, int delta, int left, int right)
        {
            var start = left + delta;
            var end = right + delta;
            while (start < end)
            {
                if (ranges is not null)
                {
                    while (ranges.Current.EndOffset <= start)
                        if (!ranges.MoveNext()) return false;
                    start = Math.Max(start, ranges.Current.StartOffset);
                    if (start >= end) break;
                }
                var stop = ranges is null ? end : Math.Min(end, ranges.Current.EndOffset);
                DrawRun(context, row, -view.ScrollOffset.X, middle, start - delta,
                    area.Document.GetTextAsMemory(start, stop - start).Span);
                start = stop;
            }
            return true;
        }
    }

    internal static void DrawLogRow(DrawingContext context, TextBox box, TextLine row, double x, double y, double width)
    {
        var mode = box.GetValue(ModeProperty);
        if (mode == WhitespaceMode.Hidden || box.Text is not { } text) return;
        var (start, end) = VisibleColumns(row, -x, width);
        end = Math.Min(end, text.Length);
        if (mode == WhitespaceMode.Selection)
        {
            start = Math.Max(start, Math.Min(box.SelectionStart, box.SelectionEnd));
            end = Math.Min(end, Math.Max(box.SelectionStart, box.SelectionEnd));
        }
        if (end > start) DrawRun(context, row, x, y + row.Height / 2, start, text.AsSpan(start, end - start));
    }

    private static (int Start, int End) VisibleColumns(TextLine row, double scroll, double width)
    {
        var start = row.FirstTextSourceIndex;
        var end = start + row.Length;
        if (scroll <= 0 && row.WidthIncludingTrailingWhitespace <= width) return (start, end);
        var left = row.GetCharacterHitFromDistance(scroll).FirstCharacterIndex;
        var right = row.GetCharacterHitFromDistance(scroll + width).FirstCharacterIndex;
        return (Math.Max(start, Math.Min(left, right) - 1), Math.Min(end, Math.Max(left, right) + 2));
    }

    private static void DrawRun(DrawingContext context, TextLine row, double origin, double y,
        int column, ReadOnlySpan<char> text)
    {
        var brush = FocusTheme.Muted;
        Pen? pen = null;
        while (!text.IsEmpty)
        {
            var index = text.IndexOfAny(' ', '\t');
            if (index < 0) break;
            var x1 = origin + row.GetDistanceFromCharacterHit(new CharacterHit(column + index));
            var x2 = origin + row.GetDistanceFromCharacterHit(new CharacterHit(column + index, 1));
            var x = (x1 + x2) / 2;
            var width = Math.Abs(x2 - x1);
            if (text[index] == ' ')
            {
                var radius = Math.Min(width / 3, Math.Max(1, row.Height / 14));
                context.DrawEllipse(brush, null, new Point(x, y), radius, radius);
            }
            else
            {
                pen ??= new Pen(brush, Math.Max(1, row.Height / 16));
                var half = width * 0.4;
                var head = Math.Min(half, row.Height / 6);
                var tip = new Point(x + half, y);
                context.DrawLine(pen, new Point(x - half, y), tip);
                context.DrawLine(pen, new Point(tip.X - head, y - head), tip);
                context.DrawLine(pen, new Point(tip.X - head, y + head), tip);
            }
            text = text[(index + 1)..];
            column += index + 1;
        }
    }
}

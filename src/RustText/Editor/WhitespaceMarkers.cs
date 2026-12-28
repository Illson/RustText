using System.Buffers;
using System.Runtime.CompilerServices;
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
        var scroll = view.ScrollOffset.X;
        var width = view.Bounds.Width;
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
                if (GetBidiIndex(row, visual) is { } bidi)
                {
                    var markers = bidi.VisibleMarkers(row, scroll, width);
                    if (markers is null) continue;
                    // Visual neighbours can be far apart in the document. Preserve
                    // the single forward walk over elements and selection segments.
                    markers.Sort(static (a, b) => a.Column.CompareTo(b.Column));
                    foreach (var marker in markers)
                        if (!DrawColumns(marker.Column, marker.Column + 1, marker)) return;
                }
                else
                {
                    var columns = GetVisibleColumns(row, scroll, width);
                    if (!DrawColumns(columns.Start, columns.End)) return;
                }

                bool DrawColumns(int left, int right, Marker? marker = null)
                {
                    // A Bidi fragment can jump over many off-screen syntax runs.
                    if (elementIndex < visual.Elements.Count && ElementEnd(elementIndex) <= left)
                    {
                        var first = elementIndex + 1;
                        var end = visual.Elements.Count;
                        while (first < end)
                        {
                            var mid = first + (end - first) / 2;
                            if (ElementEnd(mid) <= left) first = mid + 1;
                            else end = mid;
                        }
                        elementIndex = first;
                    }
                    // Folded regions and inline objects are not visible document text.
                    while (elementIndex < visual.Elements.Count)
                    {
                        var element = visual.Elements[elementIndex];
                        if (element.VisualColumn >= right) break;
                        var limit = element.VisualColumn + element.VisualLength;
                        if (element is VisualLineText && limit > left)
                        {
                            var delta = visual.FirstDocumentLine.Offset + element.RelativeTextOffset - element.VisualColumn;
                            if (!DrawVisibleText(row, middle, delta, Math.Max(left, element.VisualColumn), Math.Min(right, limit), marker)) return false;
                        }
                        if (limit > right) break;
                        elementIndex++;
                    }
                    return true;
                }

                int ElementEnd(int index)
                {
                    var element = visual.Elements[index];
                    return element.VisualColumn + element.VisualLength;
                }
            }
        }

        // Walk visible selections once, in document order. Stop after the last range.
        bool DrawVisibleText(TextLine row, double middle, int delta, int left, int right, Marker? marker)
        {
            var start = left + delta;
            var end = right + delta;
            Pen? pen = null;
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
                if (marker is { } hit)
                    DrawMarker(context, FocusTheme.Muted, ref pen, area.Document.GetCharAt(start), hit.X - scroll, middle, hit.Width, row.Height);
                else
                    DrawRun(context, row, -scroll, width, middle, start - delta,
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
        var start = 0;
        var end = text.Length;
        if (mode == WhitespaceMode.Selection)
        {
            start = Math.Max(start, Math.Min(box.SelectionStart, box.SelectionEnd));
            end = Math.Min(end, Math.Max(box.SelectionStart, box.SelectionEnd));
        }
        if (end <= start) return;

        var middle = y + row.Height / 2;
        if (GetBidiIndex(row, null) is { } bidi)
        {
            var markers = bidi.VisibleMarkers(row, -x, width);
            if (markers is null) return;
            var brush = FocusTheme.Muted;
            Pen? pen = null;
            foreach (var hit in markers)
                if (hit.Column >= start && hit.Column < end)
                    DrawMarker(context, brush, ref pen, text[hit.Column], x + hit.X, middle, hit.Width, row.Height);
        }
        else
        {
            var columns = GetVisibleColumns(row, -x, width);
            var left = Math.Max(columns.Start, start);
            var right = Math.Min(columns.End, end);
            if (right > left) DrawRun(context, row, x, width, middle, left, text.AsSpan(left, right - left));
        }
    }

    private static (int Start, int End) GetVisibleColumns(TextLine row, double scroll, double width)
    {
        var start = row.FirstTextSourceIndex;
        var end = start + row.Length;
        if (row.Start >= scroll && row.Start + row.WidthIncludingTrailingWhitespace <= scroll + width) return (start, end);
        var left = row.GetCharacterHitFromDistance(scroll).FirstCharacterIndex;
        var right = row.GetCharacterHitFromDistance(scroll + width).FirstCharacterIndex;
        return (Math.Max(start, Math.Min(left, right) - 1), Math.Min(end, Math.Max(left, right) + 2));
    }

    private readonly record struct Marker(int Column, double X, double Width);

    [ThreadStatic] private static BidiCache? _bidiCache;

    private static BidiIndex? GetBidiIndex(TextLine row, VisualLine? visual)
    {
        if (_bidiCache?.TryGet(row) is { } cached) return cached;
        // Unlike TextLineImpl, the editor's arithmetic ASCII line has no glyph runs.
        if (row is AsciiLine) return null;
        var runs = row.TextRuns;
        for (var i = 0; i < runs.Count; i++)
        {
            if (runs[i] is not ShapedTextRun { BidiLevel: > 0 }) continue;
            var index = new BidiIndex(row, runs, visual);
            (_bidiCache ??= new()).Add(row, index);
            return index;
        }
        return null;
    }

    private sealed class BidiCache
    {
        // A log layout can keep many formatted rows alive. Bound both the
        // number and storage of cached indexes; don't keep disposed rows alive.
        private const int Capacity = 128;
        private const int ByteBudget = 2 * 1024 * 1024;
        private readonly ConditionalWeakTable<TextLine, BidiIndex> _indices = new();
        private readonly Queue<(WeakReference<TextLine> Row, long Bytes)> _recent = new();
        private readonly Queue<WeakReference<TextLine>> _evicted = new();
        private WeakReference<TextLine>? _largeRow;
        private WeakReference<BidiIndex>? _largeIndex;
        private long _bytes;

        internal BidiIndex? TryGet(TextLine row)
        {
            if (_indices.TryGetValue(row, out var index)) return index;
            return _largeRow?.TryGetTarget(out var large) == true && ReferenceEquals(large, row)
                && _largeIndex?.TryGetTarget(out index) == true ? index : null;
        }

        internal void Add(TextLine row, BidiIndex index)
        {
            if (index.StorageBytes > ByteBudget)
            {
                // Reuse a single exceptional row until GC needs the storage.
                if (_largeRow is null) _largeRow = new(row);
                else _largeRow.SetTarget(row);
                if (_largeIndex is null) _largeIndex = new(index);
                else _largeIndex.SetTarget(index);
                return;
            }
            // On a sequential scan, readmitting a just-evicted row would evict the next visible row.
            foreach (var weak in _evicted)
            {
                if (!weak.TryGetTarget(out var previous) || !ReferenceEquals(previous, row)) continue;
                weak.SetTarget(null!);
                return;
            }
            while (_recent.Count >= Capacity || _bytes + index.StorageBytes > ByteBudget)
            {
                var old = _recent.Dequeue();
                if (old.Row.TryGetTarget(out var previous))
                {
                    _indices.Remove(previous);
                    if (_evicted.Count == Capacity) _evicted.Dequeue();
                    _evicted.Enqueue(old.Row);
                }
                _bytes -= old.Bytes;
            }
            _indices.Add(row, index);
            _recent.Enqueue((new(row), index.StorageBytes));
            _bytes += index.StorageBytes;
        }
    }

    private sealed class BidiIndex
    {
        private readonly record struct GlyphCheckpoint(int Index, double X);

        private const int GlyphStride = 64;
        private const int RunStride = 8;
        private readonly double[] _runEnds;
        private readonly int[] _columns;
        private readonly Dictionary<int, List<GlyphCheckpoint>>? _glyphStarts;
        internal long StorageBytes { get; }

        internal BidiIndex(TextLine row, IReadOnlyList<TextRun> runs, VisualLine? visual)
        {
            _runEnds = new double[runs.Count / RunStride];
            _columns = new int[runs.Count];
            // Approximate storage including the arrays and cache entry, not the
            // formatter's existing runs, which the index never references.
            StorageBytes = 160 + 4L * runs.Count + 8L * _runEnds.Length;
            var order = ArrayPool<int>.Shared.Rent(runs.Count);
            try
            {
                var count = 0;
                var maxLevel = 0;
                var x = row.Start;
                var hasInlineRuns = false;
                for (var i = 0; i < runs.Count; i++)
                {
                    if (runs[i] is DrawableTextRun drawable) x += drawable.Size.Width;
                    if ((i + 1) % RunStride == 0) _runEnds[i / RunStride] = x;
                    if (runs[i] is not ShapedTextRun shaped)
                    {
                        hasInlineRuns |= runs[i] is DrawableTextRun;
                        continue;
                    }
                    order[count++] = i;
                    maxLevel = Math.Max(maxLevel, shaped.BidiLevel);
                    var glyphs = shaped.ShapedBuffer;
                    if (glyphs.Length <= GlyphStride) continue;
                    var samples = new List<GlyphCheckpoint>((glyphs.Length - 1) / GlyphStride + 1) { new(0, 0) };
                    var advance = 0d;
                    var next = GlyphStride;
                    for (var glyph = 0; glyph < glyphs.Length; glyph++)
                    {
                        var info = glyphs[glyph];
                        if (glyph >= next && glyphs[glyph - 1].GlyphCluster != info.GlyphCluster)
                        {
                            samples.Add(new(glyph, advance));
                            next = glyph + GlyphStride;
                        }
                        advance += info.GlyphAdvance;
                    }
                    (_glyphStarts ??= new()).Add(i, samples);
                    StorageBytes += 128 + 16L * samples.Capacity;
                }

                // Avalonia 12 lays out TextRuns in visual order. Undo UAX #9 L2
                // (reverse the level ranges from low to high) for source columns.
                // Non-shaped objects inherit their logical predecessor's level
                // and don't change the relative ordering of the shaped runs.
                for (var level = 1; level <= maxLevel; level++)
                {
                    var start = 0;
                    while (start < count)
                    {
                        if (((ShapedTextRun)runs[order[start]]).BidiLevel < level) { start++; continue; }
                        var end = start + 1;
                        while (end < count && ((ShapedTextRun)runs[order[end]]).BidiLevel >= level) end++;
                        order.AsSpan(start, end - start).Reverse();
                        start = end;
                    }
                }
                var column = row.FirstTextSourceIndex;
                var elementIndex = 0;
                for (var i = 0; i < count; i++)
                {
                    if (hasInlineRuns && visual is not null)
                    {
                        while (elementIndex < visual.Elements.Count && visual.Elements[elementIndex].VisualColumn <= column)
                        {
                            var element = visual.Elements[elementIndex++];
                            if (element is FormattedTextElement or InlineObjectElement)
                                column = Math.Max(column, element.VisualColumn + element.VisualLength);
                        }
                    }
                    var run = order[i];
                    _columns[run] = column;
                    column += runs[run].Length;
                }
            }
            finally { ArrayPool<int>.Shared.Return(order); }
        }

        internal List<Marker>? VisibleMarkers(TextLine row, double left, double width)
        {
            var right = left + width;
            var runs = row.TextRuns;
            List<Marker>? markers = null;
            var block = UpperBound(_runEnds, left);
            var nextOrigin = block == 0 ? row.Start : _runEnds[block - 1];
            for (var run = block * RunStride; run < runs.Count && nextOrigin < right; run++)
            {
                var origin = nextOrigin;
                if (runs[run] is not DrawableTextRun drawable) continue;
                nextOrigin += drawable.Size.Width;
                if (nextOrigin <= left || nextOrigin <= origin || drawable is not ShapedTextRun shaped) continue;
                var glyphs = shaped.ShapedBuffer;
                var firstCluster = shaped.GlyphRun.Metrics.FirstCluster;
                var text = shaped.Text.Span;
                var x = origin;
                var glyph = 0;
                if (_glyphStarts?.TryGetValue(run, out var samples) == true && left > origin)
                {
                    // Seek to a cluster boundary so an advance split across
                    // several glyphs still yields its original marker centre.
                    var first = 0;
                    var last = samples.Count;
                    while (first < last)
                    {
                        var mid = first + (last - first) / 2;
                        if (origin + samples[mid].X <= left) first = mid + 1;
                        else last = mid;
                    }
                    var sample = samples[first - 1];
                    glyph = sample.Index;
                    x += sample.X;
                }
                while (glyph < glyphs.Length && x < right)
                {
                    var firstGlyph = glyph;
                    var cluster = glyphs[glyph].GlyphCluster;
                    var advance = 0d;
                    do { advance += glyphs[glyph++].GlyphAdvance; }
                    while (glyph < glyphs.Length && glyphs[glyph].GlyphCluster == cluster);
                    var center = x + advance / 2;
                    if (advance > 0 && center >= left && center < right)
                    {
                        // A space and its combining marks share the cluster's advance.
                        var start = cluster - firstCluster;
                        var nextGlyph = glyphs.IsLeftToRight ? glyph : firstGlyph - 1;
                        var end = (uint)nextGlyph < (uint)glyphs.Length
                            ? glyphs[nextGlyph].GlyphCluster - firstCluster : text.Length;
                        if (start >= 0 && end <= text.Length)
                            for (var i = start; i < end; i++)
                                if (text[i] is ' ' or '\t')
                                    (markers ??= new()).Add(new(_columns[run] + i, center, advance));
                    }
                    x += advance;
                }
            }
            return markers;
        }

        private static int UpperBound(double[] positions, double x)
        {
            var start = 0;
            var end = positions.Length;
            while (start < end)
            {
                var middle = start + (end - start) / 2;
                if (positions[middle] <= x) start = middle + 1;
                else end = middle;
            }
            return start;
        }
    }

    private static void DrawRun(DrawingContext context, TextLine row, double origin, double viewportWidth, double y,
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
            // The selection can end inside a cluster; measure to its next caret stop.
            if (x2 == x1)
                x2 = origin + row.GetDistanceFromCharacterHit(row.GetNextCaretCharacterHit(new CharacterHit(column + index)));
            var x = (x1 + x2) / 2;
            var width = Math.Abs(x2 - x1);
            var marker = text[index];
            text = text[(index + 1)..];
            column += index + 1;
            if (x < 0 || x >= viewportWidth || width <= 0) continue;
            DrawMarker(context, brush, ref pen, marker, x, y, width, row.Height);
        }
    }

    private static void DrawMarker(DrawingContext context, IBrush brush, ref Pen? pen,
        char marker, double x, double y, double width, double height)
    {
        if (marker == ' ')
        {
            var radius = Math.Min(width / 3, Math.Max(1, height / 14));
            context.DrawEllipse(brush, null, new Point(x, y), radius, radius);
        }
        else if (marker == '\t')
        {
            pen ??= new Pen(brush, Math.Max(1, height / 16));
            var half = width * 0.4;
            var head = Math.Min(half, height / 6);
            var tip = new Point(x + half, y);
            context.DrawLine(pen, new Point(x - half, y), tip);
            context.DrawLine(pen, new Point(tip.X - head, y - head), tip);
            context.DrawLine(pen, new Point(tip.X - head, y + head), tip);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Media.TextFormatting.Unicode;

namespace AvaloniaEdit.Rendering;

// Keep offsets into one immutable snapshot. Only the viewport needs actual GlyphRuns.
internal sealed class AsciiLine : TextLine
{
    internal const int MinimumLength = 64 * 1024;
    private static readonly TextEndOfParagraph End = new(1);
    private static readonly TextLineBreak Wrap = new(isSplit: true);
    private static readonly TextLineBreak Last = new(End);

    internal static double CellWidth(TextRunProperties style)
    {
        // Fixed pitch alone does not exclude contextual substitutions (e.g. JetBrains Mono).
        var face = style.Typeface.GlyphTypeface;
        // Fractional em sizes accumulate different rounding in Avalonia's formatter.
        if (style.FontRenderingEmSize != Math.Truncate(style.FontRenderingEmSize)
            || face.FamilyName is not ("Cascadia Mono" or "Consolas" or "Lucida Console")
            || style.FontFeatures is { Count: > 0 } || style.BackgroundBrush != null
            || style.TextDecorations is { Count: > 0 } || style.BaselineAlignment != BaselineAlignment.Baseline)
            return 0;

        const string alphabet = " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";
        using var sample = TextShaper.Current.ShapeText(alphabet,
            new TextShaperOptions(face, style.FontRenderingEmSize, culture: style.CultureInfo));
        if (sample.Length != alphabet.Length) return 0;
        var advance = sample[0].GlyphAdvance;
        for (var i = 0; i < sample.Length; i++)
        {
            var glyph = sample[i];
            if (glyph.GlyphCluster != i || glyph.GlyphIndex == 0 || glyph.GlyphIndex != face.CharacterToGlyphMap[alphabet[i]]
                || glyph.GlyphAdvance != advance || glyph.GlyphOffset != default)
                return 0;
        }
        return advance;
    }

    internal sealed class Layout(ReadOnlyMemory<char> text, TextRunProperties style, double cell, double width, bool wrap)
    {
        public readonly ReadOnlyMemory<char> Text = text;
        public readonly TextRunProperties Style = style;
        public readonly TextMetrics Metrics = new(style.Typeface.GlyphTypeface, style.FontRenderingEmSize);
        public readonly double Cell = cell;
        public readonly double Width = width;
        public readonly int Columns = wrap ? FitColumns(text.Length, width, cell) : text.Length;
        public readonly int ContentLength = text.Span.TrimEnd(' ').Length;
        public int ForcedSpaceEnd;

        private static int FitColumns(int length, double width, double cell)
        {
            var columns = Math.Max(1, Math.Min(length, (int)(width / cell)));
            while (columns > 1 && GreaterThan(columns * cell, width)) columns--;
            while (columns < length && LessThanOrClose((columns + 1) * cell, width)) columns++;
            return columns;
        }
    }

    // Avalonia text formatting compares widths with this tolerance (MathUtilities).
    private const double DoubleEpsilon = 2.2204460492503131e-16;
    private static bool LessThanOrClose(double value1, double value2) =>
        value1 < value2 || AreClose(value1, value2);
    private static bool GreaterThan(double value1, double value2) =>
        value1 > value2 && !AreClose(value1, value2);
    private static bool AreClose(double value1, double value2) =>
        value1 == value2 || Math.Abs(value1 - value2) < DoubleEpsilon * (Math.Abs(value1) + Math.Abs(value2) + 10);

    private readonly Layout _layout;
    private readonly int _count;
    private ReadOnlyMemory<char> Text => _layout.Text.Slice(FirstTextSourceIndex, _count);
    private bool IsLast => FirstTextSourceIndex + _count == _layout.Text.Length;

    internal AsciiLine(Layout layout, int start)
    {
        _layout = layout;
        FirstTextSourceIndex = start;
        var remaining = layout.Text.Span[start..];
        _count = layout.ContentLength - start <= layout.Columns || layout.ForcedSpaceEnd - start > layout.Columns
            ? Math.Min(layout.Columns, remaining.Length) : WrapLength(remaining, layout.Columns);
        TrailingWhitespaceLength = _count - remaining[.._count].TrimEnd(' ').Length;
    }

    private int WrapLength(ReadOnlySpan<char> text, int columns)
    {
        // Avalonia measures before trailing spaces but wraps after them. Include the
        // next three ASCII characters for the line breaker's numeric lookahead.
        var end = columns;
        while (end < text.Length && text[end] == ' ') end++;
        var breaks = new LineBreakEnumerator(text[..Math.Min(text.Length, end + 4)]);
        var last = 0;
        while (breaks.MoveNext(out var point))
        {
            if (point.PositionMeasure > columns)
            {
                if (last != 0) return last;
                // Rows are built in order. Only all-space rows share the same break context.
                if (end > columns && !text[..columns].ContainsAnyExcept(' '))
                    _layout.ForcedSpaceEnd = FirstTextSourceIndex + end;
                return columns;
            }
            last = point.PositionWrap;
        }
        return columns;
    }

    public override int FirstTextSourceIndex { get; }
    public override int Length => _count + (IsLast ? End.Length : 0);
    public override int TrailingWhitespaceLength { get; }
    public override double Width => (_count - TrailingWhitespaceLength) * _layout.Cell;
    public override double WidthIncludingTrailingWhitespace => _count * _layout.Cell;
    public override double Height => _layout.Metrics.LineHeight;
    public override double Baseline => _layout.Metrics.Baseline;
    public override double Start => 0;
    public override int NewLineLength => 0;
    public override bool HasOverflowed => GreaterThan(Width, _layout.Width);
    public override TextLineBreak TextLineBreak => IsLast ? Last : Wrap;
    public override IReadOnlyList<TextRun> TextRuns => IsLast
        ? [new TextCharacters(Text, _layout.Style), End] : [new TextCharacters(Text, _layout.Style)];

    public override CharacterHit GetCharacterHitFromDistance(double distance)
    {
        if (distance <= 0) return new CharacterHit(FirstTextSourceIndex);
        if (distance >= WidthIncludingTrailingWhitespace) return new CharacterHit(FirstTextSourceIndex + _count - 1, 1);
        var index = (int)(distance / _layout.Cell);
        var trailing = Math.Round(distance - index * _layout.Cell, 3) > _layout.Cell / 2;
        return new CharacterHit(FirstTextSourceIndex + index, trailing ? 1 : 0);
    }

    private int Column(int index) => Math.Clamp(index - FirstTextSourceIndex, 0, _count);

    public override double GetDistanceFromCharacterHit(CharacterHit hit) =>
        Column(hit.FirstCharacterIndex + hit.TrailingLength) * _layout.Cell;

    public override CharacterHit GetNextCaretCharacterHit(CharacterHit hit)
    {
        var index = hit.FirstCharacterIndex + hit.TrailingLength;
        if (IsLast && index == _layout.Text.Length) return new CharacterHit(index + End.Length);
        if (index >= FirstTextSourceIndex + _count) return hit;
        return hit.TrailingLength > 0 || index == FirstTextSourceIndex + _count - 1
            ? new CharacterHit(index, 1) : new CharacterHit(index + 1);
    }

    public override CharacterHit GetPreviousCaretCharacterHit(CharacterHit hit) =>
        new(Math.Max(FirstTextSourceIndex, hit.FirstCharacterIndex + hit.TrailingLength - 1));

    public override CharacterHit GetBackspaceCaretCharacterHit(CharacterHit hit) => GetPreviousCaretCharacterHit(hit);

    public override IReadOnlyList<TextBounds> GetTextBounds(int start, int length)
    {
        if (length <= 0) return [];
        var from = Column(start);
        var to = Column(start + length);
        var rect = new Rect(from * _layout.Cell, 0, (to - from) * _layout.Cell, Height);
        var runs = new List<TextRunBounds>(1);
        if (to > from)
            runs.Add(RunBounds(rect, FirstTextSourceIndex + from, to - from, new TextCharacters(Text, _layout.Style)));
        var end = _layout.Text.Length;
        if (IsLast && start <= end && start + length > end)
            runs.Add(RunBounds(new Rect(WidthIncludingTrailingWhitespace, 0, 0, Height), end, End.Length, End));
        return [Bounds(rect, FlowDirection.LeftToRight, runs)];
    }

    // Avalonia 12.1.6 exposes the bounds types but keeps their constructors internal.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern TextBounds Bounds(Rect rect, FlowDirection direction, IList<TextRunBounds> runs);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern TextRunBounds RunBounds(Rect rect, int start, int length, TextRun run);

    internal static void DrawViewport(VisualLine visual, DrawingContext context)
    {
        var view = visual.TextView;
        var rows = visual.TextLines;
        var height = Math.Max(rows[0].Height, view.DefaultLineHeight);
        var top = view.ScrollOffset.Y - visual.VisualTop;
        var first = Math.Max(0, (int)(top / height) - 1);
        var bottom = top + view.Bounds.Height + height;
        for (var i = first; i < rows.Count && i * height <= bottom; i++)
        {
            var row = (AsciiLine)rows[i];
            var cell = row._layout.Cell;
            var left = Math.Max(0, (int)(view.ScrollOffset.X / cell) - 1);
            var right = Math.Min(row._count, (int)((view.ScrollOffset.X + view.Bounds.Width) / cell) + 2);
            var y = i * height + (height - row.Height) / 2;
            if (left < right) row.DrawRange(context, new Point(left * cell, y), left, right - left);
        }
    }

    public override void Draw(DrawingContext context, Point origin) => DrawRange(context, origin, 0, _count);

    private void DrawRange(DrawingContext context, Point origin, int start, int length)
    {
        var style = _layout.Style;
        var face = style.Typeface.GlyphTypeface;
        var text = Text.Slice(start, length);
        var glyphs = new GlyphInfo[length];
        for (var i = 0; i < length; i++)
            glyphs[i] = new GlyphInfo(face.CharacterToGlyphMap[text.Span[i]], i, _layout.Cell);
        using var run = new GlyphRun(face, style.FontRenderingEmSize, text, glyphs);
        using (context.PushTransform(Matrix.CreateTranslation(origin)))
            context.DrawGlyphRun(style.ForegroundBrush, run);
    }

    // The editor uses cell geometry and never collapses or justifies a document row.
    public override double Extent => Height;
    public override double OverhangAfter => 0;
    public override double OverhangLeading => 0;
    public override double OverhangTrailing => 0;
    public override bool HasCollapsed => false;
    public override TextLine Collapse(params TextCollapsingProperties[] properties) => this;
    public override void Justify(JustificationProperties properties) { }
    public override void Dispose() { }
}

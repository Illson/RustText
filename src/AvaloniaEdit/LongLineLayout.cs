using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Utils;

namespace AvaloniaEdit.Rendering;

public partial class TextView
{
    internal bool HasSelectionOverlay { get; set; }

    internal bool KeepSelectionLayout(TextArea area, Selection next)
    {
        var old = area.Selection;
        if (!HasSelectionOverlay || !VisualLinesValid || !IsMeasureValid
            || old.EnableVirtualSpace || next.EnableVirtualSpace
            || old != area.EmptySelection && old is not SimpleSelection
            || next != area.EmptySelection && next is not SimpleSelection)
            return false;

        foreach (var visual in VisualLines)
        {
            if (!visual.PlainAscii) continue;
            var line = visual.FirstDocumentLine;
            if (!Inside(old.SurroundingSegment, line) || !Inside(next.SurroundingSegment, line)) continue;
            var style = visual.Elements[0].TextRunProperties;
            if (!ReferenceEquals(style.ForegroundBrush, area.SelectionForeground)
                || style.FontRenderingEmSize != FontSize || !style.Typeface.Equals(this.CreateTypeface()))
                return false;
            // A line first built under a full selection may hide a different original brush.
            if (old.IsEmpty && !visual.RetainSelection)
                visual.RetainSelection = HasSeparateGlyphs(visual);
            return visual.RetainSelection;
        }
        return false;
    }

    private static bool Inside(ISegment range, DocumentLine line) =>
        range == null || range.Offset >= line.Offset && range.EndOffset <= line.Offset + line.TotalLength;

    private static bool HasSeparateGlyphs(VisualLine visual)
    {
        if (visual.TextLines.Count > 0 && visual.TextLines[0] is AsciiLine) return true;
        // A ligature can span one cluster or replace glyphs in separate cells.
        var face = visual.Elements[0].TextRunProperties.Typeface.GlyphTypeface;
        var map = face.CharacterToGlyphMap;
        Span<ushort> ascii = stackalloc ushort[128];
        for (var c = 0; c < ascii.Length; c++) ascii[c] = map[c];

        foreach (var row in visual.TextLines)
        {
            var runs = row.TextRuns;
            for (var index = 0; index < runs.Count; index++)
            {
                var run = runs[index];
                if (run is TextEndOfLine) continue;
                if (run is not ShapedTextRun shaped) return false;
                var glyphs = shaped.ShapedBuffer;
                var text = shaped.Text.Span;
                if (glyphs.Length != text.Length || glyphs.Length == 0 || glyphs.GlyphTypeface != face)
                    return false;
                var first = glyphs[0].GlyphCluster;
                for (var i = 0; i < glyphs.Length; i++)
                {
                    var glyph = glyphs[i];
                    if (glyph.GlyphCluster != first + i || text[i] >= ascii.Length || glyph.GlyphIndex != ascii[text[i]])
                        return false;
                }
            }
        }
        return true;
    }

    internal bool KeepSelectionOnRewrap(TextArea area, VisualLine visual)
    {
        var line = visual.FirstDocumentLine;
        if (!HasSelectionOverlay || line.Length <= 4096 || !IsSingleText(visual)
            || area.Selection is not SimpleSelection selection || selection.IsEmpty || selection.EnableVirtualSpace
            || !Inside(selection.SurroundingSegment, line))
            return false;
        var style = visual.Elements[0].TextRunProperties;
        if (!ReferenceEquals(style.ForegroundBrush, area.SelectionForeground)) return false;

        // Splitting identical runs can change wrap points and freeze a copy of the selection brush.
        visual.RetainSelection = (_paragraph?.Owner is { IsDisposed: true, RetainSelection: true } previous
            && previous.FirstDocumentLine == line && _paragraph.Matches(style))
            || IsSafeUnsplitText(visual, selection.SurroundingSegment);
        return visual.RetainSelection;
    }

    private static bool IsSafeUnsplitText(VisualLine visual, ISegment range)
    {
        var line = visual.FirstDocumentLine;
        var style = visual.Elements[0].TextRunProperties;
        // Check eligibility without changing which text slices the formatter will shape.
        if (line.Length >= AsciiLine.MinimumLength && AsciiLine.CellWidth(style) > 0)
            return visual.Document.IsPrintableAscii(line.Offset, line.Length);

        // Including a delimiter must not trigger a new full-line shaping pass for other fonts.
        if (line.Length > 2097152 || range.EndOffset > line.EndOffset) return false;
        var text = visual.Document.GetText(line.Offset, line.Length);
        return text.AsSpan().IndexOfAnyExceptInRange(' ', '~') < 0
            && HasUnsplitGlyphs(text.AsMemory(), style);
    }

    private bool IsSingleText(VisualLine visual) =>
        visual.LastDocumentLine == visual.FirstDocumentLine && !Options.ShowEndOfLine
        && visual.Elements.Count == 1 && visual.Elements[0].GetType() == typeof(VisualLineText);

    private sealed record Paragraph(VisualLine Owner, TextRunProperties Style, TextRunCache Runs)
    {
        public bool Matches(TextRunProperties style) =>
            Style.Equals(style) && Style.BaselineAlignment == style.BaselineAlignment;
    }

    private Paragraph _paragraph;

    private TextRunCache PrepareParagraph(VisualLineTextSource source, double width, out AsciiLine.Layout cells)
    {
        cells = null;
        var visual = source.VisualLine;
        var line = visual.FirstDocumentLine;
        if (line.Length <= 4096 || !IsSingleText(visual)) return null;

        // GetText also supplies the formatter. Splitting a joined script can change its glyphs.
        var text = source.GetText(line.Offset, line.Length);
        var memory = text.Text.AsMemory(text.Offset, text.Count);
        visual.PlainAscii = memory.Span.IndexOfAnyExceptInRange(' ', '~') < 0;
        if (!visual.PlainAscii) return null;

        var style = visual.Elements[0].TextRunProperties;
        if (HasSelectionOverlay && line.Length >= AsciiLine.MinimumLength
            && style.Typeface == source.GlobalTextRunProperties.Typeface && style.FontRenderingEmSize == FontSize
            && AsciiLine.CellWidth(style) is > 0 and var cell)
        {
            cells = new AsciiLine.Layout(memory, style, cell, width, !_canHorizontallyScroll);
            return null;
        }
        if (_canHorizontallyScroll || line.Length > 2 * 1024 * 1024
            || VisualRoot == null || _paragraph != null && _paragraph.Owner.FirstDocumentLine != line)
            return null;

        if (_paragraph != null && !_paragraph.Matches(style)) ReleaseParagraph();
        _paragraph = new Paragraph(visual, style, _paragraph?.Runs ?? new TextRunCache());
        return _paragraph.Runs;
    }

    private static bool HasUnsplitGlyphs(ReadOnlyMemory<char> text, TextRunProperties style)
    {
        var face = style.Typeface.GlyphTypeface;
        var map = face.CharacterToGlyphMap;
        using var glyphs = TextShaper.Current.ShapeText(text,
            new TextShaperOptions(face, style.FontRenderingEmSize, culture: style.CultureInfo));
        if (glyphs.Length != text.Length) return false;
        for (var i = 0; i < glyphs.Length; i++)
            if (glyphs[i].GlyphCluster != i || glyphs[i].GlyphIndex != map[text.Span[i]])
                return false;
        return true;
    }

    private void RewrapLines()
    {
        // Only a width change can transfer shaped runs to the next layout.
        var previous = _paragraph;
        _paragraph = null;
        ClearVisualLines();
        _paragraph = previous;
    }

    private void ReleaseParagraph()
    {
        _paragraph?.Runs.Dispose();
        _paragraph = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseParagraph();
        base.OnDetachedFromVisualTree(e);
    }
}

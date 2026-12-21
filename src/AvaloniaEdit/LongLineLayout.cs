using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;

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
            if (!ReferenceEquals(visual.Elements[0].TextRunProperties.ForegroundBrush, area.SelectionForeground))
                return false;
            // A line first built under a full selection may hide a different original brush.
            if ((old.IsEmpty || visual.SelectionUniform) && !visual.RetainSelection)
                visual.RetainSelection = HasSeparateGlyphs(visual);
            return visual.RetainSelection;
        }
        return false;
    }

    private static bool Inside(ISegment range, DocumentLine line) =>
        range == null || range.Offset >= line.Offset && range.EndOffset <= line.EndOffset;

    private static bool HasSeparateGlyphs(VisualLine visual)
    {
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
        // Check the unsplit text before SelectionColorizer can hide its original brush.
        if (_paragraph?.Owner is not { IsDisposed: true, RetainSelection: true }
            && HasSelectionOverlay && IsSingleText(visual)
            && area.Selection is SimpleSelection current && !current.IsEmpty && !current.EnableVirtualSpace
            && Inside(current.SurroundingSegment, visual.FirstDocumentLine)
            && (current.SurroundingSegment.Offset > visual.FirstDocumentLine.Offset
                || current.SurroundingSegment.EndOffset < visual.FirstDocumentLine.EndOffset)
            && ReferenceEquals(visual.Elements[0].TextRunProperties.ForegroundBrush, area.SelectionForeground)
            && visual.FirstDocumentLine.Length is > 4096 and <= 2097152
            && IsSafeUnsplitText(visual))
            visual.SelectionUniform = true;

        // Only transfer an already verified selection when the same runs are rewrapped.
        if (_paragraph?.Owner is not { IsDisposed: true, RetainSelection: true } previous
            || previous.FirstDocumentLine != visual.FirstDocumentLine
            || area.Selection is not SimpleSelection selection || selection.EnableVirtualSpace
            || !Inside(selection.SurroundingSegment, visual.FirstDocumentLine)
            || !IsSingleText(visual)
            || !ReferenceEquals(visual.Elements[0].TextRunProperties.ForegroundBrush, area.SelectionForeground)
            || !_paragraph.Matches(visual.Elements[0].TextRunProperties))
            return false;
        visual.RetainSelection = true;
        return true;
    }

    private static bool IsSafeUnsplitText(VisualLine visual)
    {
        var line = visual.FirstDocumentLine;
        var text = visual.Document.GetText(line.Offset, line.Length);
        return text.AsSpan().IndexOfAnyExceptInRange(' ', '~') < 0
            && HasUnsplitGlyphs(text.AsMemory(), visual.Elements[0].TextRunProperties);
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

    private TextRunCache PrepareParagraph(VisualLineTextSource source)
    {
        var visual = source.VisualLine;
        var line = visual.FirstDocumentLine;
        if (line.Length <= 4096 || !IsSingleText(visual) && !SelectionOnlySplit(visual)) return null;

        // GetText also supplies the formatter. Splitting a joined script can change its glyphs.
        var text = source.GetText(line.Offset, line.Length);
        visual.PlainAscii = text.Text.AsSpan(text.Offset, text.Count).IndexOfAnyExceptInRange(' ', '~') < 0;
        if (!visual.PlainAscii || !IsSingleText(visual) && !visual.RetainSelection
            || _canHorizontallyScroll || line.Length > 2 * 1024 * 1024
            || VisualRoot == null || _paragraph != null && _paragraph.Owner.FirstDocumentLine != line)
            return null;

        var style = visual.Elements[0].TextRunProperties;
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

    private static bool SelectionOnlySplit(VisualLine visual)
    {
        if (!visual.SelectionUniform || visual.LastDocumentLine != visual.FirstDocumentLine
            || visual.Elements.Count < 2) return false;
        var style = visual.Elements[0].TextRunProperties;
        var end = 0;
        foreach (var element in visual.Elements)
        {
            var other = element.TextRunProperties;
            if (element.GetType() != typeof(VisualLineText) || element.VisualColumn != end
                || element.DocumentLength != element.VisualLength
                || !Equals(style.Typeface, other.Typeface)
                || !SameBrush(style.ForegroundBrush, other.ForegroundBrush)
                || !Equals(style.BackgroundBrush, other.BackgroundBrush)
                || !Equals(style.TextDecorations, other.TextDecorations)
                || !Equals(style.CultureInfo, other.CultureInfo)
                || style.FontRenderingEmSize != other.FontRenderingEmSize
                || style.BaselineAlignment != other.BaselineAlignment)
                return false;
            end += element.VisualLength;
        }
        return end == visual.FirstDocumentLine.Length;
    }

    private static bool SameBrush(IBrush first, IBrush second) =>
        ReferenceEquals(first, second) || first is ISolidColorBrush a && second is ISolidColorBrush b
        && a.Color == b.Color && a.Opacity == b.Opacity;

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

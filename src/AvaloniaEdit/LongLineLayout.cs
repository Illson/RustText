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
    internal bool SyntaxColorsOnWrap { get; set; }
    internal bool PreserveSelectionColorsOnWrap => HasSelectionOverlay && SyntaxColorsOnWrap && !_canHorizontallyScroll;

    internal bool KeepSelectionLayout(TextArea area, Selection next)
    {
        var old = area.Selection;
        if (!HasSelectionOverlay || !VisualLinesValid || !IsMeasureValid
            || old.EnableVirtualSpace || next.EnableVirtualSpace
            || old != area.EmptySelection && old is not SimpleSelection
            || next != area.EmptySelection && next is not SimpleSelection)
            return false;

        // Recoloring syntax runs changes wrap points; the overlay paints their background instead.
        // Ligatures must still take the splitting path, so check the actual shaped glyphs.
        if (PreserveSelectionColorsOnWrap)
        {
            foreach (var visual in VisualLines)
            {
                if (visual.Elements.Count == 0) continue;
                var separate = visual.RetainSelection || HasSeparateGlyphs(visual);
                CacheGlyphs(visual, separate);
                if (!separate) return false;
                visual.RetainSelection = true;
            }
            return true;
        }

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

    internal bool PreserveSelectionColorsOnWrapFor(VisualLine visual) =>
        PreserveSelectionColorsOnWrap && IsSingleText(visual) && UnsplitLine(visual);

    private bool _glyphCacheValid;
    private TextDocument _glyphCacheDocument;
    private object _glyphCacheVersion;
    private int _glyphCacheOffset;
    private int _glyphCacheLength;
    private Typeface _glyphCacheFace;
    private double _glyphCacheSize;
    private bool _glyphCacheResult;

    private bool UnsplitLine(VisualLine visual)
    {
        var line = visual.FirstDocumentLine;
        var style = visual.Elements[0].TextRunProperties;
        if (_glyphCacheValid && ReferenceEquals(_glyphCacheDocument, visual.Document)
            && ReferenceEquals(_glyphCacheVersion, visual.Document.Version)
            && _glyphCacheOffset == line.Offset && _glyphCacheLength == line.Length
            && _glyphCacheFace == style.Typeface && _glyphCacheSize == style.FontRenderingEmSize)
            return _glyphCacheResult;
        var result = HasUnsplitGlyphs(visual.Document.GetTextAsMemory(line.Offset, line.Length), style);
        CacheGlyphs(visual, result);
        return result;
    }

    private void CacheGlyphs(VisualLine visual, bool result)
    {
        var line = visual.FirstDocumentLine;
        var style = visual.Elements[0].TextRunProperties;
        _glyphCacheValid = true;
        _glyphCacheDocument = visual.Document;
        _glyphCacheVersion = visual.Document.Version;
        _glyphCacheOffset = line.Offset;
        _glyphCacheLength = line.Length;
        _glyphCacheFace = style.Typeface;
        _glyphCacheSize = style.FontRenderingEmSize;
        _glyphCacheResult = result;
    }

    internal bool KeepSelectionOnRewrap(TextArea area, VisualLine visual)
    {
        var line = visual.FirstDocumentLine;
        if (!HasSelectionOverlay || line.Length is <= 4096 or > 2097152 || !IsSingleText(visual)
            || area.Selection is not SimpleSelection selection || selection.IsEmpty || selection.EnableVirtualSpace
            || !Inside(selection.SurroundingSegment, line))
            return false;
        var style = visual.Elements[0].TextRunProperties;
        if (!ReferenceEquals(style.ForegroundBrush, area.SelectionForeground)) return false;

        // Splitting identical runs can change wrap points and freeze a copy of the selection brush.
        visual.RetainSelection = (_paragraph?.Owner is { IsDisposed: true, RetainSelection: true } previous
            && previous.FirstDocumentLine == line && _paragraph.Matches(style))
            || IsSafeUnsplitText(visual);
        return visual.RetainSelection;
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
        if (line.Length <= 4096 || !IsSingleText(visual)) return null;

        // GetText also supplies the formatter. Splitting a joined script can change its glyphs.
        var text = source.GetText(line.Offset, line.Length);
        visual.PlainAscii = text.Text.AsSpan(text.Offset, text.Count).IndexOfAnyExceptInRange(' ', '~') < 0;
        if (!visual.PlainAscii || _canHorizontallyScroll || line.Length > 2 * 1024 * 1024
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

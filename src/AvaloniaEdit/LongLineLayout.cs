using System;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Media.TextFormatting.Unicode;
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
            if (area.SelectionForeground == null) return true;
            if (Options.ShowEndOfLine) return false;
            var oldRange = old.SurroundingSegment;
            var nextRange = next.SurroundingSegment;
            // Caret navigation can build a line before scrolling it into view.
            foreach (var visual in _allVisualLines)
            {
                if (visual.Elements.Count == 0) continue;
                var line = visual.FirstDocumentLine;
                var singleLine = line == visual.LastDocumentLine;
                // A partial selection may have recolored the line and split its ligatures.
                if (!visual.RetainSelection && !visual.KeptLongSelectionColors
                    && Intersects(oldRange, visual) && !(singleLine && CoversLine(oldRange, line)))
                    return false;
                if (!Intersects(nextRange, visual)
                    || singleLine && CoversLine(nextRange, line))
                    continue;
                if (!visual.RetainSelection && !HasSeparateGlyphs(visual, remember: singleLine && line.Length > 4096))
                    return false;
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
        range == null || range.Offset >= line.Offset && range.EndOffset <= line.Offset + line.TotalLength;

    private static bool CoversLine(ISegment range, DocumentLine line) =>
        range.Offset <= line.Offset && range.EndOffset >= line.EndOffset;

    private static bool Intersects(ISegment range, VisualLine visual) =>
        range != null && range.Length > 0 && range.Offset < visual.LastDocumentLine.EndOffset
        && range.EndOffset > visual.FirstDocumentLine.Offset;

    private bool HasSeparateGlyphs(VisualLine visual, bool remember = false)
    {
        if (visual.TextLines.Count > 0 && visual.TextLines[0] is AsciiLine) return true;
        // A ligature can span one cluster or replace glyphs in separate cells.
        var leftToRight = true;
        Span<ushort> ascii = stackalloc ushort[visual.VisualLength >= 128 ? 128 : 0];
        GlyphTypeface asciiFace = null;
        foreach (var row in visual.TextLines)
        {
            var runs = row.TextRuns;
            for (var index = 0; index < runs.Count; index++)
            {
                var run = runs[index];
                if (run is TextEndOfLine) continue;
                if (run is not ShapedTextRun shaped) return false;
                var glyphs = shaped.ShapedBuffer;
                leftToRight &= glyphs.BidiLevel == 0;
                var face = glyphs.GlyphTypeface;
                if (!ascii.IsEmpty && face != asciiFace)
                {
                    var map = face.CharacterToGlyphMap;
                    for (var c = 0; c < ascii.Length; c++) ascii[c] = map[c];
                    asciiFace = face;
                }
                if (!HasSeparateGlyphs(shaped.Text.Span, glyphs, ascii))
                    return false;
            }
        }
        // shortcut: mixed-direction runs use normal relayout; prove safe reuse across font changes first.
        if (!leftToRight) return false;
        if (remember) RememberLongSelectionProof(visual, leftToRight);
        return true;
    }

    internal bool PreserveSelectionColorsOnWrapFor(TextArea area, VisualLine visual)
    {
        if (!PreserveSelectionColorsOnWrap || Options.ShowEndOfLine
            || area.Selection is not SimpleSelection selection || selection.EnableVirtualSpace
            || visual.FirstDocumentLine != visual.LastDocumentLine)
            return false;

        var line = visual.FirstDocumentLine;
        var range = selection.SurroundingSegment;
        if (!Intersects(range, visual)) return false;
        // Full coverage does not split glyphs or prove that partial selections can reuse the layout.
        if (CoversLine(range, line)) return true;
        if (line.Length > 4096 && HasLongSelectionProof(visual))
        {
            visual.RetainSelection = true;
            return true;
        }
        var resizing = line.Length > 4096
            && (_lastSelectionProof?.Matches(visual, resizing: true) == true
                || _previousSelectionProof?.Matches(visual, resizing: true) == true);
        var reusable = true;
        var checkedLongBoundary = false;
        foreach (var element in visual.Elements)
        {
            if (element is not VisualLineText) return false;
            var start = line.Offset + element.RelativeTextOffset;
            if (element.DocumentLength > 4096)
            {
                var kind = element.GetType();
                if ((kind != typeof(VisualLineText) && kind != typeof(VisualLineLinkText))
                    || !IsSafeLongBoundary(visual.Document, element, start, range.Offset - start, resizing)
                    || !IsSafeLongBoundary(visual.Document, element, start, range.EndOffset - start, resizing))
                    return false;
                checkedLongBoundary = true;
                reusable = false;
                continue;
            }
            var text = visual.Document.GetTextAsMemory(start, element.DocumentLength);
            using var glyphs = Shape(text, element.TextRunProperties);
            if (HasSeparateGlyphs(text.Span, glyphs)) continue;
            if (!IsSafeBoundary(text.Span, glyphs, range.Offset - start)
                || !IsSafeBoundary(text.Span, glyphs, range.EndOffset - start))
                return false;
            // This range leaves the element intact; a later selection might split a ligature in it.
            reusable = false;
        }
        visual.RetainSelection = reusable;
        visual.KeptLongSelectionColors = checkedLongBoundary;
        return true;
    }

    private static bool IsSafeLongBoundary(TextDocument document, VisualLineElement element, int start, int offset, bool resizing)
    {
        if (offset <= 0 || offset >= element.DocumentLength) return true;
        var style = element.TextRunProperties;
        var face = style.Typeface.GlyphTypeface;
        if (!HasBoundedSelectionContext(face) || style.FontFeatures is { Count: > 0 }) return false;

        // A clipped probe is only for these faces and simple LTR text. Monocraft
        // has ligatures up to 32 characters, even though its cells are fixed-width.
        var context = face.FamilyName == "Monocraft" ? 32 : 16;
        var from = Math.Max(0, offset - context);
        var text = document.GetTextAsMemory(start + from, offset - from + Math.Min(context, element.DocumentLength - offset));
        var map = face.CharacterToGlyphMap;
        var boundary = offset - from;
        // The old layout proved separate LTR glyphs, including fallback runs.
        // Recheck the two boundary glyphs in the base face at the new size.
        if (resizing && (map[text.Span[boundary - 1]] == 0 || map[text.Span[boundary]] == 0)) return false;
        foreach (var c in text.Span)
            if (resizing ? !IsResizeProbeCharacter(c) : !IsSimpleSelectionCharacter(c) || map[c] == 0)
                return false;

        using var glyphs = Shape(text, style, face);
        return IsSafeBoundary(text.Span, glyphs, boundary, asciiOnly: false);
    }

    private static bool IsResizeProbeCharacter(char c) =>
        c is >= ' ' and <= '~' || char.GetUnicodeCategory(c) is not
            (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    private static bool IsSimpleSelectionCharacter(char c) =>
        c is >= ' ' and <= '~'
        || char.IsLetter(c) && new Codepoint(c).Script is Script.Latin or Script.Greek or Script.Cyrillic;

    private static bool HasBoundedSelectionContext(GlyphTypeface face) =>
        face.FamilyName is "Cascadia Mono" or "Consolas" or "Lucida Console" or "JetBrains Mono" or "Monocraft";

    private readonly record struct SelectionRun(Type Kind, int Length, Typeface Typeface, double FontSize, CultureInfo Culture)
    {
        public static SelectionRun From(VisualLineElement element)
        {
            var style = element.TextRunProperties;
            return new SelectionRun(element.GetType(), element.DocumentLength, style.Typeface,
                style.FontRenderingEmSize, style.CultureInfo);
        }
    }

    private sealed record LongSelectionProof(WeakReference<ITextSourceVersion> Version, int Offset, SelectionRun[] Runs, bool LeftToRight)
    {
        public bool IsFor(VisualLine visual) =>
            Offset == visual.FirstDocumentLine.Offset
            && Version.TryGetTarget(out var version) && version == visual.Document.Version;

        public bool Matches(VisualLine visual, bool resizing = false)
        {
            if (resizing && !LeftToRight || Runs.Length != visual.Elements.Count || !IsFor(visual))
                return false;
            for (var i = 0; i < Runs.Length; i++)
            {
                var element = visual.Elements[i];
                var previous = Runs[i];
                var current = SelectionRun.From(element);
                if (resizing) previous = previous with { FontSize = current.FontSize };
                if (element.TextRunProperties.FontFeatures is { Count: > 0 } || previous != current)
                    return false;
            }
            return true;
        }
    }

    // At most two document lines can be partially selected. A redraw can change
    // brushes without changing their glyphs; don't hold onto text or edit history.
    private LongSelectionProof _lastSelectionProof, _previousSelectionProof;

    private bool HasLongSelectionProof(VisualLine visual) =>
        _lastSelectionProof?.Matches(visual) == true || _previousSelectionProof?.Matches(visual) == true;

    private void RememberLongSelectionProof(VisualLine visual, bool leftToRight)
    {
        if (_lastSelectionProof?.Matches(visual) == true) return;
        var proof = _previousSelectionProof;
        if (proof?.Matches(visual) != true)
        {
            var hasLongRun = false;
            foreach (var element in visual.Elements)
            {
                var kind = element.GetType();
                if ((kind != typeof(VisualLineText) && kind != typeof(VisualLineLinkText))
                    || element.TextRunProperties.FontFeatures is { Count: > 0 })
                    return;
                hasLongRun |= element.DocumentLength > 4096;
            }
            if (!hasLongRun) return;
            var runs = new SelectionRun[visual.Elements.Count];
            for (var i = 0; i < runs.Length; i++) runs[i] = SelectionRun.From(visual.Elements[i]);
            proof = new LongSelectionProof(new WeakReference<ITextSourceVersion>(visual.Document.Version),
                visual.FirstDocumentLine.Offset, runs, leftToRight);
        }
        _previousSelectionProof = _lastSelectionProof;
        _lastSelectionProof = proof;
    }

    private static bool IsSafeBoundary(ReadOnlySpan<char> text, ShapedBuffer glyphs, int offset, bool asciiOnly = true)
    {
        if (offset <= 0 || offset >= text.Length) return true;
        if (glyphs.Length < 2 || asciiOnly && (!char.IsAscii(text[offset - 1]) || !char.IsAscii(text[offset])))
            return false;
        var cluster = glyphs[0].GlyphCluster + offset;
        var map = glyphs.GlyphTypeface.CharacterToGlyphMap;
        for (var i = 1; i < glyphs.Length; i++)
            if (glyphs[i].GlyphCluster == cluster)
                return glyphs[i - 1].GlyphCluster == cluster - 1
                    && glyphs[i - 1].GlyphIndex == map[text[offset - 1]] && glyphs[i].GlyphIndex == map[text[offset]];
        return false;
    }

    internal bool KeepSelectionOnRewrap(TextArea area, VisualLine visual)
    {
        var line = visual.FirstDocumentLine;
        if (!HasSelectionOverlay || line.Length <= 4096 || !IsSingleText(visual)
            || area.Selection is not SimpleSelection selection || selection.IsEmpty || selection.EnableVirtualSpace
            || !Inside(selection.SurroundingSegment, line))
            return false;
        if (PreserveSelectionColorsOnWrap && CoversLine(selection.SurroundingSegment, line)) return true;
        var style = visual.Elements[0].TextRunProperties;
        // The wrapped path already tried the old proof and bounded checks for this line.
        // If neither applied, leave it to the selection formatter without a full probe.
        if (PreserveSelectionColorsOnWrap
            && (_lastSelectionProof?.IsFor(visual) == true || _previousSelectionProof?.IsFor(visual) == true
                || HasBoundedSelectionContext(style.Typeface.GlyphTypeface)))
            return false;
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
        using var glyphs = Shape(text, style);
        return HasSeparateGlyphs(text.Span, glyphs);
    }

    private static ShapedBuffer Shape(ReadOnlyMemory<char> text, TextRunProperties style, GlyphTypeface face = null) =>
        TextShaper.Current.ShapeText(text,
            new TextShaperOptions(face ?? style.Typeface.GlyphTypeface, style.FontRenderingEmSize, culture: style.CultureInfo));

    private static bool HasSeparateGlyphs(ReadOnlySpan<char> text, ShapedBuffer glyphs, ReadOnlySpan<ushort> ascii = default)
    {
        if (glyphs.Length == 0) return text.IsEmpty;
        if (glyphs.Length != text.Length) return false;
        var first = glyphs[0].GlyphCluster;
        var map = glyphs.GlyphTypeface.CharacterToGlyphMap;
        for (var i = 0; i < glyphs.Length; i++)
        {
            var glyph = glyphs[i];
            var c = text[i];
            if (glyph.GlyphCluster != first + i || glyph.GlyphIndex != (c < ascii.Length ? ascii[c] : map[c]))
                return false;
        }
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

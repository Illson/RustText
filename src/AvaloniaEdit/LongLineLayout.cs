using System;
using Avalonia;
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
            if (old.IsEmpty) visual.RetainSelection = true;
            return visual.RetainSelection;
        }
        return false;

        static bool Inside(ISegment range, DocumentLine line) =>
            range == null || range.Offset >= line.Offset && range.EndOffset <= line.EndOffset;
    }

    private sealed record Paragraph(VisualLine Owner, ITextSourceVersion Version,
        TextRunProperties Style, TextRunCache Runs);

    private Paragraph _paragraph;

    private TextRunCache PrepareParagraph(VisualLineTextSource source)
    {
        var visual = source.VisualLine;
        var line = visual.FirstDocumentLine;
        if (line.Length <= 4096 || visual.LastDocumentLine != line || Options.ShowEndOfLine
            || visual.Elements.Count != 1 || visual.Elements[0].GetType() != typeof(VisualLineText))
            return null;

        // GetText also supplies the formatter. Splitting a joined script can change its glyphs.
        var text = source.GetText(line.Offset, line.Length);
        visual.PlainAscii = text.Text.AsSpan(text.Offset, text.Count).IndexOfAnyExceptInRange(' ', '~') < 0;
        if (!visual.PlainAscii || _canHorizontallyScroll || line.Length > 2 * 1024 * 1024
            || VisualRoot == null || _paragraph != null && _paragraph.Owner.FirstDocumentLine != line)
            return null;

        var style = visual.Elements[0].TextRunProperties;
        if (_paragraph != null && (_paragraph.Version != Document.Version
            || !_paragraph.Style.Equals(style) || _paragraph.Style.BaselineAlignment != style.BaselineAlignment))
            ReleaseParagraph();
        _paragraph = new Paragraph(visual, Document.Version, style, _paragraph?.Runs ?? new TextRunCache());
        return _paragraph.Runs;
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

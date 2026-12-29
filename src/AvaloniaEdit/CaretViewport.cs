using System;
using Avalonia;
using AvaloniaEdit.Editing;

namespace AvaloniaEdit.Rendering;

public partial class TextView
{
    internal void PrepareCaretViewport(TextArea area)
    {
        if (_canHorizontallyScroll || _inMeasure || _scrollViewport.Height <= 0) return;

        // A wider line-number margin can change both the caret's own wrap
        // and the height of every row above it. Settle it before measuring either.
        for (var i = 0; i < area.LeftMargins.Count; i++)
        {
            if (area.LeftMargins[i] is not LineNumberMargin { IsMeasureValid: false, IsVisible: true }) continue;
            UpdateLayout();
            break;
        }
    }

    internal Rect MeasureCaretViewport(int lineNumber, Rect caret)
    {
        if (_canHorizontallyScroll || _scrollViewport.Height <= 0 || !double.IsFinite(_scrollViewport.Height))
            return caret;

        // CalculateCaretRectangle has already measured the target line. Its top
        // still depends on provisional heights above it, especially after paste.
        var target = GetVisualLine(lineNumber);
        if (target == null || (VisualLinesValid && _visibleVisualLines.Contains(target))) return caret;

        var oldTop = target.VisualTop;
        var remaining = _scrollViewport.Height - (caret.Bottom - oldTop);
        var line = target;
        // Walk backwards only through the part of the destination viewport
        // above the caret. Normal layout reuses these lines; no deferred scroll
        // can override a subsequent user action.
        while (remaining > 0 && line.VisualTop > _scrollOffset.Y)
        {
            var previous = line.FirstDocumentLine.PreviousLine;
            if (previous == null) break;
            if (_heightTree.GetIsCollapsed(previous.LineNumber))
                previous = _heightTree.GetLineByVisualPosition(Math.Max(0, line.VisualTop - 0.5));
            if (previous.LineNumber >= line.FirstDocumentLine.LineNumber) break;
            line = GetOrConstructVisualLine(previous);
            remaining -= line.Height;
        }
        return caret.WithY(caret.Y + (target.VisualTop - oldTop));
    }
}

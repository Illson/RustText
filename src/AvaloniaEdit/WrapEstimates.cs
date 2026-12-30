using System;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace AvaloniaEdit.Rendering;

public partial class TextView
{
    internal int WrapEstimateLineLimit { get; set; }
    private (Typeface Face, double Size) _measuredFont;
    private (int Columns, double LineHeight) _wrapEstimate;
    private (int Start, int End)? _wrapEdit;
    private DocumentLine[] _previousWrapLines;

    private void ResetWrapEstimates()
    {
        _wrapEstimate = default;
        _wrapEdit = null;
        _previousWrapLines = null;
    }

    private void InvalidateWrapEstimates(DocumentChangeEventArgs edit)
    {
        if (WrapEstimateLineLimit == 0 || _canHorizontallyScroll) return;
        var spare = WrapEstimateLineLimit - _document.LineCount;
        if (_wrapEstimate.Columns == 0)
        {
            // An off-screen deletion can bring a large document back under the limit.
            if (spare < 0 && edit.RemovalLength >= -spare) InvalidateMeasure();
            return;
        }
        // A paste may push a small document over the limit. Keep only the old
        // lines so we can clear their heights without walking the enlarged file.
        if (_previousWrapLines == null && spare >= 0 && edit.InsertionLength > spare &&
            (edit.InsertionLength > 1 || edit.InsertedText.GetCharAt(0) is '\r' or '\n' ||
             edit.Offset > 0 && _document.GetCharAt(edit.Offset - 1) == '\r'))
        {
            _previousWrapLines = new DocumentLine[_document.LineCount];
            _document.Lines.CopyTo(_previousWrapLines, 0);
        }

        var start = edit.Offset;
        var end = start + edit.InsertionLength;
        if (_wrapEdit is { } pending)
        {
            start = Math.Min(start, pending.Start);
            end = Math.Max(end, edit.GetNewOffset(pending.End));
        }
        _wrapEdit = (start, end);
        InvalidateMeasure();
    }

    // Until a line is visible, HeightTree assumes that it occupies exactly one row.
    // Seed the same tree used by scrolling, search and the minimap without constructing
    // VisualLines for the rest of the file. BuildVisualLine replaces each estimate.
    private void EstimateWrappedHeights(double width)
    {
        if (WrapEstimateLineLimit == 0 || width <= 0) return;
        // A settings change can leave inherited font metrics from the previous
        // layout. Compare with the font actually measured, not the last estimate.
        if (_defaultTextMetricsValid && (_measuredFont.Size != FontSize || !_measuredFont.Face.Equals(this.CreateTypeface())))
        {
            RecreateCachedElements();
            InvalidateDefaultTextMetrics();
            ClearVisualLines();
        }
        var height = DefaultLineHeight;
        var overLimit = _document.LineCount > WrapEstimateLineLimit;
        var columns = _canHorizontallyScroll || overLimit ? 0 : Math.Max(1, (int)(width / WideSpaceWidth));
        var reflow = _wrapEstimate != (columns, height);
        var edit = _wrapEdit;
        _wrapEdit = null;
        if ((!reflow && edit == null) || (columns == 0 && _wrapEstimate.Columns == 0)) return;

        // The same pixel offset can point thousands of lines away after a reflow.
        // Keep the first visible line and its clipped top, not the old absolute Y.
        var anchor = _scrollOffset.Y > 0 ? _heightTree.GetLineByVisualPosition(_scrollOffset.Y) : null;
        var clipped = anchor == null ? 0 : _scrollOffset.Y - _heightTree.GetVisualPosition(anchor);
        if (overLimit)
        {
            if (_previousWrapLines != null)
                foreach (var old in _previousWrapLines)
                    if (!old.IsDeleted && _heightTree.GetHeight(old) != height && GetVisualLine(old.LineNumber) == null)
                        _heightTree.SetHeight(old, height);
            ResetWrapEstimates();
        }
        else
        {
            _previousWrapLines = null;
            _wrapEstimate = (columns, height);
            var first = reflow ? 0 : edit.Value.Start;
            var end = reflow ? _document.TextLength : edit.Value.End;
            for (var line = _document.GetLineByOffset(first); line != null && line.Offset <= end; line = line.NextLine)
            {
                var rows = columns == 0 || line.Length == 0 ? 1 : 1 + (line.Length - 1) / columns;
                if (_heightTree.GetHeight(line) != rows * height && GetVisualLine(line.LineNumber) == null)
                    _heightTree.SetHeight(line, rows * height);
            }
        }
        if (anchor != null)
        {
            // A split can invalidate the first visible line even when its prefix
            // still spans several screens. Never clip to a provisional height.
            var anchorHeight = _heightTree.GetHeight(anchor);
            if (clipped >= anchorHeight)
                anchorHeight = GetOrConstructVisualLine(anchor).Height;
            var top = _heightTree.GetVisualPosition(anchor);
            var inside = Math.Clamp(clipped, 0, Math.Max(0, anchorHeight - 1));
            var offset = new Vector(_scrollOffset.X, top + inside);
            // Publish a smaller offset before shrinking the extent. Otherwise the
            // viewer clamps its old offset to the new end and writes it back.
            if (offset.Y < _scrollOffset.Y) SetScrollData(_scrollViewport, _scrollExtent, offset);
            else SetScrollOffset(offset);
        }
    }
}

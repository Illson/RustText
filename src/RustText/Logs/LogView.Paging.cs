using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using RustText.Demo.Editor;

namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    private LogPage? _draggedPage;
    private readonly SelectionAutoScroll _logSelection;
    private readonly SelectionAutoScroll _filteredSelection;

    private readonly record struct TextScrollAnchor(int First, int Last, double Offset, double ViewportY, double Step)
    {
        public TextScrollAnchor IncludeSelection(int start, int end) =>
            this with { First = Math.Min(First, Math.Min(start, end)), Last = Math.Max(Last, Math.Max(start, end)) };
    }
    private readonly record struct ScrollOverlap(int Index, int Start, int End);
    private sealed record ScrollAnchor(LogPage Page, bool Forward, TextScrollAnchor Text, ScrollOverlap Keep,
        Func<bool>? DragStillAtEdge = null);
    private readonly record struct ScrollSelection(int Caret, int Start, int End,
        (TextViewPosition Start, TextViewPosition End)? Rectangle = null)
    {
        public void Restore(TextBox text)
        {
            text.CaretIndex = Caret;
            text.SelectionStart = Start;
            text.SelectionEnd = End;
        }

        public void Restore(TextEditor editor)
        {
            var area = editor.TextArea;
            area.Selection = Rectangle is { } rectangle
                ? new RectangleSelection(area, rectangle.Start with { Location = editor.Document.GetLocation(Start) },
                    rectangle.End with { Location = editor.Document.GetLocation(End) })
                : Selection.Create(area, Start, End);
            editor.CaretOffset = Caret;
        }
    }

    private void StopFollowingOnSelection(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Mouse
            && e.GetCurrentPoint(null).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
            StopFollowingEnd();
    }

    private bool IsDraggingSelection(TextBox text) =>
        (ReferenceEquals(text, _logText) ? _logSelection : _filteredSelection).IsDragging;

    private void ContinueSelectionScroll(bool forward, Func<bool> dragStillAtEdge)
    {
        if (PageAtScrollBoundary(forward) is not { } page || GetScrollAnchor(page, forward, 1) is not { } anchor) return;
        _ = LoadPageAsync(page.StartOffset, saveHistory: false, scrollAnchor: anchor with { DragStillAtEdge = dragStillAtEdge });
    }

    private bool TryKeepScrollSelection(TextBox text, ScrollOverlap keep, int shift, out ScrollSelection? selection,
        bool limitReached = false)
    {
        selection = null;
        var dragging = IsDraggingSelection(text);
        var start = text.SelectionStart;
        var end = text.SelectionEnd;
        limitReached &= dragging;
        if (start == end && !dragging) return true;
        if (!limitReached && Math.Min(start, end) >= keep.Start && Math.Max(start, end) <= keep.End)
        {
            selection = new(Math.Clamp(text.CaretIndex, keep.Start, keep.End) + shift, start + shift, end + shift);
            return true;
        }
        if (dragging)
        {
            SetStatus(Ui.Text("Выделение не помещается в загруженный блок. Скопируйте его, прежде чем продолжить прокрутку."));
            return false;
        }
        selection = new(0, 0, 0);
        return true;
    }

    private void OnLogPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || e.KeyModifiers != KeyModifiers.None || Math.Abs(e.Delta.Y) < Math.Abs(e.Delta.X)) return;
        if (_levelFilterViewport?.IsVisible == true)
        {
            if (e.Source is Visual source && (ReferenceEquals(_filteredLogText, source) || _filteredLogText.IsVisualAncestorOf(source)))
            {
                var loading = TryContinueFilteredScroll(e.Delta.Y);
                _filteredSelection.TrackWheel(e, loading);
                if (loading) e.Handled = true;
            }
            return;
        }
        if (!IsLogTextSource(e.Source as Visual)) return;

        StopFollowingEnd();
        var forward = e.Delta.Y < 0;
        if (PageAtScrollBoundary(forward, lookAhead: !_logSelection.IsDragging) is { } page)
        {
            // Inside the page, the wheel can still move the old viewport if the read fails.
            var atEdge = PageAtScrollBoundary(forward) is not null;
            e.Handled = atEdge;
            _logSelection.TrackWheel(e, loading: atEdge);
            _ = ContinueScrollingAsync(page, forward, atEdge ? Math.Abs(e.Delta.Y) : 0);
        }
        else _logSelection.TrackWheel(e, loading: false);
    }

    private void OnLogScrollbarScrolled(object? sender, ScrollEventArgs e)
    {
        if (e.ScrollEventType != ScrollEventType.EndScroll) StopFollowingEnd();
        if (_closed || _busy || PageNavigationBlocked || _page is not { } page) return;
        if (e.ScrollEventType == ScrollEventType.ThumbTrack)
        {
            _draggedPage = page;
            return;
        }
        var endedDrag = e.ScrollEventType == ScrollEventType.EndScroll;
        if (endedDrag && !ReferenceEquals(_draggedPage, page)) return;
        _draggedPage = null;
        var forward = e.ScrollEventType is ScrollEventType.SmallIncrement or ScrollEventType.LargeIncrement;
        var backward = e.ScrollEventType is ScrollEventType.SmallDecrement or ScrollEventType.LargeDecrement;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_page, page) || _logScrollViewer is not { } scroll) return;
            var towardEnd = endedDrag ? scroll.Offset.Y >= scroll.ScrollBarMaximum.Y / 2 : forward;
            if ((forward || backward || endedDrag) && PageAtScrollBoundary(towardEnd, lookAhead: true) is not null)
                _ = ContinueScrollingAsync(page, towardEnd, steps: 0);
        }, DispatcherPriority.Background);
    }

    private LogPage? PageAtScrollBoundary(bool forward, bool lookAhead = false)
    {
        if (_closed || _busy || PageNavigationBlocked || _page is not { } page || _logScrollViewer is not { } scroll)
            return null;
        if (_pageEdit is not null && _pageSelection?.IsDragging == true) return null;

        var margin = lookAhead ? Math.Max(1, scroll.Viewport.Height / 2) : 1;
        var canContinue = forward ? page.HasMore && scroll.ScrollBarMaximum.Y - scroll.Offset.Y <= margin
            : page.StartOffset > Math.Max(_hiddenOffset, _reader.PreambleLength) && scroll.Offset.Y <= margin;
        return canContinue ? page : null;
    }

    private bool IsLogTextSource(Visual? visual)
    {
        for (; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, _logText) || ReferenceEquals(visual, _pageEditor)) return true;
        }
        return false;
    }

    private async Task ContinueScrollingAsync(LogPage page, bool forward, double steps = 1)
    {
        try
        {
            if (GetScrollAnchor(page, forward, steps) is { } anchor)
                await LoadPageAsync(page.StartOffset, saveHistory: false, scrollAnchor: anchor);
            else if (PageAtScrollBoundary(forward) is not null)
            {
                if (forward) await NavigateAsync(page.NextOffset, saveHistory: false);
                else await NavigatePreviousAsync(scrollToEnd: true, adjacent: true);
            }
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (ObjectDisposedException) when (_closed) { }
        catch (IOException error) { if (!_closed) SetStatus(Ui.Format($"Не удалось продолжить прокрутку. {error.Message}")); }
    }

    private ScrollAnchor? GetScrollAnchor(LogPage page, bool forward, double steps)
    {
        if (page.Rows.Count == 0) return null;
        var editor = VisiblePageEditor;
        var original = _pageEdit?.Original;
        var direction = forward ? steps : -steps;
        var textAnchor = editor is null ? GetTextScrollAnchor(_logText, _logScrollViewer, direction)
            : GetEditorScrollAnchor(editor, _logScrollViewer, direction);
        if (textAnchor is not { } anchor) return null;

        // shortcut: keep an active selection within a bounded window; larger ranges would need file-backed selection.
        var dragging = editor is null && IsDraggingSelection(_logText);
        var retained = anchor;
        if (editor?.TextArea.Selection.SurroundingSegment is { } range)
            retained = anchor.IncludeSelection(range.Offset, range.EndOffset);
        else if (editor is null && (_logText.SelectionStart != _logText.SelectionEnd || dragging))
            retained = anchor.IncludeSelection(_logText.SelectionStart, _logText.SelectionEnd);
        var overlapBytes = dragging ? LogDataReader.MaximumPageBytes - LogDataReader.DefaultPageBytes : 2 * LogDataReader.DefaultPageBytes;
        var overlapRows = dragging ? LogDataReader.MaximumPageSize - LogDataReader.DefaultPageSize : 3 * LogDataReader.DefaultPageSize;
        var keep = FindScrollOverlap(page.Rows, retained, forward, original?.Length ?? _logText.Text?.Length ?? 0,
            row => row.Text.Length, row => row.StartsWithinLine, (i, _) => forward
                ? page.Rows.Count - i <= overlapRows && page.NextOffset - page.Rows[i].StartOffset <= overlapBytes
                : i < overlapRows && page.Rows[i].EndOffset - page.StartOffset <= overlapBytes, original);
        return new(page, forward, anchor, keep);
    }

    internal Action? CaptureZoomAnchor()
    {
        var filtered = _levelFilterViewport?.IsVisible == true;
        if ((filtered ? _filteredLogScrollViewer : _logScrollViewer) is not { Viewport.Height: > 0 } scroll) return null;

        var text = filtered ? _filteredLogText : _logText;
        var anchor = !filtered && FollowEnd ? null : GetTextScrollAnchor(text, scroll, 0);
        var x = scroll.Offset.X;
        if (anchor is null && x == 0) return null;
        var fontSize = text.FontSize;
        return () =>
        {
            var scale = text.FontSize / fontSize;
            var y = anchor is { } row
                ? ResolveScrollAnchor(text, scroll, row with { ViewportY = row.ViewportY * scale }, row.First)
                : scroll.Offset.Y;
            scroll.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(x * scale, y));
        };
    }

    private static TextScrollAnchor? GetTextScrollAnchor(TextBox text, ScrollViewer? scroll, double steps)
    {
        if (scroll is not { Presenter: { } viewport, Viewport.Height: > 0 }
            || text.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is not { } presenter
            || presenter.TranslatePoint(default, viewport) is not { } origin) return null;
        var y = origin.Y;
        var first = -1;
        var last = 0;
        var firstY = 0d;
        foreach (var line in presenter.TextLayout.TextLines)
        {
            if (y >= scroll.Viewport.Height) break;
            if (y + line.Height > 0)
            {
                last = line.FirstTextSourceIndex;
                if (first < 0)
                {
                    first = last;
                    firstY = y;
                }
            }
            y += line.Height;
        }
        return first < 0 ? null : new(first, last, scroll.Offset.Y, firstY,
            Math.Max(1, scroll.SmallChange.Height) * Math.Clamp(steps, -1, 1));
    }

    private static TextScrollAnchor? GetEditorScrollAnchor(TextEditor editor, ScrollViewer? scroll, double steps)
    {
        var view = editor.TextArea.TextView;
        if (scroll is not { Viewport.Height: > 0 }
            || view.GetPositionFloor(new Point(0, view.VerticalOffset)) is not { } first) return null;
        var bottom = view.VerticalOffset + view.Bounds.Height - 1;
        var last = view.GetPositionFloor(new Point(0, bottom));
        var firstIndex = editor.Document.GetOffset(first.Location);
        var lastIndex = last is { } position ? editor.Document.GetOffset(position.Location) : editor.Document.TextLength;
        var y = view.GetVisualPosition(first, VisualYPosition.LineTop).Y - view.VerticalOffset;
        return new(firstIndex, lastIndex, scroll.Offset.Y, y, view.DefaultLineHeight * Math.Clamp(steps, -1, 1));
    }

    private static ScrollOverlap FindScrollOverlap<T>(IReadOnlyList<T> rows, TextScrollAnchor anchor, bool forward,
        int textLength, Func<T, int> length, Func<T, bool> continuation, Func<int, int, bool> fits, string? original = null)
    {
        if (rows.Count == 0) return default;
        var keep = 0;
        var keepText = 0;
        var textIndex = 0;
        for (var i = 1; i < rows.Count; i++)
        {
            var end = textIndex + length(rows[i - 1]);
            textIndex = end + (continuation(rows[i]) ? 0 : ScrollLineEndingLength(original, end));
            if (forward ? textIndex > anchor.First && fits(i - 1, keepText)
                : textIndex > anchor.Last || !fits(i, textIndex + length(rows[i]))) break;
            keep = i;
            keepText = textIndex;
        }
        return forward ? new(keep, keepText, textLength) : new(keep + 1, 0, keepText + length(rows[keep]));
    }

    private static int ScrollLineEndingLength(string? original, int index)
    {
        if (original is null) return Environment.NewLine.Length;
        return original.AsSpan(index).StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1;
    }

    private static (LogPage Page, int OverlapRow) ReadScrolledPage(LogDataReader reader, ScrollAnchor anchor,
        long firstOffset, long endOffset, CancellationToken token)
    {
        var old = anchor.Page;
        var first = anchor.Forward ? anchor.Keep.Index : 0;
        var count = anchor.Forward ? old.Rows.Count - first : anchor.Keep.Index;
        var start = anchor.Forward ? (first == 0 ? old.StartOffset : old.Rows[first].StartOffset)
            : Math.Max(firstOffset, reader.GetPreviousPageOffset(Math.Min(old.StartOffset, endOffset), token));
        var bytes = (int)Math.Clamp(old.Rows[first + count - 1].EndOffset - start
            + (anchor.Forward ? LogDataReader.DefaultPageBytes : 0), 4, LogDataReader.MaximumPageBytes);
        // Read the overlap and the adjacent rows together: a paused file can be rewritten at the same offsets.
        var page = reader.ReadPage(start, Math.Min(count + LogDataReader.DefaultPageSize, LogDataReader.MaximumPageSize),
            Math.Min(bytes, LogDataReader.DefaultFrameBytes), bytes, token, endOffset);
        var i = 0;
        while (i < page.Rows.Count && page.Rows[i].EndOffset <= old.Rows[first].StartOffset) i++;
        if (page.Rows.Count - i < count) return (page, -1);
        for (var index = 0; index < count; index++)
        {
            var previous = old.Rows[first + index];
            var current = page.Rows[i + index];
            if (previous == current) continue;

            // Reading backward can restore the missing prefix of the first row.
            if (index == 0 && previous.StartsWithinLine && current.StartOffset < previous.StartOffset
                && current.EndOffset == previous.EndOffset && current.IsTruncated == previous.IsTruncated
                && current.Text.EndsWith(previous.Text, StringComparison.Ordinal)) continue;

            // A larger read can finish the last row without changing its old prefix.
            if (index != count - 1 || !previous.IsTruncated || current.StartOffset != previous.StartOffset
                || current.EndOffset <= previous.EndOffset || current.StartsWithinLine != previous.StartsWithinLine
                || !current.Text.StartsWith(previous.Text, StringComparison.Ordinal)) return (page, -1);
        }
        return (page, i);
    }

    private static int GetScrolledTextShift(LogPage page, int overlapRow, ScrollAnchor anchor, string? original)
    {
        var prefix = 0;
        for (var i = 1; i <= overlapRow; i++)
        {
            prefix += page.Rows[i - 1].Text.Length;
            if (!page.Rows[i].StartsWithinLine) prefix += ScrollLineEndingLength(original, prefix);
        }
        var oldFirst = anchor.Page.Rows[anchor.Forward ? anchor.Keep.Index : 0];
        if (page.Rows[overlapRow].StartOffset < oldFirst.StartOffset)
            prefix += page.Rows[overlapRow].Text.Length - oldFirst.Text.Length;
        return prefix - anchor.Keep.Start;
    }

    private static ScrollSelection? GetEditorScrollSelection(TextEditor editor, ScrollOverlap keep, int shift)
    {
        var selection = editor.TextArea.Selection;
        var range = selection.SurroundingSegment;
        var caret = editor.CaretOffset;
        if (caret < keep.Start || caret > keep.End
            || range is not null && (range.Offset < keep.Start || range.EndOffset > keep.End)) return null;
        if (selection.IsEmpty) return new(caret + shift, caret + shift, caret + shift);
        var start = selection.StartPosition;
        var end = selection.EndPosition;
        return new(caret + shift, editor.Document.GetOffset(start.Location) + shift, editor.Document.GetOffset(end.Location) + shift,
            selection is RectangleSelection ? (start, end) : null);
    }

    private static double ResolveEditorScrollAnchor(TextEditor editor, ScrollViewer scroll, ScrollAnchor anchor, int textIndex)
    {
        if (textIndex < 0) return anchor.Forward ? 0 : scroll.ScrollBarMaximum.Y;
        var view = editor.TextArea.TextView;
        var document = editor.Document;
        var position = new TextViewPosition(document.GetLocation(textIndex));
        double TargetY() => view.GetVisualPosition(position, VisualYPosition.LineTop).Y - anchor.Text.ViewportY + anchor.Text.Step;
        var y = TargetY();
        if (!editor.WordWrap || y <= scroll.ScrollBarMaximum.Y) return y;

        // The new extent estimates unmeasured lines as one row. Measure the retained viewport before clamping to it.
        var last = textIndex + anchor.Text.Last - anchor.Text.First;
        for (var line = document.GetLineByOffset(textIndex); line is not null && line.Offset <= last; line = line.NextLine)
            view.GetOrConstructVisualLine(line);
        view.InvalidateMeasure();
        editor.UpdateLayout();
        return TargetY();
    }

    private static double ResolveScrollAnchor(TextBox text, ScrollViewer scroll, TextScrollAnchor anchor, int textIndex)
    {
        if (textIndex < 0) return scroll.ScrollBarMaximum.Y;
        if (scroll.Presenter is not { } viewport
            || text.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is not { } presenter
            || presenter.TranslatePoint(default, viewport) is not { } origin) return scroll.Offset.Y;
        var y = presenter.TextLayout.HitTestTextPosition(textIndex).Y;
        return scroll.Offset.Y + origin.Y + y - anchor.ViewportY + anchor.Step;
    }
}

using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.VisualTree;
using RustText.Demo.Editor;

namespace RustText.Demo.Logs;

// Keep the native text box responsible for hit testing, selection and copying.
internal sealed class LogLevelBands(TextBox textBox, bool showLevels = true) : Control
{
    static LogLevelBands() => AffectsRender<LogLevelBands>(WhitespaceMarkers.ModeProperty);

    private readonly List<int> _starts = [];
    private readonly List<LogLevel> _levels = [];
    private readonly List<(long Start, long End)> _sourceOffsets = [];

    private long _nextOffset = -1;

    internal IReadOnlyList<int> RowStarts => _starts;

    internal int? TextOffsetForSource(long sourceOffset)
    {
        var row = _sourceOffsets.FindIndex(offset => offset.Start == sourceOffset);
        return row < 0 ? null : _starts[row];
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusTheme.ThemeChanged += InvalidateVisual;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FocusTheme.ThemeChanged -= InvalidateVisual;
        base.OnDetachedFromVisualTree(e);
    }

    internal void SetPage(LogPage page, bool keepOverlap = false)
    {
        var carried = page.StartOffset == _nextOffset && _levels.Count > 0 ? _levels[^1] : LogLevel.Other;
        if (keepOverlap && page.Rows is [{ StartsWithinLine: true } first, ..])
        {
            var end = page.Rows.TakeWhile(row => row.StartsWithinLine).Last().EndOffset;
            var overlap = _sourceOffsets.FindIndex(old => old.Start < end && first.StartOffset < old.End);
            if (overlap >= 0) carried = _levels[overlap];
        }
        _nextOffset = page.NextOffset;
        _levels.Clear();
        _starts.Clear();
        _sourceOffsets.Clear();
        var offset = 0;
        foreach (var row in page.Rows)
        {
            if (_starts.Count == 0 || !row.StartsWithinLine)
            {
                if (_starts.Count > 0) offset += Environment.NewLine.Length;
                _starts.Add(offset);
                _levels.Add(row.StartsWithinLine ? carried : LogLevels.Classify(row.Text));
                _sourceOffsets.Add((row.StartOffset, row.EndOffset));
            }
            else _sourceOffsets[^1] = (_sourceOffsets[^1].Start, row.EndOffset);
            offset += row.Text.Length;
        }
        InvalidateVisual();
    }

    internal string SetFilteredPage(FilterPage page)
    {
        _starts.Clear();
        _levels.Clear();
        _sourceOffsets.Clear();
        _nextOffset = -1;
        var text = new StringBuilder();
        foreach (var row in page.Rows)
        {
            if (_starts.Count == 0 || !row.Continuation)
            {
                if (_starts.Count != 0) text.Append(Environment.NewLine);
                _starts.Add(text.Length);
                _levels.Add(row.Level);
                _sourceOffsets.Add((row.StartOffset, row.EndOffset));
            }
            else _sourceOffsets[^1] = (_sourceOffsets[^1].Start, row.EndOffset);
            text.Append(row.Text);
        }
        InvalidateVisual();
        return text.ToString();
    }

    internal void SetEditedText(string text)
    {
        _starts.Clear();
        _levels.Clear();
        _sourceOffsets.Clear();
        _nextOffset = -1;
        foreach (var row in LogLevelFilter.EditorRows(text, 0, default))
        {
            _starts.Add((int)row.StartOffset);
            _levels.Add(LogLevels.Classify(row.Text));
        }
        InvalidateVisual();
    }

    internal (long Start, long End)? VisibleFilteredOffsets(ScrollViewer scroll)
    {
        if (_sourceOffsets.Count == 0 || scroll.Viewport.Height <= 0 || scroll.Presenter is not { } viewport
            || FindTextPresenter() is not { } presenter
            || presenter.TranslatePoint(default, viewport) is not { } origin) return null;

        // Filtered hits need not be evenly spaced in the file. Map the visible visual lines
        // back to their source rows, including multiple visual lines for one wrapped row.
        var top = origin.Y;
        var first = -1;
        var last = -1;
        foreach (var line in presenter.TextLayout.TextLines)
        {
            if (top >= scroll.Viewport.Height) break;
            if (top + line.Height > 0)
            {
                var index = RowIndex(line.FirstTextSourceIndex);
                if (first < 0) first = index;
                last = index;
            }
            top += line.Height;
        }
        return first < 0 || last < first ? null : (_sourceOffsets[first].Start, _sourceOffsets[last].End);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!showLevels && textBox.GetValue(WhitespaceMarkers.ModeProperty) == WhitespaceMode.Hidden) return;
        if (_starts.Count == 0 || FindTextPresenter() is not { } presenter
            || presenter.TranslatePoint(default, this) is not { } origin) return;
        var y = origin.Y;
        foreach (var line in presenter.TextLayout.TextLines)
        {
            if (y >= Bounds.Height) break;
            if (y + line.Height > 0)
            {
                var index = showLevels ? RowIndex(line.FirstTextSourceIndex) : -1;
                if (index >= 0 && _levels[index] != LogLevel.Other)
                {
                    var brush = LogLevels.Brush(_levels[index]);
                    using (context.PushOpacity(0.16))
                        context.FillRectangle(brush, new Rect(0, y, Bounds.Width, line.Height));
                    context.FillRectangle(brush, new Rect(0, y, 2, line.Height));
                }
                WhitespaceMarkers.DrawLogRow(context, textBox, line, origin.X, y, Bounds.Width);
            }
            y += line.Height;
        }
    }

    private TextPresenter? FindTextPresenter() => textBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();

    internal int RowIndex(int textIndex)
    {
        var index = _starts.BinarySearch(textIndex);
        return index < 0 ? ~index - 1 : index;
    }
}

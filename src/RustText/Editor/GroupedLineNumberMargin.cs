using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

internal sealed class GroupedLineNumberMargin : LineNumberMargin
{
    private IReadOnlyList<int>? _sourceLines;
    private readonly Dictionary<(long Number, bool IsPageLine), TextLayout> _labels = [];
    private Typeface _labelTypeface;
    private double _labelSize;
    private IBrush? _labelBrush;
    private double _defaultMinWidth;

    internal void SetSourceLineNumbers(IReadOnlyList<int> lineNumbers)
    {
        _sourceLines = lineNumbers;
        InvalidateMeasure();
        InvalidateVisual();
    }

    internal long? FirstLineNumber
    {
        get;
        set
        {
            field = value;
            UpdateMinimumWidth();
            InvalidateMeasure();
            InvalidateVisual();
        }
    } = 1;

    private long SourceNumber(int row) => _sourceLines is null ? (FirstLineNumber ?? 1) + row - 1 : _sourceLines[row - 1];

    internal static GroupedLineNumberMargin? ReplaceExisting(TextEditor editor)
    {
        var margins = editor.TextArea.LeftMargins;
        var existing = margins.OfType<LineNumberMargin>().FirstOrDefault();
        if (existing is null)
        {
            return null;
        }

        var index = margins.IndexOf(existing);
        var replacement = new GroupedLineNumberMargin
        {
            Margin = existing.Margin,
            MinWidthInDigits = existing.MinWidthInDigits,
            MinWidth = existing.MinWidth,
        };
        replacement._defaultMinWidth = existing.MinWidth;
        // AvaloniaEdit puts the gutter insets on a separate line. Leave room for
        // the next wrapped cell (and the caret) when the numbers disappear.
        if (index + 1 < margins.Count && DottedLineMargin.IsDottedLineMargin(margins[index + 1]))
            margins[index + 1].Bind(IsVisibleProperty, replacement.GetObservable(IsVisibleProperty));
        replacement.Bind(TextBlock.FontFamilyProperty, editor.GetObservable(TextEditor.FontFamilyProperty));
        replacement.Bind(TextBlock.FontSizeProperty, editor.GetObservable(TextEditor.FontSizeProperty));
        replacement.SetValue(TextBlock.ForegroundProperty, editor.LineNumbersForeground);

        margins.Remove(existing);
        margins.Insert(index, replacement);
        return replacement;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        var lastNumber = _sourceLines is { Count: > 0 } ? _sourceLines[^1] : (FirstLineNumber ?? 1) + (Document?.LineCount ?? 1) - 1;
        UpdateLabelStyle();
        return new Size(Math.Max(size.Width, GetLabel(lastNumber).Width), size.Height);
    }

    public override void Render(DrawingContext drawingContext)
    {
        if (TextView is not { VisualLinesValid: true } textView)
        {
            return;
        }

        UpdateLabelStyle();
        foreach (var line in textView.VisualLines)
        {
            var row = line.FirstDocumentLine.LineNumber;
            if (_sourceLines is not null && row > _sourceLines.Count) continue;
            var text = GetLabel(SourceNumber(row));
            var y = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop);
            text.Draw(drawingContext, new Point(Bounds.Width - text.Width, y - textView.VerticalOffset));
        }
    }

    private void UpdateLabelStyle()
    {
        // The text view can lay out its lines before the gutter is measured again.
        var source = (Control?)TextView ?? this;
        var typeface = source.CreateTypeface();
        var size = source.GetValue(TextBlock.FontSizeProperty);
        var brush = GetValue(TextBlock.ForegroundProperty);
        if (_labelTypeface == typeface && _labelSize == size && ReferenceEquals(_labelBrush, brush)) return;
        ClearLabels();
        (_labelTypeface, _labelSize, _labelBrush) = (typeface, size, brush);
    }

    private void UpdateMinimumWidth()
    {
        if (TextView is null) return;
        var minimumWidth = _defaultMinWidth;
        if (FirstLineNumber is > 1)
        {
            UpdateLabelStyle();
            var lastNumber = FirstLineNumber.Value + (Document?.LineCount ?? 1) - 1;
            minimumWidth = Math.Max(minimumWidth, GetLabel(lastNumber).Width);
        }
        if (MinWidth == minimumWidth) return;
        MinWidth = minimumWidth;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateMinimumWidth();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextBlock.FontFamilyProperty || change.Property == TextBlock.FontSizeProperty
            || change.Property == TextBlock.ForegroundProperty)
        {
            UpdateMinimumWidth();
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    private TextLayout GetLabel(long number)
    {
        var key = (number, IsPageLine: FirstLineNumber is null && _sourceLines is null);
        if (_labels.TryGetValue(key, out var label)) return label;
        // Keep scrolling through a large document from retaining its entire line-number index.
        if (_labels.Count >= 256) ClearLabels();
        var text = key.IsPageLine ? LineNumbers.FormatPageLine(number) : LineNumbers.Format(number);
        label = new TextLayout(text, _labelTypeface, _labelSize, _labelBrush);
        _labels.Add(key, label);
        return label;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearLabels();
        base.OnDetachedFromVisualTree(e);
    }

    private void ClearLabels()
    {
        foreach (var label in _labels.Values) label.Dispose();
        _labels.Clear();
    }
}

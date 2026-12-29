using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;

namespace RustText.Demo.Editor;

internal sealed class DocumentMinimap : Control, IDisposable
{
    private const int Padding = 3;
    private const int PreviewColumns = 66;
    private const int RowPitch = 2;
    private const int MaxRows = 512;
    private const int MinMarkerHeight = 8;
    private const int MinReplayMarkers = 64;
    private const int MaxReplayMarkers = 2048;
    private const int MaxReplayLines = 128;
    private const int MaxReplayFoldings = 128;
    private readonly TextEditor _editor;
    private readonly Pen _viewportBorder = new(FocusTheme.Accent, 1);
    private readonly ConditionalWeakTable<VisualLine, Dictionary<int, double>> _searchRowPositions = new();
    private SearchMarkerReplay? _searchMarkerReplay;
    private WriteableBitmap? _preview;
    private (int Offset, int Length)[] _previewSamples = [];
    private ITextSourceVersion? _previewVersion;
    private (double Height, double Width, double LineHeight, int TabWidth) _previewLayout;
    private bool _previewDirty = true;
    private bool _verifyPreviewSamples;
    private bool _dragging;
    private bool _disposed;
    private bool _attached;
    private IReadOnlyList<int> _searchOffsets = [];
    private bool _showAllMatches;
    private int? _currentMatchOffset;

    public DocumentMinimap(TextEditor editor)
    {
        _editor = editor;
        // A short list of long records can fill the whole map even before scrolling.
        _editor.TextArea.TextView.WrapEstimateLineLimit = MaxRows * 4;
        // Search results belong to the document even while its tab is hidden.
        _editor.TextChanged += OnTextChanged;
        Width = PreviewColumns + Padding * 2;
        Cursor = new Cursor(StandardCursorType.Arrow);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
        ToolTip.SetTip(this, Ui.Text("Перейти к области документа"));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed) return;
        _attached = true;
        FocusTheme.ThemeChanged += OnThemeChanged;
        _editor.AddHandler(ScrollViewer.ScrollChangedEvent, OnScrollChanged);
        _editor.TextArea.TextView.VisualLinesChanged += OnVisualLinesChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleasePreview();
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        _disposed = true;
        _editor.TextChanged -= OnTextChanged;
        ReleasePreview();
        _searchOffsets = [];
        _currentMatchOffset = null;
    }

    private void ReleasePreview()
    {
        FocusTheme.ThemeChanged -= OnThemeChanged;
        _editor.RemoveHandler(ScrollViewer.ScrollChangedEvent, OnScrollChanged);
        _editor.TextArea.TextView.VisualLinesChanged -= OnVisualLinesChanged;
        _attached = false;
        ClearSearchPositions();
        _preview?.Dispose();
        _preview = null;
        _previewSamples = [];
        _previewVersion = null;
        _previewDirty = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_disposed || _editor.Document is not { } document) return;

        context.FillRectangle(FocusTheme.Editor, new Rect(Bounds.Size));
        var (lineCount, layoutHeight) = GetPreviewRows(document);
        var rows = GetRowCount(lineCount, Bounds.Height);
        if (rows == 0) return;

        var height = GetPreviewHeight(lineCount, Bounds.Height);
        var view = _editor.TextArea.TextView;
        var scrollEnd = view.ScrollOffset.Y > 0 ? view.ScrollOffset.Y + view.Bounds.Height : 0;
        var trackHeight = Math.Max(layoutHeight, scrollEnd);
        var (marker, viewportStart, viewportEnd) = ViewportMarker(document, view, height, trackHeight);
        var expandedViewport = height >= marker.Height && viewportEnd > viewportStart
            && marker.Height - (viewportEnd - viewportStart) * height > .01;
        if (marker.Height > 0)
            context.FillRectangle(FocusTheme.MinimapViewport, marker);

        if (_preview?.PixelSize.Height != rows * RowPitch)
        {
            _preview?.Dispose();
            _preview = new WriteableBitmap(new PixelSize(PreviewColumns, rows * RowPitch),
                new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            _previewDirty = true;
        }

        var layout = (layoutHeight, view.Bounds.Width, view.DefaultLineHeight, _editor.Options.IndentationSize);
        var repaint = _previewDirty || _previewLayout != layout;
        if (repaint || _verifyPreviewSamples)
        {
            var (first, end) = UpdatePreviewSamples(document, rows, lineCount, layoutHeight);
            if (repaint) PaintPreview(_preview, document, 0, rows);
            else if (first < end) PaintPreview(_preview, document, first, end);
            _previewLayout = layout;
            _previewVersion = document.Version;
            _previewDirty = false;
            _verifyPreviewSamples = false;
        }
        // Leave room for the visible empty area below the end of the document.
        var previewHeight = layoutHeight > 0 ? height * layoutHeight / trackHeight : height;
        context.DrawImage(_preview, new Rect(Padding, Padding, PreviewColumns, previewHeight));
        if (marker.Height > 1 && marker.Width > 1)
            context.DrawRectangle(null, _viewportBorder, marker.Deflate(.5));

        var folding = view.GetService(typeof(FoldingManager)) as FoldingManager;
        if (_showAllMatches)
            DrawSearchResults();
        if (_currentMatchOffset is { } current)
        {
            if (SearchMarkerFraction(current, cachePosition: false, capturePosition: false, out _, out _) is { } fraction)
                DrawSearchMarker(fraction, current: true);
        }

        void DrawSearchResults()
        {
            SearchMarkerReplay? capture = null;
            SearchMarkerReplay? decision = null;
            if (_attached && !expandedViewport && layoutHeight > 0 && view.VisualLinesValid
                && view.IsMeasureValid && _searchOffsets.Count is >= MinReplayMarkers and <= MaxReplayMarkers)
            {
                var layout = new SearchMarkerLayout(document.Version, lineCount, layoutHeight, trackHeight,
                    Bounds.Size, view.Bounds.Size, view.DefaultLineHeight, _editor.WordWrap, _editor.FontFamily,
                    _editor.FontSize, _editor.FontStyle, _editor.FontWeight, _editor.FontStretch,
                    TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
                if (_searchMarkerReplay is { } replay && replay.Matches(layout, view, folding))
                {
                    if (replay.Positions is { } positions)
                    {
                        foreach (var value in positions)
                            DrawSearchMarker(value, current: false);
                        return;
                    }
                    decision = replay;
                }
                else
                {
                    decision = SearchMarkerReplay.Create(layout, folding, _searchOffsets.Count);
                    if (decision.Positions is not null) capture = decision;
                }
            }

            foreach (var offset in _searchOffsets)
            {
                if (SearchMarkerFraction(offset, cachePosition: true, capture is not null,
                    out var replayFraction, out var line) is not { } fraction)
                {
                    // A skipped marker can become drawable once its line is formatted.
                    if (offset < document.TextLength)
                    {
                        capture?.Reject();
                        capture = null;
                    }
                    continue;
                }
                if (capture is not null && !capture.TryAdd(replayFraction, line))
                {
                    capture.Reject();
                    capture = null;
                }
                DrawSearchMarker(fraction, current: false);
            }
            _searchMarkerReplay = decision;
        }

        void DrawSearchMarker(double fraction, bool current)
        {
            if (expandedViewport)
                fraction = ProjectMarkerThroughViewport(fraction, viewportStart, viewportEnd, marker, height);
            MinimapSearchMarkers.Draw(context, Bounds.Width, Padding, height, fraction, current);
        }

        double? SearchMarkerFraction(int offset, bool cachePosition, bool capturePosition,
            out double replayFraction, out SearchMarkerLine markerLine)
        {
            replayFraction = 0;
            markerLine = default;
            if (offset >= document.TextLength) return null;
            offset = JsonFolding.FindCollapsed(folding, offset)?.StartOffset ?? offset;
            var line = document.GetLineByOffset(offset);
            var fraction = (line.LineNumber - 0.5) / lineCount;
            if (layoutHeight > 0)
            {
                var y = SearchMarkerDocumentY(view, document, folding, line, offset, layoutHeight, cachePosition, capturePosition,
                    out var replayY, out markerLine);
                if (y is null) return null;
                if (capturePosition) replayFraction = replayY / trackHeight;
                return y.Value / trackHeight;
            }
            return fraction;
        }
    }

    private double? SearchMarkerDocumentY(TextView view, TextDocument document, FoldingManager? folding,
        DocumentLine line, int offset, double layoutHeight, bool cachePosition, bool capturePosition,
        out double replayY, out SearchMarkerLine markerLine)
    {
        replayY = 0;
        markerLine = default;
        double LineBottom(DocumentLine row) => row.NextLine is { } next
            ? view.GetVisualTopByDocumentLine(next.LineNumber) : layoutHeight;

        var anchor = line;
        var anchorOffset = offset;
        var top = view.GetVisualTopByDocumentLine(line.LineNumber);
        var bottom = LineBottom(line);
        // A folded section can join its closing line to an earlier visual line.
        while (bottom <= top)
        {
            if (JsonFolding.FindCollapsed(folding, anchor.Offset) is not { } section
                || section.StartOffset >= anchor.Offset) return null;
            anchorOffset = section.StartOffset;
            anchor = document.GetLineByOffset(anchorOffset);
            top = view.GetVisualTopByDocumentLine(anchor.LineNumber);
            bottom = LineBottom(anchor);
        }

        var rowCount = Math.Max(1, (int)Math.Round((bottom - top) / view.DefaultLineHeight));
        var usesVisualLine = anchor != line || rowCount > 1;
        var visibleLine = usesVisualLine && view.VisualLinesValid ? view.GetVisualLine(anchor.LineNumber) : null;
        // The fallback through a hidden closing line depends on more than one row.
        // Draw it normally instead of retaining an incomplete layout dependency.
        if (capturePosition && anchor == line)
            markerLine = new(anchor.LineNumber, anchor.NextLine?.LineNumber ?? 0, top, bottom, usesVisualLine, visibleLine);
        if (visibleLine is not null && visibleLine.LastDocumentLine.LineNumber >= line.LineNumber)
        {
            // The same formatted line can move when preceding lines change height.
            if (_searchRowPositions.TryGetValue(visibleLine, out var positions)
                && positions.TryGetValue(offset, out var relativeY))
                return replayY = visibleLine.VisualTop + relativeY;

            var column = visibleLine.GetVisualColumn(offset - visibleLine.FirstDocumentLine.Offset);
            var textLine = visibleLine.GetTextLine(column, false);
            var y = visibleLine.GetTextLineVisualYPosition(textLine, VisualYPosition.LineMiddle);
            replayY = y;
            if (cachePosition)
            {
                relativeY = y - visibleLine.VisualTop;
                (positions ?? _searchRowPositions.GetOrCreateValue(visibleLine))[offset] = relativeY;
                if (capturePosition) replayY = visibleLine.VisualTop + relativeY;
            }
            return y;
        }

        var row = (int)((long)(anchorOffset - anchor.Offset) * rowCount / Math.Max(1, anchor.Length));
        var position = (Math.Min(row, rowCount - 1) + 0.5) / rowCount;
        return replayY = top + (bottom - top) * position;
    }

    private static double ProjectMarkerThroughViewport(double fraction, double viewportStart, double viewportEnd,
        Rect marker, double height)
    {
        // Keep the document ordered on both sides of the enlarged viewport.
        fraction = Math.Clamp(fraction, 0, 1);
        var top = (marker.Top - Padding) / height;
        var bottom = (marker.Bottom - Padding) / height;
        if (fraction < viewportStart) return fraction / viewportStart * top;
        if (fraction > viewportEnd) return bottom + (fraction - viewportEnd) / (1 - viewportEnd) * (1 - bottom);
        return top + (fraction - viewportStart) / (viewportEnd - viewportStart) * (bottom - top);
    }

    public void SetSearchOffsets(IReadOnlyList<int> offsets)
    {
        _searchOffsets = offsets;
        ClearSearchPositions();
        InvalidateVisual();
    }

    public void ShowSearch(bool hasPattern, bool onlyCurrent, (int Offset, int Length)? current)
    {
        if (!hasPattern)
        {
            _searchOffsets = [];
            ClearSearchPositions();
        }
        _showAllMatches = hasPattern && !onlyCurrent;
        _currentMatchOffset = current is { Length: > 0 } match ? match.Offset : null;
        InvalidateVisual();
    }

    private (Rect Bounds, double Start, double End) ViewportMarker(
        TextDocument document, TextView view, double track, double trackHeight)
    {
        if (document.TextLength == 0 || view.Bounds.Height <= 0 || trackHeight <= 0) return default;

        var minimum = Math.Min(MinMarkerHeight, Math.Max(0, Bounds.Height - Padding * 2));
        track = Math.Max(track, minimum);
        var scale = track / trackHeight;
        var start = Math.Clamp(view.ScrollOffset.Y * scale, 0, track);
        var end = Math.Clamp((view.ScrollOffset.Y + view.Bounds.Height) * scale, start, track);
        var markerHeight = Math.Max(minimum, end - start);
        var y = Math.Clamp((start + end - markerHeight) / 2, 0, track - markerHeight);
        return (new Rect(0, Padding + y, Bounds.Width, markerHeight), start / track, end / track);
    }

    internal static int GetRowCount(int lineCount, double height) =>
        Math.Min(MaxRows, (int)(GetPreviewHeight(lineCount, height) / RowPitch));

    private static double GetPreviewHeight(int lineCount, double height) =>
        Math.Clamp(height - Padding * 2, 0, lineCount * (double)RowPitch);

    private (int First, int End) UpdatePreviewSamples(TextDocument document, int rows, int lineCount, double layoutHeight)
    {
        if (_previewSamples.Length != rows) _previewSamples = new (int, int)[rows];
        var first = rows;
        var end = 0;
        var view = _editor.TextArea.TextView;
        var lineHeight = view.DefaultLineHeight;
        var sampleHeight = layoutHeight / lineCount;
        for (var row = 0; row < rows; row++)
        {
            var index = rows == 1 ? 0 : (int)((long)row * (lineCount - 1) / (rows - 1));
            var y = (index + .5) * sampleHeight;
            var line = layoutHeight > 0 ? view.GetDocumentLineByVisualTop(y) : document.GetLineByNumber(index + 1);
            var start = 0;
            var length = line.Length;
            if (layoutHeight > 0 && length > 0)
            {
                var top = view.GetVisualTopByDocumentLine(line.LineNumber);
                var bottom = line.NextLine is { } next ? view.GetVisualTopByDocumentLine(next.LineNumber) : layoutHeight;
                var wrappedRows = (int)Math.Round((bottom - top) / lineHeight);
                if (wrappedRows > 1)
                {
                    // shortcut: sample wrapped text without formatting off-screen lines.
                    var part = Math.Clamp((int)((y - top) / (bottom - top) * wrappedRows), 0, wrappedRows - 1);
                    start = (int)((long)part * length / wrappedRows);
                    length = (int)((long)(part + 1) * length / wrappedRows) - start;
                }
            }
            var sample = (line.Offset + start, Math.Min(length, PreviewColumns));
            if (_previewSamples[row] != sample)
            {
                _previewSamples[row] = sample;
                first = Math.Min(row, first);
                end = row + 1;
            }
        }
        return (first, end);
    }

    private unsafe void PaintPreview(WriteableBitmap preview, TextDocument document, int first, int end)
    {
        using var pixels = preview.Lock();
        var stride = pixels.RowBytes * RowPitch;
        new Span<byte>((void*)(pixels.Address + first * stride), (end - first) * stride).Clear();
        var color = FocusTheme.DocumentMinimapInk.Color;
        var letter = PremultipliedPixel(color, 65);
        var punctuation = PremultipliedPixel(color, 40);
        var tabWidth = Math.Max(1, _editor.Options.IndentationSize);
        for (var row = first; row < end; row++)
        {
            var (offset, length) = _previewSamples[row];
            var scanline = (uint*)(pixels.Address + row * RowPitch * pixels.RowBytes);
            var text = document.GetTextAsMemory(offset, length).Span;
            var column = 0;
            foreach (var character in text)
            {
                if (column >= PreviewColumns) break;
                if (character == '\t')
                {
                    column += tabWidth - column % tabWidth;
                }
                else
                {
                    if (!char.IsWhiteSpace(character))
                        scanline[column] = char.IsLetterOrDigit(character) ? letter : punctuation;
                    column++;
                }
            }
        }
    }

    private static uint PremultipliedPixel(Color color, uint opacity)
    {
        var alpha = color.A * opacity / 100;
        return (alpha << 24) | (color.R * alpha / 255 << 16)
            | (color.G * alpha / 255 << 8) | (color.B * alpha / 255);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || point.Position.Y > Padding + PreviewHeight) return;

        _dragging = true;
        e.Pointer.Capture(this);
        Jump(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
        {
            Jump(e);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (FindScrollViewer() is { } scroll)
        {
            ScrollTo(scroll, scroll.Offset.Y - e.Delta.Y * _editor.FontSize * 3);
            e.Handled = true;
        }
    }

    internal double PreviewHeight => _editor.Document is { } document
        ? GetPreviewHeight(GetPreviewRows(document).Count, Bounds.Height) : 0;

    private (int Count, double LayoutHeight) GetPreviewRows(TextDocument document)
    {
        var view = _editor.TextArea.TextView;
        if (view.DocumentHeight <= 0) return (document.LineCount, 0);
        var rows = Math.Max(1, (int)Math.Round(view.DocumentHeight / view.DefaultLineHeight));
        return (rows, view.DocumentHeight);
    }

    private void Jump(PointerEventArgs e)
    {
        var height = PreviewHeight;
        if (height > 0 && FindScrollViewer() is { } scroll)
        {
            var fraction = Math.Clamp((e.GetPosition(this).Y - Padding) / height, 0, 1);
            ScrollTo(scroll, fraction * Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            e.Handled = true;
        }
    }

    private ScrollViewer? FindScrollViewer() => _editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void OnTextChanged(object? sender, EventArgs e)
    {
        _searchOffsets = [];
        ClearSearchPositions();
        _currentMatchOffset = null;
        var previous = _previewVersion;
        _previewVersion = null;
        if (!_previewDirty && previous is not null && _editor.Document?.Version is { } current
            && previous.BelongsToSameDocumentAs(current))
        {
            using var changes = previous.GetChangesTo(current).GetEnumerator();
            if (changes.MoveNext() && changes.Current is { } edit && !changes.MoveNext())
            {
                // Shift unchanged samples into the new revision. Layout still decides which rows are visible.
                foreach (ref var sample in _previewSamples.AsSpan())
                {
                    if (sample.Offset + sample.Length <= edit.Offset) continue;
                    if (sample.Offset >= edit.Offset + edit.RemovalLength)
                        sample.Offset += edit.InsertionLength - edit.RemovalLength;
                    else
                        sample.Offset = -1;
                }
                _verifyPreviewSamples = true;
                InvalidateVisual();
                return;
            }
        }
        InvalidatePreview();
    }
    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta.Y != 0 || e.ViewportDelta != default || e.ExtentDelta != default)
            InvalidateVisual();
    }
    private void OnVisualLinesChanged(object? sender, EventArgs e)
    {
        // Scrolling can keep the same wrapped line. Matches rechecks every captured
        // line before drawing, but rejected candidates have no line keys to check.
        if (_searchMarkerReplay is { Positions: null }) _searchMarkerReplay = null;
        // Fold changes and scrolling can both rebuild visual lines at the same document height.
        if (_editor.TextArea.TextView.GetService(typeof(FoldingManager)) is FoldingManager)
            _verifyPreviewSamples = true;
        InvalidateVisual();
    }
    private void OnThemeChanged()
    {
        _searchMarkerReplay = null;
        InvalidatePreview();
    }

    private void InvalidatePreview()
    {
        _previewDirty = true;
        InvalidateVisual();
    }

    private void ClearSearchPositions()
    {
        _searchMarkerReplay = null;
        _searchRowPositions.Clear();
    }

    private readonly record struct SearchMarkerLayout(ITextSourceVersion Version, int RowCount, double DocumentHeight,
        double TrackHeight, Size Bounds, Size TextBounds, double LineHeight, bool WordWrap,
        FontFamily Font, double FontSize, FontStyle FontStyle, FontWeight FontWeight, FontStretch FontStretch, double DpiScale);

    private readonly record struct SearchMarkerLine(int Number, int NextNumber, double Top, double Bottom,
        bool UsesVisualLine, VisualLine? VisualLine);

    private readonly record struct SearchMarkerLineKey(int Number, int NextNumber, double Top, double Bottom,
        bool UsesVisualLine, WeakReference<VisualLine>? VisualLine, double VisualTop)
    {
        public bool Matches(TextView view, double layoutHeight)
        {
            if (Top != view.GetVisualTopByDocumentLine(Number)
                || Bottom != (NextNumber == 0 ? layoutHeight : view.GetVisualTopByDocumentLine(NextNumber)))
                return false;
            if (!UsesVisualLine) return true;

            // AvaloniaEdit can construct an off-screen VisualLine without a measure pass.
            var line = view.GetVisualLine(Number);
            return VisualLine is null
                ? line is null
                : VisualLine.TryGetTarget(out var cached) && ReferenceEquals(cached, line) && VisualTop == cached.VisualTop;
        }
    }

    private sealed class SearchMarkerReplay
    {
        private readonly SearchMarkerLayout _layout;
        private readonly List<(int Start, int End)>? _foldings;
        private List<SearchMarkerLineKey>? _lines;
        public List<double>? Positions { get; private set; }

        private SearchMarkerReplay(SearchMarkerLayout layout, List<(int Start, int End)>? foldings, int offsetCount)
        {
            _layout = layout;
            _foldings = foldings;
            if (foldings is null) return;
            _lines = [];
            Positions = new(offsetCount);
        }

        public static SearchMarkerReplay Create(SearchMarkerLayout layout, FoldingManager? manager, int offsetCount)
        {
            var foldings = new List<(int Start, int End)>();
            if (manager is not null)
            {
                var count = 0;
                foreach (var section in manager.AllFoldings)
                {
                    if (++count > MaxReplayFoldings) return new SearchMarkerReplay(layout, null, offsetCount);
                    if (section.IsFolded) foldings.Add((section.StartOffset, section.EndOffset));
                }
            }
            return new SearchMarkerReplay(layout, foldings, offsetCount);
        }

        public bool TryAdd(double position, SearchMarkerLine line)
        {
            if (line.Number == 0) return false;
            var lines = _lines!;
            if (lines.Count == 0 || lines[^1].Number != line.Number)
            {
                if (lines.Count == MaxReplayLines) return false;
                lines.Add(new SearchMarkerLineKey(line.Number, line.NextNumber, line.Top, line.Bottom,
                    line.UsesVisualLine, line.VisualLine is { } visual ? new WeakReference<VisualLine>(visual) : null,
                    line.VisualLine?.VisualTop ?? 0));
            }
            Positions!.Add(position);
            return true;
        }

        public void Reject()
        {
            // Keep only the admission decision until the inputs change.
            _lines = null;
            Positions = null;
        }

        public bool Matches(SearchMarkerLayout currentLayout, TextView view, FoldingManager? manager)
        {
            if (_layout != currentLayout || !FoldingsMatch(manager)) return false;
            if (_lines is not null)
                foreach (var line in _lines)
                    if (!line.Matches(view, _layout.DocumentHeight)) return false;
            return true;
        }

        private bool FoldingsMatch(FoldingManager? manager)
        {
            if (manager is null) return _foldings?.Count == 0;

            var count = 0;
            var folded = 0;
            foreach (var section in manager.AllFoldings)
            {
                if (++count > MaxReplayFoldings) return _foldings is null;
                if (_foldings is null || !section.IsFolded) continue;
                if (folded == _foldings.Count || _foldings[folded++] != (section.StartOffset, section.EndOffset)) return false;
            }
            return folded == _foldings?.Count;
        }
    }

    private static void ScrollTo(ScrollViewer scroll, double y) => scroll.SetCurrentValue(
        ScrollViewer.OffsetProperty, new Vector(scroll.Offset.X, y));
}

internal sealed class SearchHighlights : IBackgroundRenderer
{
    private readonly TextEditor _editor;

    public SearchHighlights(TextEditor editor)
    {
        _editor = editor;
        editor.TextArea.SelectionChanged += (_, _) => UpdateCurrentSelection();
        editor.TextChanged += (_, _) => ResetRanges();
    }

    internal IReadOnlyList<TextMatch> Ranges { get; private set; } = [];
    internal bool ReplayWithoutResults { get; init; }
    private bool _complete;
    private CancellationTokenSource? _pending;
    private (int Offset, int Length)[]? _spans;
    private RegexHighlightReplay? _replay;
    private SearchOptions? _literal;
    private List<int>? _literalStarts;
    private WeakReference<string>? _regexText;
    public Regex? Pattern
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            ResetRanges();
        }
    }

    private void ResetRanges()
    {
        _pending?.Cancel();
        _pending = null;
        Ranges = [];
        _complete = false;
        _spans = null;
        _replay = null;
        _literal = null;
        _literalStarts = null;
        _regexText = null;
    }

    internal void ShowPattern(Regex pattern, SearchOptions options)
    {
        // Select All may have interrupted the workspace scan before it reached this tab.
        // Keep any completed index, otherwise collect matches on the first visible paint.
        if (ReferenceEquals(Pattern, pattern)) return;
        Pattern = pattern;
        if (options.IsRegex)
            _replay = new(pattern, [0]);
        else
        {
            _literal = options;
            if (options.Pattern.AsSpan().ContainsAny('\r', '\n')) _literalStarts = [0];
        }
    }

    internal void SetResults(Regex pattern, SearchSummary result, Lazy<string>? text = null)
    {
        if (ReferenceEquals(Pattern, pattern)) ResetRanges();
        else Pattern = pattern;
        // A partial count can still highlight the viewport. Only a timeout inside the
        // expression itself makes another attempt during scrolling unsafe.
        if (result.RegexTimedOut || !result.TimedOut && (result.RegexRanges is not null || result.Count == result.Hits.Count))
        {
            Ranges = result.RegexRanges ?? result.Hits.Where(h => h.Length > 0).Select(h => new TextMatch(h.Offset, h.Length)).ToArray();
            _complete = true;
        }
        else if (result.ExactLiteralOffsets is { } offsets)
        {
            // The preview stops at 100 hits. Reuse the complete minimap index instead
            // of copying and searching a long line again on every viewport change.
            var length = result.LiteralOptions!.Pattern.Length;
            var ranges = new TextMatch[offsets.Count];
            for (var i = 0; i < offsets.Count; i++) ranges[i] = new(offsets[i], length);
            Ranges = ranges;
            _complete = true;
        }
        else if (result.LiteralOptions is { } literal)
        {
            _literal = literal;
            _literalStarts = result.HighlightCheckpoints;
        }
        else if (result.HighlightCheckpoints is { } checkpoints)
        {
            _replay = new(pattern, checkpoints);
            // Reuse the search text without pinning a full string for every inactive tab.
            if (text is { IsValueCreated: true }) _regexText = new(text.Value);
        }
    }

    private void RequestVisibleMatches(TextView view, TextDocument document, Regex regex, int firstVisible, int lastVisible)
    {
        if (_complete) return;
        // The bounded console buffer changes without a new Find. Rebuild its context
        // lazily so anchors and multiline matches still refer to the current document.
        if (ReplayWithoutResults && _literal is null) _replay ??= new(regex, [0]);
        var replay = _replay;
        var cachedText = _regexText;
        var literal = _literal;
        var starts = _literalStarts;
        var indexed = replay is not null || literal is not null;
        var lines = VisibleDocumentLines(view, document, indexed ? int.MaxValue : SearchSnapshot.BlockSize, out var spans);
        if (indexed) spans = ClipLines(view, document, spans, firstVisible, lastVisible);
        if (_spans is not null && spans.AsSpan().SequenceEqual(_spans)) return;
        if (_pending is not null)
        {
            // Let this viewport's worker hand off the updated index before starting the next one.
            _pending.Cancel();
            return;
        }
        Ranges = [];
        _spans = spans;
        if (spans.Length == 0) return;
        var request = _pending = new CancellationTokenSource();
        var token = request.Token;
        var version = document.Version;
        var snapshot = document.CreateSnapshot();
        var dispatcher = Dispatcher.UIThread;
        _ = Task.Run(async () =>
        {
            var matches = new List<TextMatch>();
            var timedOut = false;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                token.ThrowIfCancellationRequested();
                if (literal is not null && starts is not null)
                {
                    // A multiline selection can overlap itself across a physical line boundary.
                    var index = starts.BinarySearch(spans[0].Offset);
                    var start = starts[index >= 0 ? index : ~index - 1];
                    new SearchSnapshot(snapshot).CollectHighlights(new TextMatcher(literal, regex), start, spans, matches, token);
                }
                else if (replay is not null)
                {
                    if (cachedText is null || !cachedText.TryGetTarget(out var text))
                    {
                        text = snapshot.Text;
                        cachedText = new(text);
                    }
                    await replay.CollectAsync(text, spans, matches, token);
                }
                else
                {
                    // Restart at physical line boundaries to preserve non-overlap, skipping folds.
                    for (int i = 0, line = 0; i < spans.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var (left, width) = spans[i];
                        while (line + 1 < lines.Length && lines[line + 1].Offset <= left) line++;
                        var (offset, length) = lines[line];
                        var last = i;
                        if (literal is { Pattern.Length: 1, WholeWord: false })
                        {
                            length = Math.Min(width + 1, offset + length - left);
                            offset = left;
                        }
                        else if (literal is not null)
                        {
                            // Scan the non-overlapping prefix just once, even for disjoint bidi spans.
                            while (last + 1 < spans.Length && spans[last + 1].Offset <= offset + length) last++;
                            length = Math.Min(length, spans[last].Offset - offset + spans[last].Length + literal.Pattern.Length + 1);
                        }
                        var text = snapshot.GetTextAsMemory(offset, length);
                        foreach (var match in regex.EnumerateMatches(text.Span))
                        {
                            token.ThrowIfCancellationRequested();
                            while (i < last && offset + match.Index > left + width) (left, width) = spans[++i];
                            if (offset + match.Index > left + width) break;
                            if (match.Length == 0 || offset + match.Index + match.Length <= left) continue;
                            matches.Add(new(offset + match.Index, match.Length));
                            if (matches.Count == TextOperations.MaximumHighlights) break;
                        }
                        i = last;
                        if (matches.Count == TextOperations.MaximumHighlights
                            || literal is null && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds > 25) break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (RegexMatchTimeoutException) { timedOut = true; }
            dispatcher.Post(() =>
            {
                request.Dispose();
                if (!ReferenceEquals(_pending, request)) return;
                _pending = null;
                _regexText = cachedText;
                if (!token.IsCancellationRequested && ReferenceEquals(_editor.Document?.Version, version))
                {
                    Ranges = matches;
                    _complete = timedOut;
                }
                else _spans = null;
                EditorSelection.InvalidateHighlights(view);
            });
        });
    }

    public bool OnlyCurrent { get; set; }
    public (int Offset, int Length)? Current
    {
        get;
        set
        {
            field = value;
            UpdateCurrentSelection();
        }
    }
    public KnownLayer Layer => KnownLayer.Selection;

    private void UpdateCurrentSelection()
    {
        _editor.TextArea.Classes.Set("search-current", Current is { Length: > 0 } current
            && _editor.SelectionStart == current.Offset && _editor.SelectionLength == current.Length);
    }

    public void Draw(TextView view, DrawingContext drawingContext)
    {
        if (!view.VisualLinesValid || view.VisualLines.Count == 0 || _editor.Document is not { } document
            || (Pattern is null || OnlyCurrent) && Current is not { Length: > 0 })
        {
            return;
        }

        var firstRow = EditorSelection.FirstWrappedRow(view);
        var all = new BackgroundGeometryBuilder();
        if (Pattern is { } regex && !OnlyCurrent)
        {
            var first = view.VisualLines[0].FirstDocumentLine.Offset;
            if (firstRow is { Column: > 0 } row) first += row.Line.GetRelativeOffset(row.Column);
            var end = LastVisibleOffset(view, firstRow);
            RequestVisibleMatches(view, document, regex, first, end);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var match in Ranges)
            {
                if (match.Index + match.Length <= first) continue;
                if (match.Index > end) break;
                AddHighlight(all, match.Index, match.Length);
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds > 25) break;
            }
        }

        if (all.CreateGeometry() is { } matches)
        {
            drawingContext.DrawGeometry(FocusTheme.Match, FocusTheme.MatchOutline, matches);
        }

        if (Current is { Length: > 0 } current && current.Offset + current.Length <= document.TextLength)
        {
            var active = new BackgroundGeometryBuilder();
            AddHighlight(active, current.Offset, current.Length);
            if (active.CreateGeometry() is { } selected)
            {
                drawingContext.DrawGeometry(FocusTheme.CurrentMatch, FocusTheme.CurrentMatchOutline, selected);
            }
        }

        void AddHighlight(BackgroundGeometryBuilder builder, int offset, int length)
        {
            // AddSegment walks every wrapped row before the time check can run.
            foreach (var rect in EditorSelection.GetViewportSelectionRectangles(view, new(offset, offset + length), false, firstRow))
                builder.AddRectangle(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }
    }

    private static int LastVisibleOffset(TextView view, EditorSelection.WrappedRow? firstRow)
    {
        var line = view.VisualLines[^1];
        if (line.TextLines.Count > 1)
        {
            // Use the same one-row margin and heights as the selection geometry.
            var start = firstRow is { } row && row.Line == line ? row : new EditorSelection.WrappedRow(line, 0, 0, line.VisualTop);
            var top = start.Top;
            var column = start.Column;
            var bottom = view.ScrollOffset.Y + view.Bounds.Height + view.DefaultLineHeight;
            for (var i = start.Index; i < line.TextLines.Count; i++)
            {
                if (top > bottom) return line.FirstDocumentLine.Offset + line.GetRelativeOffset(column);
                var textLine = line.TextLines[i];
                top += Math.Max(textLine.Height, view.DefaultLineHeight);
                column += textLine.Length;
            }
        }
        return line.LastDocumentLine.EndOffset;
    }

    // Keep an off-screen prefix of one dense line from consuming the entire page of highlights.
    private static (int Offset, int Length)[] ClipLines(TextView view, TextDocument document, (int Offset, int Length)[] lines,
        int firstVisible, int lastVisible)
    {
        if (lines.Sum(line => line.Length + 1) <= TextOperations.MaximumHighlights) return lines;
        var spans = lines;
        if (firstVisible > lines[0].Offset || lastVisible < lines[^1].Offset + lines[^1].Length)
        {
            // A wrapped visual line can cross several folds. Either viewport edge
            // can fall in an interior span or in the gap between spans.
            var first = 0;
            var end = lines.Length;
            while (first < end && lines[first].Offset + lines[first].Length < firstVisible) first++;
            while (end > first && lines[end - 1].Offset > lastVisible) end--;
            if (first == end) return [];
            spans = lines[first..end];
            var start = Math.Max(firstVisible, spans[0].Offset);
            spans[0] = (start, spans[0].Offset + spans[0].Length - start);
            var last = spans[^1];
            spans[^1] = (last.Offset, Math.Min(last.Length, lastVisible - last.Offset));
        }
        List<(int Offset, int Length)>? clipped = null;
        var index = 0;
        var slot = 0;
        foreach (var visual in view.VisualLines)
        {
            var line = visual.FirstDocumentLine;
            if (visual.TextLines.Count != 1) continue;
            var row = visual.TextLines[0];
            if (row.WidthIncludingTrailingWhitespace <= view.Bounds.Width && view.ScrollOffset.X == 0) continue;
            var y = visual.VisualTop + 1;
            var x = view.ScrollOffset.X;
            var rightX = x + view.Bounds.Width;
            var last = visual.LastDocumentLine;
            if (view.GetPositionFloor(new Point(x, y)) is not { } left
                || view.GetPositionFloor(new Point(rightX, y)) is not { } right
                || Math.Min(left.Line, right.Line) < line.LineNumber || Math.Max(left.Line, right.Line) > last.LineNumber) continue;
            // A folded row can start and end on different physical lines. Use offsets
            // relative to its first line, just like VisualLine.GetRelativeOffset.
            int Column(int number, int column) => number == line.LineNumber ? column
                : document.GetLineByNumber(number).Offset - line.Offset + column;
            var leftColumn = Column(left.Line, left.Column);
            var rightColumn = Column(right.Line, right.Column);
            var length = last.EndOffset - line.Offset;
            var start = Math.Clamp(Math.Min(leftColumn, rightColumn) - 2, 0, length);
            var end = Math.Min(length, Math.Max(leftColumn, rightColumn));
            var bidi = row.TextRuns.Any(run => run is ShapedTextRun { ShapedBuffer.BidiLevel: > 0 });
            if (line == last && !bidi)
            {
                // The ordinary one-span case needs no list or sorting.
                slot = Math.Max(slot, index);
                while (spans[slot].Offset < line.Offset) slot++;
                if (ReferenceEquals(spans, lines)) spans = lines.ToArray();
                spans[slot] = (line.Offset + start, end - start);
                continue;
            }

            clipped ??= new(spans.Length);
            while (index < spans.Length && spans[index].Offset < line.Offset) clipped.Add(spans[index++]);
            if (bidi)
            {
                // A visible LTR prefix can touch the logical end of a long RTL run.
                // Keep the gap off-screen so its matches cannot consume the budget.
                var visible = new List<(int Start, int End)>();
                foreach (var bounds in row.GetTextBounds(0, visual.VisualLength))
                {
                    if (bounds.TextRunBounds is not { } runs) continue;
                    var rtl = bounds.FlowDirection == FlowDirection.RightToLeft;
                    foreach (var run in runs)
                    {
                        if (run.Rectangle.Right <= x || run.Rectangle.Left >= rightX) continue;
                        var from = visual.GetRelativeOffset(run.TextSourceCharacterIndex);
                        var to = visual.GetRelativeOffset(run.TextSourceCharacterIndex + run.Length);
                        if (rtl ? run.Rectangle.Right > rightX : run.Rectangle.Left < x)
                            from = Math.Max(from, (rtl ? rightColumn : leftColumn) - 2);
                        if (rtl ? run.Rectangle.Left < x : run.Rectangle.Right > rightX)
                            to = Math.Min(to, rtl ? leftColumn : rightColumn);
                        if (from < to) visible.Add((from, to));
                    }
                }
                if (visible.Count > 0)
                {
                    visible.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                    (start, end) = visible[0];
                    for (var i = 1; i < visible.Count; i++)
                    {
                        if (visible[i].Start > end)
                        {
                            AddVisible(start, end);
                            start = visible[i].Start;
                        }
                        end = Math.Max(end, visible[i].End);
                    }
                }
            }
            AddVisible(start, end);
            while (index < spans.Length && spans[index].Offset <= last.EndOffset) index++;

            // Intersect ordered screen intervals with the non-folded pieces. A
            // single physical span can contribute to more than one bidi interval.
            void AddVisible(int from, int to)
            {
                from += line.Offset;
                to += line.Offset;
                while (index < spans.Length && spans[index].Offset <= to)
                {
                    var (offset, width) = spans[index];
                    var begin = Math.Max(from, offset);
                    var limit = Math.Min(to, offset + width);
                    if (begin <= limit) clipped.Add((begin, limit - begin));
                    if (offset + width > to) break;
                    index++;
                }
            }
        }
        if (clipped is null) return spans;
        while (index < spans.Length) clipped.Add(spans[index++]);
        return clipped.ToArray();
    }

    private static (int Offset, int Length)[] VisibleDocumentLines(TextView view, TextDocument document,
        int maxLength, out (int Offset, int Length)[] spans)
    {
        var lines = new List<(int Offset, int Length)>(view.VisualLines.Count);
        List<(int Offset, int Length)>? visible = null;
        foreach (var visual in view.VisualLines)
        {
            var first = visual.FirstDocumentLine;
            var line = first;
            var start = first.Offset;
            if (first != visual.LastDocumentLine)
            {
                // Keep physical line boundaries for non-overlapping search, but only
                // charge the highlight budget for text between collapsed sections.
                visible ??= [.. lines];
                foreach (var element in visual.Elements)
                {
                    var offset = first.Offset + element.RelativeTextOffset;
                    var next = offset + element.DocumentLength;
                    if (next <= line.EndOffset) continue;
                    if (start < offset && line.Length <= maxLength)
                    {
                        lines.Add((line.Offset, line.Length));
                        // Replay includes the right endpoint, normally the newline.
                        visible.Add((start, offset - 1 - start));
                    }
                    line = document.GetLineByOffset(next);
                    start = next;
                }
            }
            if (line.Length > maxLength) continue;
            lines.Add((line.Offset, line.Length));
            visible?.Add((start, line.EndOffset - start));
        }
        var physical = lines.ToArray();
        spans = visible?.ToArray() ?? physical;
        return physical;
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RustText.Demo.Editor;

namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    private readonly TextBox _filteredLogText = new()
    {
        Classes = { "focus-log-editor" },
        IsReadOnly = true,
        AcceptsReturn = true,
        FontFamily = FocusTheme.DefaultLogFont,
        FontSize = FocusTheme.EditorFontSize,
        IsInactiveSelectionHighlightEnabled = true,
        Padding = new Thickness(8, 6),
        Background = FocusTheme.Editor,
        Foreground = FocusTheme.Text,
        TextWrapping = TextWrapping.NoWrap,
    };
    private readonly TextBlock _filterStatus = SearchBar.Status();
    private LogLevelFilterPanel? _levelFilter;
    private LogLevelBands? _filteredLevelBands;
    private CancellationTokenSource? _filterReading;
    private readonly Stack<FilterCursor> _filterHistory = new();
    private FilterCursor _filterCurrent;
    private FilterCursor? _filterNext;
    private bool _levelFilterOpen;
    private long _filterGeneration;
    private long _filterSnapshotLength;
    private int _sourceSelectionStart;
    private int _sourceSelectionEnd;
    private int _sourceCaretIndex;
    private long?[] _filteredSourceLineNumbers = [];
    private FilterPage? _filteredPage;
    private ScrollViewer? _filteredLogScrollViewer;
    private long _noFilteredMatchesBefore;

    private LogLevel SearchLevels => _levelFilterOpen ? _levelFilter!.SelectedLevels : LogLevel.All;
    internal TextBox VisibleLogText => SearchLevels == LogLevel.All ? _logText : _filteredLogText;

    private sealed record FilterScroll(FilterPage Page, bool Forward, TextScrollAnchor Text, ScrollOverlap Keep,
        Func<bool>? DragStillAtEdge);

    private Grid BuildLevelFilterViewport()
    {
        AutomationProperties.SetAutomationId(_filteredLogText, "LogLevelFilterResults");
        AutomationProperties.SetName(_filteredLogText, Ui.Text("Строки лога с выбранными уровнями"));
        AutomationProperties.SetAutomationId(_filterStatus, "LogLevelFilterStatus");
        var textLayer = new Grid { Background = FocusTheme.Editor };
        textLayer.Children.Add(_filteredLogText);
        _filteredLevelBands = new LogLevelBands(_filteredLogText) { IsHitTestVisible = false, ClipToBounds = true };
        textLayer.Children.Add(_filteredLevelBands);
        _filteredLogText.LayoutUpdated += OnFilteredLogTextLayoutUpdated;
        _levelFilter = new LogLevelFilterPanel();
        _levelFilter.LevelsChanged += OnFilterLevelsChanged;
        _levelFilter.CloseRequested += CloseInlineLevelFilter;
        _filterStatus.IsVisible = false;
        return textLayer;
    }

    internal void OpenInlineLevelFilter()
    {
        if (_closed || _levelFilterOpen || !CanFilterLevels || _levelFilterViewport is null || _levelFilter is null) return;
        _levelFilterOpen = true;
        _filterHistory.Clear();
        _filterNext = null;
        _filteredLogText.FontSize = _logText.FontSize;
        _levelFilter!.IsVisible = true;
        _levelFilterButton.Content = Ui.Text("Закрыть уровни");
        RefreshButtons();
    }

    private void CloseInlineLevelFilter()
    {
        _filterReading?.Cancel();
        _filterReading?.Dispose();
        _filterReading = null;
        if (!_levelFilterOpen) return;
        var wasFiltered = SearchLevels != LogLevel.All;
        _filterGeneration++;
        _levelFilterOpen = false;
        if (_levelFilter is not null) _levelFilter.IsVisible = false;
        ShowSourceViewport();
        if (_levelFilter is not null) _levelFilter.SetLevels(LogLevel.All);
        _filteredLogText.Text = string.Empty;
        _filteredLevelBands?.SetEditedText(string.Empty);
        _filterHistory.Clear();
        _filterNext = null;
        _levelFilterButton.Content = Ui.Text("Уровни…");
        if (wasFiltered) OnSearchLevelsChanged();
        RefreshButtons();
    }

    private void OnFilterLevelsChanged()
    {
        if (!_levelFilterOpen || _levelFilter is null) return;
        _filterGeneration++;
        var filtered = _levelFilter.SelectedLevels != LogLevel.All;
        if (filtered) ShowFilteredViewport();
        else ShowSourceViewport();
        OnSearchLevelsChanged();
        RefreshButtons();
        _filterReading?.Cancel();
        if (!filtered)
        {
            _filterNext = null;
            _filterHistory.Clear();
            _filterStatus.Text = string.Empty;
            RefreshButtons();
            return;
        }
        _filterHistory.Clear();
        _ = LoadFilteredPageAsync(new FilterCursor(_hiddenOffset));
    }

    private void OnSearchLevelsChanged()
    {
        _workspaceSearchMatch = null;
        ScheduleSearch();
        SearchLevelsChanged?.Invoke();
    }

    private Task RefreshAppendedFilterAsync()
    {
        if (_levelFilterViewport?.IsVisible != true || _filterReading is not null
            || _filteredPage is not { } page || _filterSnapshotLength >= _fileStamp.Length)
            return Task.CompletedTask;

        if (page.Next is null) return LoadFilteredPageAsync(page.Tail, page);
        _filterSnapshotLength = _fileStamp.Length;
        UpdateFilteredMinimap(page);
        return Task.CompletedTask;
    }

    private bool CanReadEarlierMatches => _filteredPage is { Rows.Count: > 0 }
        && _filterCurrent.Offset > Math.Max(_hiddenOffset, _noFilteredMatchesBefore);

    private async Task LoadFilteredPageAsync(FilterCursor cursor, FilterPage? previous = null, FilterScroll? scroll = null,
        bool readBefore = false, LogSearchSnapshot? search = null, int minimumCharacters = 0,
        CancellationToken searchToken = default)
    {
        if (_closed || _levelFilter is null) return;
        _filterReading?.Cancel();
        _filterReading?.Dispose();
        var reading = searchToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(searchToken) : new CancellationTokenSource();
        _filterReading = reading;
        var token = reading.Token;
        var generation = ++_filterGeneration;
        var scrollingStatus = Ui.Text("Поиск соседних совпадений…");
        var oldStatus = _filterStatus.Text;
        if (scroll is not null) _filterStatus.Text = scrollingStatus;
        var reset = previous is null && scroll is null && !readBefore && search is null;
        if (reset)
        {
            _filterCurrent = cursor;
            if (cursor.Offset == _hiddenOffset) _noFilteredMatchesBefore = 0;
        }
        _filterNext = null;
        // A re-entrant click must not see enabled navigation while the old text is being cleared.
        RefreshButtons();
        if (reset)
        {
            _filteredLogText.Text = string.Empty;
            _filteredSourceLineNumbers = [];
            _filteredPage = null;
            _lineGutterText.Text = string.Empty;
            RefreshLineCount();
            _filterStatus.Text = _levelFilter.SelectedLevels == 0 ? Ui.Text("Выберите уровень") : Ui.Text("Поиск по логу…");
        }
        if (_levelFilter.SelectedLevels == 0)
        {
            _filterReading = null;
            reading.Dispose();
            RefreshButtons();
            return;
        }
        var searchStamp = search is not null && search.Length >= _fileStamp.Length ? search : null;
        var stamp = searchStamp?.Stamp ?? _fileStamp;
        var dataGeneration = _dataGeneration;
        var originalDigest = searchStamp?.PrefixWitness ?? _observedDigest;
        var encoding = _reader.Encoding;
        var levels = SearchLevels;
        var firstOffset = _hiddenOffset;
        void CancelAbandonedRead()
        {
            if (ReferenceEquals(_filterReading, reading) && scroll?.DragStillAtEdge?.Invoke() == false)
                reading.Cancel();
        }
        if (scroll?.DragStillAtEdge is not null) _filteredSelection.PointerChanged += CancelAbandonedRead;
        try
        {
            var (page, scrollIndex) = await Task.Run(() =>
            {
                using var file = LogDataReader.Open(_path);
                var reader = new LogDataReader(file, encoding);
                var now = FileStamp.Read(_path, file);
                if (now != stamp && !(now.Identity == stamp.Identity && now.Length > stamp.Length && originalDigest is not null
                    && originalDigest.AsSpan().SequenceEqual(reader.ComputeBookmarkDigest(stamp.Length))))
                    throw new IOException(Ui.Text("Файл изменился. Закройте фильтр и повторите попытку."));
                var sourceLine = cursor.SourceLine ?? (cursor.Offset < reader.PreambleLength
                    ? 1 : FindLineNumber(reader, cursor.Offset, token));
                var start = cursor with { SourceLine = sourceLine };
                if (readBefore)
                    return (new FilterPage(LogLevelFilter.ReadBefore(reader, firstOffset, start, levels, token), start), 0);
                if (scroll is { Forward: false } backward)
                    return PrependFilteredRows(backward, LogLevelFilter.ReadBefore(reader, firstOffset, start, levels, token));
                // The last frame may not be a complete line yet. Keep earlier results and reread that frame.
                var prefix = previous?.Rows.Where(row => row.StartOffset < cursor.Offset).ToList();
                IEnumerable<LogRow> ReadRows(long offset, CancellationToken token) =>
                    LogLevelFilter.FileRows(reader, offset, stamp.Length, token);
                var result = LogLevelFilter.Read(ReadRows, start, levels, token, prefix,
                    Math.Max(LogLevelFilter.PageRows, previous?.Rows.Count ?? 0),
                    Math.Max(LogDataReader.DefaultPageBytes, previous?.Rows.Sum(row => row.Text.Length) ?? minimumCharacters));
                if (scroll is not { } forward) return (result, 0);
                if (result.Rows.Count == 0) return (forward.Page with { Next = null }, forward.Text.First);
                result.Rows.InsertRange(0, forward.Page.Rows.Skip(forward.Keep.Index));
                return (result, Math.Max(0, forward.Text.First - forward.Keep.Start));
            }, token);
            if (reading.IsCancellationRequested || generation != _filterGeneration || dataGeneration != _dataGeneration || _closed
                || !_levelFilterOpen || _levelFilterViewport?.IsVisible != true || scroll?.DragStillAtEdge?.Invoke() == false) return;
            if (search is not null)
            {
                if (!IsSearchSnapshotCurrent(search)) return;
                if (_filteredPage is { Rows.Count: > 0 } && _filterCurrent.Offset != cursor.Offset)
                    _filterHistory.Push(_filterCurrent);
                _filterCurrent = cursor;
            }
            ScrollSelection? selection = null;
            if (readBefore && page.Rows.Count == 0)
            {
                _noFilteredMatchesBefore = cursor.Offset;
                return;
            }
            if (readBefore) _filterCurrent = CursorAt(page.Rows[0]);
            if (reset && cursor.Offset == firstOffset && page.Rows.Count > 0) _noFilteredMatchesBefore = page.Rows[0].StartOffset;
            if (scroll is { } pending)
            {
                if (ReferenceEquals(page, pending.Page))
                {
                    _noFilteredMatchesBefore = cursor.Offset;
                    return;
                }
                if (_filteredLogScrollViewer is not { } view || !AtFilteredScrollEdge(view, pending.Forward)) return;
                if (!TryKeepScrollSelection(_filteredLogText, pending.Keep,
                    pending.Forward ? -pending.Keep.Start : scrollIndex - pending.Text.First, out selection,
                    limitReached: page.Rows.Count > LogDataReader.MaximumPageSize
                        || page.Rows.Sum(row => row.Text.Length) > LogDataReader.MaximumPageBytes)) return;
                if (pending.Page.Rows.Count == 0 || page.Rows[0].StartOffset != pending.Page.Rows[0].StartOffset)
                    _filterHistory.Clear(); // The wheel left the button's page; Back now reads from the first visible match.
                _filterCurrent = CursorAt(page.Rows[0]);
            }
            _filterSnapshotLength = stamp.Length;
            if (previous is null && scroll is null) new ScrollSelection(0, 0, 0).Restore(_filteredLogText);
            if ((previous ?? scroll?.Page) is not { } old || !page.Rows.SequenceEqual(old.Rows))
                _filteredLogText.Text = _filteredLevelBands?.SetFilteredPage(page) ?? string.Empty;
            selection?.Restore(_filteredLogText);
            _filteredPage = page;
            UpdateFilteredLineGutter(page);
            UpdateFilteredMinimap(page);
            _ = RefreshFilteredLineNumbersAsync();
            _filterNext = page.Next;
            _filterStatus.Text = page.Rows.Count == 0 ? Ui.Text("Совпадений нет") : page.Rows[0].SourceLine is { } line
                ? Ui.Format($"От строки {LineNumbers.Format(line)}") : Ui.Format($"От байта {LineNumbers.Format(page.Rows[0].StartOffset)}");
            if (scroll is { } moved)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_filterGeneration != generation || _filteredLogScrollViewer is not { } view) return;
                    var y = ResolveScrollAnchor(_filteredLogText, view, moved.Text, scrollIndex);
                    view.Offset = new Vector(view.Offset.X, y);
                    _filteredSelection.QueueSelectionUpdate();
                }, DispatcherPriority.Loaded);
            }
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (!reading.IsCancellationRequested && generation == _filterGeneration)
                _filterStatus.Text = FormatFilterReadError(error);
        }
        finally
        {
            if (scroll?.DragStillAtEdge is not null) _filteredSelection.PointerChanged -= CancelAbandonedRead;
            if (ReferenceEquals(_filterReading, reading))
            {
                if ((scroll is not null || readBefore || search is not null) && generation == _filterGeneration)
                {
                    _filterNext = _filteredPage?.Next;
                    if (_filterStatus.Text == Ui.TranslateLabel(scrollingStatus))
                        _filterStatus.Text = oldStatus is null ? null : Ui.TranslateLabel(oldStatus);
                }
                _filterReading = null;
                reading.Dispose();
                // A cancelled jump can have replaced the initial read before it produced a page.
                if (search is not null && token.IsCancellationRequested && generation == _filterGeneration && _filteredPage is null)
                    _ = LoadFilteredPageAsync(new FilterCursor(_hiddenOffset));
                else
                    RefreshButtons();
            }
        }
    }

    internal static string FormatFilterReadError(Exception error) =>
        Ui.Format($"Не удалось прочитать лог. {Ui.TranslateLabel(error.Message)}");

    private static FilterCursor CursorAt(FilterRow row) => new(row.StartOffset, row.Level, row.SourceLine, row.RelativeLine);

    private static bool AtFilteredScrollEdge(ScrollViewer view, bool forward) =>
        forward ? view.Offset.Y >= view.ScrollBarMaximum.Y - 1 : view.Offset.Y <= 1;

    private static (FilterPage Page, int TextIndex) PrependFilteredRows(FilterScroll scroll, List<FilterRow> earlier)
    {
        var page = scroll.Page;
        if (earlier.Count == 0) return (page, 0);
        if (page.Rows.Count == 0) return (page with { Rows = earlier }, -1);
        var prefixLength = earlier.Sum(row => row.Text.Length)
            + (earlier.Skip(1).Count(row => !row.Continuation) + (page.Rows[0].Continuation ? 0 : 1)) * Environment.NewLine.Length;
        earlier.AddRange(page.Rows.Take(scroll.Keep.Index));
        var next = scroll.Keep.Index < page.Rows.Count ? CursorAt(page.Rows[scroll.Keep.Index]) : page.Next;
        return (page with { Rows = earlier, Next = next }, prefixLength + scroll.Text.First);
    }

    private bool TryContinueFilteredScroll(double wheel, Func<bool>? dragStillAtEdge = null)
    {
        if (_filterReading is not null || _filteredPage is not { } page || _filteredLogScrollViewer is not { } view) return false;
        var forward = wheel < 0;
        if (!AtFilteredScrollEdge(view, forward)) return false;
        var start = page.Rows.Count == 0 ? _filterCurrent : CursorAt(page.Rows[0]);
        if (forward ? _filterNext is null : start.Offset <= Math.Max(_hiddenOffset, _noFilteredMatchesBefore)) return false;
        var anchor = GetTextScrollAnchor(_filteredLogText, view, -wheel);
        if (anchor is null && page.Rows.Count > 0) return false;
        var text = anchor ?? new TextScrollAnchor(0, 0, view.Offset.Y, 0, 0);
        var length = _filteredLogText.Text?.Length ?? 0;
        var dragging = IsDraggingSelection(_filteredLogText);
        var overlapRows = dragging ? LogDataReader.MaximumPageSize - LogLevelFilter.PageRows : LogLevelFilter.PageRows;
        var overlapCharacters = dragging ? LogDataReader.MaximumPageBytes - LogDataReader.DefaultPageBytes : LogDataReader.DefaultPageBytes;
        var retained = _filteredLogText.SelectionStart != _filteredLogText.SelectionEnd || dragging
            ? text.IncludeSelection(_filteredLogText.SelectionStart, _filteredLogText.SelectionEnd) : text;
        var keep = FindScrollOverlap(page.Rows, retained, forward, length, row => row.Text.Length, row => row.Continuation,
            (i, position) => forward
                ? page.Rows.Count - i <= overlapRows && length - position <= overlapCharacters
                : i < overlapRows && position <= overlapCharacters);
        _ = LoadFilteredPageAsync(forward ? _filterNext!.Value : start, scroll: new FilterScroll(page, forward, text, keep, dragStillAtEdge));
        return true;
    }

    private async Task NavigateFilteredAsync(bool forward)
    {
        if (_filterReading is not null || !_levelFilterOpen || _levelFilterViewport?.IsVisible != true) return;
        if (forward)
        {
            if (_filterNext is not { } next) return;
            _filterHistory.Push(_filterCurrent);
            await LoadFilteredPageAsync(next);
        }
        else if (_filterHistory.TryPop(out var previous)) await LoadFilteredPageAsync(previous);
        else if (CanReadEarlierMatches) await LoadFilteredPageAsync(_filterCurrent, readBefore: true);
    }

    private void UpdateFilteredLineGutter(FilterPage page)
    {
        var lineNumbers = new List<long?>(page.Rows.Count);
        foreach (var row in page.Rows)
        {
            if (lineNumbers.Count == 0 || !row.Continuation)
                lineNumbers.Add(row.SourceLine);
        }
        _filteredSourceLineNumbers = [.. lineNumbers];
        UpdateLineGutterText();
        RefreshLineCount();
    }

    private async Task RefreshFilteredLineNumbersAsync()
    {
        if (_levelFilterViewport?.IsVisible != true || _filteredPage is not { Rows.Count: > 0 } page
            || page.Rows[0].StartOffset > _indexedTo || !page.Rows.Any(row => row.SourceLine is null)) return;

        var reader = _reader;
        var generation = _filterGeneration;
        try
        {
            var first = page.Rows[0];
            var firstLine = first.SourceLine
                ?? await Task.Run(() => FindLineNumber(reader, first.StartOffset, _closing.Token), _closing.Token);
            if (firstLine is null || _closed || generation != _filterGeneration
                || !ReferenceEquals(reader, _reader) || !ReferenceEquals(page, _filteredPage)
                || _levelFilterViewport?.IsVisible != true) return;
            var rows = page.Rows.Select(row => row with
            {
                SourceLine = row.SourceLine ?? (firstLine + row.RelativeLine - first.RelativeLine)
            }).ToList();
            _filteredPage = page with { Rows = rows };
            UpdateFilteredLineGutter(_filteredPage);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_closed || !ReferenceEquals(reader, _reader)) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!_closed && generation == _filterGeneration && ReferenceEquals(reader, _reader))
                _filterStatus.Text = Ui.Format($"Не удалось уточнить номера строк. {Ui.TranslateLabel(error.Message)}");
        }
    }

    private void OnFilteredLogTextLayoutUpdated(object? sender, EventArgs e)
    {
        if (_levelFilterViewport?.IsVisible != true) return;
        var scrollViewer = _filteredLogText.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        AttachFilteredScrollViewer(scrollViewer);
        if (_wordWrap) UpdateLineGutterText();
        SyncFilteredViewport();
    }

    private void AttachFilteredScrollViewer(ScrollViewer? scrollViewer)
    {
        if (ReferenceEquals(scrollViewer, _filteredLogScrollViewer)) return;
        if (_filteredLogScrollViewer is not null) _filteredLogScrollViewer.ScrollChanged -= OnFilteredScrollChanged;
        _filteredLogScrollViewer = scrollViewer;
        if (scrollViewer is not null) scrollViewer.ScrollChanged += OnFilteredScrollChanged;
    }

    private void OnFilteredScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        _filteredLevelBands?.InvalidateVisual();
        SyncFilteredViewport();
    }

    private void SyncFilteredViewport()
    {
        if (_levelFilterViewport?.IsVisible == true && _filteredLogScrollViewer is { Viewport.Height: > 0 } scrollViewer)
        {
            _lineGutterScrollViewer.Height = scrollViewer.Viewport.Height;
            _lineGutterText.MinHeight = scrollViewer.Extent.Height;
            _lineGutterScrollViewer.Offset = new Vector(0, scrollViewer.Offset.Y);
            if (_filteredPage is { Rows.Count: > 0 } page) UpdateFilteredMinimap(page);
        }
    }

    private void UpdateFilteredMinimap(FilterPage page)
    {
        if (_filterSnapshotLength <= _hiddenOffset) return;
        var range = Math.Max(1, _filterSnapshotLength - _hiddenOffset);
        if (page.Rows.Count == 0)
        {
            var offset = Math.Clamp(_filterCurrent.Offset - _hiddenOffset, 0, range);
            var markerStart = offset / (double)range;
            _minimap.UpdateViewport(markerStart, Math.Min(1, markerStart + 1d / range));
            return;
        }
        var visible = _filteredLogScrollViewer is { } scroll ? _filteredLevelBands?.VisibleFilteredOffsets(scroll) : null;
        var (start, end) = visible ?? (page.Rows[0].StartOffset, page.Rows[^1].EndOffset);
        _minimap.UpdateViewport((start - _hiddenOffset) / (double)range, (end - _hiddenOffset) / (double)range);
    }

    private async Task NavigateFilteredMinimapAsync(double ratio, LogDataReader reader, long request, CancellationToken token)
    {
        if (_filterSnapshotLength <= _hiddenOffset) return;
        var length = _filterSnapshotLength;
        var available = length - _hiddenOffset;
        var generation = _filterGeneration;
        try
        {
            var aligned = await Task.Run(() =>
            {
                var target = ratio >= 1
                    ? reader.GetPreviousPageOffset(length, token)
                    : _hiddenOffset + (long)(available * Math.Clamp(ratio, 0, 1));
                return reader.AlignToNextLine(target, length, token);
            }, token);
            if (_closed || request != _minimapRequest || generation != _filterGeneration
                || _levelFilterViewport?.IsVisible != true || !ReferenceEquals(reader, _reader)) return;
            if (_filterCurrent.Offset != aligned) _filterHistory.Push(_filterCurrent);
            await LoadFilteredPageAsync(new FilterCursor(Math.Clamp(aligned, _hiddenOffset, length)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_closed || !ReferenceEquals(reader, _reader)) { }
        catch (IOException error)
        {
            if (!_closed && request == _minimapRequest)
                SetStatus(Ui.Format($"Переход по миникарте остановлен. {Ui.TranslateLabel(error.Message)}"));
        }
    }

    private void ShowFilteredViewport()
    {
        if (_levelFilterViewport is null || _levelFilterViewport.IsVisible) return;
        _sourceSelectionStart = _logText.SelectionStart;
        _sourceSelectionEnd = _logText.SelectionEnd;
        _sourceCaretIndex = _logText.CaretIndex;
        _lineGutterScrollViewer.IsVisible = true;
        _logText.IsVisible = false;
        if (_pageEditor is not null) _pageEditor.IsVisible = false;
        _levelBands.IsVisible = false;
        _verticalLogScrollbar.IsVisible = false;
        _filterStatus.IsVisible = true;
        _lineGutterScrollViewer.VerticalAlignment = VerticalAlignment.Top;
        ((Grid)_contentViewport!.Children[0]).Children.Add(_levelFilterViewport);
        _levelFilterViewport.IsVisible = true;
    }

    private void ShowSourceViewport()
    {
        if (_levelFilterViewport is null || _contentViewport is null) return;
        var wasFiltered = _levelFilterViewport.IsVisible;
        if (!wasFiltered) return;
        _levelFilterViewport.IsVisible = false;
        ((Grid)_contentViewport.Children[0]).Children.Remove(_levelFilterViewport);
        _filterStatus.IsVisible = false;
        _filteredPage = null;
        _filteredSourceLineNumbers = [];
        AttachFilteredScrollViewer(null);
        _lineGutterScrollViewer.Height = double.NaN;
        _lineGutterScrollViewer.VerticalAlignment = VerticalAlignment.Stretch;
        _lineGutterText.MinHeight = 0;
        _logText.IsVisible = _pageEdit is null;
        if (_pageEditor is not null) _pageEditor.IsVisible = _pageEdit is not null;
        _lineGutterScrollViewer.IsVisible = _pageEdit is null;
        _levelBands.IsVisible = true;
        _verticalLogScrollbar.IsVisible = true;
        UpdateLineGutterText();
        RefreshLineCount();
        UpdateMinimapViewport();
        if (_pageEdit is not null) return;
        _logText.CaretIndex = Math.Clamp(_sourceCaretIndex, 0, _logText.Text?.Length ?? 0);
        _logText.SelectionStart = Math.Clamp(_sourceSelectionStart, 0, _logText.Text?.Length ?? 0);
        _logText.SelectionEnd = Math.Clamp(_sourceSelectionEnd, 0, _logText.Text?.Length ?? 0);
    }
}

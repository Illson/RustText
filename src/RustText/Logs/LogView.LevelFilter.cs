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
    private readonly Stack<(FilterCursor Cursor, long Generation)> _filterHistory = new();
    private long _recheckHistoryThrough;
    private FilterCursor _filterCurrent;
    private FilterCursor? _filterNext;
    private bool _levelFilterOpen;
    private long _filterGeneration;
    private long _filterPageGeneration;
    private long _filterSnapshotLength;
    private int _sourceSelectionStart;
    private int _sourceSelectionEnd;
    private int _sourceCaretIndex;
    private long?[] _filteredSourceLineNumbers = [];
    private FilterPage? _filteredPage;
    private LogIndexCache? _filterVersion;
    private long _recheckAfterFilterRead;
    private bool _recheckFilteredOffsets;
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

    private bool CanReadEarlierMatches => _filteredPage is not null
        && _filterCurrent.Offset > Math.Max(_hiddenOffset, _noFilteredMatchesBefore);

    private void RecheckFilteredPage()
    {
        if (_closed || !_autoRefresh || _levelFilterViewport?.IsVisible != true) return;
        if (_filterReading is not null)
        {
            // Let a pending jump finish. A change of levels supersedes this request.
            _recheckAfterFilterRead = _filterGeneration;
            return;
        }
        if (_filteredPage is not { } page) return;
        // Reclassify from the original cursor, including skipped lines before the first hit.
        // Keep the text, selection and Back stack until a replacement is ready.
        _ = LoadFilteredPageAsync(_filterCurrent with { SourceLine = null }, previous: page, recheck: true);
    }

    private bool FilteredRowsRewritten(FilterPage previous, FilterPage page)
    {
        // A recheck can fill in line numbers or extend a partial window after Back.
        // Only compare matches in the bytes covered by the old read.
        var end = previous.Next?.Offset ?? _filterSnapshotLength;
        var i = 0;
        var j = 0;
        while (i < previous.Rows.Count)
        {
            if (j == page.Rows.Count) return true;
            var old = previous.Rows[i++];
            var row = page.Rows[j++];
            if (old.StartOffset != row.StartOffset || old.Level != row.Level || old.Continuation != row.Continuation)
                return true;
            // Reading from the tail on append can split a long line at different
            // frame boundaries. Compare the overlapping text without joining it.
            var before = old.Text.AsSpan();
            var after = row.Text.AsSpan();
            while (old.EndOffset != row.EndOffset)
            {
                if (old.EndOffset < row.EndOffset)
                {
                    if (!after.StartsWith(before)) return true;
                    if (old.EndOffset == end) return false; // Extended last line or window.
                    if (i == previous.Rows.Count || !previous.Rows[i].Continuation) return true;
                    after = after[before.Length..];
                    old = previous.Rows[i++];
                    before = old.Text.AsSpan();
                }
                else
                {
                    if (!before.StartsWith(after)) return true;
                    if (row.EndOffset == page.Next?.Offset && j == page.Rows.Count) return false;
                    if (j == page.Rows.Count || !page.Rows[j].Continuation) return true;
                    before = before[after.Length..];
                    row = page.Rows[j++];
                    after = row.Text.AsSpan();
                }
            }
            if (!before.SequenceEqual(after)) return true;
        }
        return j < page.Rows.Count && page.Rows[j].StartOffset < end && page.Rows[j].EndOffset <= _filterSnapshotLength;
    }

    private static long ReadAfterBoundary(LogDataReader reader, FilterBoundary boundary, long length, CancellationToken token)
    {
        // A new line elsewhere in the window need not move this boundary. A search jump
        // only needs its own line start; a page also needs its last record to remain whole.
        if (!boundary.Continues && boundary.EndOffset <= length && reader.IsLineStart(boundary.EndOffset)
            && (boundary.LastRecord is not { } last || last.Matches(reader, boundary.EndOffset, token)))
            return boundary.EndOffset;

        var remaining = boundary.LinesBeforeLast;
        foreach (var row in LogLevelFilter.FileRows(reader, boundary.AnchorOffset, length, token))
        {
            // A continuation may now start a record, or ReadPage may skip an empty continuation.
            if (!row.StartsWithinLine && (boundary.StartsWithinLine || row.StartOffset > boundary.AnchorOffset))
            {
                if (remaining == 0) return row.StartOffset;
                remaining--;
            }
            // Keep the exact split inside an unchanged record, but stop at any earlier line break.
            if (boundary.Continues && row.EndOffset > boundary.EndOffset) return boundary.EndOffset;
            if (row.EndOffset >= boundary.EndOffset || (remaining == 0 && !row.IsTruncated)) return row.EndOffset;
        }
        return length;
    }

    private static LogLevel ReadContinuedLevel(LogDataReader reader, long lower, long offset, long length, CancellationToken token)
    {
        // A page can begin partway through a long record whose header was rewritten.
        // Only decode the block containing its header, not all the continuation frames.
        var start = offset;
        var end = offset;
        while (start > Math.Max(lower, reader.PreambleLength) && !reader.IsNewlineBefore(start))
        {
            end = start;
            start = Math.Max(lower, reader.GetPreviousPageOffset(end, token, fullBlock: true));
            if (start >= end) return LogLevel.Other;
        }
        if (start == offset) return LogLevel.Other;
        // The block boundary may be inside the severity token. Allow one extra frame for its header.
        end += Math.Min(LogDataReader.DefaultFrameBytes, length - end);
        var level = LogLevel.Other;
        foreach (var row in LogLevelFilter.FileRows(reader, start, end, token))
        {
            if (row.StartOffset >= offset) break;
            if (!row.StartsWithinLine) level = LogLevels.Classify(row.Text);
        }
        return level;
    }

    private async Task LoadFilteredPageAsync(FilterCursor cursor, FilterPage? previous = null, FilterScroll? scroll = null,
        bool readBefore = false, LogSearchSnapshot? search = null, int minimumCharacters = 0,
        CancellationToken searchToken = default, bool recheck = false, bool reuseCursor = false)
    {
        if (_closed || _levelFilter is null) return;
        _filterReading?.Cancel();
        _filterReading?.Dispose();
        var reading = searchToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(searchToken) : new CancellationTokenSource();
        _filterReading = reading;
        var token = reading.Token;
        var generation = ++_filterGeneration;
        // With refresh off, the displayed page stays frozen across an index rebuild.
        // Check its cursor on the first forward read, including a retry after cancelled scrolling.
        var recheckCursor = recheck || (scroll is { Forward: true } && _filterPageGeneration <= _recheckHistoryThrough);
        // A page reached via Next or Back inherits the previous header and line number.
        // A fresh version stamp would certify stale data if the header changed on pause.
        var inheritedVersion = _filterVersion;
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
            // Clearing the text synchronously publishes the current source line.
            _filteredSourceLineNumbers = [];
            _filteredPage = null;
            _filteredLogText.Text = string.Empty;
            _filterVersion = null;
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
        // Only a refresh accepted after this query may extend the requested page.
        // A longer stamp left over from before a truncation is not such an append.
        var searchStamp = search is not null && (search.ObservedStamp == _fileStamp || search.Length >= _fileStamp.Length)
            ? search : null;
        byte[]? pageSamples = null;
        var stamp = searchStamp?.Stamp ?? _fileStamp;
        var dataGeneration = _dataGeneration;
        var index = _lineIndex;
        var originalDigest = searchStamp?.PrefixWitness ?? _observedDigest;
        var encoding = _reader.Encoding;
        var levels = SearchLevels;
        var firstOffset = _hiddenOffset;
        // Only a fresh read can certify all rows. Appends and scrolling retain part of the old page.
        var captureVersion = _autoRefresh && !IsConsole && scroll is null && (previous is null || recheck);
        LogIndexCache? version = null;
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
                var read = new LogDataReader.PageRead(reader, stamp.Length, token);
                if (search is not null) pageSamples = ReadPageSamples(reader, read, search);
                if (captureVersion) version = reuseCursor ? inheritedVersion : LogIndexCache.Open(file, reader, stamp.Length);
                if (search is not null && cursor.Offset > Math.Max(firstOffset, reader.PreambleLength))
                {
                    // A jump to a search hit bypasses FilterCursor.After. Remember the physical
                    // lines immediately before it so a rewrite can move the start of the hit.
                    var anchor = Math.Max(Math.Max(firstOffset, reader.PreambleLength),
                        read.GetPreviousPageOffset(cursor.Offset));
                    var lines = read.ScanLineBreaks(new(anchor, 0), cursor.Offset).Lines;
                    if (lines > 0)
                        cursor = cursor with { Previous = new(anchor, cursor.Offset, cursor.RelativeLine - 1,
                            lines - 1, !reader.IsLineStart(anchor, read), false) };
                }
                if (recheckCursor)
                {
                    var offset = cursor.Previous is { } boundary
                        ? ReadAfterBoundary(reader, boundary, stamp.Length, token) : cursor.Offset;
                    if (offset > Math.Max(firstOffset, reader.PreambleLength) && !reader.IsNewlineBefore(offset))
                    {
                        // The saved byte may now be a line ending. ReadPage skips that empty continuation.
                        var first = reader.ReadPage(offset, 1, 16, 16, token, stamp.Length);
                        if (first.Rows.Count != 0) offset = first.Rows[0].StartOffset;
                    }
                    if (cursor.Previous is { } prior)
                        cursor = cursor with { RelativeLine = prior.RelativeLine + (reader.IsLineStart(offset) ? 1 : 0) };
                    cursor = cursor with { Offset = offset, SourceLine = null,
                        ContinuedLevel = ReadContinuedLevel(reader, firstOffset, offset, stamp.Length, token) };
                }
                var sourceLine = cursor.SourceLine ?? (cursor.Offset < reader.PreambleLength
                    ? 1 : FindLineNumber(read, cursor.Offset));
                var start = cursor with { SourceLine = sourceLine };
                if (readBefore)
                {
                    var earlier = LogLevelFilter.ReadBefore(reader, firstOffset, start, levels, token);
                    return (new FilterPage(earlier, start.After(earlier)), 0);
                }
                if (scroll is { Forward: false } backward)
                    return PrependFilteredRows(backward, LogLevelFilter.ReadBefore(reader, firstOffset, start, levels, token));
                // The last frame may not be a complete line yet. Keep earlier results and reread that frame.
                var prefix = recheck ? null : previous?.Rows.Where(row => row.StartOffset < cursor.Offset).ToList();
                IEnumerable<LogRow> ReadRows(long offset, CancellationToken token) =>
                    LogLevelFilter.FileRows(reader, offset, stamp.Length, token, search is null ? null : read);
                var result = LogLevelFilter.Read(ReadRows, start, levels, token, prefix,
                    Math.Max(LogLevelFilter.PageRows, previous?.Rows.Count ?? 0),
                    Math.Max(LogDataReader.DefaultPageBytes, previous?.Rows.Sum(row => row.Text.Length) ?? minimumCharacters));
                if (pageSamples is not null && (!pageSamples.AsSpan().SequenceEqual(ReadPageSamples(reader, read, search))
                    || read.WasTruncated)) pageSamples = null;
                if (scroll is not { } forward) return (result, 0);
                if (result.Rows.Count == 0) return (forward.Page with { Next = null }, forward.Text.First);
                result.Rows.InsertRange(0, forward.Page.Rows.Skip(forward.Keep.Index));
                return (result, Math.Max(0, forward.Text.First - forward.Keep.Start));
            }, token);
            if (reading.IsCancellationRequested || generation != _filterGeneration || dataGeneration != _dataGeneration || _closed
                || !_levelFilterOpen || _levelFilterViewport?.IsVisible != true || scroll?.DragStillAtEdge?.Invoke() == false) return;
            // A read already in flight can carry source numbers from a discarded index.
            if (index != _lineIndex && !ReferenceEquals(page, scroll?.Page))
            {
                cursor = cursor with { SourceLine = null };
                page = WithoutSourceLines(page);
            }
            if (search is not null)
            {
                if (!IsSearchPageCurrent(search, stamp.Length, pageSamples))
                {
                    search.Invalidated = true;
                    return;
                }
                if (_filteredPage is { Rows.Count: > 0 } && _filterCurrent.Offset != cursor.Offset)
                    _filterHistory.Push((_filterCurrent, _filterPageGeneration));
                _filterCurrent = cursor;
            }
            ScrollSelection? selection = null;
            if (readBefore && page.Rows.Count == 0)
            {
                _noFilteredMatchesBefore = cursor.Offset;
                return;
            }
            if (readBefore) _filterCurrent = CursorAt(page.Rows[0]);
            if (recheck)
            {
                if (previous is not null && FilteredRowsRewritten(previous, page))
                    InvalidateRewrittenSearch();
                _filterCurrent = cursor;
                _noFilteredMatchesBefore = 0;
            }
            if ((reset || recheck) && cursor.Offset == firstOffset && page.Rows.Count > 0)
                _noFilteredMatchesBefore = page.Rows[0].StartOffset;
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
            if (scroll is null && (previous is null || recheck)) _filterVersion = version;
            if (previous is null && scroll is null) new ScrollSelection(0, 0, 0).Restore(_filteredLogText);
            if ((previous ?? scroll?.Page) is not { } old || !page.Rows.SequenceEqual(old.Rows))
            {
                var text = _filteredLevelBands?.SetFilteredPage(page) ?? string.Empty;
                if (text != _filteredLogText.Text) _filteredLogText.Text = text;
            }
            selection?.Restore(_filteredLogText);
            _recheckFilteredOffsets = index != _lineIndex
                || (_recheckFilteredOffsets && !recheck && (previous is not null || scroll is not null));
            _filteredPage = page;
            if (scroll is not { Forward: false }) _filterPageGeneration = generation;
            UpdateFilteredLineGutter(page);
            UpdateFilteredMinimap(page);
            _ = RefreshFilteredLineNumbersAsync();
            _filterNext = page.Next;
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
                if ((scroll is not null || readBefore || search is not null || recheck) && generation == _filterGeneration)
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
                {
                    RefreshButtons();
                    if (generation == _filterGeneration && generation == _recheckAfterFilterRead)
                        RecheckFilteredPage();
                }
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
        var next = page.Next;
        if (scroll.Keep.Index < page.Rows.Count)
        {
            var row = page.Rows[scroll.Keep.Index];
            next = CursorAt(row).After(earlier);
        }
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
            _filterHistory.Push((_filterCurrent, _filterPageGeneration));
            var recheck = _filterPageGeneration <= _recheckHistoryThrough;
            await LoadFilteredPageAsync(next, recheck: recheck, reuseCursor: !recheck);
        }
        else if (_filterHistory.TryPop(out var previous))
        {
            var recheck = previous.Generation <= _recheckHistoryThrough;
            await LoadFilteredPageAsync(previous.Cursor, recheck: recheck, reuseCursor: !recheck);
        }
        else if (CanReadEarlierMatches) await LoadFilteredPageAsync(_filterCurrent, readBefore: true);
    }

    private static FilterPage WithoutSourceLines(FilterPage page) => page with
    {
        Rows = page.Rows.Select(row => row with { SourceLine = null }).ToList(),
        Next = page.Next is { } next ? next with { SourceLine = null } : null,
        Tail = page.Tail with { SourceLine = null }
    };

    private void InvalidateFilteredLineNumbers()
    {
        if (_levelFilterViewport?.IsVisible != true) return;
        // Keep navigation and selection at their byte offsets, including the Back stack.
        _filterCurrent = _filterCurrent with { SourceLine = null };
        if (_filterNext is { } next) _filterNext = next with { SourceLine = null };
        var history = _filterHistory.ToArray();
        _filterHistory.Clear();
        for (var i = history.Length - 1; i >= 0; i--)
            _filterHistory.Push((history[i].Cursor with { SourceLine = null }, history[i].Generation));
        if (_filteredPage is not { } page) return;
        _recheckFilteredOffsets = true;
        _filteredPage = WithoutSourceLines(page);
        UpdateFilteredLineGutter(_filteredPage);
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
        TextPositionChanged?.Invoke();
        _filterStatus.Text = page.Rows.Count == 0 ? Ui.Text("Совпадений нет") : page.Rows[0].SourceLine is { } line
            ? Ui.Format($"От строки {LineNumbers.Format(line)}") : Ui.Format($"От байта {LineNumbers.Format(page.Rows[0].StartOffset)}");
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
            var token = _closing.Token;
            var read = new LogDataReader.PageRead(reader, _filterSnapshotLength, token);
            List<FilterRow> rows;
            if (_recheckFilteredOffsets)
            {
                // A rewrite can change the number of skipped lines between visible matches.
                if (page.Rows[^1].StartOffset > _indexedTo) return;
                rows = await Task.Run(() =>
                {
                    var result = new List<FilterRow>(page.Rows.Count);
                    LogLineCheckpoint? previous = null;
                    long origin = 0;
                    foreach (var row in page.Rows)
                    {
                        token.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref _filterGeneration) != generation
                            || FindLineNumber(read, row.StartOffset, previous) is not { } line) break;
                        if (previous is null) origin = line - row.RelativeLine;
                        result.Add(row with { SourceLine = line, RelativeLine = line - origin });
                        previous = new LogLineCheckpoint(row.StartOffset, line - 1);
                    }
                    return result;
                }, token);
                if (rows.Count != page.Rows.Count) return;
            }
            else
            {
                var first = page.Rows[0];
                var firstLine = first.SourceLine
                    ?? await Task.Run(() => FindLineNumber(read, first.StartOffset), token);
                if (firstLine is null) return;
                rows = page.Rows.Select(row => row with
                {
                    SourceLine = row.SourceLine ?? (firstLine + row.RelativeLine - first.RelativeLine)
                }).ToList();
            }
            if (_closed || generation != _filterGeneration
                || !ReferenceEquals(reader, _reader) || !ReferenceEquals(page, _filteredPage)
                || _levelFilterViewport?.IsVisible != true) return;
            _recheckFilteredOffsets = false;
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
            if (_filterCurrent.Offset != aligned) _filterHistory.Push((_filterCurrent, _filterGeneration));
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
        TextPositionChanged?.Invoke();
    }

    private void ShowSourceViewport()
    {
        if (_levelFilterViewport is null || _contentViewport is null) return;
        var wasFiltered = _levelFilterViewport.IsVisible;
        if (!wasFiltered) return;
        _levelFilterViewport.IsVisible = false;
        TextPositionChanged?.Invoke();
        ((Grid)_contentViewport.Children[0]).Children.Remove(_levelFilterViewport);
        _filterStatus.IsVisible = false;
        _filteredPage = null;
        _filterVersion = null;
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

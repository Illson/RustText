using System.Collections.ObjectModel;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Win32.SafeHandles;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo.Logs;

internal sealed record LogTabState(
    TextEncodingKind? Encoding = null,
    long Offset = 0,
    long HiddenOffset = 0,
    bool WordWrap = false,
    bool FollowEnd = false,
    bool AutoRefresh = true,
    bool IndexPaused = false,
    bool SearchVisible = false,
    bool Regex = false,
    bool MatchCase = false,
    bool WholeWord = false,
    string SearchText = "",
    LogFileIdentity? Identity = null,
    long Size = 0,
    LogFingerprint? Fingerprint = null,
    bool? IndexOptIn = null,
    bool EditPages = false);

internal sealed record LogSystemTime(long SecsSinceEpoch, uint NanosSinceEpoch);
internal sealed record LogFingerprint(LogSystemTime? Modified, int[] Digest);

internal sealed partial class LogView : UserControl, IDisposable
{
    private const int HistoryLimit = 100;
    private const int SearchResultsPerPage = 32;
    private const int MaximumSearchResultsPerCall = 256;
    private const int MaximumSearchBytesPerCall = 16 * 1024 * 1024;
    private const long LargeLogIndexOptInBytes = 128L * 1024 * 1024;
    private static string PageLineNumberHint => Ui.Text("Номера с «+» — в пределах страницы");
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private readonly string _path;
    private readonly bool _isDraft;
    private readonly long? _savedLineCount;
    private readonly TextEncodingKind? _encodingOverride;
    private FileStream _file;
    private LogDataReader _reader;
    private readonly CancellationTokenSource _closing = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _submitOnTick;
    private readonly List<long> _previousOffsets = [];
    private readonly ObservableCollection<LogSearchHit> _searchResults = [];
    private LogSearchSnapshot? _searchSnapshot;
    // The All Tabs panel owns its snapshots. Do not retain its previews once the panel releases them.
    private WeakReference<LogSearchSnapshot>? _workspaceSearch;
    private readonly TextBlock _fileLabel = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBox _logText = new()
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
    private readonly LogLevelBands _levelBands;
    private readonly Button _levelFilterButton = new() { Content = Ui.Text("Уровни…") };
    private readonly TextBox _percentBox = new()
    {
        Width = 76,
        FontSize = 12,
        PlaceholderText = "%",
        Text = "0",
        Background = FocusTheme.Field,
        Foreground = FocusTheme.Text,
        BorderBrush = FocusTheme.Border,
    };
    private readonly TextBox _searchBox = new() { PlaceholderText = Ui.Text("Текст или регулярное выражение") };
    private readonly ToggleButton _regexBox = SearchBar.Option(".*", Ui.Text("Регулярное выражение"));
    private readonly ToggleButton _caseBox = SearchBar.Option("Aa", Ui.Text("Учитывать регистр"));
    private readonly ToggleButton _wholeWordBox = SearchBar.Option("«»", Ui.Text("Целое слово"));
    private readonly Button _pauseButton = new();
    private readonly Button _indexButton = new();
    private readonly Button _searchButton = new() { Content = Ui.Text("Найти") };
    private readonly Button _moreButton = new() { Content = Ui.Text("Ещё") };
    private Button _cancelSearchButton = null!;
    private readonly TextBlock _searchStatusText = SearchBar.Status();
    private readonly Button _cancelIndexButton = new() { Content = Ui.Text("Остановить индекс") };
    private readonly CheckBox _wrapCheckBox = new() { Content = Ui.Text("Перенос строк") };
    private readonly Button _hideButton = new() { Content = Ui.Text("Скрыть начало") };
    private readonly Button _revealButton = new() { Content = Ui.Text("Показать весь файл") };
    private readonly Button _trimButton = new() { Content = Ui.Text("Удалить начало…") };
    private readonly Button _cancelTrimButton = new() { Content = Ui.Text("Отменить обрезку"), IsVisible = false };
    private readonly Button _timeButton = new() { Content = Ui.Text("Ко времени") };
    private readonly Button _previousButton = new() { Content = Ui.Text("Назад") };
    private readonly Button _nextButton = new() { Content = Ui.Text("Дальше") };
    private readonly ToggleButton _endButton = new() { Content = Ui.Text("Конец") };
    private readonly Button _middleButton = new() { Content = "50%" };
    private readonly Button _startButton = new() { Content = Ui.Text("Начало") };
    private readonly Button _openSearchButton = new() { Content = Ui.Text("Поиск в логе") };
    private readonly TextBlock _positionLabel = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _statusLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _countLabel = new();
    private readonly TextBlock _lineNumberLabel = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _lineGutterText = new()
    {
        FontFamily = FocusTheme.DefaultLogFont,
        FontSize = FocusTheme.EditorFontSize,
        TextAlignment = TextAlignment.Right,
        TextWrapping = TextWrapping.NoWrap,
        Foreground = FocusTheme.Gutter,
    };
    private double _gutterWidth = 64;
    private double _logLineHeight;
    private double _pageTextWidth;
    // Reserve normal spacing even when the current pane forced a tighter line.
    internal double TextLineHeight => Math.Ceiling(_logLineHeight * (_pageEditor is { IsVisible: true } ? _pageLineSpacing : 1));
    internal double MinimumLineHeight => Math.Ceiling(_logLineHeight);
    // Narrowing the text column can make the horizontal scrollbar appear.
    private double ScrollBarSize => this.FindResource("ScrollBarSize") is double size ? size : 0;
    private double LineSpace() => TextLineHeight + (_wordWrap ? 0 : ScrollBarSize);
    private Action? _updateSearchLayout;
    private readonly ScrollViewer _lineGutterScrollViewer = new()
    {
        Width = 64,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        IsHitTestVisible = false,
    };
    private ScrollViewer? _logScrollViewer;
    private readonly TextBlock _indexLabel = new();
    private readonly LogMinimap _minimap = new() { Width = 54 };
    private readonly ViewportScrollBar _verticalLogScrollbar = new();
    private Grid? _contentViewport;
    private Grid? _levelFilterViewport;
    private readonly Border _searchPanel = new()
    {
        Padding = new Thickness(6, 0, 6, 3),
        BorderThickness = new Thickness(0, 1, 0, 0),
        BorderBrush = FocusTheme.Border,
        Background = FocusTheme.Panel,
        IsVisible = false,
    };
    private readonly StackPanel _searchResultButtons = new() { Spacing = 2 };
    private bool _singleLineSearchHits;
    private readonly TextBlock _liveLabel = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        FontSize = 12,
    };

    private List<LogLineCheckpoint> _lineIndex = [];
    private readonly object _lineIndexGate = new();
    private readonly HashSet<long> _skippedSearchLines = [];
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _localSearchNavigation;
    private CancellationTokenSource? _indexCancellation;
    private CancellationTokenSource? _trimCancellation;
    private LogPage? _page;
    private TaskCompletionSource? _pageLoadFinished;
    private FileStamp _fileStamp;
    private byte[]? _observedDigest;
    private LogFileIdentity? _bookmarkIdentity;
    // A manual read can reach new bytes before refresh updates the index and file stamp.
    private long _bookmarkSize;
    private LogFingerprint? _bookmarkFingerprint;
    private long _hiddenOffset;
    private readonly long _initialOffset;
    private LogSearchCursor? _searchCursor;
    private long _indexedTo;
    private long _indexedLineCount;
    private long? _totalLineCount;
    private long _trimGeneration;
    private bool _wordWrap;
    private bool FollowEnd => _endButton.IsChecked == true;
    private enum PagePosition { Start, End, Preserve, FollowEnd }
    private bool _autoRefresh;
    private string? _consoleDisconnectMessage;
    private bool _indexPaused;
    private bool _indexOptIn;
    private bool _indexRestored;
    private LogIndexCache? _indexVersion;
    private bool _checkIndexOnResume;
    private long _indexResumeGeneration;
    private bool _busy;
    private bool _closed;
    private bool _firstFrameReported;
    private bool _searchHasMore;
    private bool _indexBuilding;
    private bool _indexStartPending;
    private bool _minimapLoading;
    private bool _minimapRefreshPending;
    private bool _minimapDragging;
    private double? _pendingMinimapRatio;
    private long _minimapRequest;
    private string _lastSearchText = string.Empty;
    private long _dataGeneration;
    private long _searchGeneration;
    private long _searchRecheckGeneration;
    private int[] _displayRowStarts = [];
    private long?[] _displaySourceLineNumbers = [];

    private readonly ConsoleCapture? _console;
    private readonly Action<SearchOptions, Guid>? _recordSearch;
    private readonly SearchHistorySeries _searchHistorySeries = new();
    private readonly Action<TextBox, ToggleButton, ToggleButton, ToggleButton, Action>? _showSearchHistory;
    internal bool IsConsole => _console is not null;

    public LogView(string path, TextEncodingKind? encoding = null, LogTabState? state = null,
        string? draftName = null, long? draftLineCount = null, ConsoleCapture? console = null, SavedPage? savedPage = null,
        Action<SearchOptions, Guid>? recordSearch = null,
        Action<TextBox, ToggleButton, ToggleButton, ToggleButton, Action>? showSearchHistory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = System.IO.Path.GetFullPath(path);
        _console = console;
        _recordSearch = recordSearch;
        _showSearchHistory = showSearchHistory;
        _isDraft = draftName is not null;
        EditsPagesByDefault = state?.EditPages ?? _isDraft;
        _savedLineCount = draftLineCount;
        _encodingOverride = encoding ?? state?.Encoding;
        _file = LogDataReader.Open(_path);
        var effectiveEncoding = LogDataReader.DetectEncoding(_file, _encodingOverride);
        _reader = new LogDataReader(_file, effectiveEncoding);
        _fileStamp = FileStamp.Read(_path, _file);
        RefreshBookmarkProof();
        var bookmarkRestorable = _isDraft || CanRestoreBookmark(state);
        var restoreState = bookmarkRestorable ? state : state is null ? null : state with { Offset = 0, HiddenOffset = 0 };
        var initialRead = BeginNavigationRead();
        var savedHiddenOffset = Math.Clamp(restoreState?.HiddenOffset ?? 0, 0, initialRead.Length);
        _hiddenOffset = savedHiddenOffset == initialRead.Length
            ? savedHiddenOffset
            : initialRead.AlignToNextLine(savedHiddenOffset);
        _wordWrap = state?.WordWrap ?? false;
        _endButton.IsChecked = !EditsPagesByDefault && restoreState?.FollowEnd == true;
        _autoRefresh = !_isDraft && restoreState?.AutoRefresh != false;
        _indexOptIn = restoreState?.IndexOptIn == true;
        _indexPaused = restoreState?.IndexPaused == true
            || (_file.Length >= LargeLogIndexOptInBytes && !_indexOptIn);
        _searchBox.Text = restoreState?.SearchText ?? string.Empty;
        _regexBox.IsChecked = restoreState?.Regex ?? false;
        _caseBox.IsChecked = restoreState?.MatchCase ?? false;
        _wholeWordBox.IsChecked = restoreState?.WholeWord ?? false;
        _searchPanel.IsVisible = restoreState?.SearchVisible ?? false;
        _refreshTimer = new DispatcherTimer { Interval = RefreshInterval };
        _refreshTimer.Tick += OnRefreshTimerTick;

        _levelBands = new LogLevelBands(_logText, SupportsLevels) { IsHitTestVisible = false, ClipToBounds = true };
        Content = BuildLayout();
        ScrollViewer.SetVerticalScrollBarVisibility(_logText, ScrollBarVisibility.Hidden);
        _logSelection = new(_logText, () => _logScrollViewer, ContinueSelectionScroll, () => _busy);
        _filteredSelection = new(_filteredLogText, () => _filteredLogScrollViewer,
            (forward, dragStillAtEdge) => TryContinueFilteredScroll(forward ? -1 : 1, dragStillAtEdge),
            () => _filterReading is not null);
        _fileLabel.Text = console?.Title ?? draftName ?? System.IO.Path.GetFileName(_path);
        if (!_isDraft && !IsConsole) ToolTip.SetTip(_fileLabel, _path);
        ConfigureInteractions();
        _searchPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) UpdateMinimapSearch();
        };
        _logText.LayoutUpdated += OnLogTextLayoutUpdated;
        RefreshButtons();

        _initialOffset = Math.Max(_hiddenOffset, restoreState?.Offset ?? _hiddenOffset);
        InitialPageLoad = LoadPageAsync(_initialOffset, saveHistory: false,
            position: FollowEnd ? PagePosition.FollowEnd : PagePosition.Start, savedPage: savedPage, pageRead: initialRead);
        LoadMinimapSamples();
        if (_indexPaused && _file.Length >= LargeLogIndexOptInBytes && !_isDraft && !IsConsole)
            _ = RestoreIndexIfCachedAsync();
        else
            StartIndexIfNeeded();
        if (_autoRefresh)
        {
            _refreshTimer.Start();
        }
    }

    public event Action<string>? StatusChanged;
    internal event Action? TextPositionChanged;
    internal event Action? SearchLevelsChanged;
    internal event Action<TextBox?>? SearchNavigationRequested;
    private long _searchNavigationRevision;

    // Page editing selects its owner only when the editor actually receives focus after loading.
    internal bool HasLocalNavigationFocus =>
        _openSearchButton.IsFocused || _searchPanel.IsKeyboardFocusWithin || _percentBox.IsFocused;

    public string Path => _path;
    public Task InitialPageLoad { get; }
    public bool EditsPagesByDefault { get; }
    public bool IsReadOnly => _pageEdit is null;
    public bool AutoRefresh => _autoRefresh;
    public long? CurrentOffset => _page?.StartOffset;
    internal long FileLength => _fileStamp.Length;
    public long? KnownLineCount => _totalLineCount ?? _savedLineCount;
    public string StatusText => _statusLabel.Text ?? string.Empty;

    public bool WordWrap
    {
        get => _wordWrap;
        set
        {
            _wordWrap = value;
            if (_pageEditor is { } editor) editor.WordWrap = value;
            _logText.TextWrapping = _filteredLogText.TextWrapping = value ? TextWrapping.Wrap : TextWrapping.NoWrap;
            var horizontalScroll = value ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            ScrollViewer.SetHorizontalScrollBarVisibility(_logText, horizontalScroll);
            ScrollViewer.SetHorizontalScrollBarVisibility(_filteredLogText, horizontalScroll);
            _wrapCheckBox.IsChecked = value;
            _updateSearchLayout?.Invoke();
        }
    }

    public LogTabState CaptureState()
    {
        return new LogTabState(
            _encodingOverride,
            // Before the first page, snapshots and transfers use the validated bookmark, not a loaded-page signal.
            _page?.StartOffset ?? (InitialPageLoad is { IsCompleted: false } ? _initialOffset : _hiddenOffset),
            _hiddenOffset,
            _wordWrap,
            FollowEnd,
            _autoRefresh,
            _indexPaused,
            _searchPanel.IsVisible,
            _regexBox.IsChecked == true,
            _caseBox.IsChecked == true,
            _wholeWordBox.IsChecked == true,
            _searchBox.Text ?? string.Empty,
            _bookmarkIdentity,
            _bookmarkSize,
            _bookmarkFingerprint,
            _indexOptIn,
            EditsPagesByDefault);
    }

    private static bool BookmarkCoversPosition(LogTabState state)
        => state.Offset >= 0 && state.Offset <= state.Size
            && state.HiddenOffset >= 0 && state.HiddenOffset <= state.Size;

    private bool CanRestoreBookmark(LogTabState? state)
    {
        if (state is null)
        {
            return true;
        }

        if (!BookmarkCoversPosition(state)) return false;
        var atStart = state.Offset == 0 && state.HiddenOffset == 0;
        if (state.Identity is null)
        {
            return atStart;
        }

        var sameIdentity = FileRevision.SameIdentity(state.Identity, ReadFileIdentity(_file.SafeFileHandle));
        if (state.Size < 0 || sameIdentity != true || _file.Length < state.Size) return false;
        if (state.Fingerprint is null) return atStart;

        var length = _file.Length;
        if (length == state.Size && state.Fingerprint.Modified is { } modified
            && GetFileModifiedTime(_file.SafeFileHandle) is { } currentModified && modified != currentModified)
            return false;

        var sameSamples = FileRevision.SameSamples(state.Fingerprint.Digest, TryReadObservedDigest(state.Size));
        return FileRevision.CompareLog(state.Size, length, sameIdentity, sameSamples)
            is RevisionChange.Same or RevisionChange.Appended;
    }

    private void RefreshBookmarkProof()
    {
        _bookmarkSize = _fileStamp.Length;
        _observedDigest = TryReadObservedDigest(_fileStamp.Length);
        _bookmarkIdentity = ReadFileIdentity(_file.SafeFileHandle);
        _bookmarkFingerprint = _observedDigest is { } digest
            ? new LogFingerprint(GetFileModifiedTime(_file.SafeFileHandle), Array.ConvertAll(digest, value => (int)value))
            : null;
    }

    private static bool IdentityEquals(LogFileIdentity expected, LogFileIdentity actual) =>
        FileRevision.SameIdentity(expected, actual) == true;

    private static LogFileIdentity? ReadFileIdentity(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var native = default(NativeFileIdInfo);
        if (!GetFileInformationByHandleEx(handle, 18, ref native, (uint)Marshal.SizeOf<NativeFileIdInfo>()))
        {
            return null;
        }

        var id = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(id.AsSpan(0, 8), native.Id.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(id.AsSpan(8, 8), native.Id.High);
        return new LogFileIdentity(native.Volume, id.Select(value => (int)value).ToArray());
    }

    private static LogSystemTime? GetFileModifiedTime(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
        {
            return null;
        }

        var modifiedUtc = ToDateTime(information.LastWriteTime);
        var ticks = modifiedUtc.Ticks - DateTime.UnixEpoch.Ticks;
        if (ticks < 0)
        {
            return null;
        }
        var seconds = ticks / TimeSpan.TicksPerSecond;
        var nanos = (uint)(ticks % TimeSpan.TicksPerSecond * 100);
        return new LogSystemTime(seconds, nanos);
    }

    public void SetFont(FontFamily? font, double size)
    {
        font ??= FocusTheme.DefaultLogFont;
        if (_pageEditor is { } editor)
        {
            editor.FontFamily = font;
            editor.FontSize = size;
        }
        _logText.FontFamily = _filteredLogText.FontFamily = _lineGutterText.FontFamily = font;
        _logText.FontSize = _filteredLogText.FontSize = _lineGutterText.FontSize = size;
        RefreshLineCount();
    }

    private int _activeSearchResult = -1;
    private LogSearchHit? _selectedSearchHit;

    public async Task NavigateMatchAsync(bool backward)
    {
        if (_closed || _busy || PageNavigationBlocked) return;
        if (string.IsNullOrEmpty(_searchBox.Text))
        {
            FocusSearch();
            return;
        }

        NotifySearchNavigation();
        if (_searchResults.Count == 0)
        {
            await SearchAsync(false);
        }
        else if (!backward && _activeSearchResult >= _searchResults.Count - 1 && _searchHasMore)
        {
            await SearchAsync(true);
        }

        if (_searchResults.Count > 0)
        {
            var index = backward
                ? (_activeSearchResult <= 0 ? _searchResults.Count - 1 : _activeSearchResult - 1)
                : (_activeSearchResult + 1) % _searchResults.Count;
            var hit = _searchResults[index];
            if (_searchSnapshot is not { } snapshot || !IsSearchSnapshotCurrent(snapshot))
            {
                ClearSearchResults();
                SetSearchStatus(Ui.Text("Файл изменился. Повторите поиск."));
                return;
            }
            await NavigateToSearchHitAsync(snapshot, hit, localSearch: true);
        }
    }

    private async Task<bool> OpenSearchHitAsync(LogSearchHit hit, LogSearchSnapshot snapshot, CancellationToken token = default,
        bool localSearch = true)
    {
        if (!IsSearchSnapshotCurrent(snapshot))
        {
            ClearSearchResults();
            SetSearchStatus(Ui.Text("Файл изменился. Повторите поиск."));
            return false;
        }
        if (!IsSearchHitCurrent(snapshot, hit)) return RemoveStaleSearchHit(hit);
        if (_closed || _busy || PageNavigationBlocked) return false;
        StopFollowingEnd();
        var filtered = snapshot.Levels != LogLevel.All;
        var matchOffset = FindDisplayedSearchOffset(hit, filtered);
        if (matchOffset is null || filtered && _filterReading is not null)
        {
            if (filtered)
            {
                // Only hits predating a resume need a new lookup. A fresh search can know the
                // line number even when a paused index has not reached that part of the file.
                var line = snapshot.IndexResumeGeneration == _indexResumeGeneration ? hit.LineNumber : null;
                await LoadFilteredPageAsync(new FilterCursor(hit.Offset, SourceLine: line), search: snapshot,
                    minimumCharacters: hit.LineLengthBytes, searchToken: token);
            }
            else
            {
                var pageBytes = Math.Clamp(hit.LineLengthBytes, LogDataReader.DefaultPageBytes, LogDataReader.MaximumSearchLineBytes);
                await LoadPageAsync(hit.Offset, saveHistory: true, maxPageBytes: pageBytes, search: snapshot,
                    searchToken: token);
            }
            // Let the new page reset its scroll position before revealing the match.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
            if (_closed || token.IsCancellationRequested || (localSearch && !ReferenceEquals(_searchSnapshot, snapshot))) return false;
            if (snapshot.Levels != SearchLevels) return false;
            if (!IsSearchSnapshotCurrent(snapshot))
            {
                ClearSearchResults();
                SetSearchStatus(Ui.Text("Файл изменился. Повторите поиск."));
                return false;
            }
            if (!IsSearchHitCurrent(snapshot, hit)) return RemoveStaleSearchHit(hit);
            if (PageNavigationBlocked) return false;
            matchOffset = FindDisplayedSearchOffset(hit, filtered);
        }
        if (matchOffset is not { } start) return false;

        if (localSearch)
        {
            _activeSearchResult = _searchResults.IndexOf(hit);
            _workspaceSearchMatch = null;
            _selectedSearchHit = hit;
            UpdateMinimapSearch();
        }

        if (!filtered && _pageEdit is not null)
        {
            _pageEditor!.Select(start, hit.MatchLength);
            _pageEditor.TextArea.Caret.BringCaretToView();
            return true;
        }
        var text = VisibleLogText;
        var end = start + hit.MatchLength;
        text.CaretIndex = end;
        text.SelectionStart = start;
        text.SelectionEnd = end;
        if (text.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is { } presenter)
            presenter.BringIntoView(presenter.CursorRectangle);
        return true;
    }

    private bool RemoveStaleSearchHit(LogSearchHit hit)
    {
        var index = _searchResults.IndexOf(hit);
        if (index >= 0)
        {
            _searchResults.RemoveAt(index);
            if (index < _searchResultButtons.Children.Count) _searchResultButtons.Children.RemoveAt(index);
            if (_activeSearchResult > index) _activeSearchResult--;
            else if (_activeSearchResult == index) _activeSearchResult = index - 1;
        }
        if (_selectedSearchHit == hit) _selectedSearchHit = null;
        UpdateMinimapSearch();
        SetSearchStatus(Ui.Text("Строка изменилась после поиска. Повторите поиск для этой строки."));
        return false;
    }

    private int? FindDisplayedSearchOffset(LogSearchHit hit, bool filtered)
    {
        var lineStart = 0;
        if (filtered)
        {
            if (_filteredPage is null || _filteredLevelBands?.TextOffsetForSource(hit.Offset) is not { } offset) return null;
            lineStart = offset;
        }
        else if (_page?.Rows.FirstOrDefault()?.StartOffset != hit.Offset) return null;

        var text = (filtered ? _filteredLogText.Text : _pageEdit?.Original ?? _logText.Text).AsSpan();
        if (lineStart > text.Length) return null;
        var line = text[lineStart..];
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0) line = line[..end];
        return hit.MatchIndex >= 0 && hit.MatchLength >= 0 && hit.MatchIndex <= line.Length - hit.MatchLength
            && LogDataReader.SearchLineDigest(line) == hit.LineDigest ? lineStart + hit.MatchIndex : null;
    }

    // Every search action supersedes deferred navigation. Only an explicit field
    // request chooses an input target; moving to a match does not.
    private void NotifySearchNavigation(TextBox? input = null)
    {
        _searchNavigationRevision++;
        SearchNavigationRequested?.Invoke(input);
    }

    public void FocusSearch()
    {
        if (PageNavigationBlocked) return;
        NotifySearchNavigation(_searchBox);
        if (!_searchBox.IsKeyboardFocusWithin)
        {
            var selection = _pageEdit is not null && SearchLevels == LogLevel.All
                ? _pageEditor!.SelectedText : VisibleLogText.SelectedText;
            if (selection is { Length: > 0 })
            {
                _regexBox.IsChecked = false;
                _searchBox.Text = selection;
            }
        }
        _searchPanel.IsVisible = true;
        _searchPanel.UpdateLayout(); // Attach the command scroller's content before focusing it.
        _searchBox.Focus();
        _searchBox.SelectAll();
        if (_searchResults.Count == 0 && _searchCancellation is null) ScheduleSearch();
    }

    internal void ResetSearchHistorySeries() => _searchHistorySeries.Reset();

    public bool CloseSearch()
    {
        if (!_searchPanel.IsVisible) return false;
        NotifySearchNavigation();
        _searchPanel.IsVisible = false;
        _searchHistorySeries.Reset();
        StopSearch();
        FocusPageEditor();
        return true;
    }

    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _closing.Cancel();
        _filterReading?.Cancel();
        _filterReading?.Dispose();
        _filterReading = null;
        StopSearch();
        _indexCancellation?.Cancel();
        _trimCancellation?.Cancel();
        _refreshTimer.Stop();
        _logSelection.Cancel();
        _filteredSelection.Cancel();
        _pageSelection?.Cancel();
        if (_pageEditor is { } editor)
        {
            _unbindPagePaste?.Invoke();
            editor.LayoutUpdated -= OnLogTextLayoutUpdated;
            ClearPageEdit();
        }
        _logText.LayoutUpdated -= OnLogTextLayoutUpdated;
        _verticalLogScrollbar.Scroll -= OnLogScrollbarScrolled;
        _verticalLogScrollbar.SetOwner(null);
        _draggedPage = null;
        _file.Dispose();
        _logText.Text = string.Empty;
        _lineGutterText.Text = string.Empty;
        _fileLabel.Text = string.Empty;
        _indexLabel.Text = string.Empty;
        _statusLabel.Text = string.Empty;
        _countLabel.Text = string.Empty;
        _lineNumberLabel.Text = string.Empty;
        _positionLabel.Text = string.Empty;
        _searchStatusText.Text = string.Empty;
        _workspaceSearchMatch = null;
        ClearSearchResults();
        _minimap.Widths = [];
        _previousOffsets.Clear();
        _skippedSearchLines.Clear();
        _displayRowStarts = [];
        _displaySourceLineNumbers = [];
        _page = null;
        _pageEdit = null;
        lock (_lineIndexGate) _lineIndex = [];
        _closing.Dispose();
    }

    private bool SupportsLevels => !_isDraft && (!EditsPagesByDefault || LogLevels.IsLogPath(_path));
    internal bool CanFilterLevels => SupportsLevels && !HasPendingEdit;

    internal Task ShowLevelFilterAsync()
    {
        if (_closed || _levelFilterViewport is null || (!_levelFilterOpen && !CanFilterLevels)) return Task.CompletedTask;
        if (_levelFilterOpen) CloseInlineLevelFilter();
        else OpenInlineLevelFilter();
        return Task.CompletedTask;
    }

    public void Dispose() => Close();

    private Control BuildLayout()
    {
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,0"),
            Background = FocusTheme.Editor,
        };

        _fileLabel.FontSize = 12;
        _fileLabel.FontWeight = FontWeight.Medium;
        _fileLabel.MinWidth = 0;
        _fileLabel.HorizontalAlignment = HorizontalAlignment.Stretch;
        _fileLabel.VerticalAlignment = VerticalAlignment.Center;
        _fileLabel.Foreground = FocusTheme.Text;
        var modeControls = BuildPageModeControls();
        const double slimBar = 8;

        SetButtonStyle(_pauseButton, "focus-quiet");
        var contextActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 5,
        };
        contextActions.Children.Add(_pauseButton);
        contextActions.Children.Add(_liveLabel);

        // A tall pane can still be narrower than the page commands. Scroll the
        // actions as one row, leaving the filename only the unused width.
        var titleGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12, Children = { modeControls, contextActions },
        };
        var headerActions = new ScrollViewer
        {
            Content = titleGroup,
            Resources = { ["ScrollBarSize"] = slimBar }, // Keep the overlay below the button centers.
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        DockPanel.SetDock(headerActions, Dock.Right);
        var contextGrid = new DockPanel { HorizontalSpacing = 10, Children = { headerActions, _fileLabel } };
        var header = new Border
        {
            Padding = new Thickness(10, 5),
            Background = FocusTheme.Chrome,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = contextGrid,
        };
        root.Children.Add(header);

        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            RowDefinitions = new RowDefinitions("*,Auto"),
            ColumnSpacing = 0,
            Background = FocusTheme.Editor,
        };
        Grid.SetRow(content, 1);
        var gutter = new Border
        {
            Padding = new Thickness(5, 6, 11, 6),
            Background = FocusTheme.Chrome,
            Child = _lineGutterText,
        };
        _lineGutterScrollViewer.Content = gutter;
        AutomationProperties.SetName(_lineGutterScrollViewer, Ui.Text("Номера строк лога"));
        AutomationProperties.SetAutomationId(_lineGutterScrollViewer, "LogLineNumbers");
        AutomationProperties.SetHelpText(_lineGutterScrollViewer, PageLineNumberHint);
        Grid.SetColumn(_lineGutterScrollViewer, 0);
        content.Children.Add(_lineGutterScrollViewer);
        Grid.SetColumn(_logText, 1);
        AutomationProperties.SetAutomationId(_logText, "LogText");
        content.Children.Add(_logText);
        Grid.SetColumn(_levelBands, 1);
        content.Children.Add(_levelBands);
        AutomationProperties.SetName(_minimap, Ui.Text("Прокрутка лога"));
        AutomationProperties.SetAutomationId(_minimap, "LogMinimap");
        Grid.SetColumn(_minimap, 2);
        content.Children.Add(_minimap);
        AutomationProperties.SetName(_verticalLogScrollbar, Ui.Text("Прокрутка страницы лога"));
        Grid.SetColumn(_verticalLogScrollbar, 3);
        content.Children.Add(_verticalLogScrollbar);
        _contentViewport = new Grid();
        _contentViewport.Children.Add(content);
        _levelFilterViewport = BuildLevelFilterViewport();
        _levelFilterViewport.IsVisible = false;
        Grid.SetColumn(_levelFilterViewport, 1);
        Grid.SetRow(_filterStatus, 1);
        Grid.SetColumnSpan(_filterStatus, 4);
        content.Children.Add(_filterStatus);
        _levelFilter!.IsVisible = false;
        var logViewport = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        logViewport.Children.Add(_levelFilter!);
        Grid.SetRow(_contentViewport, 1);
        logViewport.Children.Add(_contentViewport);
        Grid.SetRow(logViewport, 1);
        root.Children.Add(logViewport);

        var searchRow = SearchBar.MakeRows();
        var options = SearchBar.Options(_regexBox, _caseBox, _wholeWordBox);
        SearchBar.StyleInput(_searchBox);
        SearchBar.StyleCommand(_searchButton, primary: true);
        SearchBar.StyleCommand(_moreButton);
        var closeSearch = SearchBar.Icon("×", Ui.Text("Закрыть поиск (Esc)"), () => CloseSearch());
        SearchBar.AddRow(searchRow, 0, options, _searchBox, _searchButton, _moreButton, closeSearch);
        var searchResults = new ScrollViewer
        {
            Content = _searchResultButtons,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _cancelSearchButton = SearchBar.Icon("■", Ui.Text("Остановить поиск"), StopSearch);
        var searchActions = new List<Control> { _cancelSearchButton, SearchBar.ResultsToggle(searchResults) };
        if (_showSearchHistory is not null)
            searchActions.Insert(0, SearchBar.Command(Ui.Text("История поиска"),
                () => _showSearchHistory(_searchBox, _regexBox, _caseBox, _wholeWordBox, _searchHistorySeries.Reset)));
        var searchFooter = SearchBar.Footer(_searchStatusText, searchActions.ToArray());
        var footerActions = (Panel)searchActions[0].Parent!;
        var narrowSearchCommands = new WrapPanel { ItemSpacing = 4, IsVisible = false };
        var commandStack = new StackPanel { Spacing = 2, Children = { searchRow, narrowSearchCommands, searchFooter } };
        var searchCommands = new ScrollViewer
        {
            Content = commandStack,
            AllowAutoHide = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Grid.SetRow(_searchPanel, 2);
        root.Children.Add(_searchPanel);

        SetNavigationIcon(_startButton, Ui.Text("В начало лога"));
        SetNavigationIcon(_previousButton, Ui.Text("Предыдущая страница"));
        SetNavigationIcon(_nextButton, Ui.Text("Следующая страница"));
        SetButtonStyle(_endButton, "focus-icon");
        SetButtonStyle(_middleButton, "focus-quiet");
        SetButtonStyle(_timeButton, "focus-quiet");
        var percentButton = new Button { Content = Ui.Text("Перейти, %") };
        SetButtonStyle(percentButton, "focus-quiet");
        percentButton.Click += async (_, _) => await JumpByPercentageAsync();

        var navigation = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2),
            ItemSpacing = 4,
        };
        navigation.Children.Add(_startButton);
        navigation.Children.Add(_previousButton);
        navigation.Children.Add(_nextButton);
        navigation.Children.Add(_endButton);
        navigation.Children.Add(_middleButton);
        navigation.Children.Add(_percentBox);
        navigation.Children.Add(percentButton);
        navigation.Children.Add(_timeButton);

        SetButtonStyle(_indexButton, "focus-quiet");
        SetButtonStyle(_cancelIndexButton, "focus-quiet");
        SetButtonStyle(_openSearchButton, "focus-quiet");
        SetButtonStyle(_hideButton, "focus-quiet");
        SetButtonStyle(_revealButton, "focus-quiet");
        SetButtonStyle(_trimButton, "focus-danger");
        SetButtonStyle(_cancelTrimButton, "focus-quiet");
        var fileActions = new StackPanel { Spacing = 2 };
        var actionsFlyout = new Flyout { Content = fileActions, Placement = PlacementMode.Top };
        foreach (var button in new[] { _indexButton, _wrapCheckBox, _hideButton, _revealButton, _trimButton })
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Click += (_, _) => actionsFlyout.Hide();
            fileActions.Children.Add(button);
        }
        var actions = new Button { Content = Ui.Text("Действия ▾"), Flyout = actionsFlyout };
        SetButtonStyle(actions, "focus-quiet");
        navigation.Children.Add(_openSearchButton);
        SetButtonStyle(_levelFilterButton, "focus-quiet");
        ToolTip.SetTip(_levelFilterButton, Ui.Text("Фильтр строк по уровням во всём логе"));
        _levelFilterButton.Click += async (_, _) => await ShowLevelFilterAsync();
        navigation.Children.Add(_levelFilterButton);
        navigation.Children.Add(actions);
        navigation.Children.Add(_cancelIndexButton);
        navigation.Children.Add(_cancelTrimButton);

        _countLabel.FontSize = 11;
        _countLabel.Foreground = FocusTheme.Muted;
        _lineNumberLabel.FontSize = 11;
        _lineNumberLabel.Foreground = FocusTheme.Muted;
        _indexLabel.FontSize = 11;
        _indexLabel.Foreground = FocusTheme.Muted;
        _indexLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _indexLabel.MaxWidth = 160;
        _positionLabel.FontSize = 11;
        _positionLabel.Foreground = FocusTheme.Muted;
        _positionLabel.MaxWidth = 190;
        var footerContent = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(8, 3),
            Background = FocusTheme.Chrome,
        };
        footerContent.Children.Add(navigation);
        var statusRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 3, 0, 0),
        };
        statusRow.Children.Add(_countLabel);
        Grid.SetColumn(_lineNumberLabel, 1);
        statusRow.Children.Add(_lineNumberLabel);
        Grid.SetColumn(_indexLabel, 2);
        statusRow.Children.Add(_indexLabel);
        Grid.SetColumn(_positionLabel, 3);
        statusRow.Children.Add(_positionLabel);
        footerContent.Children.Add(statusRow);
        var footer = new Border
        {
            Background = FocusTheme.Chrome,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new ScrollViewer
            {
                Content = footerContent,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        double PreferredTextHeight() => Math.Max(60, LineSpace());
        var searchInsets = _searchPanel.Padding.Bottom + _searchPanel.BorderThickness.Top;
        var sideBySide = false;
        var panel = new SearchResultsPanel(searchCommands, searchResults,
            () => (sideBySide ? root.Bounds.Height : StackedHeight() - PreferredTextHeight()) - searchInsets,
            () => Math.Clamp(root.Bounds.Height / 8, 32, 48));
        _searchPanel.Child = panel;
        _updateSearchLayout = UpdateSearchLayout;
        _logText.SizeChanged += (_, _) => UpdateTextInsets();
        _filteredLogText.SizeChanged += (_, _) => UpdateTextInsets();
        footer.SizeChanged += (_, _) => UpdateSearchLayout();
        header.SizeChanged += (_, _) => UpdateSearchLayout();
        root.SizeChanged += (_, _) => UpdateSearchLayout();
        _levelFilter.SizeChanged += FilterSizeChanged;
        _filterStatus.SizeChanged += FilterSizeChanged;
        _filterStatus.PropertyChanged += VisibilityChanged;
        _levelFilter.PropertyChanged += VisibilityChanged;
        _searchPanel.PropertyChanged += VisibilityChanged;
        searchResults.PropertyChanged += VisibilityChanged;
        return root;

        static double VisibleHeight(Control control) => control.IsVisible ? control.Bounds.Height : 0;

        double FilterHeight() => VisibleHeight(_levelFilter) + VisibleHeight(_filterStatus);

        double AvailableHeight() => root.Bounds.Height - (_levelFilter.Parent == logViewport ? FilterHeight() : 0);

        // On a visibility change the grid rows still have their old heights, and a
        // returning toolbar of the same size won't raise another SizeChanged.
        double StackedHeight() => AvailableHeight() - VisibleHeight(header) - VisibleHeight(footer);

        void FilterSizeChanged(object? sender, SizeChangedEventArgs e)
        {
            // A wider command stack can unwrap the filter. Don't move it out while
            // StackPanel.ArrangeOverride is still iterating its children.
            if (_levelFilter.Parent == logViewport) UpdateSearchLayout();
            else
            {
                root.LayoutUpdated -= FilterArranged;
                root.LayoutUpdated += FilterArranged;
            }
        }

        void FilterArranged(object? sender, EventArgs e)
        {
            root.LayoutUpdated -= FilterArranged;
            UpdateSearchLayout();
        }

        void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == IsVisibleProperty) UpdateSearchLayout();
        }

        void UpdateTextInsets()
        {
            // The stacked list can also leave only a single text line. Use the actual
            // row after layout, keeping the gutter and both projections aligned.
            var surface = (Control?)VisiblePageEditor ?? VisibleLogText;
            var vertical = Math.Clamp(Math.Floor((surface.Bounds.Height - LineSpace()) / 2), 0, 6);
            var padding = new Thickness(_minimap.IsVisible ? 8 : 1, vertical);
            _logText.Padding = _filteredLogText.Padding = padding;
            if (_pageEditor is { } editor)
            {
                editor.Options.LineHeightFactor = editor.Bounds.Height < TextLineHeight ? 1 : _pageLineSpacing;
                editor.Padding = editor.Bounds.Width < _pageTextWidth + 2 ? new Thickness(0, vertical) : padding;
                // Hide the number margin and its separator together, without losing the page numbering.
                var numbers = _minimap.IsVisible && DocumentEditor.RoomForNumbers(editor.Bounds.Width, editor.FontSize);
                foreach (var margin in editor.TextArea.LeftMargins) margin.IsVisible = numbers;
            }
            gutter.Padding = new Thickness(5, vertical, 11, vertical);
            UpdateScrollBarAutoHide();
        }

        void UpdateSearchLayout()
        {
            // Scroll wrapped navigation first. In a very short split, temporarily replace
            // the log toolbars with search, leaving one text line and one hit visible.
            const double minimumNavigation = 32, commandRows = 58, minimumCommandHeight = 28;
            const double minimumResults = 48; // padding, grip and one hit
            var oneLine = Math.Max(32, LineSpace());
            var searchChrome = searchResults.IsVisible ? minimumResults : searchInsets;
            var searching = _searchPanel.IsVisible;
            var compactSearch = searching ? commandRows + searchChrome : 0;
            var roomWithFilter = root.Bounds.Height - FilterHeight();
            // A global Replace panel can leave only one row of height in a stacked log pane.
            // Give the log, its commands and its hits separate columns rather than clipping a row.
            var useSideBySide = root.Bounds.Height < oneLine + minimumCommandHeight + minimumResults;
            // In the three-column layout both text and commands normally take two fifths.
            var columnWidth = useSideBySide ? root.Bounds.Width * 0.4 : root.Bounds.Width;
            // With a single wrapped cell the caret moves to the next row and scrolls the
            // typed character out of view. Keep two cells and slim both scrollbars so
            // the remaining columns can still show the query and a hit.
            const double pageBar = 6, insets = 2;
            var cramped = useSideBySide && _pageEditor is { IsVisible: true }
                && columnWidth < _pageTextWidth + ScrollBarSize + insets;
            // The command scroller needs its own bar in addition to the Close cell.
            // A hit can share its column with an overlay bar and keep one em of text.
            var commandWidth = closeSearch.MinWidth + slimBar;
            var minimumSearchWidth = commandWidth + (searching && searchResults.IsVisible ? slimBar + _searchBox.FontSize : 0);
            _verticalLogScrollbar.MaxWidth = cramped ? pageBar : double.PositiveInfinity;
            root.ColumnDefinitions[0].MinWidth = cramped
                ? Math.Min(_pageTextWidth + pageBar + insets, Math.Max(0, root.Bounds.Width - minimumSearchWidth)) : 0;
            if (cramped != _searchPanel.Resources.ContainsKey("ScrollBarSize"))
            {
                if (cramped) _searchPanel.Resources["ScrollBarSize"] = slimBar;
                else _searchPanel.Resources.Remove("ScrollBarSize");
            }
            var narrowColumns = columnWidth < _gutterWidth + _minimap.Width + 64;
            if (sideBySide != useSideBySide)
            {
                sideBySide = useSideBySide;
                root.ColumnDefinitions[0].Width = sideBySide ? new GridLength(2, GridUnitType.Star) : GridLength.Star;
                root.ColumnDefinitions[1].Width = sideBySide ? new GridLength(3, GridUnitType.Star) : new GridLength(0);
                Grid.SetRow(_searchPanel, sideBySide ? 1 : 2);
                Grid.SetColumn(_searchPanel, sideBySide ? 1 : 0);
                Grid.SetRow(footer, sideBySide ? 1 : 3);
                Grid.SetColumn(footer, sideBySide ? 1 : 0);
                _singleLineSearchHits = sideBySide;
                foreach (var hit in _searchResultButtons.Children.OfType<Button>())
                    SetSearchHitLayout(hit);
            }
            // In a narrow nested split the fixed gutter and minimap can take the entire text column.
            _lineGutterScrollViewer.Width = narrowColumns ? 0 : _gutterWidth;
            _minimap.IsVisible = !narrowColumns;
            UpdateTextInsets();
            panel.SetSideBySide(sideBySide, balanceColumns: narrowColumns, minimumCommandWidth: cramped ? commandWidth : 0);
            // A taller pane can still be too narrow for a single row. Allow for the
            // command scroller and insets, moving the three options off the row first.
            var separateOptions = sideBySide || columnWidth < 360;
            Grid.SetRow(options, separateOptions ? 1 : 0);
            Grid.SetColumnSpan(options, separateOptions ? 5 : 1);
            var wrapCommands = columnWidth < 260 || (sideBySide && narrowColumns);
            if (narrowSearchCommands.IsVisible != wrapCommands)
            {
                // At the minimum split width the query needs the entire row, including the Close cell.
                narrowSearchCommands.IsVisible = wrapCommands;
                options.IsVisible = !wrapCommands;
                searchRow.ColumnSpacing = wrapCommands ? 0 : 4;
                Grid.SetColumn(_searchBox, wrapCommands ? 0 : 1);
                Grid.SetColumnSpan(_searchBox, wrapCommands ? 5 : 1);
                _searchPanel.Padding = new Thickness(wrapCommands ? 0 : 6, 0, wrapCommands ? 0 : 6, 3);
                if (wrapCommands)
                {
                    _searchBox.MinWidth = 0;
                    _searchBox.Padding = new Thickness(0, 2);
                }
                else
                {
                    _searchBox.ClearValue(MinWidthProperty);
                    _searchBox.ClearValue(PaddingProperty);
                }
                MoveTo(closeSearch, wrapCommands ? narrowSearchCommands : searchRow);
                MoveTo(_searchButton, wrapCommands ? narrowSearchCommands : searchRow);
                MoveTo(_moreButton, wrapCommands ? narrowSearchCommands : searchRow);
                MoveTo(_regexBox, wrapCommands ? narrowSearchCommands : options);
                MoveTo(_caseBox, wrapCommands ? narrowSearchCommands : options);
                MoveTo(_wholeWordBox, wrapCommands ? narrowSearchCommands : options);
                foreach (var action in searchActions) MoveTo(action, wrapCommands ? narrowSearchCommands : footerActions);
            }
            var stackedCompact = !sideBySide && searching
                && roomWithFilter < compactSearch + oneLine + 38 + minimumNavigation;
            header.IsVisible = !sideBySide && !stackedCompact;
            footer.IsVisible = !searching || header.IsVisible;
            SetCompactPageModeControls(modeControls, !header.IsVisible);
            var commands = searching ? commandStack : footerContent;
            MoveTo(modeControls, header.IsVisible ? titleGroup : commands, !header.IsVisible && searching ? 1 : 0);

            // Share the command scroller rather than letting the filter and its status
            // consume the last line of the source or filtered viewport.
            var minimumStack = oneLine + VisibleHeight(header) + (searching ? compactSearch : minimumNavigation);
            var sharedCommands = sideBySide || (_levelFilter.IsVisible && roomWithFilter < minimumStack) ? commands : null;
            MoveTo(_levelFilter, sharedCommands ?? (Panel)logViewport);
            MoveTo(_filterStatus, sharedCommands ?? (Panel)content);
            // Wrapped commands can still exceed two rows after the toolbars return.
            // Reserve a line and a hit against the space left by the actual toolbar rows.
            searchCommands.MaxHeight = sideBySide
                ? Math.Max(0, root.Bounds.Height - searchInsets)
                : Math.Max(minimumCommandHeight, StackedHeight() - oneLine - searchChrome);
            footer.MaxHeight = !sideBySide
                ? Math.Max(minimumNavigation, AvailableHeight() - VisibleHeight(header) - PreferredTextHeight() - compactSearch)
                : double.PositiveInfinity;
            panel.UpdateHeight();
        }

        static void MoveTo(Control control, Panel target, int? index = null)
        {
            if (control.Parent is not Panel parent || parent == target) return;
            parent.Children.Remove(control);
            target.Children.Insert(index ?? target.Children.Count, control);
        }
    }

    private static void SetButtonStyle(Button button, string styleClass)
    {
        button.Classes.Add(styleClass);
        button.FontSize = 12;
        button.Margin = new Thickness(0, 0, 4, 3);
    }

    private static void SetNavigationIcon(Button button, string name)
    {
        SetButtonStyle(button, "focus-icon");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    private void ConfigureInteractions()
    {
        _verticalLogScrollbar.Scroll += OnLogScrollbarScrolled;
        _startButton.Click += async (_, _) => await NavigateAsync(_hiddenOffset, true);
        _previousButton.Click += async (_, _) =>
        {
            if (_levelFilterViewport?.IsVisible == true) await NavigateFilteredAsync(forward: false);
            else await NavigatePreviousAsync();
        };
        _nextButton.Click += async (_, _) =>
        {
            if (_levelFilterViewport?.IsVisible == true) await NavigateFilteredAsync(forward: true);
            else await NavigateAsync(_page?.NextOffset ?? _hiddenOffset, true);
        };
        _endButton.Click += async (_, _) =>
        {
            if (FollowEnd) await GoToEndAsync();
        };
        _middleButton.Click += async (_, _) =>
        {
            var read = BeginNavigationRead();
            await NavigateToPageAsync(Math.Max(_hiddenOffset, read.AlignToNextLine(read.Length / 2)),
                saveHistory: true, scrollToEnd: false, pageRead: read);
        };
        _pauseButton.Click += (_, _) => SetAutoRefresh(!_autoRefresh);
        _indexButton.Click += (_, _) => ToggleIndexing();
        _cancelIndexButton.Click += (_, _) => { if (_indexBuilding && !_indexPaused) ToggleIndexing(); };
        _openSearchButton.Click += (_, _) => FocusSearch();
        _wrapCheckBox.Click += (_, _) => WordWrap = _wrapCheckBox.IsChecked == true;
        _hideButton.Click += async (_, _) => await HideBeginningAsync();
        _revealButton.Click += async (_, _) =>
        {
            _hiddenOffset = 0;
            LoadMinimapSamples();
            _previousOffsets.Clear();
            await NavigateAsync(0, false);
        };
        _trimButton.Click += async (_, _) => await TrimBeginningAsync();
        _cancelTrimButton.Click += (_, _) => _trimCancellation?.Cancel();
        _searchPanel.AddHandler(PointerPressedEvent, (_, _) => NotifySearchNavigation(), RoutingStrategies.Tunnel);
        // A consumed selection or caret key matters even if the query ends up unchanged.
        var queryKeys = new ControlKeyRoute();
        _searchBox.AddHandler(KeyDownEvent, (_, e) => queryKeys.Begin(e), RoutingStrategies.Tunnel);
        _searchBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (queryKeys.WasConsumed(e)) NotifySearchNavigation();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _searchPanel.GotFocus += (_, _) => NotifySearchNavigation();
        _searchPanel.AddHandler(Button.ClickEvent, (_, _) => NotifySearchNavigation(), handledEventsToo: true);
        _searchButton.Click += async (_, _) =>
        {
            _searchBox.Focus();
            await SubmitSearchAsync(false);
        };
        _moreButton.Click += async (_, _) => await SubmitSearchAsync(true);
        _searchHistorySeries.Observe(_searchBox);
        void QueryChanged()
        {
            if (_searchPanel.IsVisible) NotifySearchNavigation();
            ScheduleSearch();
        }
        _searchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) QueryChanged();
        };
        _regexBox.IsCheckedChanged += (_, _) => QueryChanged();
        _caseBox.IsCheckedChanged += (_, _) => QueryChanged();
        _wholeWordBox.IsCheckedChanged += (_, _) => QueryChanged();
        _searchDebounce.Tick += async (_, _) =>
        {
            if (_busy || IsWritingPage || _reloadingSavedPage) return;
            var submitted = _submitOnTick;
            StopPendingSearch();
            if (!_searchPanel.IsVisible || PageNavigationBlocked) return;
            if (submitted || _file.Length < TextOperations.AutomaticSearchMaxBytes)
                await SearchCoreAsync(false, jumpToFirst: true, submitted);
            else ScheduleSearch();
        };
        _timeButton.Click += async (_, _) => await JumpToTimeAsync();
        _searchBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SubmitSearchAsync(false);
            }
        };
        _logText.AddHandler(KeyDownEvent, OnLogKeyDown, RoutingStrategies.Tunnel);
        foreach (var text in new[] { _logText, _filteredLogText })
            text.AddHandler(PointerPressedEvent, StopFollowingOnSelection, RoutingStrategies.Tunnel, handledEventsToo: true);
        _logText.PropertyChanged += OnTextPositionChanged;
        _filteredLogText.PropertyChanged += OnTextPositionChanged;
        void OnTextPositionChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.SelectionStartProperty
                || e.Property == TextBox.SelectionEndProperty || e.Property == TextBox.TextProperty)
            {
                if (GetValue(WhitespaceMarkers.ModeProperty) == WhitespaceMode.Selection)
                    (ReferenceEquals(sender, _logText) ? _levelBands : _filteredLevelBands)?.InvalidateVisual();
                TextPositionChanged?.Invoke();
            }
        }
        AddHandler(PointerWheelChangedEvent, OnLogPointerWheel, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(ScrollGestureEvent, (_, e) =>
        {
            if (e.Delta.Y != 0 && IsLogTextSource(e.Source as Visual)) StopFollowingEnd();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _minimap.PointerPressed += OnMinimapPointerPressed;
        _minimap.PointerMoved += OnMinimapPointerMoved;
        _minimap.PointerReleased += OnMinimapPointerReleased;
        _minimap.PointerCaptureLost += (_, _) => _minimapDragging = false;
        _minimap.PointerWheelChanged += OnMinimapPointerWheelChanged;
        WordWrap = _wordWrap;
    }

    private async void OnLogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.X && e.KeyModifiers == KeyModifiers.Control && _pageEdit is not null
            && _pageEditor is { IsReadOnly: false, SelectionLength: 0 })
        {
            e.Handled = true;
            RunPageClipboard(() => EditorClipboard.CutLineAsync(_pageEditor, () => !_closed && _pageEdit is not null && !IsWritingPage));
            return;
        }

        if (_closed || PageNavigationBlocked || _pageEdit is not null && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;

        if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home
            || e.Key == Key.End && !e.KeyModifiers.HasFlag(KeyModifiers.Control))
            StopFollowingEnd();

        if (e.Key == Key.Home && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await NavigateAsync(_hiddenOffset, true);
        }
        else if (e.Key == Key.End && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await GoToEndAsync();
        }
        else if (e.Key == Key.PageDown)
        {
            if (_pageEdit is not null && _page?.HasMore != true) return;
            e.Handled = true;
            if (_page is { HasMore: true } page) await NavigateAsync(page.NextOffset, true);
        }
        else if (e.Key == Key.PageUp)
        {
            if (_pageEdit is not null && !(_page?.StartOffset > Math.Max(_hiddenOffset, _reader.PreambleLength))) return;
            e.Handled = true;
            await NavigatePreviousAsync(adjacent: true);
        }
        else if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            FocusSearch();
        }
    }

    private void OnMinimapPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_minimap).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _minimapDragging = true;
        e.Pointer.Capture(_minimap);
        _ = NavigateMinimapToRatioAsync(MinimapRatioAt(e.GetPosition(_minimap).Y));
        e.Handled = true;
    }

    private void OnMinimapPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_minimapDragging)
        {
            return;
        }

        _ = NavigateMinimapToRatioAsync(MinimapRatioAt(e.GetPosition(_minimap).Y));
        e.Handled = true;
    }

    private void OnMinimapPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_minimapDragging)
        {
            return;
        }

        _minimapDragging = false;
        e.Pointer.Capture(null);
        _ = NavigateMinimapToRatioAsync(MinimapRatioAt(e.GetPosition(_minimap).Y));
        e.Handled = true;
    }

    private void OnMinimapPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var viewer = _levelFilterViewport?.IsVisible == true ? _filteredLogScrollViewer : _logScrollViewer;
        if (e.Delta.Y == 0 || viewer?.Presenter is not { } presenter || VisualRoot is not Visual root) return;
        var point = e.GetCurrentPoint(root);
        e.Handled = true;
        presenter.RaiseEvent(new PointerWheelEventArgs(presenter, e.Pointer, root,
            point.Position, e.Timestamp, point.Properties, e.KeyModifiers, e.Delta));
    }

    // Computing a target (including alignment) can itself observe a shorter file. Carry
    // the same read through to publication, even if the file grows back before loading.
    private LogDataReader.PageRead BeginNavigationRead() => new(_reader, _file.Length, _closing.Token, _bookmarkSize);

    private async Task LoadPageAsync(long offset, bool saveHistory = true, PagePosition position = PagePosition.Start,
        int maxPageBytes = LogDataReader.DefaultPageBytes, LogSearchSnapshot? search = null, ScrollAnchor? scrollAnchor = null,
        CancellationToken searchToken = default, bool popHistory = false, SavedPage? savedPage = null,
        LogDataReader.PageRead? pageRead = null)
    {
        if (_closed || _busy || PageNavigationBlocked)
        {
            return;
        }

        _busy = true;
        var loaded = _pageLoadFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RefreshButtons();
        var token = searchToken.CanBeCanceled ? searchToken : _closing.Token;
        try
        {
            var firstOffset = _hiddenOffset;
            var reader = _reader;
            var generation = _dataGeneration;
            var stamp = search is null ? _fileStamp : FileStamp.Read(_path, _file);
            if (search is not null && (stamp.Identity != search.Stamp.Identity || stamp.Length < search.Length))
            {
                search.Invalidated = true;
                return;
            }
            var editPage = EditLoadedPages;
            var rowsToRead = LogDataReader.DefaultPageSize;
            // Reread the whole scrolling window after an append.
            if (savedPage is null && position == PagePosition.Preserve && _pageEdit is null && _page is { } currentPage)
            {
                rowsToRead = Math.Max(rowsToRead, currentPage.Rows.Count);
                maxPageBytes = Math.Max(maxPageBytes, (int)Math.Min(LogDataReader.MaximumPageBytes,
                    currentPage.NextOffset - currentPage.StartOffset));
            }
            var file = _file;
            var witnessed = _bookmarkSize;
            var proof = _bookmarkFingerprint;
            var (page, firstLine, edit, overlapRow, pageProof, samples) = await Task.Run(() =>
            {
                // Tie the samples, page and HasMore to one extent. A concurrent append belongs
                // to the next refresh, not to an unverified tail of this page.
                pageRead?.IncludeConfirmedAppend(witnessed);
                // The paused bookmark may predate an append or a completed truncation.
                // A fresh search owns its extent; the old proof only governs the bookmark.
                var required = search is null ? witnessed : stamp.Length;
                var read = pageRead ?? new LogDataReader.PageRead(reader, file.Length, token, required);
                var length = read.Length;
                var canKeepBookmark = length >= witnessed && proof is not null;
                var before = canKeepBookmark || search is not null ? ReadPageSamples(reader, read, search) : null;
                var requested = Math.Max(firstOffset, position == PagePosition.FollowEnd
                    ? read.GetPreviousPageOffset(length) : offset);
                var (result, index) = scrollAnchor is { } anchor
                    ? ReadScrolledPage(read, anchor, firstOffset)
                    : savedPage is { } saved ? (ReadSavedPage(read, requested, saved), -1)
                    : (read.ReadPage(requested, pageSize: rowsToRead, maxPageBytes: maxPageBytes), -1);
                var first = result.Rows.Count > 0
                    ? FindLineNumber(read, result.Rows[0].StartOffset) : null;
                var pageEdit = editPage ? ReadPageEdit(result, reader, stamp, token, savedPage?.CaretOffset) : null;
                // Even a page inside the old extent may have come from a temporary rewrite.
                // Do not lend the old samples to a new position if this read contradicted them.
                LogFingerprint? verified = null;
                var stable = false;
                if (before is not null && !result.WasTruncated && result.FileLength == length)
                {
                    var keepBookmark = canKeepBookmark && FileRevision.SameSamples(proof?.Digest,
                        length == witnessed ? before : TryReadObservedDigest(reader, witnessed, read)) == true;
                    stable = (keepBookmark || search is not null)
                        && before.AsSpan().SequenceEqual(ReadPageSamples(reader, read, search))
                        && !read.WasTruncated;
                    if (stable && keepBookmark)
                    {
                        verified = result.NextOffset > witnessed
                            ? new(GetFileModifiedTime(file.SafeFileHandle), Array.ConvertAll(before, value => (int)value))
                            : proof;
                    }
                }
                // Line counting and prefix validation can still observe EOF after ReadPage.
                if (read.WasTruncated && !result.WasTruncated) result = result with { WasTruncated = true };
                return (result, first, pageEdit, index, verified, stable ? before : null);
            }, token);
            if (_closed || token.IsCancellationRequested || generation != _dataGeneration || !ReferenceEquals(reader, _reader)
                || (position == PagePosition.FollowEnd && !FollowEnd && _page is not null))
            {
                return;
            }
            if (search is not null && !IsSearchPageCurrent(search, page.FileLength, samples))
            {
                // Reject the whole jump before changing the view, history or bookmark.
                search.Invalidated = true;
                return;
            }
            var scrollIndex = -1;
            ScrollSelection? selection = null;
            // The user can still type in the current page while the next one is being read.
            if (PageNavigationBlocked)
            {
                SetStatus(PageEditHint);
                return;
            }
            if (scrollAnchor is { } pending)
            {
                if (!ReferenceEquals(_page, pending.Page) || _levelFilterViewport?.IsVisible == true
                    || pending.DragStillAtEdge?.Invoke() == false || _logScrollViewer is not { } view
                    || edit is not null && _pageSelection?.IsDragging == true) return;
                var travel = view.Offset.Y - pending.Text.Offset;
                // Wheel events can still move the old viewport while its neighbor is being read.
                var reverseTravel = pending.Forward ? -travel : travel;
                if (reverseTravel > 1 || pending.DragStillAtEdge is not null && Math.Abs(travel) > 1) return;
                scrollAnchor = pending with { Text = pending.Text with { Step = pending.Text.Step + travel } };
                var scrollShift = 0;
                if (overlapRow >= 0)
                {
                    scrollShift = GetScrolledTextShift(page, overlapRow, pending, edit?.Original);
                    scrollIndex = Math.Max(0, pending.Text.First + scrollShift);
                }
                if (edit is not null)
                {
                    if (scrollIndex >= 0) selection = GetEditorScrollSelection(_pageEditor!, pending.Keep, scrollShift);
                }
                else if (!TryKeepScrollSelection(_logText, scrollIndex < 0 ? new ScrollOverlap(0, 0, -1) : pending.Keep,
                    scrollShift, out selection, limitReached: page.Rows.Count > LogDataReader.MaximumPageSize
                        || page.NextOffset - page.StartOffset > LogDataReader.MaximumPageBytes)) return;
            }
            else if (edit is null
                && (position is PagePosition.Start or PagePosition.End || position == PagePosition.FollowEnd && saveHistory))
            {
                selection = new(0, 0, 0);
            }

            if (popHistory)
            {
                _previousOffsets.RemoveAt(_previousOffsets.Count - 1);
            }
            else if (saveHistory && _page is { } current && current.StartOffset != page.StartOffset)
            {
                if (_previousOffsets.Count == HistoryLimit)
                {
                    _previousOffsets.RemoveAt(0);
                }
                _previousOffsets.Add(current.StartOffset);
            }

            var previousOffset = _logScrollViewer?.Offset ?? default;
            if (ReferenceEquals(proof, _bookmarkFingerprint))
            {
                if (pageProof is not null && page.NextOffset > witnessed) _bookmarkSize = page.FileLength;
                _bookmarkFingerprint = pageProof;
            }
            _page = page;
            UpdateMinimapViewport();
            if (edit is not null)
            {
                BeginPageEdit(edit, caretAtEnd: position == PagePosition.End);
                selection?.Restore(_pageEditor!);
            }
            else
            {
                var displayText = new StringBuilder();
                for (var index = 0; index < page.Rows.Count; index++)
                {
                    var row = page.Rows[index];
                    if (index > 0 && !row.StartsWithinLine)
                    {
                        displayText.Append(Environment.NewLine);
                    }
                    displayText.Append(row.Text);
                }
                _logText.Text = displayText.ToString();
                selection?.Restore(_logText);
                _levelBands.SetPage(page, keepOverlap: scrollIndex >= 0 || position == PagePosition.Preserve);
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_page, page) || _logScrollViewer is not { } scroll) return;
                if (position == PagePosition.FollowEnd && !FollowEnd) return;
                var y = position switch
                {
                    PagePosition.End or PagePosition.FollowEnd => scroll.ScrollBarMaximum.Y,
                    PagePosition.Preserve => previousOffset.Y,
                    _ => 0
                };
                if (scrollAnchor is { } anchor)
                    y = edit is null ? ResolveScrollAnchor(_logText, scroll, anchor.Text, scrollIndex)
                        : ResolveEditorScrollAnchor(_pageEditor!, scroll, anchor, scrollIndex);
                var x = scrollAnchor is not null ? previousOffset.X : scroll.Offset.X;
                scroll.Offset = new Vector(x, y);
                if (scrollAnchor is not null) _logSelection.QueueSelectionUpdate();
                if (savedPage is not null && edit is not null) _pageEditor!.TextArea.Caret.BringCaretToView();
            }, DispatcherPriority.Loaded);
            var rows = page.Rows.Count == 0 ? 0 : 1 + page.Rows.Skip(1).Count(row => !row.StartsWithinLine);
            _countLabel.Text = Ui.Format($"Строк на странице · {LineNumbers.Format(rows)}");
            if (_isDraft && !_indexOptIn && (KnownLineCount is null || (firstLine is null && rows > 0)))
            {
                _indexOptIn = true;
                _indexPaused = false;
                StartIndexIfNeeded();
            }
            UpdatePageLineNumbers(page, firstLine);
            if (firstLine is null && page.Rows.Count > 0)
            {
                bool indexCoversPage;
                lock (_lineIndexGate)
                {
                    indexCoversPage = page.Rows[0].StartOffset <= _indexedTo;
                }
                if (indexCoversPage)
                {
                    _ = RefreshCurrentPageNumbersAsync(reader, page, generation);
                }
            }
            SetStatus(page.WasTruncated
                ? Ui.Text("Файл изменился во время чтения. Позиция пересчитана по открытому файлу.")
                : edit is not null ? PageEditHint : string.Empty);
            if (!_firstFrameReported && page.Rows.Count > 0)
            {
                _firstFrameReported = true;
                TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => Program.MarkFirstLogFrame());
            }
            RefreshButtons();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_closed)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus(FormatPageLoadError(error));
        }
        finally
        {
            _busy = false;
            _pageLoadFinished = null;
            loaded.SetResult();
            RefreshButtons();
            if (!_closed && FollowEnd && position != PagePosition.FollowEnd)
            {
                _ = LoadPageAsync(_hiddenOffset, saveHistory: false, position: PagePosition.FollowEnd);
            }
            else if (_pendingMinimapRatio is { } ratio && !_closed)
            {
                _pendingMinimapRatio = null;
                _ = NavigateMinimapToRatioAsync(ratio);
            }
        }
    }

    internal static string FormatPageLoadError(Exception error) =>
        Ui.Format($"Не удалось загрузить страницу. {Ui.TranslateLabel(error.Message)}");

    private async Task NavigateMinimapToRatioAsync(double ratio)
    {
        if (_closed) return;
        var request = ++_minimapRequest;
        ratio = Math.Clamp(ratio, 0, 1);
        if (_levelFilterViewport?.IsVisible == true)
        {
            await NavigateFilteredMinimapAsync(ratio, _reader, request, _closing.Token);
            return;
        }
        if (PageNavigationBlocked) return;
        StopFollowingEnd();
        if (_busy)
        {
            _pendingMinimapRatio = ratio;
            return;
        }

        var reader = _reader;
        var token = _closing.Token;
        try
        {
            var read = BeginNavigationRead();
            var available = Math.Max(0, read.Length - _hiddenOffset);
            var target = _hiddenOffset + (long)(available * ratio);
            var aligned = await Task.Run(() => read.AlignToNextLine(
                ratio >= 1 ? read.GetPreviousPageOffset(read.Length) : target), token);
            if (_closed || request != _minimapRequest || !ReferenceEquals(reader, _reader)) return;
            if (_busy)
            {
                _pendingMinimapRatio = ratio;
                return;
            }
            await LoadPageAsync(Math.Max(_hiddenOffset, aligned), saveHistory: true, pageRead: read);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_closed || !ReferenceEquals(reader, _reader)) { }
        catch (IOException error)
        {
            if (!_closed && request == _minimapRequest) SetStatus(Ui.Format($"Переход по миникарте остановлен. {error.Message}"));
        }
    }

    private double MinimapRatioAt(double y)
    {
        var height = _minimap.Bounds.Height;
        return height <= 0 ? 0 : Math.Clamp(y / height, 0, 1);
    }

    private void StopFollowingEnd()
    {
        if (FollowEnd) _endButton.IsChecked = false;
    }

    private Task NavigateToLastPageAsync()
    {
        var read = BeginNavigationRead();
        return NavigateToPageAsync(Math.Max(_hiddenOffset, read.GetPreviousPageOffset(read.Length)),
            saveHistory: true, scrollToEnd: true, pageRead: read);
    }

    private Task GoToEndAsync()
    {
        if (EditLoadedPages) return NavigateToLastPageAsync();
        _endButton.IsChecked = true;
        _pendingMinimapRatio = null;
        _minimapRequest++;
        return LoadPageAsync(_hiddenOffset, position: PagePosition.FollowEnd);
    }

    private Task NavigateAsync(long offset, bool saveHistory) => NavigateToPageAsync(offset, saveHistory, scrollToEnd: false);

    private async Task NavigateToPageAsync(long offset, bool saveHistory, bool scrollToEnd, LogDataReader.PageRead? pageRead = null)
    {
        StopFollowingEnd();
        if (_page is { } current && offset == current.StartOffset && pageRead?.WasTruncated != true)
        {
            if (!_busy && !PageNavigationBlocked)
            {
                if (_pageEdit is not null) RestorePageCaret(scrollToEnd ? _pageEditor!.Document.TextLength : 0);
                else
                {
                    var caret = scrollToEnd ? _logText.Text?.Length ?? 0 : 0;
                    new ScrollSelection(caret, caret, caret).Restore(_logText);
                }
            }
            if (_logScrollViewer is { } scroll)
            {
                scroll.Offset = new Vector(scroll.Offset.X,
                    scrollToEnd ? Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height) : 0);
            }
            return;
        }
        await LoadPageAsync(offset, saveHistory, position: scrollToEnd ? PagePosition.End : PagePosition.Start, pageRead: pageRead);
    }

    private async Task NavigatePreviousAsync(bool scrollToEnd = false, bool adjacent = false)
    {
        if (_page is not { } page || _busy || _closed || PageNavigationBlocked)
        {
            return;
        }
        StopFollowingEnd();
        var fromHistory = !adjacent && _previousOffsets.Count > 0;
        if (!fromHistory && page.StartOffset <= _hiddenOffset) return;
        var read = fromHistory ? null : BeginNavigationRead();
        var offset = read?.GetPreviousPageOffset(page.StartOffset) ?? _previousOffsets[^1];
        await LoadPageAsync(offset, saveHistory: false, position: scrollToEnd ? PagePosition.End : PagePosition.Start,
            popHistory: fromHistory, pageRead: read);
    }

    private async Task JumpByPercentageAsync()
    {
        if (!double.TryParse(_percentBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)
            || percent is < 0 or > 100)
        {
            SetStatus(Ui.Text("Введите процент от 0 до 100."));
            return;
        }
        if (percent == 100)
        {
            await NavigateToLastPageAsync();
            return;
        }

        var reader = _reader;
        try
        {
            var read = BeginNavigationRead();
            var target = Math.Min(read.Length, Math.Max(_hiddenOffset, (long)(read.Length * percent / 100d)));
            var aligned = await Task.Run(() => read.AlignToNextLine(target), _closing.Token);
            if (_closed || reader != _reader) return;
            await NavigateToPageAsync(Math.Max(_hiddenOffset, aligned), saveHistory: true, scrollToEnd: false, pageRead: read);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_closed || reader != _reader) { }
        catch (IOException error)
        {
            SetStatus(Ui.Format($"Переход по проценту остановлен. {error.Message}"));
        }
    }

    private void ScheduleSearch()
    {
        StopSearch();
        _searchCancellation = null;
        ClearSearchResults();
        _searchStatusText.Text = "";
        ToolTip.SetTip(_searchStatusText, null);
        RefreshButtons();
        if (!_searchPanel.IsVisible || string.IsNullOrEmpty(_searchBox.Text) || _closed) return;
        // The replacement can cross the automatic search limit in either direction.
        if (IsWritingPage || _file.Length < TextOperations.AutomaticSearchMaxBytes)
            _searchDebounce.Start();
        else
            _searchStatusText.Text = Ui.Text("Нажмите «Найти» для поиска по большому файлу");
    }

    private void StopSearch()
    {
        StopPendingSearch();
        CancelSearchRead();
    }

    private void StopPendingSearch()
    {
        _searchDebounce.Stop();
        _submitOnTick = false;
    }

    private void CancelSearchRead()
    {
        _searchCancellation?.Cancel();
        _localSearchNavigation?.Cancel();
    }

    private void ClearSearchResults()
    {
        _localSearchNavigation?.Cancel();
        _searchCursor = null;
        _searchResults.Clear();
        _searchSnapshot = null;
        _searchResultButtons.Children.Clear();
        _searchHasMore = false;
        _activeSearchResult = -1;
        _selectedSearchHit = null;
        _lastSearchText = "";
        UpdateMinimapSearch();
    }

    private void SetSearchStatus(string message)
    {
        _searchStatusText.Text = message;
        ToolTip.SetTip(_searchStatusText, message);
        SetStatus(message);
    }

    private static string SearchHitLabel(LogSearchHit hit) =>
        hit.LineNumber is { } line ? $"{LineNumbers.Format(line)} · {hit.Preview}" : hit.Preview;

    private void SetSearchHitLayout(Button hit)
    {
        // In the narrow hit column the normal button insets can consume the whole preview.
        if (_singleLineSearchHits) hit.Padding = new Thickness(1, 4);
        else hit.ClearValue(PaddingProperty);
        var label = (TextBlock)hit.Content!;
        label.TextWrapping = _singleLineSearchHits ? TextWrapping.NoWrap : TextWrapping.Wrap;
        label.TextTrimming = _singleLineSearchHits ? TextTrimming.CharacterEllipsis : TextTrimming.None;
    }

    internal static string FormatSearchStatus(int count, bool hasMore, string? notice)
    {
        var status = count == 0 ? Ui.Text("Совпадений не найдено.") : Ui.Format($"Найдено {count:N0}");
        if (hasMore) status = Ui.Combine(status, Ui.Text(" · нажмите «Ещё»"));
        // The worker can skip a long line well before the search finishes and the UI language may change.
        return notice is null ? status : Ui.Format($"{status} · {Ui.TranslateLabel(notice)}");
    }

    private Task SearchAsync(bool continueSearch, bool jumpToFirst = false) =>
        SearchCoreAsync(continueSearch, jumpToFirst, submitted: false);

    private Task SubmitSearchAsync(bool continueSearch)
    {
        NotifySearchNavigation();
        if (!continueSearch && (IsWritingPage || _reloadingSavedPage) && !_closed
            && _searchPanel.IsVisible && !string.IsNullOrEmpty(_searchBox.Text))
        {
            _submitOnTick = true;
            _searchDebounce.Start();
            return Task.CompletedTask;
        }
        return SearchCoreAsync(continueSearch, jumpToFirst: !continueSearch, submitted: true);
    }

    private async Task SearchCoreAsync(bool continueSearch, bool jumpToFirst, bool submitted)
    {
        var query = _searchBox.Text ?? string.Empty;
        if (query.Length == 0)
        {
            SetSearchStatus(Ui.Text("Введите текст для поиска."));
            return;
        }

        if (_closed || _busy || PageNavigationBlocked) return;
        StopPendingSearch();
        if (continueSearch && _searchSnapshot is { } previousSnapshot && !IsSearchSnapshotCurrent(previousSnapshot))
        {
            ClearSearchResults();
            SetSearchStatus(Ui.Text("Файл изменился. Повторите поиск."));
            return;
        }
        _searchCancellation?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _searchCancellation = source;
        var token = source.Token;
        var generation = _dataGeneration;
        if (!continueSearch || !string.Equals(query, _lastSearchText, StringComparison.Ordinal))
            ClearSearchResults();
        _lastSearchText = query;
        var regex = _regexBox.IsChecked == true;
        var caseSensitive = _caseBox.IsChecked == true;
        var wholeWord = _wholeWordBox.IsChecked == true;
        RefreshButtons();
        SetSearchStatus(Ui.Text("Поиск в логе…"));
        try
        {
            var snapshot = continueSearch ? _searchSnapshot ?? CaptureSearchSnapshot() : CaptureSearchSnapshot();
            _searchSnapshot = snapshot;
            var options = new SearchOptions(query, regex, caseSensitive, wholeWord);
            // The log scanner validates the same options. Keep invalid expressions out of history.
            if (!continueSearch && _recordSearch is { } remember)
            {
                if (options.IsRegex) _ = TextOperations.BuildRegex(options);
                if (_searchHistorySeries.Record(options, submitted) is { } series) remember(options, series);
            }
            var result = await SearchSnapshotAsync(snapshot, options,
                continueSearch ? _searchCursor : null, SearchResultsPerPage, token, long.MaxValue);
            if (_closed || token.IsCancellationRequested || generation != _dataGeneration) return;
            if (!IsSearchSnapshotCurrent(snapshot) || result.FileChanged)
            {
                ClearSearchResults();
                SetSearchStatus(Ui.Text("Файл изменился. Повторите поиск."));
                return;
            }
            foreach (var hit in result.Hits)
            {
                _searchResults.Add(hit);
                var label = new TextBlock { Text = SearchHitLabel(hit), FontSize = 12, Foreground = FocusTheme.Text };
                var button = new Button
                {
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = FocusTheme.Panel,
                    Content = label,
                };
                ToolTip.SetTip(button, label.Text);
                SetButtonStyle(button, "focus-quiet");
                SetSearchHitLayout(button);
                button.Click += async (_, _) =>
                {
                    if (!ReferenceEquals(_searchSnapshot, snapshot)) return;
                    NotifySearchNavigation();
                    await NavigateToSearchHitAsync(snapshot, hit, localSearch: true);
                };
                _searchResultButtons.Children.Add(button);
            }
            UpdateMinimapSearch();
            _searchCursor = result.NextCursor;
            _searchHasMore = result.HasMore;
            SetSearchStatus(FormatSearchStatus(_searchResults.Count, _searchHasMore, result.Message));
            if (jumpToFirst && !continueSearch && result.Hits.Count > 0 && _searchBox.IsFocused)
            {
                // A live refresh can still own the page when the search finishes.
                while (_pageLoadFinished is { } loading) await loading.Task.WaitAsync(token);
                if (!token.IsCancellationRequested && _searchBox.IsFocused && ReferenceEquals(_searchSnapshot, snapshot))
                    await OpenSearchHitAsync(result.Hits[0], snapshot, token);
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException)
        {
            if (!_closed && _searchPanel.IsVisible && ReferenceEquals(_searchCancellation, source))
                SetSearchStatus(Ui.Text("Поиск остановлен"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or RegexMatchTimeoutException)
        {
            if (ReferenceEquals(_searchCancellation, source)) SetSearchStatus(Ui.Format($"Поиск остановлен. {error.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, source))
            {
                _searchCancellation = null;
                RefreshButtons();
            }
        }
    }

    internal sealed record LogSearchSnapshot(long Generation, long IndexResumeGeneration, FileStamp Stamp, long Length,
        long HiddenOffset, byte[] PrefixWitness, LogDataReader Reader, LogLevel Levels)
    {
        // A paused view can still describe a longer file than a fresh search does.
        internal FileStamp ObservedStamp { get; init; } = Stamp;
        internal IReadOnlyList<LogSearchHit> WorkspaceHits { get; set; } = [];
        internal bool Invalidated { get; set; }

        // The worker, late results and already displayed hits all belong to this
        // extent, but each operation must retain its own evidence of a short read.
        internal LogDataReader.PageRead BeginRead(CancellationToken token) => new(Reader, Length, token);
    }

    internal LogSearchSnapshot CaptureSearchSnapshot()
    {
        var current = FileStamp.Read(_path, _file);
        var sameFile = current.Identity == _fileStamp.Identity;
        var length = sameFile ? current.Length : _file.Length;
        byte[] witness;
        try { witness = _reader.ComputeBookmarkDigest(length); }
        catch (Exception error) when (error is EndOfStreamException or ArgumentOutOfRangeException) { witness = []; }
        return new LogSearchSnapshot(_searchGeneration, _indexResumeGeneration, sameFile ? current : _fileStamp,
            length, _hiddenOffset, witness, _reader, SearchLevels) { ObservedStamp = _fileStamp };
    }

    private bool IsActiveWorkspaceSearch(LogSearchSnapshot snapshot) =>
        _workspaceSearch?.TryGetTarget(out var active) == true && ReferenceEquals(active, snapshot);

    internal bool IsSearchSnapshotCurrent(LogSearchSnapshot snapshot) =>
        IsSearchPageCurrent(snapshot, snapshot.Length, snapshot.PrefixWitness);

    private bool IsSearchPageCurrent(LogSearchSnapshot snapshot, long length, byte[]? samples)
    {
        if (samples is null || length < snapshot.Length) return false;
        if (_closed || snapshot.Invalidated || snapshot.Levels != SearchLevels || snapshot.HiddenOffset != _hiddenOffset) return false;
        try
        {
            if (!ReferenceEquals(snapshot.Reader, _reader)) return false;
            // Only the two active result sets participate in the index's per-hit recheck.
            if (snapshot.Generation != _searchGeneration && !ReferenceEquals(snapshot, _searchSnapshot)
                && !IsActiveWorkspaceSearch(snapshot)) return false;
            if (snapshot.PrefixWitness.Length != SHA256.HashSizeInBytes) return false;
            var current = FileStamp.Read(_path, _file);
            if (current.Identity != snapshot.Stamp.Identity || current.Length < length) return false;
            if (current.Length == snapshot.Length && current != snapshot.Stamp) return false;
            // A page may include an append that was not part of the search. Check its
            // own extent at delivery, not only the shorter prefix used to locate the hit.
            var read = new LogDataReader.PageRead(snapshot.Reader, length, default);
            return samples.AsSpan().SequenceEqual(ReadPageSamples(snapshot.Reader, read, snapshot)) && !read.WasTruncated;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private bool IsSearchHitCurrent(LogSearchSnapshot snapshot, LogSearchHit hit)
    {
        try
        {
            var currentStamp = FileStamp.Read(_path, _file);
            if (currentStamp == snapshot.Stamp)
                return snapshot.Generation == _searchGeneration || SearchLineMatches(snapshot.Reader, hit, snapshot.BeginRead(default));
            if (hit.WasIncomplete || currentStamp.Identity != snapshot.Stamp.Identity
                || currentStamp.Length <= snapshot.Length) return false;
            if (hit.Offset != snapshot.HiddenOffset && hit.Offset != snapshot.Reader.PreambleLength
                && !snapshot.Reader.IsNewlineBefore(hit.Offset)) return false;
            var currentText = snapshot.Reader.ReadTerminatedLineText(hit.Offset, hit.LineLengthBytes);
            return currentText is not null && LogDataReader.SearchLineDigest(currentText) == hit.LineDigest;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    internal async Task<LogSearchPage> SearchSnapshotAsync(LogSearchSnapshot snapshot, SearchOptions options,
        LogSearchCursor? cursor, int maxResults, CancellationToken token,
        long maxScanBytes = MaximumSearchBytesPerCall)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        if (maxResults is < 1 or > MaximumSearchResultsPerCall)
            throw new ArgumentOutOfRangeException(nameof(maxResults));
        if (maxScanBytes < 4)
            throw new ArgumentOutOfRangeException(nameof(maxScanBytes));
        if (!IsSearchSnapshotCurrent(snapshot)) return ChangedFile();

        var start = cursor ?? new LogSearchCursor(snapshot.HiddenOffset, 0);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
        try
        {
            var search = Task.Run(() => SearchFile(snapshot, options, start, maxResults, maxScanBytes, linked.Token), linked.Token);
            return await FinishSearchAsync(snapshot, search, linked.Token);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return new LogSearchPage([], null, false, Ui.Text("Вкладка закрыта."));
        }
        catch (ObjectDisposedException) when (_closing.IsCancellationRequested)
        {
            return new LogSearchPage([], null, false, Ui.Text("Вкладка закрыта."));
        }
    }

    private static LogSearchPage ChangedFile() =>
        new([], null, false, Ui.Text("Файл изменился. Повторите поиск.")) { FileChanged = true };

    private async Task<LogSearchPage> FinishSearchAsync(LogSearchSnapshot snapshot, Task<LogSearchPage> search,
        CancellationToken token)
    {
        // A recheck only sees hits already published on the UI thread. Check a late page
        // against the rebuilt index before either search UI builds its labels.
        var generation = _searchRecheckGeneration;
        var result = await search;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!IsSearchSnapshotCurrent(snapshot))
                return ChangedFile();
            if (generation == _searchRecheckGeneration || result.Hits.Count == 0) break;

            generation = _searchRecheckGeneration;
            var changes = await Task.Run(() => CheckSearchLines(snapshot, result.Hits, token), token);
            token.ThrowIfCancellationRequested();
            if (changes is null)
                return ChangedFile();
            foreach (var hit in result.Hits)
                if (changes.TryGetValue(hit.Offset, out var line)) hit.LineNumber = line;
        }
        if (!ReferenceEquals(snapshot, _searchSnapshot) && result.Hits.Count > 0)
        {
            snapshot.WorkspaceHits = result.Hits;
            _workspaceSearch = new(snapshot);
        }
        return result;
    }

    internal async Task<bool> NavigateToSearchHitAsync(LogSearchSnapshot snapshot, LogSearchHit hit,
        CancellationToken cancellationToken = default, bool localSearch = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(hit);
        if (_closed) return false;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        _localSearchNavigation?.Cancel();
        if (localSearch) _localSearchNavigation = source;
        try
        {
            while (_pageLoadFinished is { } loading) await loading.Task.WaitAsync(source.Token);
            if (source.IsCancellationRequested || PageNavigationBlocked || _busy) return false;
            if (!localSearch && !IsSearchSnapshotCurrent(snapshot)) return false;
            return await OpenSearchHitAsync(hit, snapshot, source.Token, localSearch);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { return false; }
        finally
        {
            if (ReferenceEquals(_localSearchNavigation, source)) _localSearchNavigation = null;
        }
    }

    private LogSearchPage SearchFile(LogSearchSnapshot snapshot, SearchOptions options, LogSearchCursor cursor,
        int maxResults, long maxScanBytes, CancellationToken token)
    {
        var levels = snapshot.Levels;
        if (levels == 0) return new([], null, false, null);
        var reader = snapshot.Reader;
        var searchOffset = Math.Max(Math.Max(cursor.Offset, snapshot.HiddenOffset), reader.PreambleLength);
        // Preserve evidence of a transient EOF even if the file recovers before the UI recheck.
        var read = snapshot.BeginRead(token);
        // A rewrite can leave the same hit text but move the resume point inside CRLF.
        // A split long line, in contrast, deliberately resumes inside a record.
        if (cursor.Offset > snapshot.HiddenOffset && cursor.LineOffset < 0 && !cursor.SkipLine
            && !reader.IsLineStart(searchOffset, read))
            return ChangedFile();
        var result = reader.Search(options, cursor with { Offset = searchOffset }, snapshot.Length,
            FindLineNumber(read, searchOffset), maxResults, maxScanBytes, token,
            levels == LogLevel.All ? null : text => (levels & LogLevels.Classify(text)) != 0, read);
        return read.WasTruncated ? ChangedFile() : result;
    }

    private bool IsContinuationAt(long offset)
    {
        if (offset <= _reader.PreambleLength)
        {
            return false;
        }
        return !_reader.IsNewlineBefore(offset);
    }

    private async Task JumpToTimeAsync()
    {
        if (_closed || _busy || PageNavigationBlocked) return;
        var token = _closing.Token;
        var generation = _dataGeneration;
        try
        {
            if (!TryParseRequestedTime(_searchBox.Text?.Trim() ?? "", out var requested))
            {
                SetStatus(Ui.Text("Введите дату и время либо время в формате ЧЧ:ММ:СС[.доли]."));
                return;
            }
            var snapshot = CaptureSearchSnapshot();
            SetStatus(Ui.Text("Поиск записи по времени…"));
            var offset = await Task.Run(() => FindTimeOffset(snapshot, requested, token), token);
            if (_closed || generation != _dataGeneration) return;
            if (IsSearchSnapshotCurrent(snapshot))
            {
                if (offset is null)
                {
                    SetStatus(Ui.Text("Подходящая запись не найдена."));
                    return;
                }
                // The selected record may be new even at the current page offset.
                StopFollowingEnd();
                await LoadPageAsync(offset.Value, search: snapshot);
                if (!snapshot.Invalidated || _closed || generation != _dataGeneration) return;
            }
            SetStatus(Ui.Text("Файл изменился. Повторите переход по времени."));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_closed || generation != _dataGeneration) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or RegexMatchTimeoutException)
        {
            if (!_closed && generation == _dataGeneration) SetStatus(Ui.Format($"Переход по времени остановлен. {error.Message}"));
        }
    }

    private static long? FindTimeOffset(LogSearchSnapshot snapshot, DateTime requested, CancellationToken token)
    {
        var cursor = snapshot.HiddenOffset;
        using var scan = snapshot.BeginRead(token).BeginSequentialScan();
        while (cursor < snapshot.Length)
        {
            token.ThrowIfCancellationRequested();
            var page = scan.ReadPage(cursor, token);
            if (page.FileLength < snapshot.Length || page.WasTruncated)
            {
                snapshot.Invalidated = true;
                return null;
            }
            if (page.Rows.Count == 0 || page.NextOffset <= cursor)
            {
                break;
            }
            foreach (var row in page.Rows)
            {
                if (row.StartsWithinLine)
                {
                    continue;
                }
                if (TryReadTimestamp(row.Text, out var timestamp) && timestamp >= requested)
                {
                    return row.StartOffset;
                }
            }
            cursor = page.NextOffset;
        }
        return null;
    }

    private static readonly Regex TimestampPattern = new(
        @"(?<date>\d{4}-\d{2}-\d{2})[ T](?<time>\d{2}:\d{2}:\d{2}(?:\.\d+)?)|(?<clock>\d{2}:\d{2}:\d{2}(?:\.\d+)?)",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(20));

    private static readonly string[] TimestampDateFormats = ["yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss"];
    private static readonly string[] TimestampClockFormats = ["HH:mm:ss.FFFFFFF", "HH:mm:ss"];

    private static bool TryReadTimestamp(string line, out DateTime timestamp)
    {
        var match = TimestampPattern.Match(line);
        if (match.Success)
        {
            var date = match.Groups["date"];
            var time = match.Groups["time"];
            var clock = match.Groups["clock"];
            Span<char> value = stackalloc char[32];
            int length;
            string[] formats;
            if (date.Success)
            {
                var dateSpan = date.ValueSpan;
                var timeSpan = time.ValueSpan;
                if (timeSpan.Length > 16)
                {
                    timestamp = default;
                    return false;
                }
                dateSpan.CopyTo(value);
                value[dateSpan.Length] = ' ';
                timeSpan.CopyTo(value[(dateSpan.Length + 1)..]);
                length = dateSpan.Length + 1 + timeSpan.Length;
                formats = TimestampDateFormats;
            }
            else
            {
                var clockSpan = clock.ValueSpan;
                if (clockSpan.Length > 16)
                {
                    timestamp = default;
                    return false;
                }
                clockSpan.CopyTo(value);
                length = clockSpan.Length;
                formats = TimestampClockFormats;
            }
            if (DateTime.TryParseExact(value[..length], formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp))
            {
                return true;
            }
        }
        timestamp = default;
        return false;
    }

    private async Task HideBeginningAsync()
    {
        if (_page is not { Rows.Count: > 0 } page)
        {
            return;
        }
        var firstLine = page.Rows.FirstOrDefault(row => !IsContinuationAt(row.StartOffset));
        if (firstLine is null)
        {
            SetStatus(Ui.Text("Нельзя скрыть начало посреди длинной строки. Перейдите к следующей строке."));
            return;
        }
        var boundary = firstLine.StartOffset;
        _hiddenOffset = Math.Max(_hiddenOffset, boundary);
        UpdateMinimapViewport();
        LoadMinimapSamples();
        _previousOffsets.Clear();
        if (_page.StartOffset < _hiddenOffset)
        {
            await NavigateAsync(_hiddenOffset, false);
        }
        RefreshButtons();
        SetStatus(Ui.Text("Просмотр и поиск начинаются с выбранной строки."));
    }

    private async Task TrimBeginningAsync()
    {
        if (IsConsole || _hiddenOffset <= 0 || _busy)
        {
            return;
        }

        var boundary = _hiddenOffset;
        var expected = _fileStamp;
        var preambleLength = _reader.PreambleLength;
        var encoding = _reader.Encoding;
        var confirm = await ShowConfirmationAsync(Ui.Text("Строки перед скрытой границей будут удалены из файла. Рядом будет создана резервная копия. Продолжить?"));
        if (!confirm || _closed || _busy)
        {
            return;
        }

        _busy = true;
        RefreshButtons();
        _trimCancellation?.Dispose();
        _trimCancellation = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var token = _trimCancellation.Token;
        var generation = ++_trimGeneration;
        try
        {
            var backup = await Task.Run(() => TrimFile(_path, boundary, preambleLength, encoding,
                _encodingOverride, expected, token), token);
            if (_closed || generation != _trimGeneration)
            {
                return;
            }

            ResetFileHandle();
            SetStatus(Ui.Format($"Начало удалено. Резервная копия: {backup}"));
            _busy = false;
            await LoadPageAsync(0, saveHistory: false);
            StartIndexIfNeeded();
            LoadMinimapSamples();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
            {
                SetStatus(Ui.Text("Обрезка отменена. Исходный файл не изменён."));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus(Ui.Format($"Не удалось обрезать файл. {Ui.TranslateLabel(error.Message)}"));
        }
        finally
        {
            _trimCancellation?.Dispose();
            _trimCancellation = null;
            _busy = false;
            RefreshButtons();
        }
    }

    private async Task<bool> ShowConfirmationAsync(string message)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window is null)
        {
            return false;
        }

        var dialog = new Window
        {
            Title = Ui.Text("Подтверждение обрезки"),
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = FocusTheme.Panel,
            Foreground = FocusTheme.Text,
        };
        var result = false;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var accept = new Button { Content = Ui.Text("Удалить начало"), MinWidth = 120 };
        var cancel = new Button { Content = Ui.Text("Отмена"), MinWidth = 90 };
        SetButtonStyle(accept, "focus-danger");
        SetButtonStyle(cancel, "focus-quiet");
        accept.Click += (_, _) => { result = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        dialog.Content = new Border
        {
            Padding = new Thickness(18),
            Background = FocusTheme.Panel,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 16,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = FocusTheme.Text }, buttons }
            }
        };
        DialogWindowChrome.Apply(dialog);
        await dialog.ShowDialog(window);
        return result;
    }

    private static string TrimFile(
        string path,
        long boundary,
        long preambleLength,
        TextEncodingKind encoding,
        TextEncodingKind? encodingOverride,
        FileStamp expected,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = System.IO.Path.GetDirectoryName(path) ?? throw new IOException(Ui.Text("Не удалось определить папку файла."));
        var fileName = System.IO.Path.GetFileName(path);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var backup = System.IO.Path.Combine(directory, $"{fileName}.backup-{stamp}");
        var temp = System.IO.Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.trim");
        var backupComplete = false;
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // A same-size rewrite can introduce a BOM. Reapply the original decoding policy
            // before interpreting the byte preceding the saved boundary as a line ending.
            var reader = new LogDataReader(source, LogDataReader.DetectEncoding(source, encodingOverride));
            if (boundary <= 0 || boundary < preambleLength || boundary > source.Length
                || reader.Encoding != encoding || reader.PreambleLength != preambleLength || !reader.IsLineStart(boundary)
                || source.Length != expected.Length || ReadFileStamp(path, source) != expected)
            {
                throw new IOException(Ui.Text("Файл изменился до обрезки."));
            }

            using (var backupStream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.WriteThrough))
            {
                source.Position = 0;
                CopyWithCancellation(source, backupStream, token);
                backupStream.Flush(flushToDisk: true);
                backupComplete = true;
            }

            using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.WriteThrough))
            {
                source.Position = boundary;
                if (preambleLength > 0)
                {
                    source.Position = 0;
                    var preamble = new byte[checked((int)preambleLength)];
                    source.ReadExactly(preamble);
                    target.Write(preamble);
                }
                source.Position = boundary;
                CopyWithCancellation(source, target, token);
                target.Flush(flushToDisk: true);
            }

            CommitTrim(path, temp, source, expected, token);
            return backup;
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
            if (!backupComplete && File.Exists(backup))
            {
                File.Delete(backup);
            }
            throw;
        }
    }

    private static void CommitTrim(string path, string staged, FileStream source, FileStamp expected, CancellationToken token)
    {
        using var publishLock = DocumentFiles.AcquireSaveLock(path);
        token.ThrowIfCancellationRequested();
        if (ReadFileStamp(path, source) != expected)
        {
            throw new IOException(Ui.Text("Файл изменился во время обрезки. Исходник оставлен без изменений, резервная копия сохранена."));
        }
        DocumentFiles.PublishReplacement(staged, path, backup => ReadFileStamp(backup, source) == expected);
    }

    private static void CopyWithCancellation(Stream source, Stream target, CancellationToken token)
    {
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            target.Write(buffer, 0, read);
        }
    }

    public void SetAutoRefresh(bool enabled)
    {
        if (_isDraft || _closed) return;
        _autoRefresh = enabled;
        if (enabled)
        {
            _refreshTimer.Start();
            OnRefreshTimerTick(null, EventArgs.Empty);
        }
        else
        {
            _refreshTimer.Stop();
        }
        RefreshButtons();
    }

    private void ResetFileHandle()
    {
        var replacement = LogDataReader.Open(_path);
        var encoding = LogDataReader.DetectEncoding(replacement, _encodingOverride);
        var reader = new LogDataReader(replacement, encoding);
        _dataGeneration++;
        _indexCancellation?.Cancel();
        var previous = _file;
        _file = replacement;
        _reader = reader;
        _fileStamp = FileStamp.Read(_path, replacement);
        RefreshBookmarkProof();
        previous.Dispose();

        _previousOffsets.Clear();
        _hiddenOffset = 0;
        ResetLineIndex();
        InvalidateRewrittenSearch();
        _logText.SelectionStart = _logText.SelectionEnd = 0;
    }

    private void InvalidateRewrittenSearch()
    {
        // A search started during the pause may already describe the new bytes.
        // RecheckSearchHitsAsync validates both sets of hits after indexing, and
        // navigation checks the selected hit even before that finishes.
        if (_searchResults.Count == 0 || _searchSnapshot is not { } local || !IsSearchSnapshotCurrent(local))
            ClearRewrittenSearch();
        if (_workspaceSearch is null || !_workspaceSearch.TryGetTarget(out var workspace)
            || !IsSearchSnapshotCurrent(workspace))
        {
            _workspaceSearch = null;
            if (_workspaceSearchMatch is not null) SetWorkspaceSearchMatch(null);
        }
        _searchGeneration++;
    }

    private void ClearRewrittenSearch()
    {
        // A query queued during the write has not read from the old handle.
        if (IsWritingPage) CancelSearchRead();
        else StopSearch();
        _skippedSearchLines.Clear();
        ClearSearchResults();
        _searchStatusText.Text = "";
    }

    private async Task RecheckSearchHitsAsync(LogDataReader reader, CancellationToken token)
    {
        // The visible page alone cannot certify hits on other pages. Only reread matching lines
        // and the gaps to their nearest checkpoints, after the new index has been published.
        _searchRecheckGeneration++;
        var index = _lineIndex;
        var local = _searchSnapshot;
        var hits = _searchResults.ToArray();
        if (_workspaceSearch?.TryGetTarget(out var workspace) == true && !workspace.Invalidated && workspace.Levels == SearchLevels
            && workspace.HiddenOffset == _hiddenOffset)
        {
            var numbers = await Task.Run(() => CheckSearchLines(workspace, workspace.WorkspaceHits, token,
                fillMissingNumbers: false), token);
            // All Tabs holds its own rendered descriptions. Reject a stale snapshot independently
            // of any local search the user may have started since the rewrite.
            if (!Current()) return;
            if (numbers is null || numbers.Count > 0)
            {
                workspace.Invalidated = true;
                if (IsActiveWorkspaceSearch(workspace)) SetWorkspaceSearchMatch(null);
            }
        }
        if (local is null || hits.Length == 0 || !ReferenceEquals(local, _searchSnapshot)) return;
        var changes = await Task.Run(() => CheckSearchLines(local, hits, token), token);
        if (!Current() || !ReferenceEquals(local, _searchSnapshot)) return;
        if (changes is null)
        {
            local.Invalidated = true;
            ClearRewrittenSearch();
            return;
        }
        if (changes.Count == 0) return;
        for (var i = 0; i < _searchResults.Count; i++)
        {
            var hit = _searchResults[i];
            if (!changes.TryGetValue(hit.Offset, out var line)) continue;
            hit.LineNumber = line;
            if (_searchResultButtons.Children[i] is Button { Content: TextBlock label } button)
            {
                label.Text = SearchHitLabel(hit);
                ToolTip.SetTip(button, label.Text);
            }
        }

        bool Current() => !_closed && reader == _reader && index == _lineIndex && !token.IsCancellationRequested;
    }

    private static bool SearchLineMatches(LogDataReader reader, LogSearchHit hit, LogDataReader.PageRead read)
    {
        if (!reader.IsLineStart(hit.Offset, read)) return false;
        if (hit.WasIncomplete && hit.Offset + hit.LineLengthBytes != read.Length) return false;
        var text = hit.WasIncomplete
            ? string.Concat(read.ReadPage(hit.Offset, maxPageBytes: LogDataReader.MaximumSearchLineBytes)
                .Rows.Select(row => row.Text))
            : reader.ReadTerminatedLineText(hit.Offset, hit.LineLengthBytes);
        return !read.WasTruncated && text is not null && LogDataReader.SearchLineDigest(text) == hit.LineDigest;
    }

    private Dictionary<long, long>? CheckSearchLines(LogSearchSnapshot snapshot, IEnumerable<LogSearchHit> results,
        CancellationToken token, bool fillMissingNumbers = true)
    {
        var reader = snapshot.Reader;
        var read = snapshot.BeginRead(token);
        var numbers = new Dictionary<long, long>();
        LogLineCheckpoint? previous = null;
        long? verifiedOffset = null;
        long? line = null;
        foreach (var hit in results)
        {
            token.ThrowIfCancellationRequested();
            // Matches on one line are consecutive, but a page break can leave only some numbered.
            if (hit.Offset != verifiedOffset)
            {
                if (!SearchLineMatches(reader, hit, read)) return null;
                verifiedOffset = hit.Offset;
                line = FindLineNumber(read, hit.Offset, previous);
                if (read.WasTruncated) return null;
                if (line is { } current) previous = new(hit.Offset, current - 1);
            }
            if ((fillMissingNumbers || hit.LineNumber.HasValue) && line is { } number && hit.LineNumber != number)
                numbers[hit.Offset] = number;
        }
        return numbers;
    }

    private void ResetLineIndex(bool keepPage = false)
    {
        lock (_lineIndexGate)
        {
            _lineIndex = [];
            _indexedTo = 0;
            _indexedLineCount = 0;
        }
        _totalLineCount = null;
        _indexRestored = false;
        _indexVersion = null;
        if (keepPage) InvalidateFilteredLineNumbers();
        if (keepPage && _page is { Rows.Count: > 0 } page && page.Rows[0].StartOffset > _reader.PreambleLength)
            UpdatePageLineNumbers(page, null);
        else
            RefreshLineCount();
    }

    private static byte[]? ReadPageSamples(LogDataReader reader, LogDataReader.PageRead read, LogSearchSnapshot? search)
    {
        var samples = TryReadObservedDigest(reader, read.Length, read);
        if (samples is null || search is null) return samples;
        // Growth can move the trailing sample beyond the searched bytes. Check the
        // snapshot's own prefix on both sides of the page read in that case.
        var prefix = read.Length == search.Length ? samples : TryReadObservedDigest(reader, search.Length, read);
        return prefix is not null && search.PrefixWitness.AsSpan().SequenceEqual(prefix) ? samples : null;
    }

    private byte[]? TryReadObservedDigest(long size) => TryReadObservedDigest(_reader, size);

    private static byte[]? TryReadObservedDigest(LogDataReader reader, long size, LogDataReader.PageRead? pageRead = null)
    {
        try
        {
            return reader.ComputeBookmarkDigest(size, pageRead);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private async void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        if (_closed || _busy || _pageWrite is not null || !_autoRefresh
            || IsDraggingSelection(_levelFilterViewport?.IsVisible == true ? _filteredLogText : _logText)
            || (HasPendingEdit && (PreserveExternalPageEdit is null || AllowPreserveExternalPageEdit?.Invoke() == false)))
        {
            return;
        }

        try
        {
            var now = FileStamp.Read(_path, _file);
            // A page read can invalidate a previously available proof even at offset zero.
            // No initial samples at all should not force a reopen on every timer tick.
            var lostPageProof = _observedDigest is not null && _bookmarkFingerprint is null;
            var coversView = !lostPageProof && _page?.WasTruncated != true
                && now.Length >= _bookmarkSize && now.Length >= (_page?.FileLength ?? 0);
            if (now == _fileStamp && coversView)
            {
                await RefreshAppendedFilterAsync();
                CompleteConsoleRefresh();
                return;
            }

            var sameIdentity = now.Identity == _fileStamp.Identity;
            var previousContent = coversView && now.Length > _fileStamp.Length && sameIdentity
                ? TryReadObservedDigest(_fileStamp.Length) : null;
            bool? sameSamples = _observedDigest is { } expected && previousContent is not null
                ? expected.AsSpan().SequenceEqual(previousContent) : null;
            var appended = FileRevision.CompareLog(_fileStamp.Length, now.Length, sameIdentity, sameSamples)
                == RevisionChange.Appended
                // Matching the observed prefix does not cover a page visited beyond it while paused.
                && (_bookmarkSize == _fileStamp.Length
                    ? BookmarkCoversPosition(CaptureState())
                    : CanRestoreBookmark(CaptureState()));
            if (appended)
            {
                var wasEditing = EditLoadedPages;
                var preservedDraft = ExitPageEditForExternalRefresh();
                _fileStamp = now;
                UpdateMinimapViewport();
                // The two samples cannot validate a paused index, including a resume check still in flight.
                if (_indexVersion is not null && (_indexPaused || _indexBuilding))
                {
                    ResetLineIndex(keepPage: true);
                    RefreshButtons();
                }
                else
                {
                    // A live tail grows incrementally and no longer matches the original version.
                    _indexVersion = null;
                    _totalLineCount = null;
                    RefreshLineCount();
                }
                RefreshBookmarkProof();
                if (FollowEnd || _page?.HasMore != true || wasEditing)
                {
                    await LoadPageAsync(_page?.StartOffset ?? _hiddenOffset, saveHistory: false,
                        position: FollowEnd ? PagePosition.FollowEnd : PagePosition.Preserve);
                }
                if (preservedDraft) ReportPreservedExternalEdit();
            }
            else await ReloadRewrittenLogAsync();
            if (_closed) return;
            ApplyLargeLogIndexOptInPolicy();
            StartIndexIfNeeded();
            if (appended)
            {
                LoadMinimapSamples();
                await RefreshAppendedFilterAsync();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus(Ui.Format($"Не удалось проверить лог. {error.Message}"));
        }
    }

    private async Task ReloadRewrittenLogAsync()
    {
        ResetFileHandle();
        var preservedDraft = ExitPageEditForExternalRefresh();
        SetStatus(Ui.Text("Файл был заменён, очищен или перезаписан. Позиция и индекс сброшены."));
        await LoadPageAsync(0, saveHistory: false, position: FollowEnd ? PagePosition.FollowEnd : PagePosition.Start);
        if (_closed) return;
        LoadMinimapSamples();
        if (_levelFilterOpen && _levelFilter?.SelectedLevels != LogLevel.All)
        {
            _filterHistory.Clear();
            _ = LoadFilteredPageAsync(new FilterCursor(_hiddenOffset));
        }
        if (preservedDraft) ReportPreservedExternalEdit();
    }

    internal void ReportPreservedExternalEdit() => SetStatus(MainWindow.ExternalDraftStatus);

    internal void ReportConsoleDisconnected(string message)
    {
        if (_closed) return;
        _consoleDisconnectMessage = message;
        RefreshButtons();
        if (!_autoRefresh) SetStatus(Ui.TranslateLabel(message));
    }

    private void CompleteConsoleRefresh()
    {
        if (_consoleDisconnectMessage is null || _closed || _filterReading is not null) return;
        SetAutoRefresh(false);
        SetStatus(Ui.TranslateLabel(_consoleDisconnectMessage));
    }

    private void ApplyLargeLogIndexOptInPolicy()
    {
        if (_file.Length < LargeLogIndexOptInBytes || _indexOptIn)
        {
            return;
        }

        _indexPaused = true;
        if (_indexBuilding)
        {
            _indexCancellation?.Cancel();
        }
        RefreshButtons();
    }

    private void ToggleIndexing()
    {
        _indexPaused = !_indexPaused;
        if (_indexPaused)
            _indexCancellation?.Cancel();
        else
        {
            _indexOptIn = true;
            _indexRestored = false;
            _indexResumeGeneration++;
            // This request can outlive the cancellation of the previous worker.
            _checkIndexOnResume = true;
            StartIndexIfNeeded();
        }
        RefreshButtons();
    }

    // A fresh tab may reuse an existing index, but a miss must never opt in to a full scan.
    private async Task RestoreIndexIfCachedAsync()
    {
        var reader = _reader;
        var file = _file;
        var length = file.Length;
        var token = _closing.Token;
        var points = new List<LogLineCheckpoint>();
        try
        {
            var (cache, total) = await Task.Run(() =>
            {
                var version = LogIndexCache.Open(file, reader, length);
                var count = version?.TryLoad(file, reader, points, points, token) == true
                    ? CountIndexedLines(reader, points[^1]) : (long?)null;
                return (version, count);
            }, token);
            if (total is null || _closed || reader != _reader || !_indexPaused
                || _indexBuilding || _indexedTo != 0 || file.Length != length) return;
            lock (_lineIndexGate) _lineIndex = points;
            _indexVersion = cache;
            _indexRestored = true;
            PublishIndexProgress(reader, points, total);
            RefreshButtons();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ObjectDisposedException or OperationCanceledException) { }
    }

    private void StartIndexIfNeeded()
    {
        if (_closed || _indexPaused) return;
        if (_indexBuilding)
        {
            // A refresh can observe an append after the last length check, while hits are rechecked.
            _indexStartPending = true;
            return;
        }
        var length = _file.Length;
        if (length >= LargeLogIndexOptInBytes && !_indexOptIn)
        {
            _indexPaused = true;
            RefreshButtons();
            return;
        }
        if (_indexedTo > length) ResetLineIndex(keepPage: true);
        if (_indexedTo == length && _totalLineCount.HasValue && !_checkIndexOnResume) return;
        if (length == 0 && !_checkIndexOnResume)
        {
            _totalLineCount = 0;
            RefreshLineCount();
            return;
        }
        _ = BuildLineIndexAsync(length);
    }

    private static long CountIndexedLines(LogDataReader reader, LogLineCheckpoint end)
    {
        if (end.Offset <= reader.PreambleLength) return end.Lines;
        // A dangling UTF-16 byte is rendered at EOF. Never pair it with the preceding unit.
        var partialUnit = reader.Encoding is TextEncodingKind.Utf16LittleEndian or TextEncodingKind.Utf16BigEndian
            && (end.Offset - reader.PreambleLength) % 2 != 0;
        return end.Lines + (partialUnit || !reader.IsNewlineBefore(end.Offset) ? 1 : 0);
    }

    private enum ResumeCheck { Verified, Reindex, ReloadFile }

    private async Task BuildLineIndexAsync(long length)
    {
        var file = _file;
        var reader = _reader;
        var start = new LogLineCheckpoint(_indexedTo, _indexedLineCount);
        var points = _lineIndex;
        var gate = _lineIndexGate;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var token = cancel.Token;
        _indexCancellation = cancel;
        _indexBuilding = true;
        RefreshButtons();

        // The worker never waits for a UI round trip. A busy window naturally skips intermediate ticks.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (!token.IsCancellationRequested && reader == _reader)
                PublishIndexProgress(reader, points, null);
        };
        timer.Start();
        var follow = false;
        // Pausing automatic refresh freezes the displayed text. A manual index request
        // still reads the file, so saved hits and their line numbers must follow that index.
        var recheckSearch = _checkIndexOnResume;
        var version = _indexVersion;
        void RestartAfterTruncation()
        {
            if (points == _lineIndex) ResetLineIndex(keepPage: true);
            // Even the BOM may have changed. Recheck before using this reader again.
            _checkIndexOnResume = true;
            follow = true;
        }

        try
        {
            if (_checkIndexOnResume)
            {
                _checkIndexOnResume = false;
                // A verified handle can still refer to the old file after rotation.
                var stamp = _fileStamp;
                var witness = _autoRefresh ? _observedDigest : null;
                var visible = _autoRefresh ? _page : null;
                var hidden = _hiddenOffset;
                var reloadPage = false;
                var observed = stamp;
                // Older cursors can carry a continuation level from a different version.
                _recheckHistoryThrough = _filterGeneration;
                var filterVersion = _filterVersion;
                var recheckFilter = _autoRefresh && _levelFilterViewport?.IsVisible == true;
                var check = await Task.Run(() =>
                {
                    observed = FileStamp.Read(_path, file);
                    if (stamp.Length > length || observed.Identity != stamp.Identity ||
                        (hidden > 0 && !reader.IsLineStart(hidden)))
                        return ResumeCheck.ReloadFile;
                    // The index, source page and filter can come from three different reads.
                    if (recheckFilter && filterVersion?.IsCurrent(file, reader) == true) recheckFilter = false;
                    var verified = version?.IsCurrent(file, reader) == true;
                    if (!verified)
                    {
                        var fresh = new LogDataReader(file, LogDataReader.DetectEncoding(file, _encodingOverride));
                        if (fresh.Encoding != reader.Encoding || fresh.PreambleLength != reader.PreambleLength)
                            return ResumeCheck.ReloadFile;
                        if (witness is not null && !witness.AsSpan().SequenceEqual(reader.ComputeBookmarkDigest(stamp.Length)))
                            return ResumeCheck.ReloadFile;
                    }
                    reloadPage = !PageStillMatches(reader, visible, token);
                    return verified ? ResumeCheck.Verified : ResumeCheck.Reindex;
                }, token);
                if (_closed || reader != _reader) return;
                token.ThrowIfCancellationRequested();
                var reloadFile = check == ResumeCheck.ReloadFile || _hiddenOffset > length;
                if (reloadFile || reloadPage)
                {
                    while (_pageLoadFinished is { } loading) await loading.Task.WaitAsync(token);
                    if (_closed || reader != _reader) return;
                    token.ThrowIfCancellationRequested();
                    if (_busy || PageNavigationBlocked)
                    {
                        ResetLineIndex(keepPage: true);
                        _indexPaused = true;
                        SetStatus(Ui.Text("Файл изменился. Завершите работу со страницей и продолжите индексирование."));
                        return;
                    }
                    if (reloadFile)
                    {
                        await ReloadRewrittenLogAsync();
                        return;
                    }
                }
                if (points != _lineIndex)
                {
                    _checkIndexOnResume = true;
                    follow = true;
                    return;
                }
                // Even before the first checkpoint, a bounded scan or a filter can have
                // supplied line numbers from a prefix that has since been rewritten.
                if (check != ResumeCheck.Verified)
                {
                    ResetLineIndex(keepPage: true);
                    start = default;
                    points = _lineIndex;
                    version = null;
                }
                if (reloadPage && _autoRefresh && _page is { } current)
                {
                    // The same file and encoding still back the view. Keep the filter cursor,
                    // navigation history and any independently verified index.
                    if (_fileStamp == stamp) _fileStamp = observed;
                    RefreshBookmarkProof();
                    InvalidateRewrittenSearch();
                    await LoadPageAsync(current.StartOffset, saveHistory: false,
                        position: FollowEnd ? PagePosition.FollowEnd : PagePosition.Preserve);
                    if (_closed || reader != _reader) return;
                    LoadMinimapSamples();
                }
                if (recheckFilter) RecheckFilteredPage();
                if (start.Offset == length && _totalLineCount.HasValue)
                {
                    if (recheckSearch) await RecheckSearchHitsAsync(reader, token);
                    return;
                }
            }
            var result = await Task.Run(async () =>
            {
                if (start.Offset == 0)
                {
                    lock (gate) points.EnsureCapacity((int)Math.Min(length / LogIndexCache.Step + 1, 512 * 1024));
                }

                Task<LogLineCheckpoint> Scan() => reader.ScanIndexAsync(start, length, point =>
                {
                    lock (gate) points.Add(point);
                }, token);

                var cache = start.Offset == 0 && length >= LargeLogIndexOptInBytes && !_isDraft && !IsConsole
                    ? LogIndexCache.Open(file, reader, length) : null;
                if (start.Offset == 0) version = cache;
                var end = cache is null ? await Scan().ConfigureAwait(false)
                    : await cache.BuildAsync(file, reader, points, gate, Scan, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                long? total = end.Offset == length ? CountIndexedLines(reader, end) : null;
                return (End: end, Total: total);
            }, token);
            if (_closed || reader != _reader) return;
            if (points != _lineIndex) { follow = true; return; }
            // The scanner emits no data checkpoint for a file containing just a BOM.
            if (result.End.Offset == length && length == reader.PreambleLength)
            {
                lock (gate) points.Add(result.End);
            }
            var currentLength = file.Length;
            if (currentLength < length || result.End.Offset < length)
            {
                RestartAfterTruncation();
                return;
            }
            var publishedTotal = length == currentLength ? result.Total : null;
            _indexVersion = publishedTotal.HasValue ? version : null;
            PublishIndexProgress(reader, points, publishedTotal);
            follow = result.End.Offset > start.Offset && result.End.Offset == length && currentLength > length;
            if (recheckSearch) await RecheckSearchHitsAsync(reader, token);
        }
        catch (EndOfStreamException) when (!_closed && reader == _reader)
        {
            RestartAfterTruncation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_closed
            && reader == _reader && points == _lineIndex && file.Length < length)
        {
            RestartAfterTruncation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed && reader == _reader && points == _lineIndex)
            {
                // A partially scanned prefix must pass the same check as a complete index.
                _indexVersion = version;
                PublishIndexProgress(reader, points, null);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (!_closed && reader == _reader)
            {
                PublishIndexProgress(reader, points, null);
                _indexPaused = true;
                SetStatus(Ui.Format($"Индексирование остановлено. {Ui.TranslateLabel(error.Message)}"));
            }
        }
        finally
        {
            timer.Stop();
            _indexCancellation = null;
            _indexBuilding = false;
            follow |= _indexStartPending;
            _indexStartPending = false;
            if (!_closed)
            {
                // The user can resume while the old worker is draining cancelled reads.
                if (follow || reader != _reader || token.IsCancellationRequested) StartIndexIfNeeded();
                RefreshButtons();
            }
        }
    }

    private void PublishIndexProgress(LogDataReader reader, List<LogLineCheckpoint> points, long? total)
    {
        lock (_lineIndexGate)
        {
            if (points != _lineIndex || points.Count == 0 || (points[^1].Offset == _indexedTo && total is null)) return;
            _indexedTo = points[^1].Offset;
            _indexedLineCount = points[^1].Lines;
        }
        var updateGutter = total.HasValue || _totalLineCount.HasValue;
        _totalLineCount = total;
        if (updateGutter) RefreshLineCount();
        else RefreshIndexLabel();
        if (_page is { Rows.Count: > 0 } page && !_displaySourceLineNumbers.Any(line => line.HasValue)
            && page.Rows[0].StartOffset <= _indexedTo)
            _ = RefreshCurrentPageNumbersAsync(reader, page, _dataGeneration);
        _ = RefreshFilteredLineNumbersAsync();
    }

    private long? FindLineNumber(LogDataReader.PageRead read, long offset, LogLineCheckpoint? previous = null)
    {
        if (offset < read.PreambleLength) return null;

        LogLineCheckpoint closest;
        lock (_lineIndexGate)
        {
            if (offset > _indexedTo)
            {
                if (offset - _indexedTo > 128 * 1024)
                {
                    return null;
                }

                closest = _indexedTo >= read.PreambleLength
                    ? new LogLineCheckpoint(_indexedTo, _indexedLineCount)
                    : new LogLineCheckpoint(read.PreambleLength, 0);
            }
            else
            {
                closest = new(read.PreambleLength, 0);
                var low = 0;
                var high = _lineIndex.Count;
                while (low < high)
                {
                    var middle = low + (high - low) / 2;
                    if (_lineIndex[middle].Offset <= offset) low = middle + 1;
                    else high = middle;
                }
                if (low > 0) closest = _lineIndex[low - 1];
            }
        }

        // Adjacent filtered hits often share a block. Only read the gap between them.
        if (previous is { } point && point.Offset > closest.Offset && point.Offset <= offset) closest = point;
        var result = read.ScanLineBreaks(closest, offset);
        return !read.WasTruncated && result.Offset == offset ? result.Lines + 1 : null;
    }

    private async Task RefreshCurrentPageNumbersAsync(LogDataReader reader, LogPage page, long generation)
    {
        var token = _closing.Token;
        var index = _lineIndex;
        try
        {
            var read = new LogDataReader.PageRead(reader, page.FileLength, token);
            var line = await Task.Run(() => FindLineNumber(read, page.Rows[0].StartOffset), token);
            if (line.HasValue && !_closed && _dataGeneration == generation && ReferenceEquals(_page, page) && index == _lineIndex)
            {
                UpdatePageLineNumbers(page, line);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_closed || generation != _dataGeneration) { }
        catch (IOException error)
        {
            if (!_closed && generation == _dataGeneration) SetStatus(Ui.Format($"Не удалось уточнить номера строк. {error.Message}"));
        }
    }

    private void UpdatePageLineNumbers(LogPage page, long? lineNumber)
    {
        var rowStarts = new List<int>(page.Rows.Count);
        var lineNumbers = new List<long?>(page.Rows.Count);
        var textOffset = 0;
        for (var index = 0; index < page.Rows.Count; index++)
        {
            var row = page.Rows[index];
            if (index == 0 || !row.StartsWithinLine)
            {
                if (index > 0)
                {
                    textOffset += Environment.NewLine.Length;
                    lineNumber++;
                }
                rowStarts.Add(textOffset);
                lineNumbers.Add(lineNumber);
            }
            textOffset += row.Text.Length;
        }
        _displayRowStarts = [.. rowStarts];
        _displaySourceLineNumbers = [.. lineNumbers];

        RefreshLineCount();
        if (_pageEdit is null) UpdateLineGutterText();
        else _pageLineNumbers!.FirstLineNumber = lineNumbers.FirstOrDefault();
        TextPositionChanged?.Invoke();
    }

    internal (long Line, int Selected, int SelectedLines, bool IsPageLine)? TextPosition
    {
        get
        {
            var filtered = _levelFilterViewport?.IsVisible == true;
            if (!filtered && _page is null) return null;
            if (!filtered && _pageEdit is not null && _pageEditor is { } editor)
            {
                var line = editor.TextArea.Caret.Line;
                var first = _displaySourceLineNumbers.FirstOrDefault();
                return (first + line - 1 ?? line, editor.SelectionLength, MultiCaretEditing.SelectedLineCount(editor.TextArea), first is null);
            }
            var box = filtered ? _filteredLogText : _logText;
            var length = box.Text?.Length ?? 0;
            var caret = Math.Clamp(box.CaretIndex, 0, length);
            var start = Math.Clamp(box.SelectionStart, 0, length);
            var end = Math.Clamp(box.SelectionEnd, 0, length);
            var selected = Math.Abs(end - start);
            int RowAt(int offset)
            {
                if (filtered) return Math.Max(0, _filteredLevelBands!.RowIndex(offset));
                var index = Array.BinarySearch(_displayRowStarts, offset);
                return index < 0 ? Math.Max(0, ~index - 1) : index;
            }
            var pageLine = RowAt(caret);
            var fileLine = (filtered ? _filteredSourceLineNumbers : _displaySourceLineNumbers).ElementAtOrDefault(pageLine);
            var lines = selected == 0 ? 0 : RowAt(Math.Max(start, end) - 1) - RowAt(Math.Min(start, end)) + 1;
            return (fileLine ?? pageLine + 1, selected, lines, fileLine is null);
        }
    }

    private void UpdateDisplayedLineCount() =>
        _positionLabel.Text = DisplayLineCount is { } count ? Ui.Format($"Всего строк · {LineNumbers.Format(count)}") : "";
    private void RefreshIndexLabel() =>
        _indexLabel.Text = KnownLineCount is null && _indexedLineCount > 0
            ? Ui.Format($"Посчитано · {LineNumbers.Format(_indexedLineCount)}")
            : "";

    private void RefreshLineCount()
    {
        UpdateDisplayedLineCount();
        RefreshIndexLabel();
        var sourceLineNumbers = _levelFilterViewport?.IsVisible == true ? _filteredSourceLineNumbers : _displaySourceLineNumbers;
        var last = sourceLineNumbers.LastOrDefault();
        var lastPageLine = Array.FindLastIndex(sourceLineNumbers, static value => value is null) + 1;
        _lineNumberLabel.Text = lastPageLine > 0 ? PageLineNumberHint
            : last is { } lastLine ? Ui.Format($"Строки {LineNumbers.Format(sourceLineNumbers[0]!.Value)}–{LineNumbers.Format(lastLine)}")
            : string.Empty;

        var typeface = new Typeface(_lineGutterText.FontFamily);
        FormattedText Measure(string label) => new(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, _lineGutterText.FontSize, _lineGutterText.Foreground);
        var lastKnown = last ?? sourceLineNumbers.LastOrDefault(value => value.HasValue) ?? 0;
        var numbers = Measure(LineNumbers.Format(Math.Max(KnownLineCount ?? 0, lastKnown)));
        var lineHeight = numbers.Height;
        var width = numbers.Width;
        if (lastPageLine > 0)
            width = Math.Max(width, Measure(LineNumbers.FormatPageLine(lastPageLine)).Width);
        var measured = Math.Max(32, Math.Ceiling(width) + 16);
        var pageTextWidth = Math.Ceiling(Measure("00").Width);
        if (_gutterWidth == measured && _logLineHeight == lineHeight && _pageTextWidth == pageTextWidth) return;
        _pageTextWidth = pageTextWidth;
        _logLineHeight = lineHeight;
        _gutterWidth = measured;
        _updateSearchLayout?.Invoke();
    }

    private void OnLogTextLayoutUpdated(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _pageEdit is null ? (Control)_logText : _pageEditor)) return;
        AttachLogScrollViewer();
        if (FollowEnd && _page is { HasMore: false } && _logScrollViewer is { } scroll && scroll.Offset.Y < scroll.ScrollBarMaximum.Y)
            scroll.Offset = new Vector(scroll.Offset.X, scroll.ScrollBarMaximum.Y);
        if (_pageEdit is null)
        {
            UpdateLineGutterText();
            if (_levelFilterViewport?.IsVisible != true) _levelBands.InvalidateVisual();
        }
    }

    private void AttachLogScrollViewer()
    {
        Control surface = _pageEdit is null ? _logText : _pageEditor!;
        if (_logScrollViewer is { } current && surface.IsVisualAncestorOf(current)) return;
        var scrollViewer = surface.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (ReferenceEquals(scrollViewer, _logScrollViewer))
        {
            return;
        }
        _verticalLogScrollbar.SetOwner(scrollViewer);
        _draggedPage = null;
        if (_logScrollViewer is not null)
        {
            _logScrollViewer.ScrollChanged -= OnLogScrollChanged;
        }
        _logScrollViewer = scrollViewer;
        if (_logScrollViewer is not null)
        {
            UpdateScrollBarAutoHide();
            _logScrollViewer.ScrollChanged += OnLogScrollChanged;
            _lineGutterScrollViewer.Offset = new Vector(0, _logScrollViewer.Offset.Y);
        }
    }

    private void UpdateScrollBarAutoHide()
    {
        // In the shortest split only the line itself fits. Overlay the scrollbar
        // like the filtered viewport until it can have its own row again.
        if (_logScrollViewer is { } viewer)
            viewer.AllowAutoHide = !_wordWrap && ((Control?)VisiblePageEditor ?? _logText).Bounds.Height < LineSpace();
    }

    private void OnLogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_levelFilterViewport?.IsVisible == true) return;
        if (_logScrollViewer is { } scrollViewer)
        {
            _lineGutterScrollViewer.Offset = new Vector(0, scrollViewer.Offset.Y);
            UpdateMinimapViewport();
            _levelBands.InvalidateVisual();
        }
    }

    private void UpdateLineGutterText()
    {
        var isFiltered = _levelFilterViewport?.IsVisible == true;
        var sourceLineNumbers = isFiltered ? _filteredSourceLineNumbers : _displaySourceLineNumbers;
        var scrollViewer = isFiltered ? _filteredLogScrollViewer : _logScrollViewer;
        if (sourceLineNumbers.Length == 0)
        {
            _lineGutterText.Text = string.Empty;
            return;
        }

        string Label(int index) => sourceLineNumbers[index] is { } line
            ? LineNumbers.Format(line)
            : LineNumbers.FormatPageLine(index + 1);
        var values = new List<string>();
        var textBox = isFiltered ? _filteredLogText : _logText;
        var rowStarts = isFiltered ? _filteredLevelBands!.RowStarts : _displayRowStarts;
        var layout = isFiltered && !_wordWrap ? null
            : textBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.TextLayout;
        if (layout is not null && layout.TextLines.Count > 0 && rowStarts.Count == sourceLineNumbers.Length)
        {
            var text = textBox.Text ?? string.Empty;
            var rowIndex = 0;
            foreach (var visualLine in layout.TextLines)
            {
                var start = Math.Clamp(visualLine.FirstTextSourceIndex, 0, text.Length);
                while (rowIndex + 1 < rowStarts.Count && rowStarts[rowIndex + 1] <= start)
                {
                    rowIndex++;
                }

                values.Add(start == rowStarts[rowIndex] ? Label(rowIndex) : string.Empty);
            }
        }
        else
        {
            for (var index = 0; index < sourceLineNumbers.Length; index++)
                values.Add(Label(index));
        }

        _lineGutterText.Text = string.Join(Environment.NewLine, values);
        if (scrollViewer is not null)
        {
            _lineGutterScrollViewer.Offset = new Vector(0, scrollViewer.Offset.Y);
        }
    }

    private async void LoadMinimapSamples()
    {
        if (_closed) return;
        if (_minimapLoading)
        {
            _minimapRefreshPending = true;
            return;
        }
        _minimapRefreshPending = false;
        var length = _file.Length;
        if (length == 0)
        {
            _minimap.Widths = [];
            return;
        }
        _minimapLoading = true;
        var generation = _dataGeneration;
        var reader = _reader;
        var start = _hiddenOffset;
        try
        {
            var token = _closing.Token;
            var widths = await Task.Run(() => reader.ReadMinimapWidths(start, length, token), token);
            if (_closed || generation != _dataGeneration || start != _hiddenOffset)
            {
                return;
            }
            _minimap.Widths = widths;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            if (!_closed)
            {
                SetStatus(Ui.Format($"Миникарта не обновлена. {error.Message}"));
            }
        }
        finally
        {
            _minimapLoading = false;
            if (!_closed && (_minimapRefreshPending || generation != _dataGeneration || start != _hiddenOffset))
            {
                Dispatcher.UIThread.Post(LoadMinimapSamples);
            }
        }
    }

    private void RefreshButtons()
    {
        if (_closed) return;
        var enabled = !_busy && !PageNavigationBlocked;
        UpdatePageModeControls();
        _levelFilterButton.IsVisible = SupportsLevels;
        // The read-only text also uses this overlay for whitespace markers.
        _levelBands.IsVisible = _pageEdit is null && _levelFilterViewport?.IsVisible != true;
        _levelFilterButton.IsEnabled = CanFilterLevels || _levelFilterOpen;
        _pauseButton.Content = _autoRefresh ? Ui.Text("Пауза") : Ui.Text("Продолжить");
        _liveLabel.Text = _isDraft ? "" : _consoleDisconnectMessage is not null ? Ui.Text("● Источник отключён")
            : _autoRefresh ? Ui.Text("● Обновляется") : Ui.Text("● На паузе");
        _liveLabel.Foreground = _autoRefresh && _consoleDisconnectMessage is null ? FocusTheme.Success : FocusTheme.Muted;
        _indexButton.Background = _indexPaused ? FocusTheme.Hover : Brushes.Transparent;
        _indexButton.Foreground = _indexPaused ? FocusTheme.Accent : FocusTheme.Text;
        var largeIndexOptInRequired = _file.Length >= LargeLogIndexOptInBytes && !_indexOptIn && _totalLineCount is null;
        _indexButton.Content = _indexRestored ? Ui.Text("Индекс готов")
            : !_indexPaused ? Ui.Text("Индексирование")
            : largeIndexOptInRequired ? Ui.Text("Индексировать весь файл") : Ui.Text("Продолжить индекс");
        ToolTip.SetTip(_indexButton, _indexRestored
            ? Ui.Text("Загружен сохранённый индекс. Нажмите, чтобы индексировать и новые строки.")
            : _indexPaused && largeIndexOptInRequired
                ? Ui.Text("Большой файл не индексируется автоматически. Нажмите, чтобы начать полный проход.")
                : Ui.Text("Построить индекс строк для навигации по файлу."));
        _previousButton.IsEnabled = enabled && (_previousOffsets.Count > 0 || _page?.StartOffset > _hiddenOffset);
        _nextButton.IsEnabled = enabled && _page?.HasMore == true;
        _startButton.IsEnabled = enabled && _page is not null;
        _endButton.IsEnabled = _page is not null && !PageNavigationBlocked && (!_busy || FollowEnd);
        _middleButton.IsEnabled = enabled && _file.Length > 0;
        _pauseButton.IsVisible = !_isDraft;
        _liveLabel.IsVisible = !_isDraft && (_pageEdit is null || EditsPagesByDefault);
        _pauseButton.IsEnabled = !_closed && _consoleDisconnectMessage is null;
        _indexButton.IsEnabled = !_closed && (!_indexBuilding || _indexCancellation is not null);
        _cancelIndexButton.IsVisible = _indexBuilding && !_indexPaused;
        _cancelTrimButton.IsVisible = _trimCancellation is not null;
        _hideButton.IsVisible = !_isDraft && !EditsPagesByDefault;
        _revealButton.IsVisible = !_isDraft && !EditsPagesByDefault;
        _trimButton.IsVisible = !_isDraft && !EditsPagesByDefault && !IsConsole;
        var canChangeBeginning = enabled && _pageEdit is null;
        _hideButton.IsEnabled = canChangeBeginning && _page?.Rows.Count > 0;
        _revealButton.IsEnabled = canChangeBeginning && _hiddenOffset > 0;
        _trimButton.IsEnabled = canChangeBeginning && _hiddenOffset > 0;
        _searchButton.IsEnabled = enabled && _searchCancellation is null;
        _moreButton.IsEnabled = _searchButton.IsEnabled && _searchHasMore;
        _cancelSearchButton.IsVisible = _searchCancellation is not null;
        _openSearchButton.IsEnabled = enabled;
        _timeButton.IsEnabled = enabled;
        if (_levelFilterViewport?.IsVisible == true)
        {
            _previousButton.IsEnabled = !_busy && _filterReading is null && (_filterHistory.Count > 0 || CanReadEarlierMatches);
            _nextButton.IsEnabled = !_busy && _filterReading is null && _filterNext.HasValue;
            _startButton.IsEnabled = _endButton.IsEnabled = _middleButton.IsEnabled = false;
            _timeButton.IsEnabled = false;
            _hideButton.IsEnabled = _revealButton.IsEnabled = _trimButton.IsEnabled = false;
            _levelFilterButton.Content = Ui.Text("Закрыть уровни");
        }
        if (_levelFilterOpen)
        {
            _levelFilter!.IsEnabled = !HasPendingEdit;
            _levelFilterButton.IsEnabled = true;
            if (_levelFilter.SelectedLevels != LogLevel.All)
                _editPageButton.IsEnabled = _savePageButton.IsEnabled = _cancelPageButton.IsEnabled = false;
        }
    }

    private void SetStatus(string text)
    {
        _statusLabel.Text = text;
        _statusLabel.IsVisible = text.Length > 0;
        StatusChanged?.Invoke(text);
    }

    private bool TryParseRequestedTime(string text, out DateTime requested)
    {
        if (DateTime.TryParseExact(text, ["yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out requested))
        {
            return true;
        }
        if (DateTime.TryParseExact(text, ["HH:mm:ss.FFFFFFF", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            var current = _page?.Rows.FirstOrDefault()?.Text;
            if (current is not null && TryReadTimestamp(current, out var currentTimestamp))
            {
                requested = currentTimestamp.Date + time.TimeOfDay;
            }
            else
            {
                requested = DateTime.Today + time.TimeOfDay;
            }
            return true;
        }
        requested = default;
        return false;
    }

    private static FileStamp ReadFileStamp(string path, FileStream file)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // Open the path anew: the held reader can still refer to the old file after rotation.
                using var pathHandle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (GetFileInformationByHandle(pathHandle, out var information))
                {
                    var index = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
                    var length = ((long)information.FileSizeHigh << 32) | information.FileSizeLow;
                    var creation = ToDateTime(information.CreationTime);
                    var lastWrite = ToDateTime(information.LastWriteTime);
                    return new FileStamp(length, lastWrite, creation, true,
                        $"{information.VolumeSerialNumber:X8}:{index:X16}");
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var info = new FileInfo(path);
        return new FileStamp(info.Exists ? info.Length : file.Length, info.LastWriteTimeUtc, info.CreationTimeUtc,
            info.Exists, $"fallback:{info.CreationTimeUtc.Ticks}:{info.Exists}");
    }

    private static DateTime ToDateTime(Win32FileTime value) => DateTime.FromFileTimeUtc(((long)value.High << 32) | value.Low);

    internal readonly record struct FileStamp(long Length, DateTime LastWriteUtc, DateTime CreationUtc, bool Exists, string Identity)
    {
        public static FileStamp Read(string path, FileStream file) => ReadFileStamp(path, file);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, ref NativeFileIdInfo information, uint bufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileIdInfo
    {
        public ulong Volume;
        public FileId128 Id;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct FileId128
    {
        public ulong Low;
        public ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public Win32FileTime CreationTime;
        public Win32FileTime LastAccessTime;
        public Win32FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

}

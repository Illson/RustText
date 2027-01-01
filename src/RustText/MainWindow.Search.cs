using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using AvaloniaEdit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using RustText.Demo.Editor;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private TextBox _searchInput = null!;
    private TextBox _replacement = null!;
    private ToggleButton _regexOption = null!;
    private ToggleButton _caseOption = null!;
    private ToggleButton _wordOption = null!;
    private ToggleButton _allTabs = null!;
    private ToggleButton _onlyCurrent = null!;
    private ToggleButton _replaceMode = null!;
    private Button _findAll = null!;
    private Button _cancelSearch = null!;
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly SearchHistorySeries _searchHistorySeries = new();
    private WorkTab? _searchTab;
    private WorkTab? _searchHistoryTab;
    private TextBlock _searchStatus = null!;
    private ListBox _searchResults = null!;
    private SearchResultsPanel _searchPanel = null!;
    private (Button Command, IPointer Pointer)? _searchHeightHold;
    private HashSet<long>? _unlistedResultTabs;
    private CancellationTokenSource? _searchCancellation;
    private (WorkTab Tab, SearchHit Hit)? _searchFocus;
    private MarkdownCodeSelection? _markdownCodeSelection;
    private LogView? _workspaceSearchLog;
    private CancellationTokenSource? _workspaceResultNavigation;
    private CancellationTokenSource? _editorNavigation;
    private SearchSnapshot? _searchSnapshot;
    private WeakReference<SearchSnapshot>? _lastNavigation;
    private Regex? _highlightPattern;

    private SearchSnapshot GetSearchSnapshot(TextDocument document, bool active = true)
    {
        var cached = _searchSnapshot;
        if (cached is null) _lastNavigation?.TryGetTarget(out cached);
        if (cached is null || !ReferenceEquals(cached.Version, document.Version))
            cached = new(document.CreateSnapshot());
        if (active && PanelHost.IsVisible) _searchSnapshot = cached;
        else if (active) _lastNavigation = new(cached);
        return cached;
    }

    private void BuildSearchPanel()
    {
        _searchInput = new TextBox { PlaceholderText = Ui.Text("Найти в тексте") };
        _replacement = new TextBox { PlaceholderText = Ui.Text("Заменить на") };
        SearchBar.StyleInput(_searchInput);
        SearchBar.StyleInput(_replacement);
        _regexOption = SearchBar.Option(".*", Ui.Text("Регулярное выражение"));
        _caseOption = SearchBar.Option("Aa", Ui.Text("Учитывать регистр"));
        _wordOption = SearchBar.Option("«»", Ui.Text("Целое слово"));
        _allTabs = SearchBar.Option(Ui.Text("Все вкладки"), Ui.Text("Искать во всех вкладках"));
        _onlyCurrent = SearchBar.Option(Ui.Text("Только текущее"), Ui.Text("Подсвечивать только текущее совпадение"));
        _searchResults = new ListBox();
        _searchStatus = SearchBar.Status();

        var rows = SearchBar.MakeRows();
        var find = SearchBar.Command(Ui.Text("Найти"), () =>
        {
            _searchInput.Focus();
            Run(FindAsync);
        }, primary: true);
        _findAll = SearchBar.Command(Ui.Text("Найти все"), () => Run(() => FindMatchesAsync(selectAll: true)),
            description: Ui.Text("Выделить все совпадения в текущем документе"));
        SearchBar.AddRow(rows, 0, SearchBar.Options(_regexOption, _caseOption, _wordOption),
            _searchInput, find, _findAll, SearchBar.Icon("×", Ui.Text("Закрыть поиск (Esc)"), CloseSearchPanel));

        var replace = SearchBar.Command(Ui.Text("Заменить"), () => Run(() => ReplaceAsync(false)));
        var replaceAll = SearchBar.Command(Ui.Text("Заменить все"), () => Run(() => ReplaceAsync(true)));
        var replaceLabel = new TextBlock
        {
            Text = Ui.Text("Замена"),
            Foreground = FocusTheme.Muted,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        SearchBar.AddRow(rows, 1, replaceLabel, _replacement, replace, replaceAll);
        _replaceMode = SearchBar.Option(Ui.Text("Замена"), Ui.Text("Показать или скрыть поля замены (Ctrl+H)"));
        _replaceMode.IsCheckedChanged += (_, _) => SetReplacementVisible();
        SetReplacementVisible();

        _cancelSearch = SearchBar.Icon("■", Ui.Text("Остановить поиск"), CancelSearch);
        _cancelSearch.IsVisible = false;
        var resultsToggle = SearchBar.ResultsToggle(_searchResults);
        resultsToggle.Click += (_, _) =>
        {
            _focus.Navigate();
            if (_searchResults.IsVisible) RevealShellHitAfterLayout(onlyIfVisible: true);
        };
        var footer = SearchBar.Footer(_searchStatus,
            _allTabs, _onlyCurrent, _replaceMode, _cancelSearch,
            SearchBar.Command(Ui.Text("История поиска"), () => Run(() => ShowSearchHistoryAsync(
                ActiveTab, _searchInput, _regexOption, _caseOption, _wordOption, _searchHistorySeries.Reset))),
            SearchBar.Icon("↑", Ui.Text("Предыдущее совпадение (Shift+F3)"), () => Run(() => NavigateSearchFromAsync(true, null))),
            SearchBar.Icon("↓", Ui.Text("Следующее совпадение (F3)"), () => Run(() => NavigateSearchFromAsync(false, null))),
            resultsToggle);
        var commands = new ScrollViewer
        {
            Content = new StackPanel { Spacing = 2, Children = { rows, footer } },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var panelPadding = PanelHost.Padding;
        var toolbarPadding = ToolbarHost.Padding;
        _searchPanel = new SearchResultsPanel(commands, _searchResults, () => AvailableSearchHeight(compact: false),
            () => ActiveTab?.Shell is null ? 112 : Math.Clamp(40 + Bounds.Height - MinHeight, 40, 112),
            CommandBudget);
        PanelHost.Child = _searchPanel;
        PanelHost.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) _searchPanel.UpdateHeight();
        };

        double CommandBudget()
        {
            // Once commands and hits share their last row, reclaim outer insets for
            // text. Decide against the normal padding so changing it cannot feed back.
            var budget = AvailableSearchHeight(compact: true) + PanelHost.Padding.Bottom - panelPadding.Bottom;
            if (ToolbarHost.IsVisible)
                budget += ToolbarHost.Padding.Top + ToolbarHost.Padding.Bottom - toolbarPadding.Top - toolbarPadding.Bottom;
            if (_searchHeightHold is null)
            {
                var tight = PanelHost.IsVisible && budget < SearchResultsPanel.MinimumCommandHeight;
                PanelHost.Padding = tight ? new Thickness(panelPadding.Left, 0, panelPadding.Right, 0) : panelPadding;
                ToolbarHost.Padding = tight ? new Thickness(toolbarPadding.Left, 0, toolbarPadding.Right, 0) : toolbarPadding;
            }
            return budget;
        }

        PanelHost.GotFocus += (_, _) => _focus.Navigate();
        AddHandler(PointerReleasedEvent, (_, e) => ReleaseSearchHeight(e.Pointer), RoutingStrategies.Bubble, handledEventsToo: true);
        Deactivated += (_, _) => ReleaseSearchHeight();
        SizeChanged += (_, _) => _searchPanel.UpdateHeight();
        ToolbarHost.SizeChanged += (_, _) => _searchPanel.UpdateHeight();
        ToolbarHost.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) _searchPanel.UpdateHeight();
        };

        // A held Enter can outlive the search panel. Don't let auto-repeat submit a terminal draft.
        var enterInSearch = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (PanelHost.IsKeyboardFocusWithin) enterInSearch = true;
            else if (enterInSearch && ActiveTab?.Shell?.IsKeyboardFocusWithin == true) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) enterInSearch = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => enterInSearch = false;

        _searchInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Run(FindAsync);
        };
        _replacement.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && PanelHost.IsVisible) _focus.Navigate();
        };
        _searchHistorySeries.Observe(_searchInput);
        _searchInput.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            if (PanelHost.IsVisible) _focus.Navigate();
            ScheduleSearch();
        };
        foreach (var option in new[] { _regexOption, _caseOption, _wordOption, _allTabs, _onlyCurrent, _replaceMode })
            option.IsCheckedChanged += (_, _) => { if (PanelHost.IsVisible) _focus.Navigate(); };
        _regexOption.IsCheckedChanged += (_, _) => ScheduleSearch();
        _caseOption.IsCheckedChanged += (_, _) => ScheduleSearch(caseChanged: true);
        _wordOption.IsCheckedChanged += (_, _) => ScheduleSearch();
        _allTabs.IsCheckedChanged += (_, _) => { _searchHistorySeries.Reset(); ScheduleSearch(); };
        _onlyCurrent.IsCheckedChanged += (_, _) => RefreshSearchHighlights();
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            if (PanelHost.IsVisible)
                Run(() => FindMatchesAsync(automatic: true));
        };
        Closed += (_, _) => CancelSearch();
        // F3 and the terminal's End button can move the selection without changing the selected row.
        _searchResults.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (_searchResults.SelectedItem is ListBoxItem { Tag: EditorSearchResult } item
                && e.GetCurrentPoint(null).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed
                && IsWithin(e.Source as Visual, item))
                _searchResults.SelectedItem = null;
        }, RoutingStrategies.Tunnel);
        _searchResults.SelectionChanged += (_, _) =>
        {
            ClearWorkspaceSearchMatch();
            if (_searchResults.SelectedItem is not ListBoxItem { Tag: SearchResult result } item
                || !_tabs.ContainsKey(result.Tab.Id)) return;
            if (result is LogSearchResult fromLog)
            {
                Run(() => OpenWorkspaceLogResultAsync(item, fromLog));
                return;
            }

            var fromEditor = (EditorSearchResult)result;
            if (fromEditor.Tab.Revision != fromEditor.Revision || fromEditor.Tab.SearchEditor is not { } editor
                || !ReferenceEquals(editor.Document, fromEditor.Document))
            {
                _searchStatus.Text = Ui.Text("Текст изменился. Повторите поиск.");
                return;
            }

            var switchingShell = fromEditor.Tab.Shell is not null && !ReferenceEquals(ActiveTab, fromEditor.Tab);
            _searchFocus = (fromEditor.Tab, fromEditor.Hit);
            SelectText(fromEditor.Tab, fromEditor.Hit.Offset, fromEditor.Hit.Length, searchEditor: editor);
            if (switchingShell) RevealShellHitAfterLayout(onlyIfVisible: false);
            RefreshSearchHighlights();
        };

        void SetReplacementVisible()
        {
            foreach (var control in new Control[] { replaceLabel, _replacement, replace, replaceAll })
                control.IsVisible = _replaceMode.IsChecked == true;
            if (_replaceMode.IsChecked == true && CloseFilterForReplacement())
                _replacement.Focus();
        }
    }

    private static StackPanel Row(params Control[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        foreach (var control in controls)
        {
            panel.Children.Add(control);
        }

        return panel;
    }

    private SearchOptions CurrentQuery() => new(_searchInput.Text ?? "", _regexOption.IsChecked == true,
        _caseOption.IsChecked == true, _wordOption.IsChecked == true);

    private bool CloseFilterForReplacement()
    {
        if (ActiveTab is not { EditorLogFilter.IsFiltering: true } tab) return false;
        CloseEditorLevelFilter(tab);
        return true;
    }

    private void OpenSearchPanel(bool replace = false)
    {
        var preview = ActiveTab?.MarkdownPreview;
        var source = ActiveTab?.Editor;
        var previewVersion = preview is not null ? source?.Document.Version : null;
        var previewSelection = preview?.IsKeyboardFocusWithin == true && source is not null
            && FocusManager?.GetFocusedElement() is SelectableTextBlock block
            ? preview.SearchSelection(block, source.Document) : null;
        var selectedText = previewSelection?.Text;
        if (ActiveTab is { } active) ShowMarkdownSource(active);
        if (ActiveTab?.IsTool == true) return;
        if (!replace && ActiveTab?.Log is { } log)
        {
            if (PanelHost.IsVisible) CloseSearchPanel();
            log.FocusSearch();
            return;
        }

        _focus.SearchNavigation(_searchInput);
        if (ActiveTab?.SearchEditor is { } editor && !_searchInput.IsKeyboardFocusWithin && !_replacement.IsKeyboardFocusWithin)
        {
            if (preview is null)
            {
                var selection = MultiCaretEditing.Primary(editor.TextArea);
                if (selection.Length > 0) selectedText = editor.Document.GetText(selection.Start, selection.Length);
            }
            if (!string.IsNullOrEmpty(selectedText))
            {
                _regexOption.IsChecked = false;
                if (previewSelection?.SourceOffset is not null) _wordOption.IsChecked = false;
                _searchInput.Text = selectedText;
            }
        }

        if (replace) CloseFilterForReplacement();
        PanelHost.IsVisible = true;
        _replaceMode.IsChecked = replace;
        PanelHost.UpdateLayout(); // Attach the command scroller before the first focus request.
        _searchInput.Focus();
        _searchInput.SelectAll();
        ScheduleSearch();
        if (previewSelection is { SourceOffset: int offset } selected && ActiveTab is { SearchEditor: { } sourceEditor } tab
            && previewVersion is { } version && ReferenceEquals(version, sourceEditor.Document.Version))
        {
            SelectText(tab, offset, selected.Text.Length, focusEditor: false, searchEditor: sourceEditor);
            _markdownCodeSelection = new(tab, version, sourceEditor.TextArea.Selection, CurrentQuery(),
                selected.LeadingSpaces, selected.TrailingSpaces);
            _searchFocus = (tab, new SearchHit(offset, selected.Text.Length, 0, ""));
            RefreshSearchHighlights();
        }
    }

    private MarkdownCodeSelection? CurrentMarkdownCodeSelection(bool caseChanged = false)
    {
        if (_markdownCodeSelection is not { } selected || !ReferenceEquals(selected.Tab, ActiveTab)
            || selected.Tab.SearchEditor is not { } editor || !ReferenceEquals(selected.Version, editor.Document.Version)
            || !ReferenceEquals(selected.Selection, editor.TextArea.Selection)) return null;

        var options = CurrentQuery();
        if (selected.Options == options) return selected;
        // A new mapping instance invalidates any replacement already in flight.
        return caseChanged && !options.IsRegex && (selected.Options with { MatchCase = options.MatchCase }) == options
            ? selected with { Options = options } : null;
    }

    private RowDefinition SearchRow => ((Grid)PanelHost.Parent!).RowDefinitions[Grid.GetRow(PanelHost)];

    private void HoldSearchHeight(Button command, IPointer pointer)
    {
        // Activation can clear hits or hide the entire panel. Reserve its grid row
        // so neither change moves the pressed command before the click completes.
        ReleaseSearchHeight();
        _searchHeightHold = (command, pointer);
        SearchRow.Height = new GridLength(SearchRow.ActualHeight);
        command.PointerCaptureLost += SearchCommandCaptureLost;
    }

    private void SearchCommandCaptureLost(object? sender, PointerCaptureLostEventArgs e) => ReleaseSearchHeight(e.Pointer);

    private void ReleaseSearchHeight(IPointer? pointer = null)
    {
        if (_searchHeightHold is not { } hold || pointer is not null && pointer != hold.Pointer) return;
        _searchHeightHold = null;
        hold.Command.PointerCaptureLost -= SearchCommandCaptureLost;
        SearchRow.Height = GridLength.Auto;
        _searchPanel.UpdateHeight();
    }

    private void CloseSearchPanel()
    {
        _searchHistorySeries.Reset();
        _editorNavigation?.Cancel();
        // F3 still works after Esc, but a closed search must not pin the whole document.
        if (_searchSnapshot is not null) _lastNavigation = new(_searchSnapshot);
        _searchSnapshot = null;
        // A page or loading document has no SearchEditor to focus below. Only the
        // disappearing panel can pass its input on; a new local query supersedes it.
        if (PanelHost.IsKeyboardFocusWithin && ActiveTab is { SearchEditor: null } tab)
            QueueEditorFocus(tab, FocusManager?.GetFocusedElement());
        PanelHost.IsVisible = false;
        ActiveTab?.Shell?.FocusHistorySearch();
        ClearWorkspaceSearchMatch();
        CancelSearch();
        ClearSearchResults();
        _highlightPattern = null;
        _searchFocus = null;
        _markdownCodeSelection = null;
        RefreshSearchHighlights();
        if (ActiveTab?.Shell is { } shell) shell.FocusInput();
        else if (ActiveTab?.MarkdownPreview is { } preview) preview.Focus();
        else (ActiveTab?.EditorLogFilter?.VisibleEditor ?? ActiveTab?.SearchEditor)?.TextArea.Focus();
    }

    private void ClearWorkspaceSearchMatch()
    {
        _workspaceResultNavigation?.Cancel();
        _workspaceSearchLog?.SetWorkspaceSearchMatch(null);
        _workspaceSearchLog = null;
    }

    private async Task OpenWorkspaceLogResultAsync(ListBoxItem item, LogSearchResult result)
    {
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workspaceResultNavigation = navigation;
        try
        {
            if (result.Tab.Log is { } log && log.IsSearchSnapshotCurrent(result.Snapshot))
            {
                Select(result.Tab);
                if (await log.NavigateToSearchHitAsync(result.Snapshot, result.Hit, navigation.Token))
                {
                    if (!navigation.IsCancellationRequested && PanelHost.IsVisible
                        && ReferenceEquals(_searchResults.SelectedItem, item) && ReferenceEquals(result.Tab.Log, log))
                    {
                        _workspaceSearchLog = log;
                        log.SetWorkspaceSearchMatch(result.Hit, result.Snapshot.Length);
                    }
                    return;
                }
            }
            if (!navigation.IsCancellationRequested && PanelHost.IsVisible && ReferenceEquals(_searchResults.SelectedItem, item))
                _searchStatus.Text = Ui.Text("Лог изменился или недоступен. Повторите поиск.");
        }
        finally
        {
            if (ReferenceEquals(_workspaceResultNavigation, navigation)) _workspaceResultNavigation = null;
        }
    }

    private bool IsSearchingAllTabs => _searchCancellation is not null && _allTabs.IsChecked == true;

    private void ClearSearchResults()
    {
        _searchResults.Items.Clear();
        _unlistedResultTabs = null;
    }

    private void ForgetSearchTab(WorkTab tab)
    {
        if (ReferenceEquals(_searchHistoryTab, tab)) _searchHistoryTab = null;
        var isSearchSource = ReferenceEquals(_searchTab, tab);
        var searching = IsSearchingAllTabs;
        if (isSearchSource || searching) CancelSearch();

        if (isSearchSource) _searchTab = null;
        // F3 can cache a different tab from the one that started an all-tabs search.
        if (tab.SearchEditor is { } editor
            && _searchSnapshot?.Version.BelongsToSameDocumentAs(editor.Document.Version) == true)
        {
            _searchSnapshot = null;
            _editorNavigation?.Cancel();
        }
        if (_searchFocus is { } focus && ReferenceEquals(focus.Tab, tab)) _searchFocus = null;

        var matchingItems = _searchResults.Items.OfType<ListBoxItem>().Where(item =>
            item.Tag is SearchResult result && ReferenceEquals(result.Tab, tab)).ToArray();
        if (_searchResults.SelectedItem is ListBoxItem selected && matchingItems.Contains(selected))
            _searchResults.SelectedItem = null;
        foreach (var item in matchingItems)
        {
            _searchResults.Items.Remove(item);
        }
        // A tab can contribute to the total after the preview is full.
        if (!searching && (matchingItems.Length > 0 || _unlistedResultTabs?.Contains(tab.Id) == true))
        {
            _unlistedResultTabs = null;
            _searchStatus.Text = "";
            ToolTip.SetTip(_searchStatus, null);
        }
    }

    private void CancelSearch()
    {
        _searchDebounce.Stop();
        var search = _searchCancellation;
        _searchCancellation = null;
        search?.Cancel();
        _cancelSearch.IsVisible = false;
        if (search is not null && PanelHost.IsVisible) _searchStatus.Text = Ui.Text("Поиск остановлен");
    }

    private void ScheduleSearch(bool caseChanged = false)
    {
        _editorNavigation?.Cancel();
        if (string.IsNullOrEmpty(_searchInput.Text) || !ReferenceEquals(_searchSnapshot?.Version, ActiveTab?.SearchEditor?.Document.Version))
            _searchSnapshot = null;
        CancelSearch();
        if (!ReferenceEquals(_searchTab, ActiveTab)) _searchHistorySeries.Reset();
        _searchTab = ActiveTab;
        _highlightPattern = null;
        _markdownCodeSelection = CurrentMarkdownCodeSelection(caseChanged);
        if (_markdownCodeSelection is null) _searchFocus = null;
        ClearSearchResults();
        _searchStatus.Text = "";
        ToolTip.SetTip(_searchStatus, null);
        _findAll.IsEnabled = _searchTab?.Editor is { IsReadOnly: false };
        RefreshSearchHighlights();
        if (PanelHost.IsVisible && _searchTab is { } tab && !string.IsNullOrEmpty(_searchInput.Text)
            && (_allTabs.IsChecked == true || (tab.Editor is not null || tab.SearchEditor is not null) && IsAutomaticSearchSize(tab)))
            _searchDebounce.Start();
    }

    private void RefreshSearchAfterAttach(WorkTab tab, bool replacedEditor)
    {
        if (_closing || tab.Closing || !PanelHost.IsVisible) return;
        // A search may itself load a deferred tab. Only a replacement invalidates its scan.
        if (!replacedEditor && _searchCancellation is not null) return;
        if (ReferenceEquals(tab, ActiveTab) || replacedEditor && _allTabs.IsChecked == true
            && _tabs.TryGetValue(tab.Id, out var current) && ReferenceEquals(tab, current))
            ScheduleSearch();
    }

    private void RefreshSearchForLevelFilter(WorkTab tab)
    {
        if (_closing || tab.Closing) return;
        if (ToolbarHost.IsVisible && ReferenceEquals(tab, ActiveTab)) RefreshToolbar(tab);
        if (ReferenceEquals(tab, ActiveTab) && tab.Log is null || PanelHost.IsVisible && _allTabs.IsChecked == true)
            ScheduleSearch();
    }

    private void RevealShellHitAfterLayout(bool onlyIfVisible)
    {
        if (_searchFocus is not { Tab.Shell: { } shell } current || !ReferenceEquals(ActiveTab, current.Tab)) return;
        var editor = shell.Output;
        var area = editor.TextArea;
        var view = area.TextView;
        // Expanding the list should keep a visible hit in view without undoing a manual scroll.
        if (onlyIfVisible && (!view.VisualLinesValid || view.GetVisualLine(area.Caret.Line) is null
            || !new Rect(view.Bounds.Size).Intersects(area.Caret.CalculateCaretRectangle().Translate(-view.ScrollOffset))))
            return;

        var revision = current.Tab.Revision;
        UpdateLayout();
        if (_searchFocus == current && ReferenceEquals(ActiveTab, current.Tab) && current.Tab.Revision == revision
            && editor.SelectionStart == current.Hit.Offset && editor.SelectionLength == current.Hit.Length)
            ScrollToSearchHit(editor, current.Hit.Offset);
    }

    private double AvailableSearchHeight(bool compact)
    {
        var height = Bounds.Height - TitleBar.Bounds.Height - StatusBar.Bounds.Height
            - (ToolbarHost.IsVisible ? ToolbarHost.Bounds.Height : 0)
            - PanelHost.Padding.Bottom - PanelHost.BorderThickness.Top;
        return height - ReservedHeight(_root);

        // Each stacked group needs its own tab strip and some visible text.
        double ReservedHeight(Group group) => group.Axis switch
        {
            Orientation.Vertical => 5 + Math.Max(ReservedHeight(group.First!) / group.Ratio,
                ReservedHeight(group.Second!) / (1 - group.Ratio)),
            Orientation.Horizontal => Math.Max(ReservedHeight(group.First!), ReservedHeight(group.Second!)),
            _ when compact => EditorHeight(group, compact: true),
            _ when group.Tabs.SelectedItem is TabItem { Content: ProxyCheckerView } => 148, // commands, headers and one row
            _ when group.Tabs.SelectedItem is TabItem { Content: ShellTab } => 152, // command input
            _ when group.Tabs.SelectedItem is TabItem { Content: LogView } => 230, // header and navigation
            _ => EditorHeight(group, compact: false),
        };
    }

    private double EditorHeight(Group group, bool compact, bool minimumSpacing = false)
    {
        var tab = SelectedIn(group);
        var filter = tab?.EditorLogFilter;
        var editor = filter?.VisibleEditor ?? tab?.Editor;
        var line = tab?.Log is { } log ? (minimumSpacing ? log.MinimumLineHeight : log.TextLineHeight)
            : editor is null ? 17 : DocumentEditor.RequiredLineHeight(editor, minimumSpacing);
        var notices = tab?.JsonBanner?.Parent is StackPanel panel ? panel.Bounds.Height : 0;
        var header = group.Tabs.HeaderBar?.Bounds.Height ?? WorkspaceTabs.HeaderRowHeight;
        if (compact) return header + Math.Max(30, line) + notices;
        return Math.Max(80, header + line + 16) + notices + (filter?.SearchChromeHeight ?? 0);
    }

    // Once search reaches one row, unequal tab headers can leave the taller group
    // short of a line even though the other group has space to spare. Constrain the
    // actual star rows without changing the saved split ratio or overflowing the grid.
    private sealed class VerticalSearchSplit(MainWindow window, Group group) : Grid
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            var tight = window.PanelHost.IsVisible && window._searchPanel.AtMinimumHeight;
            var first = tight ? MinimumHeight(group.First!) : 0;
            var second = tight ? MinimumHeight(group.Second!) : 0;
            var available = Math.Max(0, availableSize.Height - RowDefinitions[1].Height.Value);
            if (first + second > available)
            {
                // A drag can expand one header before the rows are constrained.
                // Protect the side that fits in its half and let the taller header
                // compact again. Never lock the splitter if neither side can fit.
                if (first > available / 2) first = 0;
                if (second > available / 2) second = 0;
            }
            RowDefinitions[0].MinHeight = first;
            RowDefinitions[2].MinHeight = second;
            return base.MeasureOverride(availableSize);
        }

        private double MinimumHeight(Group node) => node.Axis switch
        {
            Orientation.Vertical => 5 + MinimumHeight(node.First!) + MinimumHeight(node.Second!),
            Orientation.Horizontal => Math.Max(MinimumHeight(node.First!), MinimumHeight(node.Second!)),
            _ => window.EditorHeight(node, compact: true, minimumSpacing: true),
        };
    }

    private void RefreshSearchForActiveTab()
    {
        var active = ActiveTab;
        if (!ReferenceEquals(_markdownCodeSelection?.Tab, active)) _markdownCodeSelection = null;
        if (!ReferenceEquals(_searchHistoryTab, active))
        {
            _searchHistorySeries.Reset();
            _searchHistoryTab?.Log?.ResetSearchHistorySeries();
            _searchHistoryTab = active;
        }
        _searchPanel.UpdateHeight();
        if (PanelHost.IsVisible && !ReferenceEquals(_searchTab, ActiveTab) && _allTabs.IsChecked != true)
            ScheduleSearch();
        else
        {
            _findAll.IsEnabled = ActiveTab?.Editor is { IsReadOnly: false };
            RefreshSearchHighlights();
        }
    }

    private static bool IsAutomaticSearchSize(WorkTab tab) =>
        (tab.Log?.FileLength ?? tab.Stamp?.Length ?? (long)((tab.Editor ?? tab.SearchEditor)?.Document.TextLength ?? 0) * sizeof(char))
        < TextOperations.AutomaticSearchMaxBytes;

    private Task FindAsync() => FindMatchesAsync();

    private async Task FindMatchesAsync(bool selectAll = false, bool automatic = false)
    {
        if (!automatic) _focus.Navigate();
        CancelSearch();
        var options = CurrentQuery();
        if (options.Pattern.Length == 0)
        {
            if (!automatic) _searchStatus.Text = Ui.Text("Введите текст для поиска");
            return;
        }
        Regex query;
        // ScheduleSearch invalidates this on query changes. Select all only rescans
        // the active tab, so keep the other tabs' highlight checkpoints intact.
        try { query = _highlightPattern ?? TextOperations.BuildRegex(options); }
        catch (ArgumentException ex)
        {
            _searchStatus.Text = ex.Message;
            return;
        }

        var active = ActiveTab;
        var allTabs = _allTabs.IsChecked == true;
        if (active is { Closing: false } && _searchHistorySeries.Record(options, submitted: !automatic) is { } series)
            RecordSearch(active, options, series, allTabs: allTabs && !selectAll);
        // A mapped Markdown selection is already the current hit. Count without moving away from it.
        var jumpToFirst = !selectAll && _searchInput.IsFocused && (!automatic || _searchFocus is null);
        var candidates = allTabs && !selectAll ? _tabs.Values.ToArray() : active is { } selected ? [selected] : [];
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _searchCancellation = source;
        _cancelSearch.IsVisible = true;
        var preserveResults = allTabs && selectAll;
        if (!preserveResults) ClearSearchResults();
        _highlightPattern = query;
        _searchStatus.Text = Ui.Text("Поиск…");
        var incomplete = false;
        var results = new List<SearchResult>(100);
        HashSet<long>? unlistedTabs = null;
        var total = 0L;
        var target = jumpToFirst || selectAll ? active?.SearchEditor : null;
        var initialSelection = target?.TextArea.Selection;
        var initialCaret = target?.CaretOffset;
        bool SelectionUnchanged(TextEditor editor) => target is null || ReferenceEquals(target, editor)
            && initialCaret == editor.CaretOffset && Equals(initialSelection, editor.TextArea.Selection);
        SearchSummary? selection = null;
        TextEditor? selectionEditor = null;
        long selectionRevision = 0;
        var initialFocus = selectAll || jumpToFirst ? FocusManager?.GetFocusedElement() as InputElement : null;
        var focusMoved = false;
        (SearchHit Hit, long Revision)? firstShellHit = null;
        bool CanJump(WorkTab tab, TextEditor editor, long revision) => !source.IsCancellationRequested
            && !focusMoved && _searchInput.IsFocused && _editorNavigation is null
            && ReferenceEquals(tab, ActiveTab) && ReferenceEquals(tab.SearchEditor, editor) && tab.Revision == revision;
        void OnLostFocus(object? sender, RoutedEventArgs args) => focusMoved = true;
        if (initialFocus is not null) initialFocus.LostFocus += OnLostFocus;
        try
        {
            foreach (var tab in candidates)
            {
                source.Token.ThrowIfCancellationRequested();
                // A mode switch keeps Loading set until its session checkpoint completes.
                // The attached view can already be searched, even if the save is slow.
                if (automatic && (tab.Deferred is not null || !IsAutomaticSearchSize(tab)
                    || tab is { Loading: true, Editor: null, Log: null }))
                {
                    incomplete = true;
                    continue;
                }
                if (tab.Deferred is { DraftRef: not null, DraftLogMode: not false } draft
                    && SessionStorage.GetDraftLength(draft) > LineGeneratorThreshold)
                {
                    incomplete = true;
                    continue;
                }
                if (tab.Deferred is not null)
                {
                    try { await ActivateDeferredAsync(tab); }
                    catch (Exception ex) when (IsUserError(ex) || ex is OperationCanceledException)
                    {
                        incomplete = true;
                    }
                }
                if (allTabs && !selectAll && tab.Log is { } log)
                {
                    var remaining = 100 - results.Count;
                    if (remaining == 0 || log.HasPendingEdit)
                    {
                        incomplete = true;
                        continue;
                    }
                    try
                    {
                        var snapshot = log.CaptureSearchSnapshot();
                        var page = automatic
                            ? await log.SearchSnapshotAsync(snapshot, options, null, remaining, source.Token)
                            : await log.SearchSnapshotAsync(snapshot, options, null, remaining, source.Token, long.MaxValue);
                        if (!ReferenceEquals(tab.Log, log) || !log.IsSearchSnapshotCurrent(snapshot))
                        {
                            incomplete = true;
                            continue;
                        }
                        total += page.Hits.Count;
                        incomplete |= page.HasMore || page.Message is not null;
                        foreach (var hit in page.Hits) results.Add(new LogSearchResult(tab, snapshot, hit));
                    }
                    catch (Exception error) when (IsUserError(error) && !source.IsCancellationRequested)
                    {
                        incomplete = true;
                    }
                    continue;
                }
                if (tab.SearchEditor is not { } editor)
                {
                    incomplete |= tab.Deferred is not null || tab.Loading || tab.Recovery is not null;
                    continue;
                }

                incomplete |= tab.ConsoleText?.HasEarlierOutput == true || tab.Shell?.HasEarlierOutput == true;
                var document = editor.Document;
                var isActive = ReferenceEquals(tab, active);
                var editorSnapshot = GetSearchSnapshot(document, isActive);
                var anchors = isActive && !options.IsRegex
                    ? new List<int>() : null;
                var revision = tab.Revision;
                var filter = tab.EditorLogFilter is { IsFiltering: true } activeFilter ? activeFilter : null;
                var previewLimit = 100 - results.Count;
                var captureFirst = jumpToFirst && ReferenceEquals(tab, active);
                var resultLimit = captureFirst ? Math.Max(1, previewLimit) : previewLimit;
                var caretLimit = selectAll ? MultiCaretEditing.MaxCarets : 0;
                var minimap = filter is null ? tab.Minimap : null;
                var lineCount = minimap is null ? 0 : document.LineCount;
                var first = captureFirst ? new TaskCompletionSource<SearchHit>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                var scan = Task.Run(() => editorSnapshot.Find(options, query, resultLimit, source.Token,
                    caretLimit, lineCount, anchors, first is null ? null : first.SetResult), source.Token);
                // A miss completes only the scan. A hit can be selected while the same pass keeps counting.
                Task ready = first is null ? scan : Task.WhenAny(first.Task, scan);
                await ready.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
                if (first?.Task.IsCompletedSuccessfully == true && CanJump(tab, editor, revision)
                    && ReferenceEquals(editor.Document.Version, editorSnapshot.Version) && SelectionUnchanged(editor))
                {
                    var hit = await first.Task;
                    _searchFocus = (tab, hit);
                    SelectText(tab, hit.Offset, hit.Length, focusEditor: false, searchEditor: editor);
                    if (tab.Shell is not null) firstShellHit = (hit, revision);
                    // Stopping the count skips the final refresh. Publish this hit now without
                    // starting a second viewport scan before the search index is available.
                    RefreshSearchHighlights(deferPattern: true);
                }
                var result = await scan;
                source.Token.ThrowIfCancellationRequested();
                if (tab.Revision != revision || !ReferenceEquals(tab.SearchEditor?.Document.Version, editorSnapshot.Version))
                {
                    incomplete = true;
                    continue;
                }
                minimap?.SetSearchOffsets(result.MinimapOffsets);
                if (isActive && ReferenceEquals(tab, ActiveTab))
                    _searchSnapshot = editorSnapshot.WithNavigationIndex(result, anchors);
                tab.SearchHighlights?.SetResults(query, result, editorSnapshot.Text);
                total += result.Count;
                incomplete |= result.TimedOut;
                if (previewLimit > 0)
                {
                    foreach (var hit in result.Hits)
                    {
                        var line = filter?.SourceLines?[hit.Line - 1] ?? hit.Line;
                        results.Add(new EditorSearchResult(tab, hit with { Line = line }, revision, document));
                    }
                }
                else if (result.Count > 0) (unlistedTabs ??= []).Add(tab.Id);
                if (selectAll)
                {
                    selection = result;
                    selectionEditor = editor;
                    selectionRevision = revision;
                }
            }

            source.Token.ThrowIfCancellationRequested();
            if (!preserveResults)
            {
                _unlistedResultTabs = unlistedTabs;
                foreach (var result in results)
                {
                    _searchResults.Items.Add(new ListBoxItem
                    {
                        Content = result.Caption,
                        Tag = result,
                    });
                }
            }

            _searchStatus.Text = incomplete ? Ui.Format($"Найдено {total:N0} · результаты неполные") : Ui.Format($"Найдено {total:N0}");
            if (!preserveResults && total > results.Count)
                ToolTip.SetTip(_searchStatus, Ui.Format($"В списке первые {results.Count:N0} совпадений"));
            // The results list can shrink the terminal after the first scroll. Keep the user's selection and focus.
            if (firstShellHit is { } pending && active is not null && target is not null
                && _searchResults.IsVisible && results.Count > 0)
            {
                UpdateLayout();
                if (CanJump(active, target, pending.Revision) && target.SelectionStart == pending.Hit.Offset
                    && target.SelectionLength == pending.Hit.Length)
                    ScrollToSearchHit(target, pending.Hit.Offset);
            }
            if (!selectAll) return;
            if (!ReferenceEquals(ActiveTab, active) || active?.MultiCaret is not { } multiCaret || active.Revision != selectionRevision
                || !ReferenceEquals(active.Editor, selectionEditor) || selectionEditor is not { IsReadOnly: false }
                || selection is null) return;
            if (selection.TimedOut)
            {
                _searchStatus.Text = Ui.Text("Истекло время поиска. Уточните запрос.");
                return;
            }
            if (selection.Count > MultiCaretEditing.MaxCarets)
            {
                _searchStatus.Text = Ui.Format($"Найдено {selection.Count:N0} · максимум {MultiCaretEditing.MaxCarets:N0} курсоров");
                ToolTip.SetTip(_searchStatus, _searchStatus.Text);
                return;
            }
            if (selection.Carets is { Count: > 0 } ranges)
            {
                // Typing after a click in the editor must not overwrite every match.
                if (!SelectionUnchanged(selectionEditor) || focusMoved && selectionEditor.IsKeyboardFocusWithin) return;
                multiCaret.SelectMatches(ranges, focusEditor: !focusMoved
                    && ReferenceEquals(initialFocus, FocusManager?.GetFocusedElement()));
                _searchStatus.Text = Ui.Format($"Выделено {MultiCaretEditing.Count(selectionEditor.TextArea):N0}");
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            if (initialFocus is not null) initialFocus.LostFocus -= OnLostFocus;
            if (ReferenceEquals(_searchCancellation, source))
            {
                _searchCancellation = null;
                _cancelSearch.IsVisible = false;
                RefreshSearchHighlights();
            }
        }
    }

    private Task NavigateSearchAsync(bool backward) => ActiveTab?.Log is { } log
        ? log.NavigateMatchAsync(backward) : NavigateSearchFromAsync(backward, null);

    private async Task NavigateSearchFromAsync(bool backward, int? startOffset, FocusCoordinator.Navigation? fromReplacement = null)
    {
        if (ActiveTab is not { SearchEditor: { } editor } tab)
        {
            return;
        }

        var destination = fromReplacement ?? _focus.Navigate();
        var options = CurrentQuery();
        if (options.Pattern.Length == 0)
        {
            OpenSearchPanel();
            return;
        }
        var query = _highlightPattern ?? TextOperations.BuildRegex(options);
        if (!tab.Closing && _searchHistorySeries.Record(options, submitted: false) is { } series)
            RecordSearch(tab, options, series, allTabs: _allTabs.IsChecked == true);
        _highlightPattern = query;
        var initialSelection = editor.TextArea.Selection;
        var selection = MultiCaretEditing.Primary(editor.TextArea);
        var same = _searchFocus is { } focused && ReferenceEquals(focused.Tab, tab)
            && focused.Hit.Offset == selection.Start && focused.Hit.Length == selection.Length;
        var offset = startOffset ?? (backward ? selection.Start : editor.CaretOffset);
        if (startOffset is null && !backward && same)
        {
            offset = selection.Length > 0 ? selection.End : AfterEmptyMatch(selection.Start, editor.Document.TextLength);
        }
        var snapshot = GetSearchSnapshot(editor.Document);
        var revision = tab.Revision;
        _editorNavigation?.Cancel();
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _editorNavigation = navigation;
        var initialFocus = FocusManager?.GetFocusedElement() as InputElement;
        void OnLostFocus(object? sender, RoutedEventArgs args) => navigation.Cancel();
        if (initialFocus is not null) initialFocus.LostFocus += OnLostFocus;
        TextMatch? result;
        try
        {
            result = await Task.Run(() => snapshot.FindNext(options, query, offset, backward, navigation.Token), navigation.Token);
        }
        catch (OperationCanceledException) when (navigation.IsCancellationRequested) { return; }
        catch (TimeoutException) when (navigation.IsCancellationRequested) { return; }
        finally
        {
            if (initialFocus is not null) initialFocus.LostFocus -= OnLostFocus;
            if (ReferenceEquals(_editorNavigation, navigation)) _editorNavigation = null;
        }
        if (navigation.IsCancellationRequested || tab.Revision != revision
            || !ReferenceEquals(tab.SearchEditor?.Document.Version, snapshot.Version) || !ReferenceEquals(ActiveTab, tab)
            || CurrentQuery() != options || !Equals(initialSelection, editor.TextArea.Selection)
            || selection != MultiCaretEditing.Primary(editor.TextArea))
        {
            return;
        }

        if (result is not { } match)
        {
            _searchStatus.Text = Ui.Text("Совпадений нет");
            return;
        }

        _searchFocus = (tab, new SearchHit(match.Index, match.Length, 0, ""));
        SelectText(tab, match.Index, match.Length, focusEditor: destination.Current, searchEditor: editor);
        RefreshSearchHighlights();
    }

    private static int AfterEmptyMatch(int offset, int textLength) => offset < textLength ? offset + 1 : 0;

    private async Task ReplaceAsync(bool all)
    {
        if (ActiveTab is not { Editor: { } editor } tab || !CanEdit(allowPreview: true))
        {
            return;
        }

        // The click supersedes a pending preview even if replacement finds no next hit.
        var destination = _focus.Navigate();
        ShowMarkdownSource(tab);
        var options = CurrentQuery();
        var query = TextOperations.BuildRegex(options);
        var replacement = _replacement.Text ?? "";
        var source = GetSearchSnapshot(editor.Document);
        var revision = tab.Revision;
        var format = tab.Format;
        if (!all)
        {
            var codeSelection = CurrentMarkdownCodeSelection();
            MultiCaretEditing.CollapseToPrimary(editor.TextArea);
            // A rectangular selection is not one contiguous match. Select a match first.
            if (editor.TextArea.Selection is RectangleSelection)
            {
                await NavigateSearchFromAsync(false, null, destination);
                return;
            }

            var selection = editor.TextArea.Selection;
            var offset = editor.SelectionStart;
            var length = editor.SelectionLength;
            var token = _lifetime.Token;
            var padding = codeSelection is { LeadingSpaces: > 0 } or { TrailingSpaces: > 0 } ? codeSelection : null;
            var insertedText = padding is null ? replacement
                : new string(' ', padding.LeadingSpaces) + replacement + new string(' ', padding.TrailingSpaces);
            (string? Text, MixedLineEndings? Endings) ReplaceSelection() =>
                SnapshotReplacement.ReplaceSelection(source, options, query, insertedText, offset, length, format.MixedEndings, token);
            var (inserted, endings) = options.IsRegex || format.MixedEndings is not null
                ? await Task.Run(ReplaceSelection, token) : ReplaceSelection();
            if (!PanelHost.IsVisible || !ReferenceEquals(ActiveTab, tab) || !CanApply() || !Equals(selection, editor.TextArea.Selection)
                || offset != editor.SelectionStart || CurrentQuery() != options || (_replacement.Text ?? "") != replacement
                || codeSelection is not null && !ReferenceEquals(codeSelection, CurrentMarkdownCodeSelection())) return;

            int? nextOffset = null;
            if (inserted is not null)
            {
                if (endings is null) editor.Document.Replace(offset, length, inserted);
                else DocumentFormatHistory.For(editor.Document, format).Replace(offset, length, inserted,
                    format with { MixedEndings = endings });
                var end = offset + inserted.Length;
                editor.Select(end, 0);
                editor.CaretOffset = end;
                nextOffset = length == 0 ? AfterEmptyMatch(end, editor.Document.TextLength) : end;
            }

            if (padding is not null) _searchStatus.Text = Ui.Format($"Заменено {(inserted is null ? 0 : 1):N0}");
            else await NavigateSearchFromAsync(false, nextOffset, destination);
            return;
        }

        var result = await Task.Run(() => SnapshotReplacement.ReplaceAll(source, options, query, replacement,
            _lifetime.Token, format.MixedEndings), _lifetime.Token);
        if (!CanApply()) return;

        if (result.Count > 0)
        {
            MultiCaretEditing.CollapseToPrimary(editor.TextArea);
            if (result.MixedEndings is { } mixedEndings)
            {
                var updatedFormat = EditorFileFormat.From(format.Encoding, format.Ending, mixedEndings);
                DocumentFormatHistory.For(editor.Document, format).Restore(result.Text, updatedFormat);
            }
            else
            {
                editor.Document.Replace(0, editor.Document.TextLength, result.Text);
            }
        }

        _searchStatus.Text = Ui.Format($"Заменено {result.Count:N0}");

        bool CanEdit(bool allowPreview = false) => !_closing && !_closed && !_workspaceSwitchPending && !tab.Closing && !tab.Loading
            && IsOpenTab(tab) && ReferenceEquals(tab.Editor, editor) && editor.IsEnabled
            && (!editor.IsReadOnly || allowPreview && tab.MarkdownPreview is not null);

        bool CanApply()
        {
            if (!CanEdit()) return false;
            if (tab.Revision != revision || tab.Format != format
                || !ReferenceEquals(editor.Document.Version, source.Version))
                throw new InvalidOperationException(Ui.Text("Текст или формат документа изменился во время замены."));
            return true;
        }
    }

    private sealed record MarkdownCodeSelection(WorkTab Tab, ITextSourceVersion Version, Selection Selection,
        SearchOptions Options, int LeadingSpaces, int TrailingSpaces);

    private void RefreshSearchHighlights(bool deferPattern = false)
    {
        SearchOptions? options = null;
        foreach (var tab in _tabs.Values)
        {
            var filter = tab.EditorLogFilter;
            var editor = filter?.VisibleEditor ?? tab.SearchEditor;
            var highlights = tab.SearchHighlights;
            if (highlights is null || editor is null)
            {
                continue;
            }

            if (!deferPattern)
            {
                if (PanelHost.IsVisible && _highlightPattern is { } pattern
                    && (ReferenceEquals(tab, ActiveTab) || _allTabs.IsChecked == true))
                    highlights.ShowPattern(pattern, options ??= CurrentQuery());
                else highlights.Pattern = null;
            }
            highlights.OnlyCurrent = _onlyCurrent.IsChecked == true;
            highlights.Current = PanelHost.IsVisible && _searchFocus is { } active && ReferenceEquals(active.Tab, tab)
                ? (active.Hit.Offset, active.Hit.Length) : null;
            if (filter?.IsFiltering != true)
                tab.Minimap?.ShowSearch(highlights.Pattern is not null, highlights.OnlyCurrent, highlights.Current);
            EditorSelection.InvalidateHighlights(editor.TextArea.TextView);
        }
    }

    private void RefreshSearchResultTitles()
    {
        // A placeholder may have become a user title since the search. Keep the hit and selection intact.
        foreach (var item in _searchResults.Items.OfType<ListBoxItem>())
            if (item.Tag is SearchResult result)
                item.Content = result.Caption;
    }

    private abstract record SearchResult(WorkTab Tab, string Description)
    {
        public string Caption => $"{Tab.Label.Text} · {Description}";
    }

    private sealed record EditorSearchResult(WorkTab Tab, SearchHit Hit, long Revision, TextDocument Document)
        : SearchResult(Tab, $"{Hit.Line}: {Hit.Preview}");
    private sealed record LogSearchResult(WorkTab Tab, LogView.LogSearchSnapshot Snapshot, LogSearchHit Hit)
        : SearchResult(Tab, Hit.LineNumber is { } line ? $"{LineNumbers.Format(line)}: {Hit.Preview}" : Hit.Preview);
}

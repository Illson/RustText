using System.Buffers;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RustText.Demo.Editor;

namespace RustText.Demo;

public partial class MainWindow
{
    private const int HistoryPageSize = 8;
    private readonly HashSet<HistoryKind> _collapsedHistory = [];

    internal static string FormatRecentReadError(Exception error) =>
        Ui.Format($"Не удалось прочитать список недавних файлов. {Ui.TranslateLabel(error.Message)}");

    private IEnumerable<WorkTab> AllLoadedTabs() =>
        _workspace.Windows.Where(window => !window._closed).SelectMany(window => window.LoadedWorkspaceTabs());

    private async Task ShowHomeAsync()
    {
        _home = true;
        RefreshToolbar(null);
        WorkspaceHost.Background = FocusTheme.Editor;
        SetCaption(null);
        _workspace.Catalog ??= await _workspace.CatalogStore.LoadAsync(_lifetime.Token);
        var recentWarning = await RetryPendingRecentAsync(AllLoadedTabs());
        try { _recent = await _storage.GetRecentFilesAsync(_lifetime.Token); }
        catch (Exception error) when (IsUserError(error))
        {
            recentWarning = FormatRecentReadError(error);
        }
        if (!_home || _closed) return;

        var search = new TextBox { PlaceholderText = Ui.Text("Поиск по имени или пути") };
        var extension = new TextBox { PlaceholderText = Ui.Text("Расширение, например .json") };
        var content = new TextBox { PlaceholderText = Ui.Text("Текст внутри файлов") };
        var searchNotice = new TextBlock { Foreground = FocusTheme.Muted, TextWrapping = TextWrapping.Wrap };
        CancellationTokenSource? contentSearch = null;
        var searchContent = FocusButton(new Button { Content = Ui.Text("Найти в файлах") });
        var stopSearch = FocusButton(Button(Ui.Text("Остановить поиск"), () => contentSearch?.Cancel()));
        stopSearch.IsVisible = false;
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        Grid.SetColumn(extension, 1);
        filters.Children.Add(search);
        filters.Children.Add(extension);
        var searchFields = new StackPanel { Spacing = 6, Children = { filters, content, Row(searchContent, stopSearch), searchNotice } };
        HashSet<string>? contentMatches = null;
        var sections = new StackPanel { Spacing = 10 };
        var recent = HistorySection(HistoryKind.Recent, Ui.Text("Недавние файлы"));
        var closed = HistorySection(HistoryKind.Closed, Ui.Text("Закрытые файлы"));
        var ghosts = HistorySection(HistoryKind.Drafts, Ui.Text("Призрачные вкладки"));
        var fileSizes = new Dictionary<string, Task<long?>>(StringComparer.OrdinalIgnoreCase);
        var draftSizes = new Dictionary<string, Task<long?>>(StringComparer.OrdinalIgnoreCase);
        var revision = 0;
        var timedRows = new List<(TextBlock Label, long? Lines, long Worked)>();
        foreach (var panel in new[] { recent, closed, ghosts })
        {
            panel.Back.Click += (_, _) => { panel.Page--; Rebuild(); };
            panel.Next.Click += (_, _) => { panel.Page++; Rebuild(); };
        }
        foreach (var input in new[] { search, extension, content })
            input.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty) ResetSearch();
            };
        searchFields.DetachedFromVisualTree += (_, _) => contentSearch?.Cancel();

        var head = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
        head.Children.Add(new TextBlock { Text = Ui.Text("История файлов"), FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(FocusButton(Button(Ui.Text("Открыть…"), () => Run(() => OpenDialogAsync())), primary: true));
        head.Children.Add(FocusButton(Button(Ui.Text("Новый документ"), () => { ShowGroups(); NewTab(); })));
        if (_tabs.Count > 0) head.Children.Add(FocusButton(Button(Ui.Text("К вкладкам"), ShowGroups)));

        var surface = new Grid
        {
            MaxWidth = 900, Margin = new Thickness(18), RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 10
        };
        var scroll = new ScrollViewer { Content = sections };
        Grid.SetRow(searchFields, 1);
        Grid.SetRow(scroll, 2);
        surface.Children.Add(head);
        surface.Children.Add(searchFields);
        surface.Children.Add(scroll);
        searchContent.Click += (_, _) => Run(SearchContentAsync);
        content.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            Run(SearchContentAsync);
        };
        WorkspaceHost.Content = surface;
        _lastHomeRefresh = DateTimeOffset.Now;
        _refreshHome = Rebuild;
        _refreshHomeTimes = () =>
        {
            foreach (var (label, lines, worked) in timedRows)
                label.Text = DescribeWork(lines, worked).TrimStart(' ', '·');
        };
        Rebuild();
        SetStatus(_workspaceLoadWarning ?? recentWarning ?? Ui.Text("История файлов"));
        FormatText.Text = "";

        // Another window can restore a file after this page opened. Read pending
        // paths on every rebuild and search, independent of the initial warning.
        IEnumerable<RecentFileEntry> RecentFiles()
        {
            var pending = AllLoadedTabs().Where(tab => tab.PendingRecent is { Committed: false } write
                && SamePath(write.Entry.Path, tab.Path)).Select(tab => tab.PendingRecent!.Entry);
            return _recent.Concat(pending).DistinctBy(entry => entry.Path, FilePathIdentity.Comparer);
        }

        void Rebuild()
        {
            timedRows.Clear();
            // Match the search order: prefer recent files, then the newest closed entry for each path.
            var remaining = contentMatches is null ? null : new HashSet<string>(contentMatches, contentMatches.Comparer);
            var recentFiles = RecentFiles().Where(item => MatchesFile(item.Path, item.Path)
                && (remaining?.Remove(item.Path) ?? true)).ToArray();
            var closedFiles = _closedTabs.Where(item => item.Path is { } path && MatchesFile(path, ClosedTabDisplayName(item))
                && (remaining?.Remove(path) ?? true)).ToArray();
            var storage = SessionStorage;
            var closedDrafts = string.IsNullOrWhiteSpace(extension.Text) && contentMatches is null
                ? DraftHistory(storage).Where(item => MatchesName(item.Name)).ToArray() : [];

            FillHistory(recent, recentFiles, item =>
            {
                var name = Path.GetFileName(item.Path);
                return HistoryRow(name, item.Path, WorkDetails(item.LineCount, item.LastWorkedMs), FileSize(item.Path),
                    () => Run(() => OpenRecentAsync(item)), Ui.Text("Удалить из недавних"), () => Run(() => ForgetRecentFileAsync(item.Path)),
                    token => ReadRecentPreviewAsync(item, token));
            });
            FillHistory(closed, closedFiles, item => ClosedRow(storage, item, ClosedTabDisplayName(item), FileSize(item.Path!)));
            FillHistory(ghosts, closedDrafts, item => item.Archive is { } entry
                ? HistoryRow(item.Label, null, WorkDetails(Settings.ShowDraftLineCount ? item.Tab.LineCount : null, item.Tab.LastWorkedMs),
                    Task.FromResult<long?>(entry.Bytes), () => Run(() => RestoreArchivedDraftAsync(storage, entry)),
                    Ui.Text("Удалить из архива"), () => Run(async () =>
                    {
                        if (await ConfirmForgetDraftAsync(item.Name)) await RemoveArchivedDraftAsync(storage, entry);
                    }), token => ReadArchivedPreviewAsync(storage, entry, token))
                : ClosedRow(storage, item.Tab, item.Name, DraftSize(item.Tab)));

            var allDraftSizes = _closedTabs.Where(item => item.Path is null && item.DraftRef is not null)
                .DistinctBy(item => item.DraftRef, StringComparer.OrdinalIgnoreCase).Select(DraftSize).ToArray();
            _ = UpdateGhostSizeAsync(++revision, allDraftSizes, closedDrafts.Length, closedDrafts.Count(item => item.Archive is not null));
        }

        bool MatchesName(string value) => value.Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);

        bool MatchesFile(string path, string name) =>
            (MatchesName(path) || MatchesName(name)) && MatchesHistoryExtension(path, extension.Text);

        void ResetSearch()
        {
            contentSearch?.Cancel();
            contentMatches = null;
            searchNotice.Text = "";
            recent.Page = closed.Page = ghosts.Page = 0;
            Rebuild();
        }

        async Task SearchContentAsync()
        {
            if (content.Text is not { Length: > 0 } query) return;
            contentSearch?.Cancel();
            var paths = RecentFiles().Where(item => MatchesFile(item.Path, item.Path))
                .Select(item => (item.Path, Encoding: RecentReadEncoding(item)))
                .Concat(_closedTabs.Where(item => item.Path is { } path && MatchesFile(path, ClosedTabDisplayName(item)))
                    .Select(item => (Path: item.Path!, Encoding: item.Log is null ? SavedReadEncoding(item) : SavedLogReadEncoding(item))))
                .DistinctBy(item => item.Path, FilePathIdentity.Comparer).ToArray();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            contentSearch = source;
            stopSearch.IsVisible = true;
            searchNotice.Text = Ui.Text("Поиск…");
            try
            {
                var (matches, skipped) = await Task.Run(() =>
                {
                    var found = new HashSet<string>(FilePathIdentity.Comparer);
                    var unread = 0;
                    foreach (var (path, encoding) in paths)
                    {
                        source.Token.ThrowIfCancellationRequested();
                        try
                        {
                            var (match, partial) = SearchHistoryFile(path, query, source.Token, encoding);
                            if (match) found.Add(path);
                            else if (partial) unread++;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            unread++;
                        }
                    }
                    return (found, unread);
                }, source.Token);
                if (source.IsCancellationRequested || !ReferenceEquals(contentSearch, source)
                    || !ReferenceEquals(WorkspaceHost.Content, surface)) return;
                contentMatches = matches;
                recent.Page = closed.Page = ghosts.Page = 0;
                Rebuild();
                searchNotice.Text = skipped == 0 ? Ui.Format($"Найдено файлов: {matches.Count:N0}")
                    : Ui.Format($"Найдено файлов: {matches.Count:N0}. Не проверено полностью: {skipped:N0}.");
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            {
                if (ReferenceEquals(contentSearch, source) && searchNotice.Text == Ui.Text("Поиск…"))
                    searchNotice.Text = Ui.Text("Поиск остановлен");
            }
            finally
            {
                if (ReferenceEquals(contentSearch, source))
                {
                    contentSearch = null;
                    stopSearch.IsVisible = false;
                }
            }
        }

        Control ClosedRow(StorageService storage, SessionTab item, string name, Task<long?> size) => HistoryRow(name, item.Path,
            WorkDetails(item.Path is not null || Settings.ShowDraftLineCount ? item.LineCount : null, item.LastWorkedMs), size, () => Run(() => RestoreClosedAsync(item)),
            item.DraftRef is null ? Ui.Text("Удалить из истории") : Ui.Text("Удалить сохранённый черновик"),
            () => Run(() => ForgetClosedTabAsync(item)), token => ReadClosedPreviewAsync(storage, item.Id, token));

        TextBlock WorkDetails(long? lines, long? worked)
        {
            var label = new TextBlock
            {
                Text = DescribeWork(lines, worked).TrimStart(' ', '·'), Foreground = FocusTheme.Muted, FontSize = 12,
                MaxWidth = 175, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            };
            if (worked.HasValue) timedRows.Add((label, lines, worked.Value));
            return label;
        }

        Task<long?> FileSize(string path) => CachedSize(fileSizes, path, () => path);

        Task<long?> DraftSize(SessionTab item) => item.DraftRef is { } reference
            ? CachedSize(draftSizes, reference, () => SessionStorage.GetDraftPath(item)) : Task.FromResult<long?>(0);

        async Task UpdateGhostSizeAsync(int requestedRevision, Task<long?>[] sizes, int count, int archived)
        {
            var values = await Task.WhenAll(sizes);
            if (requestedRevision == revision)
            {
                var amount = values.Sum(value => value ?? 0);
                if (values.All(value => value is not null) || amount > 0)
                    ghosts.Summary.Text = archived == 0 ? Ui.Format($"{LineNumbers.Format(count)}  ·  Всего {FormatHistorySize(amount)} на диске")
                        : Ui.Format($"{LineNumbers.Format(count)}  ·  В архиве: {LineNumbers.Format(archived)}  ·  Вне архива: {FormatHistorySize(amount)}");
            }
        }

        HistoryPanel HistorySection(HistoryKind kind, string title)
        {
            var items = new StackPanel { Spacing = 2 };
            var summary = new TextBlock { Foreground = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            header.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 });
            Grid.SetColumn(summary, 1);
            header.Children.Add(summary);

            var page = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = FocusTheme.Muted };
            var back = FocusButton(new Button { Content = Ui.Text("Назад") });
            var next = FocusButton(new Button { Content = Ui.Text("Дальше") });
            var navigation = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { back, page, next }
            };
            var expander = new Expander
            {
                Header = header, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = FocusTheme.Panel, BorderBrush = FocusTheme.Border,
                IsExpanded = !_collapsedHistory.Contains(kind),
                Content = new StackPanel { Spacing = 5, Children = { items, navigation } }
            };
            AutomationProperties.SetName(expander, title);
            var panel = new HistoryPanel(items, summary, page, back, next, navigation);
            expander.PropertyChanged += (_, change) =>
            {
                if (change.Property != Expander.IsExpandedProperty) return;
                if (expander.IsExpanded) _collapsedHistory.Remove(kind);
                else _collapsedHistory.Add(kind);
            };
            sections.Children.Add(expander);
            return panel;
        }
    }

    internal static bool MatchesHistoryExtension(string path, string? filter)
    {
        var extension = filter?.Trim().TrimStart('.') ?? "";
        return extension.Length == 0 ||
            Path.GetExtension(path).AsSpan().TrimStart('.').Equals(extension, StringComparison.OrdinalIgnoreCase);
    }

    internal static (bool Found, bool Partial) SearchHistoryFile(string path, string query, CancellationToken token,
        TextEncodingKind? savedEncoding = null)
    {
        token.ThrowIfCancellationRequested();
        using var file = DocumentFiles.OpenForRead(path);
        var limit = file.Length;
        const int chunkBytes = 16 * 1024;
        Span<byte> bytes = stackalloc byte[chunkBytes];
        var prefixLength = (int)Math.Min(3, limit);
        var prefixRead = file.ReadAtLeast(bytes[..prefixLength], prefixLength, throwOnEndOfStream: false);
        var prefix = bytes[..prefixRead];
        var kind = savedEncoding ?? DocumentFiles.EncodingFromPreamble(prefix);
        file.Position = DocumentFiles.PreambleLength(prefix, kind);
        var remaining = limit - file.Position;
        if (remaining == 0 || query.AsSpan().ContainsAny('\r', '\n')) return (false, file.Length < limit);

        var matcher = new TextMatcher(new SearchOptions(query, false, false, false), multiline: false);
        var encoding = DocumentFiles.GetEncoding(kind, strict: false);
        var decoder = encoding.GetDecoder();
        var buffer = ArrayPool<char>.Shared.Rent(checked(encoding.GetMaxCharCount(chunkBytes) + query.Length - 1));
        try
        {
            var carry = 0;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                var read = file.Read(bytes[..(int)Math.Min(chunkBytes, remaining)]);
                token.ThrowIfCancellationRequested();
                if (read == 0) break;
                remaining -= read;
                var count = decoder.GetChars(bytes[..read], buffer.AsSpan(carry), flush: remaining == 0);
                var text = buffer.AsSpan(0, carry + count);
                if (matcher.Enumerate(text).MoveNext()) return (true, false);
                // Only starts within this suffix can match across the next chunk boundary.
                carry = Math.Min(text.Length, query.Length - 1);
                text[^carry..].CopyTo(buffer);
            }
            return (false, remaining != 0 || file.Length < limit);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static void FillHistory<T>(HistoryPanel panel, IReadOnlyList<T> items, Func<T, Control> row)
    {
        var pages = Math.Max(1, (items.Count + HistoryPageSize - 1) / HistoryPageSize);
        panel.Page = Math.Clamp(panel.Page, 0, pages - 1);
        panel.Rows.Children.Clear();
        panel.Summary.Text = LineNumbers.Format(items.Count);
        if (items.Count == 0)
            panel.Rows.Children.Add(new TextBlock { Text = Ui.Text("Список пуст"), Foreground = FocusTheme.Muted, Margin = new Thickness(8, 4) });
        foreach (var item in items.Skip(panel.Page * HistoryPageSize).Take(HistoryPageSize)) panel.Rows.Children.Add(row(item));
        panel.Navigation.IsVisible = pages > 1;
        panel.PageLabel.Text = Ui.Format($"{panel.Page + 1} из {pages}");
        panel.Back.IsEnabled = panel.Page > 0;
        panel.Next.IsEnabled = panel.Page + 1 < pages;
    }

    private static Control HistoryRow(string name, string? path, TextBlock meta, Task<long?> size,
        Action open, string removeLabel, Action remove, Func<CancellationToken, Task<string>> readPreview)
    {
        var nameLabel = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
        var fileSize = new TextBlock { Text = "—", Foreground = FocusTheme.Muted, FontSize = 12, TextAlignment = TextAlignment.Right };
        _ = DisplaySizeAsync();
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,78"), ColumnSpacing = 10 };
        columns.Children.Add(nameLabel);
        Grid.SetColumn(meta, 1);
        columns.Children.Add(meta);
        Grid.SetColumn(fileSize, 2);
        columns.Children.Add(fileSize);
        var openButton = FocusButton(Button("", open));
        openButton.Content = columns;
        openButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        openButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(openButton, name);
        AttachHistoryPreview(openButton, name, path, readPreview);

        var close = Button("", remove);
        close.Classes.Add("focus-icon");
        close.Content = new Avalonia.Controls.Shapes.Path
        {
            Width = 12, Height = 12, Data = Geometry.Parse("M 2,2 L 10,10 M 10,2 L 2,10"),
            Stroke = FocusTheme.Muted, StrokeThickness = 1.65, StrokeLineCap = PenLineCap.Round
        };
        AutomationProperties.SetName(close, $"{removeLabel}: {name}");
        ToolTip.SetTip(close, removeLabel);
        var result = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
        result.Children.Add(openButton);
        Grid.SetColumn(close, 1);
        result.Children.Add(close);
        return result;

        async Task DisplaySizeAsync()
        {
            if (await size is { } bytes) fileSize.Text = FormatHistorySize(bytes);
        }
    }

    private static Task<long?> CachedSize(Dictionary<string, Task<long?>> cache, string key, Func<string?> path)
    {
        if (cache.TryGetValue(key, out var existing)) return existing;
        var size = Task.Run<long?>(() =>
        {
            try { return path() is { } file ? new FileInfo(file).Length : null; }
            catch (Exception error) when (IsUserError(error)) { return null; }
        });
        cache.Add(key, size);
        return size;
    }

    internal static string FormatHistorySize(long bytes)
    {
        string[] units = [Ui.Text("Б"), Ui.Text("КиБ"), Ui.Text("МиБ"), Ui.Text("ГиБ"), Ui.Text("ТиБ"), Ui.Text("ПиБ")];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit + 1 < units.Length)
        {
            value /= 1024;
            unit++;
        }
        return Ui.Combine(value.ToString("0.#", CultureInfo.CurrentCulture), " ", units[unit]);
    }

    private async Task ForgetRecentFileAsync(string path)
    {
        await RemoveRecentAndCancelRetriesAsync(path, _lifetime.Token);
        RefreshHistoryMenus();
    }

    private async Task RemoveRecentAndCancelRetriesAsync(string path, CancellationToken token)
    {
        // Invalidate before queuing the removal. Any write already queued on the
        // storage gate runs first; opening Home cannot enqueue a stale retry behind it.
        foreach (var tab in AllLoadedTabs())
            if (tab.PendingRecent is { } pending && SamePath(pending.Entry.Path, path))
                tab.PendingRecent = null;
        _recent = await _storage.RemoveRecentAsync(path, token);
    }

    private async Task ForgetClosedTabAsync(SessionTab saved)
    {
        var storage = SessionStorage;
        if (!_closedTabs.Any(item => SameHistoryEntry(item, saved)) || !_workspace.ClosedTabOperations.Add(saved.Id)) return;
        try
        {
            if (saved.DraftRef is not null && !await ConfirmForgetDraftAsync(ClosedTabDisplayName(saved))) return;
            if (_closed || _closing || !ReferenceEquals(storage, SessionStorage)) return;

            try
            {
                if (!await SaveWorkspaceSessionAsync(excludeWindow: null, forgetClosedTab: saved)) return;
                var stillPresent = saved.DraftRef is { } reference && !reference.StartsWith("legacy/", StringComparison.Ordinal)
                    && File.Exists(storage.GetDraftPath(saved));
                if (stillPresent) _workspace.SetLastCheckpoint(StorageCacheKey(storage), null);
                SetStatus(stillPresent ? Ui.Text("Запись удалена. Файл черновика пока остаётся в профиле.") : Ui.Text("Запись удалена."));
            }
            finally { RefreshHistoryMenus(); }
        }
        finally { _workspace.ClosedTabOperations.Remove(saved.Id); }
    }

    private Task<bool> ConfirmForgetDraftAsync(string name, Window? owner = null)
    {
        var body = DialogPanel(new TextBlock { Text = Ui.Format($"Сохранённый текст «{name}» будет удалён."), TextWrapping = TextWrapping.Wrap });
        var dialog = Dialog(Ui.Text("Удалить черновик?"), body);
        var cancel = FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close(false)));
        cancel.IsCancel = true;
        var delete = Button(Ui.Text("Удалить"), () => dialog.Close(true));
        delete.Classes.Add("focus-danger");
        body.Children.Add(Row(cancel, delete));
        return dialog.ShowDialog<bool>(owner ?? this);
    }

    private enum HistoryKind { Recent, Closed, Drafts }

    private sealed record HistoryPanel(StackPanel Rows, TextBlock Summary, TextBlock PageLabel, Button Back, Button Next, StackPanel Navigation)
    {
        public int Page { get; set; }
    }
}

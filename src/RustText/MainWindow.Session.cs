using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RustText.Demo.Editor;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private const string EmptyStartupWindowId = "window:fffffffffffffffffffffffffffffff0";
    private readonly StorageService _storage;
    private List<SessionTab> _closedTabs = [];
    private IReadOnlyList<RecentFileEntry> _recent = [];
    private MenuItem? _recentMenu;
    private MenuItem? _closedFilesMenu;
    private MenuItem? _closedDraftsMenu;
    private const int ClosedDraftsMenuLimit = 16;
    private MenuItem? _showArchivedDrafts;
    private Action? _refreshHome;
    private Action? _refreshHomeTimes;
    private DateTimeOffset _lastHomeRefresh;
    private SessionState? _pendingSession;
    private bool _validatingStartupSession;
    private bool _mountingSessionTabs;
    private bool _emptyStartupPreserveAllHistory;
    private SessionTab[] _emptyHistoryBaseline = [];
    private static string FallbackSessionWarning => Ui.Text("Последний снимок не удалось прочитать полностью. Открыт предыдущий, файлы оставлены без изменений. Сохраните нужные черновики в отдельные файлы.");

    private async Task RestoreSessionAsync()
    {
        _workspace.Catalog ??= await _workspace.CatalogStore.LoadAsync(_lifetime.Token);
        _validatingStartupSession = true;
        try
        {
            if (!_workspace.SettingsReady)
            {
                _workspace.Settings = _workspace.StartupSettings ?? await _storage.LoadSettingsAsync(_lifetime.Token);
                _workspace.SettingsReady = true;
                // A locked profile may only become readable after the window has been built in the system language.
                if (_workspace.StartupSettings is null && Settings.Language is { } language && ApplyLanguage(language))
                    RefreshFileAssociationLanguage();
                if (OperatingSystem.IsWindows())
                {
                    // Older profiles could save the disabled default without recording a choice.
                    await SaveWorkspaceSettingsAsync(static settings =>
                        settings is { AutoCheckUpdates: false, AutoCheckUpdatesChoiceMade: false }
                            ? settings with { AutoCheckUpdates = true, AutoCheckUpdatesChoiceMade = true }
                            : settings);
                }
            }
            _recent = await _storage.GetRecentFilesAsync(_lifetime.Token);
        }
        catch (Exception error) when (IsUserError(error))
        {
            SetStatus(error.Message);
        }

        ApplyToolbarVisibility();
        if (_windowId == WorkspaceCatalogStore.PrimaryWindowId
            && Settings.WorkspaceStartupMode == WorkspaceStartupMode.Specific
            && Settings.StartupWorkspaceId is { } preferred
            && _workspace.Catalog.Workspaces.Any(item => item.Id == preferred))
        {
            _workspaceId = preferred;
        }
        else if (_workspace.Catalog.WindowAssignments.TryGetValue(_windowId, out var assignedWorkspace))
        {
            _workspaceId = assignedWorkspace;
        }
        _startEmpty = _windowId == WorkspaceCatalogStore.PrimaryWindowId
            && Settings.WorkspaceStartupMode == WorkspaceStartupMode.Empty;
        if (_startEmpty)
        {
            _workspaceId = WorkspaceCatalogStore.DefaultWorkspaceId;
        }
        ApplyTabHeaderSettings();
        ApplyWorkspaceTheme();
        _closedTabs = _workspace.GetClosedTabs(SessionStorage);
        await LoadArchivedHistoryAsync();

        var restore = _startEmpty
            ? SessionStorage.LoadSessionAsync(_lifetime.Token)
            : SessionStorage.LoadSessionAsync(_lifetime.Token, ShowPendingSessionAsync);

        SessionState? state;
        try { state = await restore; }
        catch (Exception error) when (_startEmpty && IsUserError(error))
        {
            state = null;
            _workspace.UnavailableSessions.Add(WorkspaceCacheKey);
            _workspaceLoadWarning = Ui.Format($"Черновики пустого окна не удалось прочитать. {error.Message}");
            SetStatus(_workspaceLoadWarning);
        }
        finally { _validatingStartupSession = false; }
        if (_closed) return;

        if (state is null && (_pendingSession is not null || SessionStorage.HasSessionCheckpoint || SessionStorage.CheckpointReadBlocked))
        {
            _workspace.UnavailableSessions.Add(WorkspaceCacheKey);
            _workspaceLoadWarning ??= Ui.Text("Сохранённое рабочее пространство не удалось прочитать. Его файлы оставлены без изменений.");
            SetStatus(_workspaceLoadWarning);
            if (_pendingSession is not null) MountSessionTabs(new SessionState([]), pending: false);
            _pendingSession = null;
            RefreshHistoryMenus();
            return;
        }

        if (SessionStorage.CheckpointReadBlocked)
        {
            _workspace.UnavailableSessions.Add(WorkspaceCacheKey);
            if (state is not null) _workspaceLoadWarning = FallbackSessionWarning;
        }
        _closedTabs.RemoveAll(tab => IsKnownEmptyUntitledDraft(tab, SessionStorage));
        if (state is not null && !_startEmpty) RestoreDetachedDraftTracking(SessionStorage, _workspaceId, state);
        if (_workspace.SettingsReady && (Settings.WordWrap is null || Settings.FontSize is null))
        {
            await SaveWorkspaceSettingsAsync(settings => settings with
            {
                WordWrap = settings.WordWrap ?? state?.Wrap ?? true,
                FontSize = settings.FontSize ?? state?.FontSize ?? FocusTheme.EditorFontSize
            });
        }
        _wordWrap = Settings.WordWrap ?? true;
        _fontSize = Settings.FontSize ?? FocusTheme.EditorFontSize;
        ApplyTextAppearance();

        if (_startEmpty)
        {
            if (state is not null) AddEmptyStartupHistory(state);
            RefreshHistoryMenus();
            return;
        }

        if (state is null)
        {
            RefreshHistoryMenus();
            return;
        }

        _closedTabs.AddRange((state.ClosedTabs ?? []).Where(tab => !IsKnownEmptyUntitledDraft(tab, SessionStorage)));
        StorageService.TrimClosedBookmarks(_closedTabs);
        if (!ReferenceEquals(state, _pendingSession))
        {
            MountSessionTabs(state, pending: false);
        }
        else
        {
            foreach (var tab in _tabs.Values.Where(tab => tab.CheckingSession))
            {
                tab.CheckingSession = false;
                tab.Item.Content = DeferredContent(tab);
            }
        }
        _pendingSession = null;
        RestoreBorrowedWorkspaceOwner();
        RefreshHistoryMenus();
    }

    private bool WillCoverRestoredTab(WorkTab selected)
    {
        if (_startupPaths is not [var path] || selected.Deferred is not
            { Path: { } previous, DraftRef: null, Log: null, LogOffset: null } || EncryptedTabFile.HasExtension(previous)
            || EncryptedTabFile.HasExtension(path) || !File.Exists(path)) return false;
        var fullPath = Path.GetFullPath(path);
        return !_tabs.Values.Any(tab => SamePath(tab.Path, fullPath));
    }

    private void AddEmptyStartupHistory(SessionState state)
    {
        _closedTabs.RemoveAll(tab => IsKnownEmptyUntitledDraft(tab, SessionStorage));
        var openHistory = state.Tabs.Where(tab => !IsKnownEmptyUntitledDraft(tab, SessionStorage)).ToArray();
        var closedHistory = (state.ClosedTabs ?? []).Where(tab => !IsKnownEmptyUntitledDraft(tab, SessionStorage)).ToArray();
        _emptyStartupPreserveAllHistory |= openHistory.Length > 0 || closedHistory.Length > 100;
        _workspace.NextId = Math.Max(_workspace.NextId,
            state.Tabs.Concat(state.ClosedTabs ?? []).Select(tab => tab.Id).DefaultIfEmpty().Max());
        var existingIds = _closedTabs.Select(tab => tab.Id).ToHashSet();
        var reopenedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var tab in openHistory)
        {
            if (existingIds.Add(tab.Id))
                _closedTabs.Insert(0, tab with { ClosedAtMs = tab.ClosedAtMs ?? reopenedAt });
        }
        foreach (var tab in closedHistory)
        {
            if (existingIds.Add(tab.Id)) _closedTabs.Add(tab);
        }
        if (!_emptyStartupPreserveAllHistory) StorageService.TrimClosedBookmarks(_closedTabs);
        _emptyHistoryBaseline = [.. _closedTabs];
    }

    private static bool IsKnownEmptyUntitledDraft(SessionTab tab, StorageService storage)
    {
        if (tab.Path is not null) return false;
        if (tab.DraftRef is null) return true;
        try { return storage.GetDraftLength(tab) == 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private bool PreserveEmptyHistory(StorageService storage) =>
        _emptyStartupPreserveAllHistory && _workspace.SessionStores.TryGetValue(
            (WorkspaceCatalogStore.DefaultWorkspaceId, EmptyStartupWindowId), out var scratch) && ReferenceEquals(scratch, storage);

    private async Task ShowPendingSessionAsync(SessionState state)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_closed || _pendingSession is not null) return;
            _pendingSession = state;
            MountSessionTabs(state, pending: true);
        });
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
    }

    private void MountSessionTabs(SessionState state, bool pending)
    {
        _mountingSessionTabs = true;
        try
        {
            foreach (var tab in _tabs.Values.Where(tab => tab.CheckingSession).ToArray()) RemoveTab(tab);
            var liveTabs = TabsInVisualOrder().ToArray();
            foreach (var tab in liveTabs) tab.Group.Tabs.Items.Remove(tab.Item);

            RestoreWorkspaceWindowSize(state.WindowWidth, state.WindowHeight, state.Maximized);

            _wordWrap = Settings.WordWrap ?? state.Wrap;
            _wordWrapMenu.IsChecked = _wordWrap;
            _fontSize = Settings.FontSize ?? Math.Clamp(state.FontSize, 8, 48);
            _workspace.NextId = Math.Max(_workspace.NextId, state.Tabs.Concat(state.ClosedTabs ?? []).Select(tab => tab.Id).DefaultIfEmpty().Max());
            _root = state.Layout is { } layout ? RestoreLayout(layout) : MakeGroup();
            var groups = Groups().ToArray();
            _active = groups.FirstOrDefault(group => group.Id == state.ActiveGroupId) ?? groups[0];
            foreach (var saved in state.Tabs)
            {
                if (_tabs.ContainsKey(saved.Id)) continue;
                var group = FindSavedGroup(state.Layout, saved.Id);
                var tab = AddTab(saved.Id, groups.FirstOrDefault(current => current.Id == group) ?? _active, false);
                tab.CheckingSession = pending;
                SetDeferred(tab, saved);
            }

            foreach (var group in groups)
            {
                if (FindSavedSelection(state.Layout, group.Id) is { } id && _tabs.TryGetValue(id, out var tab))
                    group.Tabs.SelectedItem = tab.Item;
            }

            if (state.ActiveGroupId is null && state.Active >= 0 && state.Active < state.Tabs.Count
                && _tabs.TryGetValue(state.Tabs[state.Active].Id, out var active))
            {
                _active = active.Group;
                _active.Tabs.SelectedItem = active.Item;
            }

            foreach (var tab in liveTabs)
            {
                tab.Group = _active;
                _active.Tabs.Items.Add(tab.Item);
            }
            if (liveTabs.LastOrDefault() is { } live) _active.Tabs.SelectedItem = live.Item;
            ShowGroups();
        }
        finally { _mountingSessionTabs = false; }
    }

    private Group RestoreLayout(WorkspaceLayout state)
    {
        _workspace.NextId = Math.Max(_workspace.NextId, state.GroupId);
        if (state.First is not { } first || state.Second is not { } second)
        {
            return MakeGroup(state.GroupId);
        }

        return new Group(state.GroupId)
        {
            Axis = state.Split == "Vertical" ? Orientation.Vertical : Orientation.Horizontal,
            Ratio = Math.Clamp(state.Ratio, .1, .9),
            First = RestoreLayout(first),
            Second = RestoreLayout(second)
        };
    }

    private static long? FindSavedGroup(WorkspaceLayout? state, long tabId)
    {
        if (state is null)
        {
            return null;
        }

        return state.Tabs?.Contains(tabId) == true ? state.GroupId
            : FindSavedGroup(state.First, tabId) ?? FindSavedGroup(state.Second, tabId);
    }

    private static long? FindSavedSelection(WorkspaceLayout? state, long groupId)
    {
        if (state is null)
        {
            return null;
        }

        return state.GroupId == groupId ? state.ActiveTab
            : FindSavedSelection(state.First, groupId) ?? FindSavedSelection(state.Second, groupId);
    }

    private WorkspaceLayout CaptureLayout(Group group, Dictionary<long, WorkTab>? tabs = null, WorkTab? movingOut = null)
    {
        tabs ??= _tabs;
        return group.Axis is { } axis
            ? new WorkspaceLayout(group.Id, Split: axis.ToString(), Ratio: group.Ratio,
                First: CaptureLayout(group.First!, tabs, movingOut), Second: CaptureLayout(group.Second!, tabs, movingOut))
            : new WorkspaceLayout(group.Id, group.Tabs.Items.OfType<TabItem>()
                .Select(item => tabs.Values.First(tab => ReferenceEquals(tab.Item, item)))
                .Where(tab => !tab.IsTransient && tab != movingOut).Select(tab => tab.Id).ToArray(),
                group.Tabs.SelectedItem is TabItem selected && selected != movingOut?.Item
                    ? tabs.Values.FirstOrDefault(tab => ReferenceEquals(tab.Item, selected) && !tab.IsTransient)?.Id : null);
    }

    private SessionTab CaptureTab(WorkTab tab, bool includeEndings = true)
        => ForCurrentFile(tab, CaptureView(tab, includeEndings));

    private static bool IsLogBookmark(SessionTab saved) => saved.Log is not null || saved.LogOffset is not null;

    private SessionTab ForCurrentFile(WorkTab tab, SessionTab saved)
    {
        // A paused view keeps displaying its own snapshot. A clean tab, however,
        // will read the replacement file when restored, not that old snapshot.
        if (tab.NewerDisk is not { Write: { } write } notice || !SamePath(saved.Path, write.Entry.Path)
            || !notice.AfterSave && !IsLogBookmark(saved) || tab.Dirty
            || tab.Recovery is not null || tab.Log?.HasPendingEdit == true) return saved;
        return AfterDiskSave(saved, write);
    }

    // A direct save carries its own evidence, independent of the old bookmark's
    // completeness. Keep the first choice for a subsequent rotation in either case.
    private SessionTab AfterDiskSave(SessionTab saved, DiskWrite write) =>
        write.Unconfirmed?.Remember(saved) ?? WithDiskEncoding(saved, write.Entry);

    private SessionTab WithDiskEncoding(SessionTab saved, RecentFileEntry disk)
    {
        if (saved.DraftRef is not null) return saved;
        var encoding = RecentReadEncoding(disk);
        var log = IsLogBookmark(saved) ? SavedLogState(saved) : null;
        var revision = log is null ? null : LogView.DiskRevision(disk);
        // Never turn a writer's unverified decoder into a permanent choice for a log.
        if (log is not null && revision is null) return saved;
        var original = ClosedReadEncoding(saved);
        if (original == encoding && (revision is null || LogView.MatchesRevision(log!, revision))) return saved;
        // A stamped editor can also receive a save while closed. Keep both choices
        // until its old byte range is checked, even if Recent is later cleared.
        var remember = revision is not null || log is null && saved.Stamp is not null && LogView.DiskRevision(disk) is not null;
        return saved with
        {
            Stamp = log is null ? saved.Stamp : null,
            OriginalLogRead = remember ? saved.OriginalLogRead ?? new(original) : null,
            Encoding = encoding ?? saved.Encoding, DiskEncoding = encoding,
            AutoDetectEncoding = encoding is null,
            LogOffset = saved.LogOffset is null ? null : 0,
            Log = log is not null && revision is not null ? log with
            {
                Encoding = encoding, Offset = 0, HiddenOffset = 0,
                Identity = revision.Identity, Size = revision.Size,
                Fingerprint = new(disk.Log?.Fingerprint?.Modified, revision.Digest)
            } : null
        };
    }

    private SessionTab CaptureView(WorkTab tab, bool includeEndings)
    {
        var color = TabColorHex(tab);
        if (tab.Deferred is { } pending)
        {
            return pending.TabColor == color && pending.SearchDraftId == tab.SearchDraftId
                ? pending : pending with { TabColor = color, SearchDraftId = tab.SearchDraftId };
        }

        if (tab.Recovery is { } recovered)
        {
            return tab.Log is { } preview
                ? recovered with
                {
                    DraftOffset = preview.CurrentOffset ?? recovered.DraftOffset,
                    LineCount = preview.KnownLineCount,
                    TabColor = color,
                    SearchDraftId = tab.SearchDraftId
                }
                : recovered with { TabColor = color, SearchDraftId = tab.SearchDraftId };
        }

        var editor = tab.Editor;
        var log = tab.Log?.CaptureState() ?? (tab.PendingFileOpenMode is FileOpenMode.PagedEditor or FileOpenMode.Log
            ? new LogTabState(tab.Encoding, WordWrap: _wordWrap, AutoRefresh: tab.AutoRefresh,
                EditPages: tab.PendingFileOpenMode == FileOpenMode.PagedEditor) : null);
        var caret = editor?.CaretOffset ?? 0;
        var selection = editor is null ? default : MultiCaretEditing.Primary(editor.TextArea);
        var selectionStart = selection.Start;
        var selectionLength = selection.Length;
        var lineEndings = includeEndings ? tab.Format.CaptureLineEndings() : null;
        return new SessionTab(tab.Id, tab.Path, tab.Encoding, selectionStart, selectionLength,
            caret < selectionStart + selectionLength, editor?.HorizontalOffset ?? 0, editor?.VerticalOffset ?? 0,
            LogOffset: log?.Offset, LineCount: editor?.Document.LineCount,
            LastWorkedMs: tab.LastWorked.ToUnixTimeMilliseconds(), LineEnding: tab.Format.Ending,
            LineEndingMap: lineEndings, Stamp: log is null || tab.Dirty ? tab.Stamp : null, Log: log)
        {
            DiskEncoding = tab.DiskEncoding != tab.Encoding ? tab.DiskEncoding : null,
            OriginalLogRead = tab.Log?.OriginalLogRead,
            AutoDetectEncoding = tab.AutoDetectEncoding,
            JsonValidationDisabled = tab.JsonDisabled,
            AutoRefresh = tab.AutoRefresh,
            DraftLogMode = editor is null ? null : false,
            CustomTitle = tab.CustomTitle,
            TabColor = color,
            IsPinned = tab.IsPinned,
            UntitledName = tab.Path is null ? UntitledName(tab) : null,
            SearchDraftId = tab.SearchDraftId,
            LocalArchiveOriginId = tab.LocalArchiveOriginId
        };
    }

    private async Task SaveSessionAsync()
    {
        await SaveWorkspaceSessionAsync(excludeWindow: null);
        // Retry before releasing the live tabs on close or restart. A failed history write
        // must not prevent the session and its drafts from being saved.
        if (_closing) await RetryPendingRecentAsync(LoadedWorkspaceTabs());
        await _storage.Statistics.FlushAsync();
    }

    private readonly HashSet<StorageService> _archivedClosingStores = [];

    private sealed record ClosingSessionHistory(StorageService Storage, HashSet<long> TabIds,
        (int Index, SessionTab Tab)[] Previous);

    private async Task ArchiveClosingSharedViewsAsync(WorkspaceViewState[] views, List<ClosingSessionHistory> rollback)
    {
        await _workspace.SaveGate.WaitAsync(_lifetime.Token);
        try
        {
            var staged = new List<(WorkspaceViewState View, HashSet<long> Ids, List<SessionTab> Entries)>();
            foreach (var view in views)
            {
                if (!SessionViews(view.Storage, this).Any()) continue;
                var ids = new HashSet<long>();
                var entries = new List<SessionTab>();
                foreach (var tab in WorkspaceTabsInVisualOrder(view.Root, view.Tabs).ToArray())
                {
                    if (tab.IsTransient) continue;
                    ids.Add(tab.Id);
                    if (await CaptureClosedTabAsync(tab, view.Storage, preserveUnsavedText: true) is { } saved)
                        entries.Add(saved);
                }
                staged.Add((view, ids, entries));
            }

            // Until this window disappears, its cached and live tabs must not re-enter Tabs in a survivor's checkpoint.
            foreach (var (view, ids, entries) in staged)
            {
                var history = view.ClosedTabs;
                rollback.Add(new(view.Storage, ids, history.Select((tab, index) => (Index: index, Tab: tab))
                    .Where(entry => ids.Contains(entry.Tab.Id)).ToArray()));
                history.RemoveAll(tab => ids.Contains(tab.Id));
                entries.Reverse();
                history.InsertRange(0, entries);
                _archivedClosingStores.Add(view.Storage);
            }
        }
        finally { _workspace.SaveGate.Release(); }
    }

    private void RestoreClosingSessionHistory(List<ClosingSessionHistory> views)
    {
        foreach (var view in views)
        {
            var history = _workspace.GetClosedTabs(view.Storage);
            history.RemoveAll(tab => view.TabIds.Contains(tab.Id));
            foreach (var (index, tab) in view.Previous)
                history.Insert(Math.Clamp(index, 0, history.Count), tab);
            _workspace.SetLastCheckpoint(StorageCacheKey(view.Storage), null);
        }
        _archivedClosingStores.Clear();
        if (views.Count > 0) RefreshHistoryMenus();
    }

    private async Task PreserveDetachedDraftsOnCloseAsync(HashSet<StorageService>? restartStores = null)
    {
        var views = _workspaceViews.Append(KeyValuePair.Create(_startEmpty ? EmptyStartupWindowId : _workspaceId, CaptureWorkspaceView()))
            .ToLookup(pair => pair.Value.Storage);
        var stores = views.ToDictionary(group => group.Key, group => group.First().Key);
        if (restartStores is null && _windowId != WorkspaceCatalogStore.PrimaryWindowId && HasRestorableWindowAssignment())
        {
            // A previous run can have saved other workspaces under the same window assignment.
            foreach (var workspace in _workspace.Catalog!.Workspaces)
                if (!_workspace.SharedSessionAliases.Contains((workspace.Id, _windowId))
                    && Directory.Exists(StorageService.WorkspaceRootDirectory(_storage.ProfileBaseDirectory, workspace.Id, _windowId)))
                    stores.TryAdd(_workspace.GetStorage(workspace.Id, _windowId), workspace.Id);
        }

        var token = _lifetime.Token;
        var handled = new List<StorageService>();
        await _workspace.SaveGate.WaitAsync(token);
        try
        {
            foreach (var (source, workspaceId) in stores)
            {
                if (restartStores?.Contains(source) == true) continue;
                var otherViews = restartStores is null && SessionViews(source, this).Any();
                var complete = !otherViews && _windowId != WorkspaceCatalogStore.PrimaryWindowId && workspaceId != EmptyStartupWindowId
                    ? PrepareDetachedDraftRecovery(source, workspaceId) : null;
                if (!_workspace.DetachedDrafts.TryGetValue(source, out var recovery))
                {
                    if (complete is not { } target) continue;
                    recovery = new DetachedDraftRecovery(target.Primary);
                    _workspace.DetachedDrafts.Add(source, recovery);
                }
                restartStores?.Add(source);
                var closingTabs = views[source].SelectMany(view => view.Value.Tabs.Values);
                var closingIds = closingTabs.Select(tab => tab.Id).ToHashSet();
                var pending = recovery.DestinationIds.Keys.Where(id => !otherViews || closingIds.Contains(id)).ToHashSet();
                if (pending.Count == 0 && complete is null) continue;

                var saved = await source.LoadSessionAsync(token);
                if (source.CheckpointReadBlocked || saved is null && source.HasSessionCheckpoint)
                    throw new InvalidDataException(Ui.Text("Не удалось прочитать черновики закрываемого окна. Сеанс оставлен без изменений."));
                if (saved is not null && complete is not null && !views.Contains(source))
                    RestoreDetachedDraftTracking(source, workspaceId, saved);
                var drafts = (saved?.Tabs ?? []).Concat(saved?.ClosedTabs ?? [])
                    .Where(tab => tab.DraftRef is not null && (complete is not null || pending.Contains(tab.Id)))
                    .DistinctBy(tab => tab.Id).ToArray();
                foreach (var draft in drafts)
                {
                    recovery.DestinationIds.TryAdd(draft.Id, null);
                    pending.Add(draft.Id);
                }
                var savedIds = drafts.Select(tab => tab.Id).ToHashSet();
                var recoverableDrafts = drafts.Where(tab => !IsKnownEmptyUntitledDraft(tab, source)).ToArray();
                if (closingTabs.Any(tab => (complete is not null || pending.Contains(tab.Id))
                    && !(tab.Path is null && tab.Editor?.Document.TextLength == 0
                        && tab.Recovery is null && tab.Deferred?.DraftRef is null)
                    && (tab.Dirty || tab.Recovery is not null || tab.Deferred?.DraftRef is not null || tab.Path is null && tab.Editor is not null)
                    && !savedIds.Contains(tab.Id)))
                    throw new IOException(Ui.Text("Черновик вынесенной вкладки ещё не сохранён. Повторите закрытие окна."));
                var primary = recovery.PrimaryStorage;
                SessionState? destination = null;
                if (saved is not null && saved.OutgoingHandoff != Guid.Empty)
                {
                    destination = await LoadHandoffDestinationAsync(primary, token);
                    if (destination.PendingHandoffs?.GetValueOrDefault(saved.OutgoingHandoff) is { } accepted)
                        saved = await ConfirmDraftDeliveryAsync(source, saved, recovery, destination, accepted, token);
                }
                if (recovery.Handoffs.Values.Any(receipt => receipt.ReplacedArchiveId is not null))
                    await RetryArchiveCleanupAsync(recovery, destination ??= await LoadHandoffDestinationAsync(primary, token), token);
                if (saved is not null && recoverableDrafts.Length > 0)
                {
                    destination = await MergeDetachedDraftsAsync(source, saved, recovery, recoverableDrafts,
                        destination ?? await LoadHandoffDestinationAsync(primary, token), token);
                }

                if (complete is not null || pending.Count != savedIds.Count)
                {
                    var replaced = new HashSet<(long Id, Guid Document, string Hash)>();
                    foreach (var entry in await source.DraftArchive.GetEntriesAsync(token))
                    {
                        var id = entry.Tab.Id;
                        if (complete is null && (!pending.Contains(id) || savedIds.Contains(id))) continue;
                        if (recovery.Handoffs.TryGetValue(id, out var receipt) && receipt.DocumentId is { } document
                            && document == entry.Tab.SearchDraftId && receipt.DestinationId.HasValue)
                        {
                            destination ??= await LoadHandoffDestinationAsync(primary, token);
                            var (delivered, origin, previousHash) = ResolveHandoff(destination, recovery.Branches[id], receipt, entry.Sha256);
                            if (delivered) continue;
                            if (origin is { } priorId && previousHash is not null) replaced.Add((priorId, document, previousHash));
                        }
                        await source.DraftArchive.CopyEntryToAsync(entry, primary.DraftArchive, token, handoff: true);
                    }
                    // CopyEntryToAsync verifies and commits the ZIP first. A failed copy
                    // must not remove anything; retrying the same archive is idempotent.
                    if (replaced.Count > 0)
                    {
                        bool Superseded(SessionTab tab) => tab.Path is null && tab.SearchDraftId is { } document
                            && tab.DraftSha256 is { } hash && replaced.Contains((tab.LocalArchiveOriginId ?? tab.Id, document, hash));
                        await primary.RemoveTabHistoryAsync(new HashSet<long>(), Superseded, token);
                        _workspace.GetClosedTabs(primary).RemoveAll(Superseded);
                        _workspace.SetLastCheckpoint(StorageCacheKey(primary), null);
                        foreach (var old in await primary.DraftArchive.GetLocalEntriesAsync(token))
                            if (Superseded(old.Tab) && old.Sha256 == old.Tab.DraftSha256)
                                await primary.DraftArchive.RemoveAsync(old, token, localOnly: true);
                        RefreshHistoryMenus();
                    }
                }

                // A remaining view or failed restart may hand off the same draft again.
                if (restartStores is null && !otherViews) handled.Add(source);
            }
            foreach (var source in handled) _workspace.DetachedDrafts.Remove(source);
        }
        finally { _workspace.SaveGate.Release(); }
    }

    private static async Task<SessionState> LoadHandoffDestinationAsync(StorageService primary, CancellationToken token)
    {
        var checkpoint = await primary.LoadSessionAsync(token);
        if (primary.CheckpointReadBlocked || checkpoint is null && primary.HasSessionCheckpoint)
            throw new InvalidDataException(Ui.Text("Не удалось прочитать основной сеанс рабочего пространства для восстановления черновика."));
        return checkpoint ?? new SessionState([]);
    }

    private static (bool Delivered, long? OriginId, string? PreviousHash) ResolveHandoff(SessionState destination, Guid branch,
        DraftHandoff receipt, string? sourceHash)
    {
        // The destination may have rolled back even if the source has since changed
        // again. Select the local origin and hash from the same side of the receipt.
        var accepted = destination.AcceptedHandoffs?.GetValueOrDefault(branch) >= receipt.Sequence;
        return accepted
            ? (sourceHash is not null && sourceHash == receipt.SentSha256, receipt.DestinationId, receipt.SentSha256)
            : (false, receipt.ReplacedOriginId ?? receipt.DestinationId, receipt.ReplacedSha256);
    }

    private static async Task<SessionState> ConfirmDraftDeliveryAsync(StorageService source, SessionState saved,
        DetachedDraftRecovery recovery, SessionState destination, DraftDelivery delivery, CancellationToken token)
    {
        // A later destination edit, deletion or unrelated delivery can hide every
        // copied tab. Only the matching batch in the verified branch proves receipt.
        if (delivery.Id != saved.OutgoingHandoff || delivery.Branch == Guid.Empty || delivery.Drafts is not { Count: > 0 }
            || delivery.Drafts.Values.Any(item => item?.Receipt is not { Sequence: > 0, DestinationId: not null } receipt
                || !(destination.AcceptedHandoffs?.GetValueOrDefault(delivery.Branch) >= receipt.Sequence)))
            throw new InvalidDataException(Ui.Text("Не удалось проверить сеанс. История оставлена без изменений."));
        // A restored tab and a ZIP awaiting removal may still refer to the same batch row.
        foreach (var id in recovery.DestinationIds.Keys.ToArray())
        {
            var original = saved.OutgoingDraftIds?.GetValueOrDefault(id, id) ?? id;
            if (!delivery.Drafts.TryGetValue(original, out var item)) continue;
            var receipt = item.Receipt;
            recovery.DestinationIds[id] = receipt.DestinationId;
            recovery.Branches[id] = delivery.Branch;
            recovery.Handoffs[id] = receipt;
            recovery.Transferred[id] = new SessionTab(id, item.Path, default, DraftSha256: receipt.SentSha256)
                { SearchDraftId = receipt.DocumentId };
        }
        var committed = await source.SaveSessionWithDraftReadersAsync(recovery.Checkpoint(saved), null, token,
            preserveAllClosedTabs: true, confirmation: delivery);
        await recovery.PrimaryStorage.ClearPendingHandoffAsync(delivery.Id, token);
        return committed;
    }

    private async Task RetryArchiveCleanupAsync(DetachedDraftRecovery recovery, SessionState destination, CancellationToken token)
    {
        // A later edit can replace the receipt. Finish cleanup first, but only if
        // the destination still includes the commit that superseded this exact ZIP.
        var primary = recovery.PrimaryStorage;
        var local = (await primary.DraftArchive.GetLocalEntriesAsync(token)).ToDictionary(entry => entry.Id);
        foreach (var (id, receipt) in recovery.Handoffs)
        {
            if (receipt.ReplacedArchiveId is not { } archiveId || !local.TryGetValue(archiveId, out var old)
                || receipt.DocumentId != old.Tab.SearchDraftId || receipt.ReplacedSha256 != old.Sha256
                || !(destination.AcceptedHandoffs?.GetValueOrDefault(recovery.Branches[id]) >= receipt.Sequence)) continue;
            await primary.DraftArchive.RemoveAsync(old, token, localOnly: true);
            RefreshHistoryMenus();
        }
    }

    private async Task<SessionState> MergeDetachedDraftsAsync(StorageService source, SessionState saved, DetachedDraftRecovery recovery,
        SessionTab[] drafts, SessionState checkpoint, CancellationToken token)
    {
        var primary = recovery.PrimaryStorage;
        var cacheKey = StorageCacheKey(primary);
        if (_workspace.UnavailableSessions.Contains(cacheKey) && SessionViews(primary, null).Any())
            throw new InvalidDataException(Ui.Text("Основное окно не восстановило сеанс. Закройте его перед повторным закрытием этого окна."));

        var liveViews = SessionViews(primary, null).ToList();
        if (liveViews.Count > 0 && (_workspace.UnavailableSessions.Contains(cacheKey)
            || liveViews.Any(view => view.Owner._validatingStartupSession)))
            throw new InvalidDataException(Ui.Text("Основное окно ещё не восстановило сеанс."));
        var liveHistory = liveViews.Count > 0 ? _workspace.GetClosedTabs(primary) : null;
        var existing = liveHistory ?? checkpoint.ClosedTabs ?? [];
        _workspace.NextId = Math.Max(_workspace.NextId, checkpoint.Tabs.Concat(checkpoint.ClosedTabs ?? []).Concat(existing)
            .Select(tab => tab.Id).DefaultIfEmpty().Max());
        var activeIds = checkpoint.Tabs.Select(tab => tab.Id).Concat(liveViews.SelectMany(view => view.View.Tabs.Keys)).ToHashSet();
        // Local tab numbers can coincide across independent checkpoints. A content hash
        // alone cannot tell two documents (or even two untitled notes) apart.
        var committedTabs = checkpoint.Tabs.Concat(existing).ToLookup(tab => tab.Id);
        ILookup<long?, SessionTab>? restoredHistory = null;
        var readers = new Dictionary<long, Func<TextReader>>();
        var recovered = new List<SessionTab>();
        DraftDelivery? delivery = null;
        ILookup<long, DraftArchiveEntry>? local = null;
        var superseded = new Dictionary<long, DraftArchiveEntry>();
        var closedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var draft in drafts)
        {
            var destination = recovery.DestinationIds[draft.Id];
            long? predecessorId = null;
            recovery.Transferred.TryGetValue(draft.Id, out var previous);
            // A document ID is not a revision. The receiving checkpoint must include
            // the handoff itself, even when a later edit or deletion removed the copy.
            if (previous?.SearchDraftId is { } document && document == draft.SearchDraftId && previous.Path == draft.Path)
            {
                var branch = recovery.Branches.GetValueOrDefault(draft.Id);
                if (recovery.Handoffs.TryGetValue(draft.Id, out var receipt))
                {
                    var (delivered, origin, previousHash) = ResolveHandoff(checkpoint, branch, receipt, draft.DraftSha256);
                    if (delivered) continue;
                    previous = previous with { DraftSha256 = previousHash };
                    predecessorId = origin;
                }
                else if (SameRevision(draft, previous) && (primary.LoadedLatestCheckpoint && checkpoint.RecoveryBranch == branch
                    || checkpoint.Tabs.Concat(existing).Any(tab => tab.SearchDraftId == draft.SearchDraftId)))
                    continue; // Older manifests have no per-transfer sequence.
            }
            if (committedTabs[draft.Id].Any(tab => SameRevision(draft, tab))
                || destination is { } mapped && committedTabs[mapped].Any(tab => SameRevision(draft, tab)))
                continue;
            if (delivery is null)
            {
                // Reserve once per actual batch, before the receiver can publish it.
                // Keep the prior receipts intact in case this attempt never commits.
                delivery = new DraftDelivery(Guid.NewGuid(), Guid.Empty, []);
                var prepared = recovery.Checkpoint(saved) with { OutgoingHandoff = delivery.Id, OutgoingDraftIds = null };
                saved = await source.SaveSessionWithDraftReadersAsync(prepared, null, token, preserveAllClosedTabs: true);
                recovery.OutgoingDraftIds.Clear();
            }
            if (predecessorId is { } priorId && previous is { Path: null, DraftSha256: not null })
            {
                // A local restore can move the predecessor more than once. Replace it
                // under its current number only if the document and bytes still match.
                restoredHistory ??= existing.Where(tab => tab.LocalArchiveOriginId.HasValue).ToLookup(tab => tab.LocalArchiveOriginId);
                if (restoredHistory[priorId].FirstOrDefault(tab => SameRevision(previous, tab)) is { } restored)
                    destination = restored.Id;
                local ??= (await primary.DraftArchive.GetLocalEntriesAsync(token)).ToLookup(entry => entry.Tab.LocalArchiveOriginId ?? entry.Tab.Id);
                if (local[priorId].FirstOrDefault(entry => entry.Sha256 == previous.DraftSha256 && SameRevision(previous, entry.Tab)) is { } old)
                    superseded.Add(draft.Id, old);
            }
            if (destination is not { } id || activeIds.Contains(id)
                || committedTabs[id].Any(tab => previous is null || !SameRevision(previous, tab)))
                id = NextId();
            var archive = superseded.GetValueOrDefault(draft.Id);
            var replaced = archive?.Tab ?? committedTabs[id].FirstOrDefault();
            var replacedOrigin = replaced?.LocalArchiveOriginId ?? replaced?.Id;
            delivery.Drafts.Add(draft.Id, new(draft.Path, new DraftHandoff(0, replaced?.DraftSha256, id,
                draft.SearchDraftId, draft.DraftSha256)
            {
                ReplacedOriginId = replacedOrigin == id ? null : replacedOrigin,
                ReplacedArchiveId = archive?.Id
            }));
            var path = source.GetDraftPath(draft)!;
            readers.Add(id, () => new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false));
            recovered.Add(draft with { Id = id, LocalArchiveOriginId = null, DraftRef = null, DraftSha256 = null, ClosedAtMs = closedAt });
        }
        if (delivery is null) return checkpoint;

        SessionState committed;
        if (liveHistory is not null)
        {
            // Include live tabs and their drafts so checkpoint pruning keeps any newly opened recovery files.
            committed = (await SaveSessionViewsAsync(primary, liveViews, forget: null, force: true, recovered, readers, delivery))!;
            liveHistory.RemoveAll(tab => readers.ContainsKey(tab.Id));
            liveHistory.InsertRange(0, committed.ClosedTabs!.Where(tab => readers.ContainsKey(tab.Id)));
            if (!liveViews[0].Owner.PreserveEmptyHistory(primary)) StorageService.TrimClosedBookmarks(liveHistory);
            RefreshHistoryMenus();
        }
        else
        {
            // Only the closed history changes when the primary session is on disk.
            var updated = checkpoint with { ClosedTabs = [.. recovered, .. existing.Where(tab => !readers.ContainsKey(tab.Id))] };
            committed = await primary.SaveSessionWithDraftReadersAsync(updated, readers, token, delivery: delivery);
        }
        _workspace.SetLastCheckpoint(cacheKey, null);
        // Closing even the last view can fail on a later ZIP or workspace. Persist
        // receipts for the exact open and closed revisions before any further work.
        await ConfirmDraftDeliveryAsync(source, saved, recovery, committed, committed.PendingHandoffs![delivery.Id], token);
        foreach (var old in superseded.Values)
            await primary.DraftArchive.RemoveAsync(old, token, localOnly: true);
        if (superseded.Count > 0) RefreshHistoryMenus();
        return committed;
    }

    private static bool SameRevision(SessionTab left, SessionTab right) =>
        left.SearchDraftId is not null && left.SearchDraftId == right.SearchDraftId
        && left.Path == right.Path && left.DraftSha256 is not null && left.DraftSha256 == right.DraftSha256;

    // A handoff can reuse a closed tab's number while a menu or confirmation is open.
    // Checkpoint rotation, on the other hand, can relocate unchanged draft bytes.
    private static bool SameHistoryEntry(SessionTab current, SessionTab displayed) =>
        current.Id == displayed.Id && current.SearchDraftId == displayed.SearchDraftId && current.Path == displayed.Path
        && current.ClosedAtMs == displayed.ClosedAtMs && current.DraftSha256 == displayed.DraftSha256
        && (displayed.DraftSha256 is not null || current.DraftRef == displayed.DraftRef);

    private async Task<bool> SaveWorkspaceSessionAsync(MainWindow? excludeWindow, SessionTab? forgetClosedTab = null)
    {
        var activeStorage = SessionStorage;
        var activeTabs = _tabs;
        if (forgetClosedTab is null && !_restoreFinished && !_closing)
            return false;

        await _workspace.SaveGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(activeStorage, SessionStorage) || !ReferenceEquals(activeTabs, _tabs)) return false;
            if (forgetClosedTab is not null && !_closedTabs.Any(tab => SameHistoryEntry(tab, forgetClosedTab))) return false;
            var stores = _workspaceViews.Values.Prepend(CaptureWorkspaceView()).ToLookup(view => view.Storage);
            foreach (var ownViews in stores)
            {
                var storage = ownViews.Key;
                var isActive = ReferenceEquals(storage, activeStorage);
                if (_workspace.UnavailableSessions.Contains(StorageCacheKey(storage)))
                {
                    if (isActive && forgetClosedTab is not null)
                        throw new IOException(Ui.Text("Сеанс недоступен. История оставлена без изменений."));
                    if (_closing && ownViews.SelectMany(view => view.Tabs.Values).Any(tab =>
                            (tab.Dirty || tab.Recovery is not null || tab.Deferred?.DraftRef is not null)
                            && (tab.Revision != 0 || !storage.HasFallbackDraft(tab.Id, (tab.Recovery ?? tab.Deferred)?.DraftRef))))
                        throw new IOException(Ui.Text("Сеанс недоступен. Сохраните новые правки в отдельные файлы перед закрытием окна."));
                    continue;
                }
                var empty = isActive && _startEmpty && _tabs.Count == 0;
                if (empty && forgetClosedTab is null && _closedTabs.SequenceEqual(_emptyHistoryBaseline)) continue;
                var views = SessionViews(storage, isActive ? excludeWindow : null).ToList();
                if (views.Count == 0 && isActive && forgetClosedTab is not null) return false;
                if (views.Count == 0) continue;
                var force = _closing && (isActive || _archivedClosingStores.Contains(storage));
                var saved = await SaveSessionViewsAsync(storage, views, isActive ? forgetClosedTab : null, force);
                if (empty && saved is { Tabs.Count: 0, ClosedTabs: { } history })
                    _emptyHistoryBaseline = [.. history];
            }
            return true;
        }
        finally { _workspace.SaveGate.Release(); }
    }

    private IEnumerable<(MainWindow Owner, WorkspaceViewState View)> SessionViews(StorageService storage, MainWindow? excludeWindow)
    {
        var windows = _workspace.Windows.Where(window => !window._closed && !ReferenceEquals(window, excludeWindow)
            && !window._archivedClosingStores.Contains(storage)).ToArray();
        // A shared default session keeps the visible primary layout first, followed by detached and hidden views.
        foreach (var window in windows.OrderByDescending(window => window._windowId == WorkspaceCatalogStore.PrimaryWindowId))
        {
            if (ReferenceEquals(window.SessionStorage, storage))
                yield return (window, window.CaptureWorkspaceViewForPersistence());
        }
        foreach (var window in windows)
        {
            foreach (var view in window._workspaceViews.Values.Where(view => ReferenceEquals(view.Storage, storage)))
                yield return (window, view);
        }
    }

    private async Task<SessionState?> SaveSessionViewsAsync(StorageService storage,
        List<(MainWindow Owner, WorkspaceViewState View)> views, SessionTab? forget, bool force,
        IReadOnlyList<SessionTab>? recovered = null, IReadOnlyDictionary<long, Func<TextReader>>? draftReaders = null,
        DraftDelivery? delivery = null, WorkTab? movingOut = null, SessionTab? movingIn = null)
    {
        var (owner, home) = views[0];
        var entries = views.SelectMany(pair =>
        {
            var byItem = pair.View.Tabs.Values.ToDictionary(tab => tab.Item);
            return pair.Owner.Groups(pair.View.Root).SelectMany(group => group.Tabs.Items.OfType<TabItem>())
                .Select(item => (pair.Owner, Tab: byItem[item])).Where(entry => !entry.Tab.IsTransient && entry.Tab != movingOut);
        }).ToArray();
        var tabs = entries.Select(entry => entry.Tab).ToArray();
        var deferredTabs = tabs.Select(tab => tab.Deferred).ToArray();
        var recoveries = tabs.Select(tab => tab.Recovery).ToArray();
        var state = entries.Select(entry => entry.Owner.CaptureTab(entry.Tab, includeEndings: false)).ToList();
        var selected = home.Tabs.Values.FirstOrDefault(tab => ReferenceEquals(tab.Item, home.Active.Tabs.SelectedItem));
        var history = _workspace.GetClosedTabs(storage);
        var preserveHistory = owner.PreserveEmptyHistory(storage);
        var historyToSave = recovered is null ? history : recovered.Concat(history).DistinctBy(tab => tab.Id);
        var capturedHistory = historyToSave.Where(tab => forget is null || !SameHistoryEntry(tab, forget)).ToList();
        if (!preserveHistory) StorageService.TrimClosedBookmarks(capturedHistory, draftReaders);
        var session = new SessionState(state, capturedHistory, Math.Max(0, Array.IndexOf(tabs, selected)),
            double.IsFinite(home.Width) ? home.Width : 1080, double.IsFinite(home.Height) ? home.Height : 700,
            home.Maximized, home.WordWrap, home.FontSize, owner.CaptureLayout(home.Root, home.Tabs, movingOut), home.Active.Id);
        if (_workspace.DetachedDrafts.TryGetValue(storage, out var tracked)) session = tracked.Checkpoint(session);
        var cacheKey = StorageCacheKey(storage);
        var fingerprint = CheckpointFingerprint(session, tabs);
        if (!force && forget is null && _workspace.GetLastCheckpoint(cacheKey) == fingerprint) return null;

        var existing = _workspace.GetLiveDrafts(cacheKey);
        Dictionary<long, Func<TextReader>> readers = draftReaders is null ? [] : new(draftReaders);
        var live = new Dictionary<long, (AvaloniaEdit.Document.TextDocument Document, long Revision)>();
        for (var i = 0; i < tabs.Length; i++)
        {
            var tab = tabs[i];
            // The fingerprint excludes the map. Materialize it only for an actual checkpoint,
            // preserving the original maps carried by deferred or recovery tabs.
            if (tab.Deferred is null && tab.Recovery is null && tab.Format.CaptureLineEndings() is { } endings)
                state[i] = state[i] with { LineEndingMap = endings };
            if (tab.Editor is not { } editor || !(tab.Dirty || tab.Path is null)) continue;
            var document = editor.Document;
            live.Add(tab.Id, (document, tab.Revision));
            if (existing.TryGetValue(tab.Id, out var prior) && prior.Revision == tab.Revision
                && prior.Document.TryGetTarget(out var previousDocument) && ReferenceEquals(previousDocument, document))
                state[i] = state[i] with { DraftRef = prior.Saved.DraftRef, DraftSha256 = prior.Saved.DraftSha256 };
            else
                readers.Add(tab.Id, document.CreateSnapshot().CreateReader);
        }

        // The extra tab has no live control until the destination checkpoint is durable.
        if (movingIn is not null) session = AppendWorkspaceTab(session, movingIn);
        var committed = await storage.SaveSessionWithDraftReadersAsync(session, readers, _lifetime.Token,
            preserveAllClosedTabs: preserveHistory, delivery: delivery);
        existing.Clear();
        for (var i = 0; i < tabs.Length; i++)
        {
            var saved = committed.Tabs[i];
            if (deferredTabs[i] is { } deferred && ReferenceEquals(tabs[i].Deferred, deferred))
                tabs[i].Deferred = saved;
            if (recoveries[i] is { } recovery && ReferenceEquals(tabs[i].Recovery, recovery)) tabs[i].Recovery = saved;
            if (saved.DraftRef is not null && live.TryGetValue(saved.Id, out var document))
                existing.Add(saved.Id, new(new(document.Document), document.Revision, saved));
        }
        for (var i = 0; i < Math.Min(capturedHistory.Count, committed.ClosedTabs?.Count ?? 0); i++)
        {
            var index = history.FindIndex(tab => ReferenceEquals(tab, capturedHistory[i]));
            if (index >= 0) history[index] = committed.ClosedTabs![i];
        }
        if (forget is not null)
        {
            history.RemoveAll(tab => SameHistoryEntry(tab, forget));
            _workspace.SetLastCheckpoint(cacheKey, null);
            await storage.RemoveHistoryFromPreviousCheckpointAsync(forget.Id,
                forget.DraftRef is not null && committed.Tabs.All(tab => tab.Id != forget.Id), _lifetime.Token);
        }
        // An incoming tab was appended after fingerprinting the live controls.
        _workspace.SetLastCheckpoint(cacheKey, movingIn is null ? fingerprint : null);
        return committed;
    }

    private SessionTab? FindSavedLiveDraft(WorkTab tab, StorageService? storage = null) =>
        _workspace.GetLiveDrafts(storage is null ? WorkspaceCacheKey : StorageCacheKey(storage)).TryGetValue(tab.Id, out var saved)
        && saved.Revision == tab.Revision
        && saved.Document.TryGetTarget(out var document)
        && ReferenceEquals(document, tab.Editor?.Document) ? saved.Saved : null;

    private static int CheckpointFingerprint(SessionState state, WorkTab[] tabs)
    {
        var hash = new HashCode();
        hash.Add(state.Active);
        hash.Add(state.ActiveGroupId);
        hash.Add(state.WindowWidth);
        hash.Add(state.WindowHeight);
        hash.Add(state.Maximized);
        hash.Add(state.Wrap);
        hash.Add(state.FontSize);
        hash.Add(state.ClosedDraftMappingsConfirmed);
        foreach (var mapping in state.DetachedDrafts ?? []) hash.Add(mapping);
        foreach (var branch in state.DestinationBranches ?? []) hash.Add(branch);
        foreach (var receipt in state.DestinationHandoffs ?? []) hash.Add(receipt);
        foreach (var original in state.OutgoingDraftIds ?? []) hash.Add(original);
        AddLayout(state.Layout);
        for (var i = 0; i < tabs.Length; i++)
        {
            hash.Add(WithoutEndings(state.Tabs[i]));
            hash.Add(tabs[i].Revision);
            hash.Add(tabs[i].Dirty);
        }

        foreach (var tab in state.ClosedTabs ?? [])
        {
            hash.Add(WithoutEndings(tab));
        }

        return hash.ToHashCode();

        static SessionTab WithoutEndings(SessionTab tab) => tab.LineEndingMap is null ? tab : tab with { LineEndingMap = null };

        void AddLayout(WorkspaceLayout? node)
        {
            if (node is null)
            {
                return;
            }

            hash.Add(node.GroupId);
            hash.Add(node.ActiveTab);
            hash.Add(node.Split);
            hash.Add(node.Ratio);
            foreach (var id in node.Tabs ?? [])
            {
                hash.Add(id);
            }

            AddLayout(node.First);
            AddLayout(node.Second);
        }
    }

    private void SetDeferred(WorkTab tab, SessionTab saved)
    {
        if (saved.SearchDraftId is { } draftId) tab.SearchDraftId = draftId;
        tab.LocalArchiveOriginId = saved.LocalArchiveOriginId;
        tab.CustomTitle = saved.CustomTitle;
        ApplyTabColor(tab, saved.TabColor is { } hex && Color.TryParse(hex, out var color) ? color : null);
        tab.IsPinned = saved.IsPinned;
        tab.Path = saved.Path;
        tab.Format = EditorFileFormat.From(saved.Encoding, saved.LineEnding,
            saved.LineEndingMap?.Select(value => (LineEndingKind)value));
        ApplyDeferredReadMode(tab, saved);
        tab.Stamp = saved.Stamp;
        tab.JsonDisabled = saved.JsonValidationDisabled;
        tab.AutoRefresh = saved.AutoRefresh ?? true;
        tab.LastWorked = saved.LastWorkedMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.Now;
        tab.Deferred = saved;
        tab.Item.Content = DeferredContent(tab);
        SetMarkdownAvailable(tab, !tab.IsLog && saved.DraftOffset is null && saved.DraftLogMode != true
            && MarkdownFormat.IsExtension(Path.GetExtension(saved.Path)));
        UpdateTab(tab);
    }

    private static void ApplyDeferredReadMode(WorkTab tab, SessionTab saved)
    {
        tab.DiskEncoding = saved.DiskEncoding ?? saved.Encoding;
        tab.AutoDetectEncoding = SavedAutoDetectEncoding(saved);
    }

    private Control DeferredContent(WorkTab tab) => tab.CheckingSession
        ? new TextBlock { Text = Ui.Text("Проверка сохранённой вкладки…"), Margin = new Thickness(18) }
        : FocusButton(Button(Ui.Text("Загрузить вкладку"), () => Run(() => OpenDeferredTabAsync(tab))), primary: true);

    private Task ActivateDeferredAsync(WorkTab tab) =>
        ActivateDeferredCoreAsync(tab, allowDuringWorkspaceSwitch: false, focusEditor: false);

    private Task<SessionTab?> OpenDeferredTabAsync(WorkTab tab) =>
        ActivateDeferredCoreAsync(tab, allowDuringWorkspaceSwitch: false, focusEditor: true);

    private Task ActivateDeferredDuringWorkspaceSwitchAsync(WorkTab tab) =>
        ActivateDeferredCoreAsync(tab, allowDuringWorkspaceSwitch: true, focusEditor: true);

    private async Task<SessionTab?> ActivateDeferredCoreAsync(WorkTab tab, bool allowDuringWorkspaceSwitch,
        bool focusEditor, FileReadPurpose purpose = FileReadPurpose.Activate, SessionTab? reopenLog = null)
    {
        if ((_workspaceSwitchPending && !allowDuringWorkspaceSwitch)
            || tab.Closing || tab.Deferred is not { } saved || tab.Loading || tab.CheckingSession || _closed)
        {
            return null;
        }
        if (saved is { Path: { } encryptedPath, DraftRef: null } && EncryptedTabFile.HasExtension(encryptedPath))
        {
            RemoveTab(tab);
            if (_restoreFinished && _tabs.Count == 0) await ShowHomeAsync();
            await DecryptTabPathAsync(encryptedPath);
            return null;
        }

        var focus = focusEditor ? CaptureEditorFocusRequest() : null;
        var storage = SessionStorage;
        var workspaceId = _workspaceId;
        var tabs = _tabs;
        bool IsCurrentTab() => _workspaceId == workspaceId && ReferenceEquals(_tabs, tabs)
            && tabs.TryGetValue(tab.Id, out var current) && ReferenceEquals(current, tab);

        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        tab.Loading = true;
        tab.LoadCancellation = source;
        tab.Item.Content = LoadingSurface(source, Ui.Text("Восстановление вкладки…"));
        try
        {
            var token = source.Token;
            using var input = new EditorRestoreInput(tab.RecentVersion);
            var previousDeferred = saved;
            var previousTitle = tab.CustomTitle;
            if (reopenLog is not null)
            {
                // Loading already owns activation, so selecting now cannot start another read.
                // Keep the previous bookmark available if the replacement cannot be verified.
                Select(tab);
                saved = reopenLog with { Id = tab.Id };
            }
            saved = await storage.ResolveCurrentDraftAsync(saved, token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentTab()) return null;
            // A moved tab can be activated before its first destination checkpoint.
            // Keep the editor's original decoder until even a previously delivered save
            // notice has been checked against the file being opened.
            if (saved is not { Log: null, LogOffset: null, Stamp: not null }) saved = ForCurrentFile(tab, saved);
            saved = await ResolveReplacedFileAsync(saved, tab, token, input, purpose);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentTab()) return null;
            if (reopenLog is not null)
            {
                // A checkpoint can refresh the snapshot instance without changing the view.
                if (tab.Deferred is not { DraftRef: null } pending || pending.Id != tab.Id
                    || !SamePath(pending.Path, saved.Path)) return null;
                SetDeferred(tab, saved with
                {
                    TabColor = TabColorHex(tab), IsPinned = tab.IsPinned,
                    CustomTitle = ReferenceEquals(tab.CustomTitle, previousTitle) ? saved.CustomTitle : tab.CustomTitle
                });
            }
            else if (input.File is null && ReferenceEquals(tab.Deferred, previousDeferred))
            {
                tab.Deferred = saved;
            }
            if (IsLogBookmark(saved) && saved.Path is { } logPath)
            {
                RestoreSavedLog(tab, logPath, saved);
            }
            else if (saved.DraftRef is not null)
            {
                var draftPath = storage.GetDraftPath(saved);
                if (draftPath is not null && (saved.DraftLogMode == true || saved.DraftOffset.HasValue
                    || saved.DraftLogMode is null && new FileInfo(draftPath).Length > LineGeneratorThreshold))
                {
                    AttachPagedDraftEditor(tab, saved, draftPath);
                }
                else
                {
                    var draft = await storage.LoadDraftAsync(saved, token, fullEditor: saved.DraftLogMode == false) ?? "";
                    if (!IsCurrentTab()) return null;
                    if (!TryShareFileEditor(tab, saved.Encoding, draft, stamp: saved.Stamp))
                    {
                        AttachEditor(tab, draft);
                        tab.Dirty = draft.Length != 0 || tab.Path is not null;
                        tab.RestoredDirty = tab.Dirty;
                    }
                    if (tab.Stamp is null && tab.Path is { } original && File.Exists(original))
                    {
                        try
                        {
                            if (saved.LegacyStamp is { } legacy)
                            {
                                var stamp = await DocumentFiles.GetStampAsync(original, token);
                                if (!IsCurrentTab()) return null;
                                if (stamp.Length == legacy.Length && stamp.LastWriteUtc == legacy.LastWriteUtc
                                    && (legacy.CreatedUtc is null || File.GetCreationTimeUtc(original) == legacy.CreatedUtc))
                                {
                                    tab.Stamp = stamp;
                                }
                            }
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }

                        tab.DiskStatus = tab.Stamp is null
                            ? Ui.Text("Проверьте исходник и сохраните черновик через «Сохранить как».") : null;
                    }
                }
            }
            else if (saved.Path is { } path)
            {
                // Resolution may have changed even just the auto/explicit mode since SetDeferred.
                // The live view must remember the decision used to read or share the document.
                ApplyDeferredReadMode(tab, saved);
                var encoding = SavedReadEncoding(saved);
                if (encoding is null || !TrySharePendingEditor(tab, encoding.Value))
                {
                    if ((input.File?.Length ?? new FileInfo(path).Length) > DocumentFiles.MaximumDocumentBytes)
                        AttachLog(tab, path, encoding,
                            new LogTabState(encoding, WordWrap: _wordWrap, AutoRefresh: tab.AutoRefresh, EditPages: true));
                    else
                    {
                        var (loaded, prepared, evidence) = await ReadEditorFileAsync(path, encoding, token, input);
                        if (!IsCurrentTab()) return null;
                        await AttachOpenedEditorAsync(tab, loaded, encoding, token, prepared, evidence);
                    }
                }
            }
            else
            {
                AttachEditor(tab, "");
            }

            RestoreEditorView(tab, saved);

            tab.Deferred = null;
            UpdateTab(tab);
            focus?.Invoke(tab);
            if (IsCurrentTab() && !token.IsCancellationRequested) PublishRestoredEditor(tab, input);
            return saved;
        }
        catch (Exception error)
        {
            if (IsCurrentTab())
            {
                var retry = FocusButton(Button(Ui.Text("Повторить загрузку"), () => Run(() => OpenDeferredTabAsync(tab))), primary: true);
                if (saved.Path is { } missing && error is FileNotFoundException or DirectoryNotFoundException)
                {
                    tab.DiskStatus = Ui.Format($"Файл не найден. {missing}");
                    tab.Item.Content = DialogPanel(new TextBlock { Text = tab.DiskStatus, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, retry);
                }
                else tab.Item.Content = retry;
            }
            throw;
        }
        finally
        {
            tab.Loading = false;
            tab.LoadCancellation = null;
        }
    }

    private readonly record struct EditorReadCheck(SavedFileRevision? Previous, bool Observe);

    private readonly record struct EditorReadEvidence(FileStamp Stamp, SavedFileRevision? Revision,
        SavedFileRevision? Replaced = null);

    private EditorReadCheck CheckEditorHistory(string path)
    {
        var previous = EditorHistory(path) is { } recent ? LogView.DiskRevision(recent) : null;

        // The writer's entry can be absent, or confirmation may still be pending.
        // A log carrying that write can later verify it for its own view. Preserve
        // this independent reader's choice for search, not its position in that log.
        var observe = _workspace.ClosedTabs.Values.Any(history => history.Any(HasWrite))
            || AllLoadedTabs().Any(tab => tab.Deferred is { } saved ? HasWrite(saved)
                : tab.Log is { } log && (log.OriginalLogRead is not null || tab.NewerDisk?.Write is not null)
                    && SamePath(path, tab.Path));
        return new(previous, observe);

        bool HasWrite(SessionTab saved) => IsLogBookmark(saved) && SamePath(path, saved.Path)
            && (saved.OriginalLogRead is not null || UnconfirmedWrite.FromBookmark(saved) is not null);
    }

    // A rename need not notify any window. Validate the proposed decoder on
    // the handle used for the actual read, not the one used before the await.
    private sealed class EditorRestoreInput(long recentVersion = 0) : IDisposable
    {
        public FileStream? File { get; private set; }

        private string? _digest;
        public long RecentVersion { get; } = recentVersion;
        public EditorReadEvidence? Evidence { get; private set; }
        public FileStamp? Original { get; private set; }
        public FileStamp? Repair { get; private set; }

        public void CheckReturn(string path, FileStamp previous)
        {
            File ??= DocumentFiles.OpenForRead(path);
            Original = previous;
        }

        public async Task<bool> IsReplacementAsync(string path, SavedFileRevision? revision, FileStamp previous,
            bool prefixMatched, CancellationToken token)
        {
            if (!OpenCurrent()) return false;
            // Never scan the tail of a file that has grown into a paged log.
            if (File!.Length > DocumentFiles.MaximumDocumentBytes) return !prefixMatched;
            var (same, digest) = await OpenedFileText.CheckEditorInputAsync(File, previous, token);
            token.ThrowIfCancellationRequested();
            // The path can have moved during either comparison. Only the handle
            // acquired after the final await may supply the bytes to the editor.
            if (!OpenCurrent()) return false;
            _digest = digest;
            return !same;

            bool OpenCurrent()
            {
                File?.Dispose();
                File = DocumentFiles.OpenForRead(path);
                return revision is null || LogView.MatchesFile(File, revision) == true;
            }
        }

        public async Task<OpenedFileText> ReadAsync(string path, TextEncodingKind? encoding, EditorReadCheck check,
            CancellationToken token, bool useBlocks = false)
        {
            token.ThrowIfCancellationRequested();
            await using var opened = File is null ? DocumentFiles.OpenForRead(path) : null;
            var stream = File ?? opened!;
            var loaded = await OpenedFileText.ReadForPreparationAsync(stream, encoding, token, useBlocks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (_digest is not null && loaded.Stamp.Sha256 != _digest)
                throw new IOException(Ui.Text("Файл изменился во время чтения."));

            // Check the earlier extent on the handle we actually decoded. An append
            // preserves it. A mismatch must not survive until a future tab close.
            SavedFileRevision? verified = null;
            if (check.Previous is { } revision)
            {
                var matches = LogView.MatchesFile(stream, revision);
                if (matches == false) Repair = loaded.Stamp;
                if (matches == true) verified = revision;
            }
            // With a competing log the reader also needs its own observation if
            // the old proof belongs to a different file, not just when absent.
            if (verified is null && check.Observe) verified = LogView.CaptureSavedRevision(stream, loaded.Stamp);
            Evidence = new(loaded.Stamp, verified, Repair is null ? null : check.Previous);
            // A rename can invalidate the bookmark before the prefix check. Then
            // only an exact match of the entire document proves the return.
            if (Original is { } original && (_digest is not null || original.Length > 0
                && original.Length == loaded.Stamp.Length && string.Equals(original.Sha256, loaded.Stamp.Sha256,
                    StringComparison.OrdinalIgnoreCase))) Repair = loaded.Stamp;
            return loaded;
        }

        public void Dispose() => File?.Dispose();
    }

    private static SessionTab OriginalRead(SessionTab saved, LogReadPreference original) => saved with
    {
        Encoding = original.Encoding ?? saved.Encoding, DiskEncoding = original.Encoding,
        AutoDetectEncoding = original.Encoding is null, OriginalLogRead = null
    };

    private enum FileReadPurpose { Activate, Reopen, Close }

    // Closing an unloaded log can be the first check after a save. Once a
    // reader has taken over, a passive close cannot publish another bookmark.
    private static bool CanCheckLogOnClose(WorkTab tab) =>
        tab.Deferred is not null && tab.NewerDisk is not { AfterSave: false };

    // Both a live notification and an entry recovered from Recent describe a
    // particular file revision, not every future file at the same path.
    private async ValueTask<SessionTab> ResolveReplacedFileAsync(SessionTab saved, WorkTab source,
        CancellationToken token, EditorRestoreInput input, FileReadPurpose purpose)
    {
        if (saved.Path is not { } path || saved.DraftRef is not null) return saved;
        var readingLog = IsLogBookmark(saved)
            && (purpose != FileReadPurpose.Close || CanCheckLogOnClose(source));
        if (!readingLog && saved.Log?.Identity is null && saved.Stamp is null) return saved;
        var recent = source.NewerDisk?.Entry is { } notified && SamePath(path, notified.Path) ? notified
            : _workspace.PendingSaves.GetValueOrDefault(path)?.Entry
            ?? _recent.FirstOrDefault(item => SamePath(path, item.Path));
        if (saved is { Log: null, LogOffset: null, Stamp: { } previous }
            && (saved.OriginalLogRead is not null || recent is { Log: not null } or { ViewAsLog: true }
                or { LogOffset: not null } or { SavedRevision: not null }))
            return await ResolveEditorReadAsync(saved, source, path, previous, recent, input, token);

        var unconfirmed = UnconfirmedWrite.FromBookmark(saved);
        // A passive close must leave the pre-save bookmark intact for the first reader.
        if (unconfirmed is not null && purpose == FileReadPurpose.Close) return saved;
        var borrowed = saved.OriginalLogRead is not null && saved.Log?.Identity is not null;
        // Closing a hidden tab can postdate a save without ever reading the file.
        // On explicit restore check the disk bookmark used by search, even if a
        // page edit keeps the old handle alive or Recent no longer has the path.
        var verifyReopenedLog = purpose == FileReadPurpose.Reopen && readingLog;
        if (!borrowed && !verifyReopenedLog && unconfirmed is null
            && (recent is null || recent.LastWorkedMs < (saved.ClosedAtMs ?? saved.LastWorkedMs))) return saved;
        // Even when the decoders agree, a previous writer can still overwrite
        // the new log's position and proof on close or on a delayed retry.
        if (!readingLog && (recent is null || RecentReadEncoding(recent) == ClosedReadEncoding(saved))) return saved;
        using var file = DocumentFiles.OpenForRead(path);
        var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        var modifiedLater = recent is null || recent.LastWorkedMs < new DateTimeOffset(modified).ToUnixTimeMilliseconds();
        if (readingLog || saved.Log?.Identity is not null)
        {
            var (action, observation) = LogView.ResolveBookmark(file, SavedLogState(saved), recent, modifiedLater, readingLog);
            if (action == LogView.BookmarkAction.UseRecent && recent is not null)
            {
                // Recent proves which file the other view read, not how it was
                // written. Use its proof without publishing over its choice.
                saved = WithDiskEncoding(saved, recent);
                if (unconfirmed is null) return saved;
                observation = saved.Log;
                action = LogView.BookmarkAction.VerifyOnly;
            }
            if (observation is null) return saved;

            // An incomplete bookmark cannot prove a replacement. A successful
            // write can still prove its own bytes, never by its timestamp alone.
            var target = RestoreTarget(source);
            TextEncodingKind? confirmed = action != LogView.BookmarkAction.PublishCurrent && unconfirmed is not null
                && await ConfirmsWriteAsync(file, path, unconfirmed.Stamp, observation, source, token)
                ? unconfirmed.Encoding : null;
            // Do not publish a superseded restore over a newer reader either.
            if (target != RestoreTarget(source)) return saved;
            if (confirmed is { } writtenEncoding)
            {
                observation = observation with { Encoding = writtenEncoding };
                saved = saved with
                {
                    OriginalLogRead = saved.OriginalLogRead ?? new(ClosedReadEncoding(saved)),
                    Encoding = writtenEncoding, AutoDetectEncoding = false
                };
            }
            else if (action == LogView.BookmarkAction.VerifyOnly) return saved;
            else if (action == LogView.BookmarkAction.Replaced && saved.OriginalLogRead is { } original)
            {
                observation = observation with { Encoding = original.Encoding };
                saved = OriginalRead(saved, original);
            }

            saved = saved with
            {
                Log = observation, LogOffset = observation.Offset, Stamp = null, DiskEncoding = observation.Encoding
            };
            if (action == LogView.BookmarkAction.VerifyOnly) return saved;
            // A passive close can disprove a recorded revision, not a reader's
            // choice without one. Live notices do not survive a restart.
            if (purpose == FileReadPurpose.Close && (recent is null || LogView.DiskRevision(recent) is null))
                return saved;

            // Supersede both the pending retry and the old writer before either
            // can publish its decoder again. Do not resurrect a forgotten path.
            if (_workspace.PendingSaves.ContainsKey(path) || _recent.Any(item => SamePath(path, item.Path)))
            {
                // An edited page or ordinary editor may still own the old bytes.
                var entry = CaptureRecent(source, path, saved) with { Encoding = observation.Encoding, ViewAsLog = true };
                QueueReadRevision(source, entry);
                if (source.Loading) RefreshHistoryMenus();
            }
            return saved;
        }
        var replaced = !modifiedLater && saved.Stamp is { } stamp && (stamp.Length != file.Length || stamp.LastWriteUtc != modified);
        return replaced && recent is not null ? WithDiskEncoding(saved, recent) : saved;
    }

    // The helper could not return a handle. Only compare the editor-sized written
    // extent; a log can have grown arbitrarily since then. A newer operation wins.
    private async Task<bool> ConfirmsWriteAsync(FileStream file, string path, FileStamp stamp,
        LogTabState observation, WorkTab source, CancellationToken token)
    {
        if (stamp.Length <= 0 || observation.Size < stamp.Length
            || observation.Identity is not { } id || observation.Fingerprint is not { } proof) return false;
        var version = source.RecentVersion;
        var revision = new SavedFileRevision(id, observation.Size, proof.Digest);
        var change = LogIndexVersion.ChangeTime(file.SafeFileHandle);
        var matches = await OpenedFileText.MatchesPrefixAsync(file, stamp, token);
        token.ThrowIfCancellationRequested();
        using var current = DocumentFiles.OpenForRead(path);
        CheckCurrent(current);
        var now = LogIndexVersion.ChangeTime(current.SafeFileHandle);
        if (change is null || change != now)
        {
            // Recheck the range, not just its edges: an append can coexist with
            // a rewrite in the middle under the same ID and last-write time.
            matches = await OpenedFileText.MatchesPrefixAsync(current, stamp, token);
            token.ThrowIfCancellationRequested();
            using var latest = DocumentFiles.OpenForRead(path);
            CheckCurrent(latest);
            if (now != LogIndexVersion.ChangeTime(latest.SafeFileHandle))
                throw new IOException(Ui.Text("Файл изменился во время чтения."));
        }
        return matches == true;

        void CheckCurrent(FileStream next)
        {
            if (version != source.RecentVersion || source.Closing || !IsOpenTab(source) || !SamePath(path, source.Path)
                || LogView.MatchesFile(next, revision) != true) throw new IOException(Ui.Text("Файл изменился во время чтения."));
        }
    }

    // A prior save can outlive its entry in Recent. That decoder is a fallback
    // for the replacement, not a new choice for the editor's original bytes.
    private async ValueTask<SessionTab> ResolveEditorReadAsync(SessionTab saved, WorkTab source, string path,
        FileStamp previous, RecentFileEntry? recent, EditorRestoreInput input, CancellationToken token)
    {
        var own = saved.OriginalLogRead is { } choice ? OriginalRead(saved, choice) : saved;
        var observed = recent is null ? null : LogView.DiskRevision(recent);
        if (observed is null && saved.OriginalLogRead is null
            || observed is not null && RecentReadEncoding(recent!) == ClosedReadEncoding(own)) return own;
        using var stream = DocumentFiles.OpenForRead(path);
        var notice = source.NewerDisk;
        if (observed is not null && LogView.MatchesFile(stream, observed) != true) return Original();
        var unchanged = await OpenedFileText.MatchesPrefixAsync(stream, previous, token);
        token.ThrowIfCancellationRequested();
        if (unchanged is null) return own;
        // A save can supersede either answer. Identity and edge samples alone cannot
        // extend a prefix comparison across an in-place rewrite on the same handle.
        if (!ReferenceEquals(notice, source.NewerDisk))
        {
            notice = source.NewerDisk;
            if (notice is not { AfterSave: true, Entry: var latest } || !SamePath(path, latest.Path)
                || LogView.DiskRevision(latest) is not { } revision) return own;
            observed = revision;
            recent = latest;
            unchanged = false;
        }
        var replaced = await input.IsReplacementAsync(path, observed, previous, unchanged.Value, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(notice, source.NewerDisk))
            throw new IOException(Ui.Text("Файл изменился во время чтения."));
        return !replaced ? Original() : observed is null ? saved : WithDiskEncoding(own, recent!);

        SessionTab Original()
        {
            // Only undo a borrowed save decoder. Two independent readers may
            // legitimately prefer different decoders for exactly the same bytes.
            if (observed is not null && notice is not { AfterSave: false }
                && (saved.OriginalLogRead is not null || notice is { AfterSave: true }))
                input.CheckReturn(path, previous);
            return own;
        }
    }

    private void RestoreSavedLog(WorkTab tab, string path, SessionTab saved)
    {
        var state = SavedLogState(saved);
        tab.AutoDetectEncoding = SavedAutoDetectEncoding(saved);
        AttachLog(tab, path, state.Encoding, state, originalLogRead: saved.OriginalLogRead);
    }

    private LogTabState SavedLogState(SessionTab saved)
    {
        var encoding = SavedLogReadEncoding(saved);
        if (saved.Log is not { } state) return new LogTabState(encoding, saved.LogOffset ?? 0, WordWrap: _wordWrap);
        return state.Encoding == encoding ? state : state with { Encoding = encoding };
    }

    private static TextEncodingKind? SavedLogReadEncoding(SessionTab saved)
    {
        if (SavedAutoDetectEncoding(saved)) return null;
        if (saved.Log is not { } log) return saved.Encoding;
        // After an unread close Log can still show the original choice. The
        // borrowed decoder belongs to the revision checked by ResolveBookmark,
        // not to a later, unconfirmed write in DiskEncoding.
        return saved.OriginalLogRead is { } choice && log.Encoding == choice.Encoding
            ? saved.Encoding : log.Encoding;
    }

    private static TextEncodingKind? ClosedReadEncoding(SessionTab saved) =>
        IsLogBookmark(saved) ? SavedLogReadEncoding(saved) : SavedReadEncoding(saved);

    private static bool SavedAutoDetectEncoding(SessionTab saved) =>
        saved.AutoDetectEncoding ?? (saved.Log?.Encoding is null && saved.Encoding != TextEncodingKind.Windows1251);

    private static TextEncodingKind? SavedReadEncoding(SessionTab saved) =>
        SavedAutoDetectEncoding(saved) ? null : saved.DiskEncoding ?? saved.Encoding;

    private static void RestoreEditorView(WorkTab tab, SessionTab saved)
    {
        if (tab.Editor is not { } editor)
        {
            return;
        }

        var size = editor.Document.TextLength;
        var start = Math.Clamp(saved.SelectionStart, 0, size);
        var length = Math.Clamp(saved.SelectionLength, 0, size - start);
        if (saved.SelectionUsesUtf8)
        {
            var text = editor.Text;
            start = Utf8IndexToUtf16(text, saved.SelectionStart);
            var end = Utf8IndexToUtf16(text, (long)saved.SelectionStart + saved.SelectionLength);
            length = Math.Max(0, end - start);
        }

        editor.Select(start, length);
        editor.CaretOffset = saved.Reversed ? start : start + length;
        Dispatcher.UIThread.Post(() =>
        {
            if (editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
            {
                scroll.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(saved.ScrollX, saved.ScrollY));
            }
        }, DispatcherPriority.Loaded);
    }

    private const long LineGeneratorThreshold = 8L * 1024 * 1024;

    internal static int Utf8IndexToUtf16(string text, long byteOffset)
    {
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (byteOffset < rune.Utf8SequenceLength)
            {
                break;
            }

            byteOffset -= rune.Utf8SequenceLength;
            index += rune.Utf16SequenceLength;
        }

        return index;
    }

    private void AttachPagedDraftEditor(WorkTab tab, SessionTab saved, string draftPath, bool focus = false,
        LogView.SavedPage? savedPage = null)
    {
        var name = saved.Path is { } path ? Path.GetFileName(path) : saved.UntitledName;
        var state = new LogTabState(TextEncodingKind.Utf8, saved.DraftOffset ?? 0, WordWrap: _wordWrap,
            EditPages: saved.DraftLogMode != true);
        var lineCount = saved.DraftOffset.HasValue ? saved.LineCount : null;
        AttachLog(tab, draftPath, TextEncodingKind.Utf8, state,
            name is null ? Ui.Text("Черновик") : DisplayUntitledName(name), lineCount, savedPage: savedPage);
        tab.Recovery = saved;
        UpdateTab(tab);
        var editor = tab.Log!;
        if (focus) FocusPagedEditorAfterLoad(tab, editor);
        editor.CommitDraftPage = async (temporary, hash, page, focusEditor, token) =>
        {
            await _workspace.SaveGate.WaitAsync(token);
            try
            {
                if (_workspace.UnavailableSessions.Contains(WorkspaceCacheKey))
                    throw new IOException(Ui.Text("Сеанс недоступен. Сохраните правки в отдельный файл."));
                var current = tab.Recovery ?? throw new IOException(Ui.Text("Черновик недоступен."));
                var edited = SessionStorage.AdoptEditedDraft(current, temporary, hash) with { DraftOffset = page.Offset, LineCount = null };
                tab.ExternalDraftSource = null;
                AttachPagedDraftEditor(tab, edited, SessionStorage.GetDraftPath(edited)!, focusEditor, page);
            }
            finally { _workspace.SaveGate.Release(); }
            await GuardAsync(async () =>
            {
                if (tab.Log is { } reloaded) await reloaded.InitialPageLoad;
                await SaveSessionAsync();
                if (ReferenceEquals(tab, ActiveTab)) SetStatus(Ui.Text("Страница черновика сохранена."));
            });
        };
    }

    private void FocusPagedEditorAfterLoad(WorkTab tab, LogView editor) => Run(async () =>
    {
        await editor.InitialPageLoad;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ReferenceEquals(tab.Log, editor) && ReferenceEquals(tab, ActiveTab)) editor.FocusPageEditor();
        }, DispatcherPriority.Loaded);
    });

    private async Task SaveCurrentDraftCopyAsync(WorkTab tab)
    {
        if (tab.Log?.HasPendingEdit == true) throw new IOException(Ui.Text("Сохраните страницу перед созданием копии."));
        if (tab.Recovery is not { } recovery) return;
        var current = await SessionStorage.ResolveCurrentDraftAsync(recovery, _lifetime.Token);
        if (ReferenceEquals(tab.Recovery, recovery)) tab.Recovery = current;
        if (SessionStorage.GetDraftPath(current) is { } path) await SaveDraftCopyAsync(path);
    }

    private async Task<SessionTab?> RememberClosedAsync(
        WorkTab tab,
        bool preserveUnsavedText = false,
        bool deferHistoryLimit = false)
    {
        if (tab.IsTransient) return null;
        SessionTab? saved;
        await _workspace.SaveGate.WaitAsync(_lifetime.Token);
        try
        {
            saved = await CaptureClosedTabAsync(tab, SessionStorage, preserveUnsavedText);
            _closedTabs.RemoveAll(item => item.Id == tab.Id);
            if (saved is not null) _closedTabs.Insert(0, saved);
            if (!deferHistoryLimit && !PreserveEmptyHistory(SessionStorage)) StorageService.TrimClosedBookmarks(_closedTabs);
        }
        finally { _workspace.SaveGate.Release(); }

        RefreshHistoryMenus();
        return saved;
    }

    // Called with SaveGate held, using the store of the view being closed rather than the visible workspace.
    private async Task<SessionTab?> CaptureClosedTabAsync(WorkTab tab, StorageService storage, bool preserveUnsavedText)
    {
        var saved = CaptureTab(tab);
        // Closing an unselected tab can be its first use since a peer saved.
        // Compare the old timestamp before recording this close, not afterwards.
        if ((tab.Deferred is not null || tab.NewerDisk is not null && saved.Log?.Identity is not null)
            && !tab.Dirty && tab.Recovery is null && tab.Log?.HasPendingEdit != true)
        {
            using var input = new EditorRestoreInput();
            try
            {
                var resolved = await ResolveReplacedFileAsync(saved, tab, _lifetime.Token, input, FileReadPurpose.Close);
                // A passive close has not decoded the file. Keep the save notice for the first real read.
                if (input.Original is null) saved = resolved;
            }
            catch (Exception error) when (IsUserError(error))
            {
                // Leave this snapshot undated and out of Recent. A later reopen
                // can retry against the saved revision once the file is readable.
                // No page was read. Keep the view's preference in Log and
                // the temporary decoder with the save receipt for the retry.
                if (tab.Deferred is not null && saved is { Stamp: null, OriginalLogRead: { } choice, Log: { } paused })
                    saved = saved with { Log = paused with { Encoding = choice.Encoding } };
                return saved with { ClosedAtMs = null };
            }
        }
        saved = saved with { ClosedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        var isEmptyUntitled = tab.Path is null && (tab.Editor is { } liveEditor
            ? liveEditor.Document.TextLength == 0
            : IsKnownEmptyUntitledDraft(saved, storage));
        if (_workspace.UnavailableSessions.Contains(StorageCacheKey(storage))
            && (saved.DraftRef is not null || !isEmptyUntitled && tab.Path is null || preserveUnsavedText && tab.Dirty))
            throw new IOException(Ui.Text("Сеанс недоступен. Сохраните черновик в отдельный файл перед закрытием вкладки."));
        if (isEmptyUntitled) return null;
        if (tab.Editor is not { } editor || tab.Path is not null && !(preserveUnsavedText && tab.Dirty)) return saved;
        if (FindSavedLiveDraft(tab, storage) is { } existingDraft)
            return saved with { DraftRef = existingDraft.DraftRef, DraftSha256 = existingDraft.DraftSha256 };
        return await storage.SaveClosedDraftAsync(saved, editor.Document.CreateSnapshot().CreateReader, _lifetime.Token);
    }

    private Task RestoreLastClosedAsync() => _closedTabs.Count > 0 ? RestoreClosedAsync(_closedTabs[0]) : Task.CompletedTask;

    private Task RestoreClosedAsync(SessionTab saved) => RestoreClosedCoreAsync(saved, allowDuringWorkspaceSwitch: false);

    private Task RestoreClosedWhileHoldingWorkspaceSwitchGateAsync(SessionTab saved) =>
        RestoreClosedCoreAsync(saved, allowDuringWorkspaceSwitch: true);

    private async Task RestoreClosedCoreAsync(SessionTab saved, bool allowDuringWorkspaceSwitch)
    {
        if ((_workspaceSwitchPending && !allowDuringWorkspaceSwitch)
            || _workspace.Windows.Any(window => window._archivedClosingStores.Contains(SessionStorage))
            || _closedTabs.Find(tab => SameHistoryEntry(tab, saved)) is not { } current
            || !_workspace.ClosedTabOperations.Add(saved.Id))
        {
            return;
        }

        // An open menu may still hold the bookmark from before a peer saved.
        saved = current;
        _closedTabRestoreOperations++;
        try
        {
            if (saved is { Path: { } encryptedPath, DraftRef: null } && EncryptedTabFile.HasExtension(encryptedPath))
            {
                RemoveClosedEntry(saved);
                await DecryptTabPathAsync(encryptedPath);
            }
            else await RestoreClosedCoreAsync(saved);
        }
        finally
        {
            _closedTabRestoreOperations--;
            _workspace.ClosedTabOperations.Remove(saved.Id);
        }
    }

    // A reload can keep both the text revision and the history generation.
    // Bind a pending restore to the actual view, including a mode change in progress.
    private static (Control? Editor, LogView? Log, bool Deferred, bool Loading) RestoreTarget(WorkTab tab) =>
        (tab.Editor, tab.Log, tab.Deferred is not null, tab.Loading);

    private static bool HasUnsavedEdits(WorkTab tab) => tab.Dirty || tab.Log?.HasPendingEdit == true;

    private async Task RestoreClosedCoreAsync(SessionTab saved)
    {
        var focusEditor = CaptureEditorFocusRequest();
        if (saved is { Path: { } path, DraftRef: null })
        {
            var isLog = IsLogBookmark(saved);
            var opensAsLog = isLog && saved.Log?.EditPages != true;
            var existing = _tabs.Values.FirstOrDefault(tab =>
                tab.OpensAsLog == opensAsLog && tab.Recovery is null && SamePath(tab.Path, path));
            if (existing is not null)
            {
                if (existing.Loading && existing.Deferred is null)
                {
                    Select(existing);
                    return;
                }

                var recentVersion = existing.RecentVersion;
                // Selection belongs to the command, not to the result of a file check.
                var live = existing.Deferred is null;
                if (live) Select(existing);
                SessionTab? disk = null;
                if (!existing.Loading && !HasUnsavedEdits(existing) && existing.Deferred?.DraftRef is null)
                {
                    var target = RestoreTarget(existing);
                    var revision = existing.Revision;
                    var navigationVersion = existing.EditorNavigationVersion;
                    var originalTitle = existing.CustomTitle;
                    // A deferred view resolves its encoding as part of its own activation.
                    using var input = new EditorRestoreInput(recentVersion);
                    if (live)
                        saved = await ResolveReplacedFileAsync(saved, existing, _lifetime.Token, input, FileReadPurpose.Reopen);
                    if (!IsOpenTab(existing) || existing.Closing || HasUnsavedEdits(existing)
                        || existing.Revision != revision || target != RestoreTarget(existing)
                        || !SamePath(path, existing.Path)) return;
                    if (existing.Deferred is not null && isLog)
                    {
                        disk = await ActivateDeferredCoreAsync(existing, allowDuringWorkspaceSwitch: false,
                            focusEditor: false, purpose: FileReadPurpose.Reopen, reopenLog: saved);
                        if (disk is null) return;
                    }
                    else if (existing.Deferred is not null)
                    {
                        SetDeferred(existing, saved with { Id = existing.Id, TabColor = TabColorHex(existing), IsPinned = existing.IsPinned });
                    }
                    else if (isLog)
                    {
                        RestoreSavedLog(existing, path, saved);
                    }
                    else if (existing.Editor is not null
                        && !await RestoreClosedEditorAsync(existing, path, saved, input, navigationVersion))
                    {
                        return;
                    }
                    if (saved.CustomTitle is { } title && ReferenceEquals(existing.CustomTitle, originalTitle))
                    {
                        existing.CustomTitle = title;
                        UpdateTab(existing);
                    }
                }

                if (!IsOpenTab(existing) || existing.Closing) return;
                // Only an ordinary deferred activation (including a moved draft) still needs selection.
                if (!live && disk is null) Select(existing);
                await existing.WaitForLoadAsync();
                if (existing.Log is { } log)
                {
                    await log.InitialPageLoad;
                    if (!ReferenceEquals(existing.Log, log) || log.CurrentOffset is null) return;
                }
                if (!IsOpenTab(existing) || existing.Closing || existing.Deferred is not null
                    || !SamePath(existing.Path, path)) return;
                focusEditor(existing);
                // Preserving an edit prevents reattaching the view, not checking
                // which bytes Home will search. Keep the closed key until success.
                RecentFileEntry? diskOnly = null;
                if (recentVersion == existing.RecentVersion && HasUnsavedEdits(existing)
                    && (isLog || saved is { OriginalLogRead: not null, Stamp: not null }))
                {
                    var target = RestoreTarget(existing);
                    using var input = new EditorRestoreInput(recentVersion);
                    disk = await ResolveReplacedFileAsync(saved, existing, _lifetime.Token, input, FileReadPurpose.Reopen);
                    if (!IsOpenTab(existing) || existing.Closing || target != RestoreTarget(existing)
                        || !SamePath(path, existing.Path)) return;
                    if (!isLog && input.File is not null && recentVersion == existing.RecentVersion)
                    {
                        // No view adopted this reading, even if the user pressed Undo while
                        // we checked the prefix. Never copy a live edit's position or proof.
                        diskOnly = new RecentFileEntry(path, SavedReadEncoding(disk));
                        if (input.Original is not null && EditorHistory(path) is not null)
                            QueueReadRevision(null, diskOnly);
                    }
                }
                RemoveClosedEntry(saved, recentVersion == existing.RecentVersion ? existing : null, disk, diskOnly);
                await RememberReopenedFileAsync(existing);
                return;
            }
        }

        if (_tabs.TryGetValue(saved.Id, out var sameTab))
        {
            Select(sameTab);
            focusEditor(sameTab);
            return;
        }

        var collectAtStart = Settings.CollectStatistics;
        var tab = AddTab(saved.Id);
        SetDeferred(tab, saved);
        try
        {
            var recentVersion = tab.RecentVersion;
            var opened = await ActivateDeferredCoreAsync(tab, allowDuringWorkspaceSwitch: false,
                focusEditor: true, purpose: FileReadPurpose.Reopen);
            RemoveClosedEntry(saved, recentVersion == tab.RecentVersion ? tab : null, opened);
        }
        catch
        {
            RemoveTab(tab);
            throw;
        }
        if (collectAtStart && saved.DraftRef is null && saved.Path is not null && tab.Deferred is null)
            Run(() => CountOpenedFileAsync(tab));
        await RememberReopenedFileAsync(tab);
    }

    private async Task RememberReopenedFileAsync(WorkTab tab)
    {
        if (await RetryRecentAsync(tab) is { } warning && !_closed) SetStatus(warning);
    }

    private async Task<bool> RestoreClosedEditorAsync(WorkTab tab, string path, SessionTab saved,
        EditorRestoreInput input, long navigationVersion)
    {
        var encoding = SavedReadEncoding(saved);
        // The decoder can agree with a live editor whose bytes are obsolete. Use the same
        // path verification and shared-document guards as an explicit reload.
        var read = input.ReadAsync(path, encoding, CheckEditorHistory(path), _lifetime.Token, useBlocks: true);
        if (!await ApplyEditorReadAsync(tab, tab.Editor!, read, encoding is null, (saved, navigationVersion))) return false;
        tab.EditorEvidence = input.Evidence;
        tab.JsonDisabled = saved.JsonValidationDisabled;
        ScheduleJsonValidation(tab);
        PublishRestoredEditor(tab, input);
        return true;
    }

    private void PublishRestoredEditor(WorkTab tab, EditorRestoreInput input)
    {
        if (input.RecentVersion != tab.RecentVersion || input.Repair is null || tab.Stamp != input.Repair
            || tab.Closing || tab.Path is not { } path || !IsOpenTab(tab)
            || !_workspace.PendingSaves.ContainsKey(path) && !_recent.Any(entry => SamePath(path, entry.Path))) return;
        var entry = CaptureRecent(tab, path);
        if (!HasDiskReading(tab, entry)) return;
        QueueReadRevision(tab, entry);
        RefreshHistoryMenus();
    }

    private void RemoveClosedEntry(SessionTab closed, WorkTab? reopened = null, SessionTab? opened = null,
        RecentFileEntry? diskOnly = null)
    {
        // Remove the original history item, but use the decoder resolved for this read.
        // Rotation can end a borrowed encoding even when Recent no longer has the path.
        var saved = opened ?? closed;
        // Publish the replacement before refreshing other windows' open Home pages.
        if (reopened is { Deferred: null } && saved.Path is { } path && IsOpenTab(reopened)
            && SamePath(path, reopened.Path) && !_workspace.PendingSaves.ContainsKey(path)
            && !_recent.Any(entry => SamePath(entry.Path, path)))
        {
            // A live edit can use a different decoder from the disk hit. Never pair
            // its offsets with another encoding or index the recovery preview.
            var encoding = ClosedReadEncoding(saved);
            var entry = diskOnly ?? (reopened.Recovery is null
                ? CaptureRecent(reopened, path) : new RecentFileEntry(path, encoding));
            // Select can start the deferred read itself. In that case the caller still
            // has the old snapshot, but the live editor has the accepted decoder.
            var decoded = reopened.Editor is not null && HasDiskReading(reopened, entry);
            if ((!decoded && RecentReadEncoding(entry) != encoding) || (saved.Log is not null && HasUnsavedEdits(reopened)))
            {
                var bookmark = saved.Log is { } log ? log with { Encoding = encoding } : null;
                entry = new RecentFileEntry(path, encoding, ViewAsLog: bookmark is not null || saved.LogOffset is not null,
                    LogOffset: bookmark?.Offset ?? saved.LogOffset, Log: bookmark);
            }
            // The first successful restore can be the only observer of a rotation.
            // Its local retry must protect that observation just like a shared one.
            if (diskOnly is not null || HasDiskReading(reopened, entry))
                CancelRecentRetries(path, diskOnly is null ? reopened : null, new DiskNotice(entry));
            reopened.PendingRecent = new PendingRecentWrite(entry);
        }
        _closedTabs.RemoveAll(item => SameHistoryEntry(item, closed));
        RefreshHistoryMenus();
    }

    private Task<string?> RecordRecentAsync(WorkTab tab, bool afterSave = false, SessionTab? closed = null,
        SavedFileRevision? savedRevision = null)
    {
        if (tab.Path is not { } path || tab.Recovery is not null)
        {
            return Task.FromResult<string?>(null);
        }

        if (!afterSave)
        {
            if (closed is null && tab.Log is { } opened)
            {
                var previous = _workspace.PendingSaves.GetValueOrDefault(path)?.Entry
                    ?? _recent.FirstOrDefault(item => SamePath(path, item.Path));
                if (previous is not null && LogView.DiskRevision(previous) is { } revision && opened.ReplacesRevision(revision))
                    return RetryRecentWriteAsync(QueueReadRevision(tab, CaptureRecent(tab, path)), null);
            }
            if (_workspace.PendingSaves.TryGetValue(path, out var saved))
            {
                // The live reader may have navigated since the verified first
                // read. Refresh its view, but never borrow an older tab's offsets.
                if (tab.NewerDisk is null && tab.Log is not null && closed is { ClosedAtMs: not null, Log: { } latest }
                    && saved.Entry.Log is { } queued && LogView.SameBookmarkRevision(latest, queued))
                    _workspace.PendingSaves[path] = saved = new PendingRecentWrite(CaptureRecent(tab, path, closed));
                return RetryRecentWriteAsync(saved, null);
            }
            if (tab.NewerDisk?.Entry is { } disk && SamePath(path, disk.Path)
                && (closed is null || !CanCheckLogOnClose(tab) || tab.Deferred?.Log?.Identity is null))
                return Task.FromResult<string?>(null);
            if (closed is not null && (closed.ClosedAtMs is null || UnconfirmedWrite.FromBookmark(closed) is not null))
                return Task.FromResult<string?>(null);
            if (closed is not null && tab.Deferred is not null
                && _recent.FirstOrDefault(item => SamePath(path, item.Path)) is { } recorded
                && !CanRecordDeferredClose(closed, recorded)) return Task.FromResult<string?>(null);
            var reading = CaptureRecent(tab, path, closed);
            // A new reader owns the search entry even if there was no previous
            // bookmark to compare. Closing an older view isn't a fresh read.
            if (closed is null && HasDiskReading(tab, reading)
                && AllLoadedTabs().Any(peer => !ReferenceEquals(peer, tab) && SamePath(path, peer.Path)))
                return RetryRecentWriteAsync(QueueReadRevision(tab, reading), null);
            return WriteRecentAsync(reading);
        }

        // A saved file outlives its tab. Replace the old decoder and bookmark
        // in every window before queuing the write, even if the tab closes next.
        tab.NewerDisk = null;
        var entry = CaptureRecent(tab, path);
        if (entry.Log is null) entry = entry with { SavedRevision = savedRevision };
        return RetryRecentWriteAsync(QueueDiskRevision(tab, entry), null);
    }

    // A disk-only log observation can coexist with a page edit. An editor
    // must actually have decoded its snapshot, not just joined a dirty buffer.
    private static bool HasDiskReading(WorkTab tab, RecentFileEntry entry) => entry.Log is not null
        ? LogView.DiskRevision(entry) is not null
        : !entry.ViewAsLog && entry.LogOffset is null && tab is { Editor: not null, Dirty: false, Recovery: null }
            && tab.DecodedSnapshot is { } read && read.Stamp == tab.Stamp && read.Encoding == RecentReadEncoding(entry);

    // Closing a snapshot is not a new read. Its own choice stays in Closed.
    // Use the last interaction (not the close time) only to order positions.
    private static bool CanRecordDeferredClose(SessionTab closed, RecentFileEntry recorded)
    {
        if (ClosedReadEncoding(closed) != RecentReadEncoding(recorded)) return false;
        var newer = closed.LastWorkedMs > recorded.LastWorkedMs;
        if (LogView.DiskRevision(recorded) is not { } revision)
            return newer && IsLogBookmark(closed) == recorded.ViewAsLog;
        if (closed.Log is not { } log) return newer && closed.LogOffset is null;
        // A log that borrowed the writer's saved revision can supply the missing
        // bookmark. An editor may itself have inherited valid proof from a log.
        return (newer || recorded.SavedRevision is not null && closed.OriginalLogRead is not null)
            && LogView.MatchesRevision(log, revision);
    }

    // Stamp and DiskEncoding belong to the successful ordinary save. They are
    // not proof of the current file ID or a new choice for the log's reader.
    private sealed record UnconfirmedWrite(FileStamp Stamp, TextEncodingKind Encoding)
    {
        public SessionTab? Remember(SessionTab saved) =>
            saved.DraftRef is null && IsLogBookmark(saved) ? saved with { Stamp = Stamp, DiskEncoding = Encoding } : null;

        public static UnconfirmedWrite? FromBookmark(SessionTab saved) =>
            IsLogBookmark(saved) && saved is { Stamp: { } stamp, DiskEncoding: { } encoding, DraftRef: null }
                ? new(stamp, encoding) : null;
    }

    private PendingRecentWrite QueueDiskRevision(WorkTab tab, RecentFileEntry entry)
    {
        var path = entry.Path;
        var write = entry is { Log: null, SavedRevision: null } && tab.EditorEvidence is { Revision: null } editor
            && editor.Stamp == tab.Stamp && tab.DiskEncoding is { } format
            ? new UnconfirmedWrite(editor.Stamp, format) : null;
        var saved = new DiskWrite(entry, write);
        foreach (var history in _workspace.ClosedTabs.Values)
        {
            for (var i = 0; i < history.Count; i++)
            {
                var bookmark = history[i];
                if (!SamePath(bookmark.Path, path)) continue;
                var updated = AfterDiskSave(bookmark, saved);
                if (!ReferenceEquals(updated, bookmark)) history[i] = updated;
            }
        }
        return QueueRecentRevision(tab, new DiskNotice(saved));
    }

    // A verified read can retire a stale writer and correct search, but only
    // saving the file authorizes changing another view's decoder or position.
    private sealed record DiskWrite(RecentFileEntry Entry, UnconfirmedWrite? Unconfirmed);

    private sealed record DiskNotice(RecentFileEntry Entry)
    {
        public bool AfterSave { get; }
        public DiskWrite? Write { get; private init; }

        public DiskNotice(DiskWrite write) : this(write.Entry)
        {
            AfterSave = true;
            Write = write;
        }

        // The latest reader owns search. A mounted log still displays its old
        // handle, so its next checkpoint needs the last write, not that reader.
        public DiskNotice ForPeer(WorkTab peer) =>
            !AfterSave && peer.Log is not null && peer.NewerDisk?.Write is { } write
                ? this with { Write = write } : this;
    }

    private PendingRecentWrite QueueReadRevision(WorkTab? source, RecentFileEntry entry)
        => QueueRecentRevision(source, new DiskNotice(entry));

    private PendingRecentWrite QueueRecentRevision(WorkTab? source, DiskNotice notice)
    {
        var entry = notice.Entry;
        CancelRecentRetries(entry.Path, source, notice);
        var pending = new PendingRecentWrite(entry);
        _workspace.PendingSaves[entry.Path] = pending;
        return pending;
    }

    private RecentFileEntry CaptureRecent(WorkTab tab, string path, SessionTab? closed = null)
    {
        // A tab can be closed before its editor has been loaded.
        var view = closed ?? CaptureTab(tab, includeEndings: false);
        var encoding = closed is not null && tab.Deferred is not null ? ClosedReadEncoding(view) : tab.ReadEncoding;
        var previous = _recent.FirstOrDefault(item => SamePath(path, item.Path));
        // The revision describes bytes, not a decoder. Retain the reader's own
        // choice and position. A passive close cannot invent or reassign proof.
        SavedFileRevision? proof = null;
        if (!tab.IsLog && view is { Log: null, LogOffset: null })
        {
            var recorded = previous is null ? null : LogView.DiskRevision(previous);
            if (tab.Deferred is not null && closed is not null)
            {
                if (previous is not null && RecentReadEncoding(previous) == encoding) proof = recorded;
            }
            else if (tab.EditorEvidence is { Revision: { } verified } read && read.Stamp == tab.Stamp
                && (recorded is null || LogView.SameRevision(verified, recorded)
                    || read.Replaced is { } old && LogView.SameRevision(old, recorded))) proof = verified;
        }
        return new RecentFileEntry(path, encoding, tab.IsLog, view.SelectionStart,
            view.SelectionLength, view.LogOffset, view.LineCount,
            Reversed: view.Reversed, ScrollX: view.ScrollX, ScrollY: view.ScrollY,
            JsonValidationDisabled: view.JsonValidationDisabled, Log: view.Log,
            SelectionUsesUtf8: view.SelectionUsesUtf8)
        {
            SavedRevision = proof
        };
    }

    private sealed class PendingRecentWrite(RecentFileEntry entry)
    {
        public RecentFileEntry Entry { get; } = entry;
        public Task<string?>? InFlight { get; set; }
        public bool Committed { get; set; }
    }

    private void CancelRecentRetries(string path, WorkTab? source = null, DiskNotice? notice = null)
    {
        _workspace.PendingSaves.Remove(path);
        foreach (var tab in AllLoadedTabs())
        {
            if (tab.PendingRecent is { } pending && SamePath(pending.Entry.Path, path))
                tab.PendingRecent = null;
            if (!SamePath(tab.Path, path)) continue;
            tab.RecentVersion++;
            if (notice is null) continue;
            // Disk-only observations have no owner. No previous view, including
            // one whose edit was discarded during the read, can publish over them.
            var sharesRevision = source is not null && (notice.AfterSave || !HasUnsavedEdits(source))
                && (ReferenceEquals(tab, source) || source.Editor is { } editor
                    && ReferenceEquals(editor.Document, tab.Editor?.Document));
            tab.NewerDisk = sharesRevision ? null : notice.ForPeer(tab);
            // A later reader can replace the notification before the first load
            // or checkpoint. Carry the save on the dormant log itself, as in Closed.
            if (!sharesRevision && notice.AfterSave && tab.Deferred is { } deferred && IsLogBookmark(deferred))
            {
                var updated = ForCurrentFile(tab, deferred);
                if (!ReferenceEquals(updated, deferred)) tab.Deferred = updated;
            }
        }
    }

    private async Task<string?> WriteRecentAsync(RecentFileEntry entry, PendingRecentWrite? pending = null)
    {
        try
        {
            await _storage.AddRecentAsync(entry, _lifetime.Token);
            if (pending is not null) pending.Committed = true;
            _recent = await _storage.GetRecentFilesAsync(_lifetime.Token);
        }
        catch (Exception error) when (IsUserError(error))
        {
            // The file was saved even if updating the recent list failed. Rebuild
            // existing menus and Home rows that captured the previous decoder.
            if (pending is not null && ReferenceEquals(_workspace.PendingSaves.GetValueOrDefault(entry.Path), pending))
                RefreshHistoryMenus();
            return FormatRecentUpdateError(error);
        }
        RefreshHistoryMenus();
        return null;
    }

    private async Task<string?> RetryPendingRecentAsync(IEnumerable<WorkTab> tabs)
    {
        string? warning = null;
        foreach (var pending in _workspace.PendingSaves.Values.ToArray())
            warning = await RetryRecentWriteAsync(pending, null) ?? warning;
        foreach (var tab in tabs.Where(tab => tab.PendingRecent is not null).ToArray())
            warning = await RetryRecentAsync(tab) ?? warning;
        return warning;
    }

    private Task<string?> RetryRecentAsync(WorkTab tab) => tab.PendingRecent is { } pending
        ? RetryRecentWriteAsync(pending, tab) : Task.FromResult<string?>(null);

    private async Task<string?> RetryRecentWriteAsync(PendingRecentWrite pending, WorkTab? tab)
    {
        var path = pending.Entry.Path;
        bool IsCurrent() => tab is null
            ? ReferenceEquals(_workspace.PendingSaves.GetValueOrDefault(path), pending)
            : ReferenceEquals(tab.PendingRecent, pending) && SamePath(path, tab.Path)
                && _workspace.Windows.Any(window => !window._closed && window.FindTabWorkspace(tab) is not null);

        while (IsCurrent())
        {
            if (tab is not null && (pending.Committed || _recent.Any(item => SamePath(path, item.Path))))
            {
                tab.PendingRecent = null;
                return null;
            }
            var borrowed = pending.InFlight is not null;
            var write = pending.InFlight ??= WriteRecentAsync(pending.Entry, pending);
            try { return await write; }
            catch (OperationCanceledException) when (borrowed && !_lifetime.IsCancellationRequested)
            {
                // The old window closed during the handoff. Only a live owner can retry.
            }
            finally
            {
                if (ReferenceEquals(pending.InFlight, write)) pending.InFlight = null;
                if (pending.Committed && IsCurrent())
                {
                    if (tab is null) _workspace.PendingSaves.Remove(path);
                    else tab.PendingRecent = null;
                }
            }
        }
        return null;
    }

    internal static string FormatRecentUpdateError(Exception error) =>
        Ui.Format($"Не удалось обновить список недавних файлов. {Ui.TranslateLabel(error.Message)}");

    private async Task OpenRecentAsync(RecentFileEntry entry)
    {
        var encoding = RecentReadEncoding(entry);
        // Start the final page directly; a second attachment would invalidate the first
        // load and race with both recording history and counting a successful open.
        var log = entry.Log ?? (entry.LogOffset is { } offset ? new LogTabState(entry.Encoding, offset) : null);
        var editPages = log?.EditPages == true;
        await OpenSinglePathCoreAsync(entry.Path, !editPages && entry.ViewAsLog, encoding, editPages,
            editPages ? null : RestoreRecentEditor, log);

        void RestoreRecentEditor(WorkTab opened)
        {
            if (opened.Editor is null || !_tabs.TryGetValue(opened.Id, out var current) || !ReferenceEquals(current, opened))
                return;
            opened.JsonDisabled = entry.JsonValidationDisabled;
            ScheduleJsonValidation(opened);
            RestoreEditorView(opened, new SessionTab(
                opened.Id,
                entry.Path,
                entry.Encoding ?? opened.Encoding,
                entry.SelectionStart,
                entry.SelectionLength,
                entry.Reversed,
                entry.ScrollX,
                entry.ScrollY)
            {
                SelectionUsesUtf8 = entry.SelectionUsesUtf8
            });
        }
    }

    private static TextEncodingKind? RecentReadEncoding(RecentFileEntry entry) =>
        entry.Log is { } bookmark ? bookmark.Encoding : entry.Encoding;

    private IEnumerable<RecentFileEntry> RecentWithPendingSaves() => _workspace.PendingSaves.Count == 0 ? _recent
        : _workspace.PendingSaves.Values.Where(write => !write.Committed).Select(write => write.Entry)
            .Concat(_recent).DistinctBy(entry => entry.Path, FilePathIdentity.Comparer);

    private void RefreshHistoryMenus()
    {
        foreach (var window in _workspace.Windows.ToArray())
        {
            window._recent = _recent;
            window.RefreshHistoryMenusLocal();
            window._refreshHome?.Invoke();
        }
    }

    private void RefreshHistoryMenusLocal()
    {
        if (_showArchivedDrafts is { } toggle) toggle.IsChecked = Settings.ShowArchivedDrafts;
        if (_recentMenu is { } recent)
        {
            recent.Items.Clear();
            foreach (var item in RecentWithPendingSaves().Take(16))
            {
                var name = Path.GetFileName(item.Path);
                recent.Items.Add(HistoryCommand(name + DescribeWork(item.LineCount, item.LastWorkedMs), name, item.Path,
                    () => Run(() => OpenRecentAsync(item)), token => ReadRecentPreviewAsync(item, token)));
            }

            recent.Items.Add(Command(Ui.Text("Вся история"), () => Run(ShowHomeAsync)));
        }

        if (_closedFilesMenu is { } closedFiles)
        {
            var storage = SessionStorage;
            closedFiles.Items.Clear();
            foreach (var item in _closedTabs.Where(item => item.Path is not null))
            {
                var name = ClosedTabDisplayName(item);
                closedFiles.Items.Add(HistoryCommand(name + DescribeWork(item.LineCount, item.LastWorkedMs), name, item.Path,
                    () => Run(() => RestoreClosedAsync(item)), token => ReadClosedPreviewAsync(storage, item.Id, token)));
            }
        }

        if (_closedDraftsMenu is { IsSubMenuOpen: true } closedDrafts)
            PopulateClosedDraftsMenu(closedDrafts);
    }

    private void PopulateClosedDraftsMenu(MenuItem menu)
    {
        var storage = SessionStorage;
        ResetClosedDraftsMenu(menu);
        var index = 0;
        foreach (var item in DraftHistory(storage).Take(ClosedDraftsMenuLimit))
        {
            var label = item.Label + DescribeWork(Settings.ShowDraftLineCount ? item.Tab.LineCount : null, item.Tab.LastWorkedMs);
            menu.Items.Insert(index++, HistoryCommand(label, item.Label, null,
                () => Run(() => item.Archive is { } entry ? RestoreArchivedDraftAsync(storage, entry) : RestoreClosedAsync(item.Tab)),
                token => item.Archive is { } entry
                    ? ReadArchivedPreviewAsync(storage, entry, token)
                    : ReadClosedPreviewAsync(storage, item.Tab.Id, token)));
        }
    }

    private void ResetClosedDraftsMenu(MenuItem menu)
    {
        menu.Items.Clear();
        menu.Items.Add(Command(Ui.Text("Вся история"), () => Run(ShowHomeAsync)));
    }

    private string ClosedTabDisplayName(SessionTab tab, StorageService? storage = null)
    {
        if (tab.CustomTitle is { Length: > 0 } title) return title;
        if (tab.Path is { } path)
        {
            return Path.GetFileName(path);
        }

        return DisplayUntitledName(ClosedDraftTitle(tab, storage));
    }

    private string ClosedDraftTitle(SessionTab tab, StorageService? storage)
    {
        // Empty means a known blank first line. Only older drafts with no saved title need a disk read.
        if (tab.UntitledName is { } name) return LimitUntitledName(name);
        if (tab.DraftRef is not null && (storage ?? SessionStorage).GetDraftPath(tab) is { } draftPath)
        {
            try
            {
                using var reader = new StreamReader(draftPath, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
                return ReadUntitledTitle(reader);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return string.Empty;
    }

    private static string DescribeWork(long? lines, long? stamp)
    {
        var summary = lines is { } count ? Ui.Format($" · {LineNumbers.Format(count)} строк") : "";
        if (stamp is { } milliseconds)
        {
            var worked = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            var ago = DateTimeOffset.UtcNow - worked;
            summary += ago switch
            {
                { TotalMinutes: < 1 } => Ui.Text(" · только что"),
                { TotalHours: < 1 } => Ui.Format($" · {(int)ago.TotalMinutes} мин назад"),
                { TotalDays: < 1 } => Ui.Format($" · {(int)ago.TotalHours} ч назад"),
                _ => $" · {worked.LocalDateTime:g}"
            };
        }

        return summary;
    }
}

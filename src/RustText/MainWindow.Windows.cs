using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private readonly WorkspaceSession _workspace;
    private readonly bool _restoreWorkspace;
    private bool _workspaceSwitchPending;
    private int _closedTabRestoreOperations;

    private sealed class WorkspaceSession
    {
        public int? GlassPreviewIntensity { get; set; }
        public int GlassPreviewRevision { get; set; }
        public StorageService Storage { get; } = StorageService.OpenDefault();
        public WorkspaceCatalogStore CatalogStore { get; } = new(StorageService.GetProfileBaseDirectory());
        public WorkspaceCatalog? Catalog;
        public SemaphoreSlim SaveGate { get; } = new(1, 1);
        public SemaphoreSlim WorkspaceSwitchGate { get; } = new(1, 1);
        public SemaphoreSlim CloseGate { get; } = new(1, 1);
        public SemaphoreSlim SettingsGate { get; } = new(1, 1);
        public (Window Dialog, Control UpdatesPage, Action SelectUpdates)? SettingsDialog;
        public DispatcherTimer? AutomaticUpdateTimer;
        public bool AutomaticUpdateStartupCheckAttempted;
        public bool UpdateCheckInProgress;
        public bool UpdateHandling;
        public (DateTime Time, UpdateCheckResult? Result, bool SecureConnectionError)? LastUpdateCheck;
        public Action? RefreshUpdateSettings;
        public UpdateRelease? KnownUpdate;
        public string? DismissedUpdateVersion;
        public UserSettings Settings { get; set; } = new();
        public UserSettings? StartupSettings { get; init; }
        public bool SettingsReady { get; set; }
        public List<MainWindow> Windows { get; } = [];
        public Dictionary<string, List<SessionTab>> ClosedTabs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, PendingRecentWrite> PendingSaves { get; } = new(FilePathIdentity.Comparer);
        public Dictionary<(string WorkspaceId, string WindowId), StorageService> SessionStores { get; } = [];
        public HashSet<(string WorkspaceId, string WindowId)> SharedSessionAliases { get; } = [];
        public Dictionary<StorageService, DetachedDraftRecovery> DetachedDrafts { get; } = [];
        public HashSet<string> ClosingAssignments { get; } = [];
        public HashSet<long> ClosedTabOperations { get; } = [];
        public Dictionary<string, Dictionary<long, SavedLiveDraft>> LiveDrafts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int?> LastCheckpoints { get; } = new(StringComparer.Ordinal);
        public HashSet<string> UnavailableSessions { get; } = new(StringComparer.Ordinal);
        public long NextId;
        public TabDrag? Drag;

        public WorkspaceSession()
        {
            // The profile store also owns the primary default checkpoint, even while parked.
            SessionStores.Add((WorkspaceCatalogStore.DefaultWorkspaceId, WorkspaceCatalogStore.PrimaryWindowId), Storage);
        }

        public StorageService GetStorage(string workspaceId, string windowId, bool shareDefaultSession = false)
        {
            var key = (workspaceId, windowId);
            if (SessionStores.TryGetValue(key, out var storage)) return storage;
            if (shareDefaultSession && workspaceId == WorkspaceCatalogStore.DefaultWorkspaceId)
            {
                ShareSession(workspaceId, windowId, Storage);
                return Storage;
            }
            storage = StorageService.OpenWorkspace(Storage.ProfileBaseDirectory, workspaceId, windowId);
            SessionStores.Add(key, storage);
            return storage;
        }

        public void ShareSession(string workspaceId, string windowId, StorageService storage)
        {
            var key = (workspaceId, windowId);
            SessionStores[key] = storage;
            SharedSessionAliases.Add(key);
        }

        public void ReleaseSharedSession(string workspaceId, string windowId, StorageService storage)
        {
            var key = (workspaceId, windowId);
            if (SessionStores.TryGetValue(key, out var existing) && ReferenceEquals(existing, storage))
            {
                SessionStores.Remove(key);
                SharedSessionAliases.Remove(key);
            }
        }

        public List<SessionTab> GetClosedTabs(StorageService storage)
        {
            var key = StorageCacheKey(storage);
            if (!ClosedTabs.TryGetValue(key, out var tabs)) ClosedTabs.Add(key, tabs = []);
            return tabs;
        }

        public Dictionary<long, SavedLiveDraft> GetLiveDrafts(string workspaceId)
        {
            if (!LiveDrafts.TryGetValue(workspaceId, out var drafts)) LiveDrafts.Add(workspaceId, drafts = []);
            return drafts;
        }

        public int? GetLastCheckpoint(string workspaceId) =>
            LastCheckpoints.GetValueOrDefault(workspaceId);

        public void SetLastCheckpoint(string workspaceId, int? fingerprint) =>
            LastCheckpoints[workspaceId] = fingerprint;
    }

    private sealed record WorkspaceViewState(Dictionary<long, WorkTab> Tabs, Group Root, Group Active, bool Home,
        double Width, double Height, bool Maximized, bool WordWrap, double FontSize, StorageService Storage, List<SessionTab> ClosedTabs);

    private sealed record DetachedDraftRecovery(StorageService PrimaryStorage)
    {
        public Dictionary<long, long?> DestinationIds { get; } = [];
        public Dictionary<long, SessionTab> Transferred { get; } = [];
        public Dictionary<long, Guid> Branches { get; } = [];
        public Dictionary<long, DraftHandoff> Handoffs { get; } = [];
        public Dictionary<long, long> OutgoingDraftIds { get; } = [];

        public bool RestoreLocalArchive(SessionTab archived, long id)
        {
            var old = archived.Id;
            if (archived.SearchDraftId is null || old == id || OutgoingDraftIds.ContainsValue(old)
                || Handoffs.TryGetValue(old, out var prior) && prior.DocumentId != archived.SearchDraftId
                || Transferred.TryGetValue(old, out var sent) && (sent.Path != archived.Path || sent.SearchDraftId != archived.SearchDraftId)
                || !DestinationIds.TryGetValue(old, out var destination)) return false;

            // Only a verified local ZIP continues the original transfer. Keep the last
            // sent hash, not the archived bytes: the archive can contain a subsequent edit.
            DestinationIds[id] = destination;
            if (Branches.TryGetValue(old, out var branch)) Branches[id] = branch;
            if (prior is not null)
            {
                Handoffs[id] = prior;
                Transferred[id] = archived with { Id = id, DraftSha256 = prior.SentSha256, LineEndingMap = null };
            }
            else if (sent is not null) Transferred[id] = sent with { Id = id };
            OutgoingDraftIds[id] = OutgoingDraftIds.Remove(old, out var original) ? original : old;
            return true;
        }

        // The ZIP can still be present after a failed session save or index replacement.
        // Until removal succeeds it needs its own receipt too, including across restart.
        public void CompleteLocalRestore(long old)
        {
            DestinationIds.Remove(old);
            Branches.Remove(old);
            Handoffs.Remove(old);
            Transferred.Remove(old);
        }

        public SessionState Checkpoint(SessionState session)
        {
            var history = session.ClosedTabs ?? [];
            var mappings = CheckpointDestinations(history);
            return session with
            {
                DetachedDrafts = mappings,
                OutgoingDraftIds = OutgoingDraftIds.Count == 0 ? null : OutgoingDraftIds.Where(pair => mappings.ContainsKey(pair.Key)).ToDictionary(),
                ClosedDraftMappingsConfirmed = history.Any(tab => mappings.GetValueOrDefault(tab.Id) is not null),
                DestinationBranches = CheckpointBranches(mappings),
                DestinationHandoffs = CheckpointHandoffs(mappings, session.Tabs.Concat(history))
            };
        }

        private Dictionary<long, DraftHandoff>? CheckpointHandoffs(Dictionary<long, long?> mappings,
            IEnumerable<SessionTab> tabs)
        {
            // A null mapping means the new revision is pending. Keep the prior receipt so
            // a retry after restart can replace only the exact copy it previously sent.
            var receipts = Handoffs.Where(pair => mappings.ContainsKey(pair.Key)).ToDictionary();
            // A Save As can keep the document ID. Never attribute a receipt from the
            // original path to the new file, even if the bytes happen to match.
            if (receipts.Count > 0)
                foreach (var tab in tabs)
                    if (Transferred.TryGetValue(tab.Id, out var sent)
                        && (sent.Path != tab.Path || sent.SearchDraftId != tab.SearchDraftId))
                        receipts.Remove(tab.Id);
            return receipts.Count == 0 ? null : receipts;
        }

        private Dictionary<long, Guid>? CheckpointBranches(Dictionary<long, long?> mappings)
        {
            var branches = Branches.Where(pair => mappings.ContainsKey(pair.Key)).ToDictionary();
            return branches.Count == 0 ? null : branches;
        }

        // A closed draft's destination acknowledges this exact revision, not future edits.
        private Dictionary<long, long?> CheckpointDestinations(List<SessionTab> history)
        {
            var result = DestinationIds.OrderBy(pair => pair.Key).ToDictionary();
            foreach (var tab in history)
                if (result.GetValueOrDefault(tab.Id) is not null
                    && (!Transferred.TryGetValue(tab.Id, out var sent) || !SameRevision(tab, sent)))
                    result[tab.Id] = null;
            return result;
        }
    }

    private WorkspaceViewState CaptureWorkspaceView() => new(_tabs, _root, _active, _home,
        Width, Height, WindowState == WindowState.Maximized, _wordWrap, _fontSize, SessionStorage, _closedTabs);

    private StorageService SessionStorage => _startEmpty
        ? _workspace.GetStorage(WorkspaceCatalogStore.DefaultWorkspaceId, EmptyStartupWindowId)
        : _workspace.GetStorage(_workspaceId, _windowId, _shareDefaultSession);
    private static string StorageCacheKey(StorageService storage) => Path.GetFullPath(storage.RootDirectory)
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
    private string WorkspaceCacheKey => StorageCacheKey(SessionStorage);

    private IEnumerable<WorkTab> LoadedWorkspaceTabs() =>
        _tabs.Values.Concat(_workspaceViews.Values.SelectMany(view => view.Tabs.Values)).Distinct();

    private sealed record SavedLiveDraft(WeakReference<TextDocument> Document, long Revision, SessionTab Saved);

    internal MainWindow? FindOtherWindow() =>
        _workspace.Windows.LastOrDefault(window => !ReferenceEquals(window, this) && !window._closed && window.IsVisible);

    private bool SharesSessionWith(MainWindow window) =>
        ReferenceEquals(SessionStorage, window.SessionStorage)
        || string.Equals(SessionStorage.RootDirectory, window.SessionStorage.RootDirectory, StringComparison.OrdinalIgnoreCase);

    private string? LiveOwnerAssignment(string ownerId)
    {
        var owner = _workspace.Windows.FirstOrDefault(window => window != this && !window._closed && window._windowId == ownerId);
        if (owner is null) return null;
        // Specific/empty startup overrides the primary view, not its saved assignment.
        // In particular, the empty view uses the default ID but a different checkpoint.
        return ownerId == WorkspaceCatalogStore.PrimaryWindowId
            ? _workspace.Catalog?.WindowAssignments.GetValueOrDefault(ownerId) ?? owner._workspaceId
            : owner._workspaceId;
    }

    private string[] BorrowedWorkspaces(string ownerId, string? activeId)
    {
        // A tab detached a second time still saves to the first window's directory.
        // Never register the alias as an independent checkpoint.
        return _workspace.SessionStores
            .Where(pair => pair.Key.WindowId == ownerId && pair.Key.WorkspaceId != activeId
                && !_workspace.SharedSessionAliases.Contains(pair.Key))
            .SelectMany(pair => SessionViews(pair.Value, this)
                .Where(view => view.Owner._windowId != ownerId)
                .Select(view => (pair.Key.WorkspaceId, Active: ReferenceEquals(view.Owner.SessionStorage, pair.Value))))
            .Where(view => view.Active || activeId is null)
            .OrderByDescending(view => view.Active)
            .Select(view => view.WorkspaceId).Distinct().ToArray();
    }

    private async Task PreserveBorrowedWindowAssignmentAsync()
    {
        if (_workspace.Catalog is not { } catalog) return;
        // Re-evaluate the original owner as each borrower leaves, even after the
        // owner has closed. Commit the new pointer before the closing window goes away.
        foreach (var (ownerId, assigned) in catalog.WindowAssignments)
        {
            var primary = ownerId == WorkspaceCatalogStore.PrimaryWindowId;
            if (primary && catalog.BorrowedWorkspaces?.ContainsKey(ownerId) != true) continue;
            var active = LiveOwnerAssignment(ownerId);
            var remaining = BorrowedWorkspaces(ownerId, active);
            if (primary && remaining.Length == 0) active = assigned;
            if (active is null && remaining.Length == 0) continue;
            var selected = active ?? remaining[0];
            var additional = active is null ? remaining[1..] : remaining;
            if (selected == assigned && additional.SequenceEqual(catalog.BorrowedWorkspaces?.GetValueOrDefault(ownerId) ?? []))
                continue;
            await _workspace.CatalogStore.SetWindowWorkspaceAsync(ownerId, selected, _lifetime.Token, additional);
            _workspace.Catalog = await _workspace.CatalogStore.LoadAsync(_lifetime.Token);
        }
    }

    private async Task ReleaseWindowAssignmentsAsync()
    {
        // A detached view borrows the owner's checkpoint, not its own window ID.
        // Keep the owner discoverable on disk until the last borrower has closed.
        _workspace.ClosingAssignments.Add(_windowId);
        foreach (var id in _workspace.ClosingAssignments.ToArray())
        {
            if (_workspace.SessionStores.Any(pair => pair.Key.WindowId == id
                && !_workspace.SharedSessionAliases.Contains(pair.Key) && SessionViews(pair.Value, null).Any()))
                continue;
            _workspace.Catalog = await _workspace.CatalogStore.RemoveWindowAsync(id);
            _workspace.ClosingAssignments.Remove(id);
        }
    }

    private bool HasRestorableWindowAssignment() =>
        _workspace.Catalog?.WindowAssignments.GetValueOrDefault(_windowId) is { } assignedWorkspace
        && !(_shareDefaultSession && assignedWorkspace == WorkspaceCatalogStore.DefaultWorkspaceId)
        && !_workspace.SharedSessionAliases.Contains((assignedWorkspace, _windowId));

    private HashSet<StorageService> RestorableAssignedStores(MainWindow[] windows)
    {
        var assignedWindows = windows.Where(window => window.HasRestorableWindowAssignment())
            .Select(window => window._windowId).ToHashSet(StringComparer.Ordinal);
        return _workspace.SessionStores
            .Where(pair => assignedWindows.Contains(pair.Key.WindowId) && !_workspace.SharedSessionAliases.Contains(pair.Key))
            .Select(pair => pair.Value).ToHashSet();
    }

    private void RestoreDetachedDraftTracking(StorageService storage, string workspaceId, SessionState state)
    {
        if (state.DetachedDrafts is not { Count: > 0 } drafts) return;
        var primary = _workspace.GetStorage(workspaceId, WorkspaceCatalogStore.PrimaryWindowId);
        if (ReferenceEquals(storage, primary)) return;
        // A rolled-back sender still knows which revision the receiver committed. As for
        // ordinary receipts, ResolveHandoff must check the receiver's restored prefix.
        var batch = state.ConfirmedOutgoing is { } sentBatch && sentBatch.Id == state.OutgoingHandoff
            && sentBatch.Id != Guid.Empty && sentBatch.Branch != Guid.Empty ? sentBatch : null;
        foreach (var (id, destinationId) in drafts)
        {
            var original = state.OutgoingDraftIds?.GetValueOrDefault(id, id) ?? id;
            var item = batch?.Drafts?.GetValueOrDefault(original);
            var receipt = item?.Receipt ?? state.DestinationHandoffs?.GetValueOrDefault(id);
            var branch = item is not null ? batch!.Branch : state.DestinationBranches?.GetValueOrDefault(id);
            var mapped = receipt?.DestinationId ?? destinationId;
            RecordDetachedDraft(id, (storage, primary), mapped);
            if (original != id) _workspace.DetachedDrafts[storage].OutgoingDraftIds.TryAdd(id, original);
            _workspace.NextId = Math.Max(_workspace.NextId, Math.Max(id, mapped ?? 0));
            // The source may already be in the archive and absent from both tab lists.
            if (receipt is { Sequence: > 0, DocumentId: not null, SentSha256: not null }
                && branch is { } verifiedBranch && verifiedBranch != Guid.Empty)
            {
                var tracking = _workspace.DetachedDrafts[storage];
                tracking.Handoffs.TryAdd(id, receipt);
                tracking.Branches.TryAdd(id, verifiedBranch);
                if (item is not null)
                    tracking.Transferred.TryAdd(id, new SessionTab(id, item.Path, default, DraftSha256: receipt.SentSha256)
                        { SearchDraftId = receipt.DocumentId });
            }
        }
        var recovery = _workspace.DetachedDrafts[storage];
        foreach (var tab in state.Tabs.Concat(state.ClosedTabs ?? []))
            if (recovery.Handoffs.TryGetValue(tab.Id, out var sent) && sent.DocumentId == tab.SearchDraftId)
                recovery.Transferred.TryAdd(tab.Id, tab with { LineEndingMap = null, DraftSha256 = sent.SentSha256 });
        if (!state.ClosedDraftMappingsConfirmed) return;
        // Earlier manifests only associated a sequence with a confirmed closed tab.
        foreach (var tab in state.ClosedTabs ?? [])
            if (drafts.GetValueOrDefault(tab.Id) is not null && !recovery.Handoffs.ContainsKey(tab.Id)
                && recovery.Transferred.TryAdd(tab.Id, tab with { LineEndingMap = null })
                && state.DestinationBranches?.TryGetValue(tab.Id, out var branch) == true)
            {
                recovery.Branches[tab.Id] = branch;
                if (state.DestinationHandoffs?.GetValueOrDefault(tab.Id) is { Sequence: > 0 } receipt)
                    recovery.Handoffs[tab.Id] = receipt with
                    {
                        DestinationId = drafts[tab.Id], DocumentId = tab.SearchDraftId, SentSha256 = tab.DraftSha256
                    };
            }
    }

    private void RestoreBorrowedWorkspaceOwner()
    {
        if (!_workspace.SharedSessionAliases.Contains((_workspaceId, _windowId))) return;
        var storage = SessionStorage;
        var owner = _workspace.Windows.FirstOrDefault(window => !window._closed && window != this
            && !_workspace.SharedSessionAliases.Contains((_workspaceId, window._windowId))
            && _workspace.SessionStores.GetValueOrDefault((_workspaceId, window._windowId)) == storage);
        if (owner is null || ReferenceEquals(owner.SessionStorage, storage) || owner._workspaceViews.ContainsKey(_workspaceId)) return;

        // The restored borrower mounted all tabs. Keep the owner's parked view empty
        // but attached to the same history so either close order hands off drafts once.
        var group = owner.MakeGroup();
        owner._workspaceViews.Add(_workspaceId, CaptureWorkspaceViewForPersistence() with
        {
            Tabs = [], Root = group, Active = group, Home = true
        });
    }

    private async Task RestoreAssignedWorkspaceWindowsAsync()
    {
        if (_windowId != WorkspaceCatalogStore.PrimaryWindowId) return;
        _workspace.Catalog ??= await _workspace.CatalogStore.LoadAsync(_lifetime.Token);
        foreach (var assignment in _workspace.Catalog.WindowAssignments)
        {
            if (assignment.Key != WorkspaceCatalogStore.PrimaryWindowId)
            {
                if (_workspace.Windows.Any(window => !window._closed && window._windowId == assignment.Key)) continue;
                var window = new MainWindow([], _workspace, assignment.Value, assignment.Key) { _recent = _recent };
                App.TrackWindow(window);
                window.Show();
            }
            foreach (var id in _workspace.Catalog.BorrowedWorkspaces?.GetValueOrDefault(assignment.Key) ?? [])
            {
                var storage = _workspace.GetStorage(id, assignment.Key);
                // A specific startup workspace may have already mounted this checkpoint.
                if (ReferenceEquals(storage, SessionStorage)) continue;
                var alias = "window:" + Guid.NewGuid().ToString("N");
                _workspace.ShareSession(id, alias, storage);
                var detached = new MainWindow([], _workspace, id, alias) { _recent = _recent };
                detached.Closed += (_, _) => _workspace.ReleaseSharedSession(id, alias, storage);
                App.TrackWindow(detached);
                detached.Show();
            }
        }
    }

    private IEnumerable<WorkTab> TabsInVisualOrder() => WorkspaceTabsInVisualOrder(_root, _tabs);

    private IEnumerable<WorkTab> WorkspaceTabsInVisualOrder(Group root, Dictionary<long, WorkTab> tabs)
    {
        var byItem = tabs.Values.ToDictionary(tab => tab.Item);
        return Groups(root).SelectMany(group => group.Tabs.Items.OfType<TabItem>()).Select(item => byItem[item]);
    }

    private async Task OpenTabWindow(WorkTab tab, PixelPoint? dropPoint = null)
    {
        if (!CanDragTab(tab)) return;
        if (_startEmpty && !CanTransferStoredDraft(tab, sharesStorage: false)) return;

        var workspaceId = _workspaceId;
        var windowId = "window:" + Guid.NewGuid().ToString("N");
        var sourceStorage = SessionStorage;
        var primaryStorage = _workspace.GetStorage(workspaceId, WorkspaceCatalogStore.PrimaryWindowId);
        if (_startEmpty)
        {
            // The default checkpoint isn't mounted. Register an independent session for crash recovery.
            await _workspace.CatalogStore.SetWindowWorkspaceAsync(windowId, workspaceId, _lifetime.Token);
            _workspace.Catalog = await _workspace.CatalogStore.LoadAsync();
            if (!CanDragTab(tab) || !IsOpenTab(tab) || _workspaceSwitchPending || !ReferenceEquals(sourceStorage, SessionStorage)
                || !CanTransferStoredDraft(tab, sharesStorage: false))
            {
                _workspace.Catalog = await _workspace.CatalogStore.RemoveWindowAsync(windowId);
                return;
            }
        }
        var independent = !_startEmpty && !ReferenceEquals(sourceStorage, primaryStorage);
        var sharedStorage = independent || workspaceId != WorkspaceCatalogStore.DefaultWorkspaceId ? sourceStorage : null;
        if (sharedStorage is not null)
            _workspace.ShareSession(workspaceId, windowId, sharedStorage);
        var window = new MainWindow([], _workspace, workspaceId, windowId,
            shareDefaultSession: !_startEmpty && sharedStorage is null, restoreWorkspace: false)
        {
            _fontSize = _fontSize,
            _wordWrap = _wordWrap,
            _recent = _recent
        };
        if (!_startEmpty)
            window.Closed += (_, _) => _workspace.ReleaseSharedSession(workspaceId, windowId, sourceStorage);
        if (dropPoint is { } point)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            var x = point.X - 65;
            var y = point.Y - 18;
            if (Screens.ScreenFromPoint(point) is { } screen)
            {
                var work = screen.WorkingArea;
                window.Width = Math.Min(window.Width, Math.Max(window.MinWidth, work.Width / screen.Scaling));
                window.Height = Math.Min(window.Height, Math.Max(window.MinHeight, work.Height / screen.Scaling));
                var width = (int)Math.Ceiling(window.Width * screen.Scaling);
                var height = (int)Math.Ceiling(window.Height * screen.Scaling);
                x = Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width));
                y = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Bottom - height));
            }
            window.Position = new PixelPoint(x, y);
        }

        App.TrackWindow(window);
        window.Show();
        try
        {
            TransferTab(tab, window, window._active, null);
        }
        catch
        {
            window.Close();
            throw;
        }

        window.Activate();
    }

    private void TransferTab(WorkTab tab, MainWindow destination, Group group, WorkTab? before)
    {
        if (tab.Closing || tab.Saving || tab.Log?.HasPendingEdit == true || !_tabs.ContainsKey(tab.Id) || ReferenceEquals(tab, before)) return;
        if (ReferenceEquals(this, destination))
        {
            MoveTab(tab, group, before);
            return;
        }
        var shared = SharesSessionWith(destination);
        if (!CanTransferStoredDraft(tab, shared)) return;

        var detachedRecovery = destination.PrepareDetachedDraftRecovery();
        var saved = CaptureTab(tab);
        if (!shared && saved.LocalArchiveOriginId.HasValue) saved = saved with { LocalArchiveOriginId = null };
        // Independent sessions may have assigned this ID to another live or closed draft.
        if (!shared && (destination._closedTabs.Any(item => item.Id == tab.Id)
            || SessionViews(destination.SessionStorage, null).Any(pair => pair.View.Tabs.ContainsKey(tab.Id))))
            saved = saved with { Id = NextId() };
        var copy = destination.AddTab(saved.Id, group, select: false);
        copy.DraftOriginName = tab.DraftOriginName;
        try
        {
            copy.DeferredMarkdownOffset = tab.DeferredMarkdownOffset;
            copy.PendingRecent = tab.PendingRecent;
            copy.NewerDisk = tab.NewerDisk;
            copy.PendingLogOpenCount = tab.PendingLogOpenCount;
            destination.SetDeferred(copy, saved);
            copy.JsonValidationRequested = tab.JsonValidationRequested;
            copy.SyntaxHighlightingDisabled = tab.SyntaxHighlightingDisabled;
            if (tab.Editor is { } editor)
            {
                destination.AttachEditor(copy, editor.Document);
                copy.DecodedSnapshot = tab.DecodedSnapshot;
                copy.EditorEvidence = tab.EditorEvidence;
                copy.Deferred = null;
                copy.Dirty = tab.Dirty;
                copy.RestoredDirty = tab.RestoredDirty;
                copy.Revision = tab.Revision;
                copy.DiskStatus = tab.DiskStatus;
                copy.LastWorked = tab.LastWorked;
                RestoreEditorView(copy, saved);
                if (tab.MarkdownPreview is not null) destination.ShowMarkdownPreview(copy);
                destination.UpdateTab(copy);
            }
            destination.MoveTab(copy, group, before);
        }
        catch
        {
            destination.RemoveTab(copy);
            throw;
        }

        RemoveTab(tab);
        if (detachedRecovery is { } recoveryTarget)
            destination.RecordDetachedDraft(copy.Id, recoveryTarget);
        if (_tabs.Count == 0 && !_closing && destination.IsVisible)
        {
            Close();
        }
    }

    private bool CanTransferStoredDraft(WorkTab tab, bool sharesStorage)
    {
        if (sharesStorage || tab.Editor is not null || (tab.Recovery ?? tab.Deferred)?.DraftRef is null)
            return true;

        SetStatus(tab.Recovery is null
            ? Ui.Text("Сначала откройте сохранённый черновик, чтобы перенести его в другой сеанс.")
            : Ui.Text("Для переноса постраничного черновика в другой сеанс используйте «Сохранить копию…»."));
        return false;
    }

    private (StorageService Source, StorageService Primary)? PrepareDetachedDraftRecovery()
    {
        if (_windowId == WorkspaceCatalogStore.PrimaryWindowId || _startEmpty) return null;
        return PrepareDetachedDraftRecovery(SessionStorage, _workspaceId);
    }

    private (StorageService Source, StorageService Primary)? PrepareDetachedDraftRecovery(StorageService source, string workspaceId)
    {
        var primary = _workspace.GetStorage(workspaceId, WorkspaceCatalogStore.PrimaryWindowId);
        if (string.Equals(StorageCacheKey(source), StorageCacheKey(primary), StringComparison.OrdinalIgnoreCase))
            return null;
        if (_workspace.DetachedDrafts.TryGetValue(source, out var existing)
            && !string.Equals(StorageCacheKey(existing.PrimaryStorage), StorageCacheKey(primary), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Ui.Text("Окно черновика уже связано с другим рабочим пространством."));
        return (source, primary);
    }

    private void RecordDetachedDraft(long tabId, (StorageService Source, StorageService Primary) target, long? destinationId = null)
    {
        if (!_workspace.DetachedDrafts.TryGetValue(target.Source, out var recovery))
            _workspace.DetachedDrafts.Add(target.Source, recovery = new DetachedDraftRecovery(target.Primary));
        recovery.DestinationIds.TryAdd(tabId, destinationId);
    }

    private void TrackDetachedDraft(WorkTab tab)
    {
        if (PrepareDetachedDraftRecovery() is { } target)
            RecordDetachedDraft(tab.Id, target);
    }

}

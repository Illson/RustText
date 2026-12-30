using Avalonia.Controls;
using Avalonia.Media;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private void PopulateTabWorkspaceMenu(MenuItem menu, WorkTab tab)
    {
        menu.Items.Clear();
        foreach (var workspace in _workspace.Catalog?.Workspaces ?? [])
        {
            if (!_startEmpty && workspace.Id == _workspaceId) continue;
            var label = Ui.Format($"Переместить в «{WorkspaceChoiceLabel(workspace)}»");
            var item = Command(label, () => Run(() => MoveTabToWorkspaceAsync(tab, workspace.Id)));
            item.Header = new TextBlock { Text = label, MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis };
            item.Icon = CreateWorkspaceBadge(workspace.Symbol ?? DefaultWorkspaceSymbol, workspace.Color);
            ToolTip.SetTip(item, label);
            menu.Items.Add(item);
        }
        menu.IsEnabled = menu.Items.Count > 0 && CanMoveToWorkspace(tab);
    }

    private bool CanMoveToWorkspace(WorkTab tab) => _restoreFinished && CanStartTabBatch() && IsOpenTab(tab)
        && CanDragTab(tab) && !tab.OpeningPage && _closedTabRestoreOperations == 0;

    private async Task MoveTabToWorkspaceAsync(WorkTab tab, string workspaceId)
    {
        if (!CanMoveToWorkspace(tab) || !_startEmpty && workspaceId == _workspaceId) return;
        await _workspace.WorkspaceSwitchGate.WaitAsync(_lifetime.Token);
        try
        {
            await _workspace.SaveGate.WaitAsync(_lifetime.Token);
            try
            {
                var catalog = await _workspace.CatalogStore.LoadAsync(_lifetime.Token);
                if (!catalog.Workspaces.Any(entry => entry.Id == workspaceId))
                    throw new KeyNotFoundException(Ui.Text("Рабочее пространство не найдено."));
                if (!CanMoveToWorkspace(tab)) return;
                var destination = _workspace.GetStorage(workspaceId, WorkspaceCatalogStore.PrimaryWindowId);
                if (_workspace.UnavailableSessions.Contains(WorkspaceCacheKey)
                    || _workspace.UnavailableSessions.Contains(StorageCacheKey(destination)))
                    throw new IOException(Ui.Text("Сеанс недоступен для записи. Перезапустите приложение после восстановления доступа."));
                var checkpoint = await destination.LoadSessionAsync(_lifetime.Token);
                if (destination.CheckpointReadBlocked || checkpoint is null && destination.HasSessionCheckpoint)
                    throw new InvalidDataException(Ui.Text("Сохранённое рабочее пространство не удалось прочитать. Его файлы оставлены без изменений."));
                if (!CanMoveToWorkspace(tab)) return;
                checkpoint ??= new SessionState([]);
                if (HasWorkspaceDuplicate(tab, MoveDestinationViews(destination), checkpoint)) return;
                if (await RetryRecentAsync(tab) is { } warning) throw new IOException(warning);
                if (!CanMoveToWorkspace(tab)) return;
                await CommitWorkspaceMoveAsync(tab, workspaceId, destination, checkpoint);
            }
            finally { _workspace.SaveGate.Release(); }
        }
        finally { _workspace.WorkspaceSwitchGate.Release(); }
        if (_tabs.Count == 0) await ShowHomeAsync();
    }

    private List<(MainWindow Owner, WorkspaceViewState View)> MoveDestinationViews(StorageService destination)
    {
        var views = SessionViews(destination, null).ToList();
        if (views.Any(pair => pair.Owner._closing))
            throw new InvalidOperationException(Ui.Text("Окно выбранного рабочего пространства закрывается."));
        if (views.Any(pair => !pair.Owner._restoreFinished || pair.Owner._validatingStartupSession))
            throw new InvalidOperationException(Ui.Text("Основное окно ещё не восстановило сеанс."));
        return views;
    }

    private bool HasWorkspaceDuplicate(WorkTab tab, List<(MainWindow Owner, WorkspaceViewState View)> views,
        SessionState? checkpoint = null, WorkTab? copy = null)
    {
        bool Duplicate(string? path, Guid? draftId) => tab.Path is not null
            ? SamePath(tab.Path, path) : draftId == tab.SearchDraftId;
        var duplicate = views.Count == 0 ? checkpoint?.Tabs.Any(saved => Duplicate(saved.Path, saved.SearchDraftId)) == true
            : views.SelectMany(pair => pair.View.Tabs.Values).Any(open => open != copy && Duplicate(open.Path, open.SearchDraftId));
        if (duplicate) SetStatus(tab.Path is not null ? Ui.Text("Файл уже открыт в выбранном рабочем пространстве.")
            : Ui.Text("Черновик уже открыт в выбранном рабочем пространстве."));
        return duplicate;
    }

    private static SessionState AppendWorkspaceTab(SessionState state, SessionTab incoming)
    {
        return state with { Tabs = [.. state.Tabs, incoming], Layout = AppendToActiveGroup(state.Layout) };

        WorkspaceLayout? AppendToActiveGroup(WorkspaceLayout? node)
        {
            if (node is null) return null;
            if (node.GroupId == state.ActiveGroupId)
                return node with { Tabs = [.. node.Tabs ?? [], incoming.Id], ActiveTab = node.ActiveTab ?? incoming.Id };
            return node with { First = AppendToActiveGroup(node.First), Second = AppendToActiveGroup(node.Second) };
        }
    }

    private async Task CommitWorkspaceMoveAsync(WorkTab tab, string workspaceId, StorageService destination,
        SessionState checkpoint)
    {
        var editor = tab.Editor;
        if (editor is not null && HasUndoableLocalEdit(tab, editor))
            throw new IOException(Ui.Text("Локальные правки можно вернуть через Ctrl+Z. Восстановите и сохраните их перед переносом вкладки."));
        var enabledEditors = DocumentViews(tab).Select(pair => pair.Tab.Editor)
            .OfType<AvaloniaEdit.TextEditor>().Where(view => view.IsEnabled).ToArray();
        var revision = tab.Revision;
        tab.Closing = true;
        try
        {
            foreach (var view in enabledEditors) view.IsEnabled = false;
            tab.Log?.SetWindowCloseInputBlocked(true);
            _workspace.NextId = Math.Max(_workspace.NextId, checkpoint.Tabs.Concat(checkpoint.ClosedTabs ?? [])
                .Select(saved => saved.Id).DefaultIfEmpty().Max());
            var original = CaptureTab(tab);
            var incoming = original with { Id = NextId(), LocalArchiveOriginId = null, DraftRef = null, DraftSha256 = null };
            var readers = new Dictionary<long, Func<TextReader>>();
            if (editor is not null && (tab.Dirty || tab.Path is null))
                readers.Add(incoming.Id, editor.Document.CreateSnapshot().CreateReader);
            else if (original.DraftRef is not null)
            {
                var saved = await SessionStorage.ResolveCurrentDraftAsync(original, _lifetime.Token);
                var path = SessionStorage.GetDraftPath(saved)!;
                readers.Add(incoming.Id, () => new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete), new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false));
            }

            // A path-only transfer must reopen the same log or the exact bytes of a clean editor.
            // Hold the verified handle until both checkpoints are committed and the source is removed.
            using var logFile = original is { Path: { } logPath, DraftRef: null, Log: not null }
                ? new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
            if (logFile is not null)
                await LogView.VerifyWorkspaceTransferAsync(logFile, tab.Log, original.Log!, _lifetime.Token);
            using var file = editor is not null && !tab.Dirty && original.Path is { } filePath
                ? new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan) : null;
            if (file is not null && (original.Stamp is not { } stamp || file.Length != stamp.Length
                || await FileStamp.CaptureAsync(file, _lifetime.Token) != stamp))
                throw new IOException(Ui.Text("Содержимое вкладки изменилось."));

            // Commit the destination first. The live source stays intact until both checkpoints succeed.
            var views = MoveDestinationViews(destination);
            if (HasWorkspaceDuplicate(tab, views, checkpoint)) return;
            SessionState committed;
            if (views.Count == 0)
            {
                var updated = AppendWorkspaceTab(checkpoint, incoming);
                committed = await destination.SaveSessionWithDraftReadersAsync(updated, readers, _lifetime.Token, preserveAllClosedTabs: true);
                _workspace.SetLastCheckpoint(StorageCacheKey(destination), null);
            }
            else
            {
                committed = (await SaveSessionViewsAsync(destination, views, forget: null, force: true,
                    draftReaders: readers, movingIn: incoming))!;
            }
            try
            {
                if (original.DraftSha256 is { } hash && !hash.Equals(committed.Tabs[^1].DraftSha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(Ui.Text("Содержимое вкладки изменилось."));
                await FinishWorkspaceMoveAsync(tab, revision, workspaceId, destination, committed.Tabs[^1], views.Count > 0, logFile);
            }
            catch (Exception error) when (IsUserError(error))
            {
                throw new IOException(Ui.Format($"Перенос не завершён. Исходная вкладка оставлена открытой. Проверьте выбранное пространство перед повторной попыткой. {error.Message}"), error);
            }
        }
        finally
        {
            tab.Closing = false;
            foreach (var view in enabledEditors) view.IsEnabled = true;
            tab.Log?.SetWindowCloseInputBlocked(false);
        }
    }

    private async Task FinishWorkspaceMoveAsync(WorkTab tab, long revision, string workspaceId,
        StorageService destination, SessionTab incoming, bool wasLive, FileStream? logFile)
    {
        // Closing a split replaces the root and active group while the checkpoint is written.
        var views = MoveDestinationViews(destination);
        if (wasLive != (views.Count > 0)) throw new IOException(Ui.Text("Содержимое вкладки изменилось."));
        var duplicate = HasWorkspaceDuplicate(tab, views);
        WorkTab? copy = null;
        if (!duplicate && views.Count > 0)
        {
            var (owner, view) = views[0];
            if (!owner.Groups(view.Root).Contains(view.Active)) throw new IOException(Ui.Text("Содержимое вкладки изменилось."));
            copy = owner.AddTabTo(view.Tabs, view.Active, incoming.Id, select: false);
            owner.SetDeferred(copy, incoming);
            copy.Closing = true; // Keep the provisional copy deferred and immovable until commit.
        }

        var source = SessionStorage;
        try
        {
            if (!duplicate && tab.Revision == revision)
            {
                await SaveSessionViewsAsync(source, SessionViews(source, null).ToList(), forget: null, force: true, movingOut: tab);
                if (logFile is not null)
                {
                    // The handle prevents rotation, but a writer can truncate it during either checkpoint.
                    try { await LogView.VerifyWorkspaceTransferAsync(logFile, tab.Log, incoming.Log!, _lifetime.Token); }
                    catch
                    {
                        await SaveSessionViewsAsync(source, SessionViews(source, null).ToList(), forget: null, force: true);
                        throw;
                    }
                }
            }

            var current = SessionViews(destination, null).ToList();
            duplicate = duplicate || HasWorkspaceDuplicate(tab, current, copy: copy);
            var reachable = copy is null ? current.Count == 0 : current.Any(pair =>
                pair.View.Tabs.GetValueOrDefault(copy.Id) == copy && pair.Owner.Groups(pair.View.Root).Contains(copy.Group)
                && copy.Group.Tabs.Items.Contains(copy.Item) && !pair.Owner._closing);
            if (tab.Revision != revision || !reachable || duplicate)
            {
                // A shared document can change even with input disabled. Undo the exclusion
                // under SaveGate, capturing the latest text rather than the pre-move snapshot.
                await SaveSessionViewsAsync(source, SessionViews(source, null).ToList(), forget: null, force: true);
                if (!duplicate) throw new IOException(Ui.Text("Содержимое вкладки изменилось."));
                if (copy is not null)
                {
                    views[0].Owner.RemoveTab(copy, views[0].View.Tabs);
                    copy = null;
                }
                var remaining = MoveDestinationViews(destination);
                if (remaining.Count > 0) await SaveSessionViewsAsync(destination, remaining, forget: null, force: true);
                return;
            }
            RemoveTab(tab);
        }
        finally
        {
            if (copy is not null)
            {
                copy.Closing = false;
                var (owner, view) = views[0];
                if (owner.IsOpenTab(copy) && owner.Groups().Contains(copy.Group))
                {
                    if (owner._home || ReferenceEquals(owner.ActiveTab, copy)) owner.Select(copy);
                }
                else if (owner._workspaceViews.TryGetValue(workspaceId, out var cached) && cached.Home
                    && ReferenceEquals(cached.Tabs, view.Tabs) && cached.Tabs.GetValueOrDefault(copy.Id) == copy)
                    owner._workspaceViews[workspaceId] = cached with { Home = false };
            }
        }
    }
}

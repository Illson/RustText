using Avalonia.Threading;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private static bool TabAutoRefresh(WorkTab tab) =>
        tab.Log?.AutoRefresh ?? tab.Deferred?.Log?.AutoRefresh ?? tab.AutoRefresh;

    private void SetTabAutoRefresh(WorkTab tab, bool enabled)
    {
        tab.AutoRefresh = enabled;
        if (tab.Log is { } log) log.SetAutoRefresh(enabled);
        if (tab.Deferred is { } saved)
        {
            tab.Deferred = saved with
            {
                AutoRefresh = enabled,
                Log = saved.Log is { } state ? state with { AutoRefresh = enabled } : null
            };
        }
        WatchEditorFile(tab);
        tab.FileWatch?.Schedule(force: true);
    }

    private void WatchEditorFile(WorkTab tab)
    {
        if (tab.AutoRefresh && tab is { Editor: { }, Path: { } path, Stamp: not null })
        {
            if (tab.FileWatch is { } existing && SamePath(existing.Path, path)) return;
            tab.FileWatch?.Dispose();
            tab.FileWatch = new EditorFileWatch(path, (watch, attempt) => RefreshEditorFileAsync(tab, watch, attempt));
            tab.FileWatch.Schedule(force: true);
            return;
        }
        tab.FileWatch?.Dispose();
        tab.FileWatch = null;
    }

    private async Task<bool> RefreshEditorFileAsync(WorkTab tab, EditorFileWatch watch, int attempt)
    {
        if (tab.Editor is not { } editor || tab.Stamp is not { } stamp || !IsCurrent()) return false;
        var views = DocumentViews(tab);
        if (tab.Loading || views.Any(Busy)) return true;
        try
        {
            var file = new FileInfo(watch.Path);
            if (!file.Exists) throw new FileNotFoundException(Ui.Text("Файл отсутствует на диске."), watch.Path);
            var readEncoding = tab.ReadEncoding;
            EditorRefresh loaded = default;
            var draftPreserved = false;
            if (file.Length <= DocumentFiles.MaximumDocumentBytes)
            {
                // Shared views have separate watchers, but only need one validation and document.
                var wasDecoded = tab.DecodedSnapshot is { } decoded && decoded.Stamp == stamp
                    && decoded.Encoding == readEncoding;
                watch.Pending = views.Select(view => view.Tab.FileWatch?.Pending).FirstOrDefault(pending =>
                    pending is { Read.IsCompleted: false } && pending.Stamp == stamp
                    && pending.Encoding == readEncoding && pending.WasDecoded == wasDecoded)
                    ?? new PendingRefresh(stamp, readEncoding, wasDecoded,
                        OpenedFileText.ReadRefreshAsync(watch.Path, readEncoding, stamp, wasDecoded, Thread.CurrentThread, watch.Token));
                try { loaded = await watch.Pending.Read; }
                // The view that started the shared read may have closed.
                catch (OperationCanceledException) when (!watch.Token.IsCancellationRequested) { return true; }
                finally { watch.Pending = null; }
                if (loaded.Document is not null && tab.Dirty && IsCurrent())
                    draftPreserved = await HasPreservedDraftAsync(tab, editor.Document, watch.Token);
                if (!IsCurrent()) return false;
                if (tab.Loading || tab.ReadEncoding != readEncoding || DocumentViews(tab).Any(Busy)) return true;
                if (loaded.Stamp.Sha256 == stamp.Sha256)
                {
                    tab.Stamp = loaded.Stamp;
                    tab.DecodedSnapshot = (loaded.Stamp, readEncoding);
                    if (tab.DiskStatus is not null && tab.DiskStatus != ExternalDraftStatus
                        && tab.DiskStatus != ExternalUndoStatus) ReportDiskState(null);
                    return false;
                }
            }

            var dirty = tab.Dirty || HasUndoableLocalEdit(tab, editor);
            if (loaded.Document is not { } document)
            {
                // Open the paged editor before moving the draft: opening the replacement can fail.
                views = DocumentViews(tab);
                AttachLog(tab, watch.Path, readEncoding, new LogTabState(readEncoding, WordWrap: _wordWrap,
                    AutoRefresh: tab.AutoRefresh, EditPages: true), preserveEditorChanges: dirty);
                if (dirty) tab.Log?.ReportPreservedExternalEdit();
                foreach (var (owner, peer) in views)
                {
                    if (ReferenceEquals(peer, tab)) continue;
                    var peerEncoding = peer.ReadEncoding;
                    owner.AttachLog(peer, watch.Path, peerEncoding, new LogTabState(peerEncoding, WordWrap: owner._wordWrap,
                        AutoRefresh: peer.AutoRefresh, EditPages: true));
                    peer.RestoredDirty = peer.Dirty = false;
                    owner.UpdateTab(peer);
                }
            }
            else
            {
                ReplaceEditorFromDisk(tab, editor, document, loaded.Stamp, loaded.Format!, readEncoding,
                    loaded.MatchesAutoDetection, autoRefresh: true, draftPreserved: draftPreserved);
            }

            if (dirty) Run(SaveSessionAsync);
        }
        catch (OperationCanceledException) when (watch.Token.IsCancellationRequested) { }
        catch (Exception error) when (IsCurrent() && error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (error is IOException && attempt < 3) return true;
            ReportDiskState(FormatAutoRefreshError(error));
        }
        catch (Exception error) when (IsUserError(error) && !IsCurrent()) { }
        return false;

        bool IsCurrent() => !_closing && !tab.Closing && tab.AutoRefresh && ReferenceEquals(tab.FileWatch, watch)
            && ReferenceEquals(tab.Editor, editor) && tab.Stamp == stamp;

        // Closing the previous window disables the moved editor until the session is saved.
        static bool Busy((MainWindow Owner, WorkTab Tab) view) =>
            view.Tab.Saving || view.Tab is { MarkdownPreview: not null, Editor.IsEnabled: false };

        void ReportDiskState(string? message)
        {
            if (tab.DiskStatus != message)
            {
                tab.DiskStatus = message;
                if (ReferenceEquals(tab, ActiveTab)) UpdateStatus(tab);
            }
        }
    }

    internal static string FormatAutoRefreshError(Exception error) =>
        error is FileNotFoundException or DirectoryNotFoundException
            ? Ui.Text("Файл отсутствует на диске.")
            : Ui.Format($"Не удалось обновить файл. {Ui.TranslateLabel(error.Message)}");

    internal static string ExternalDraftStatus => Ui.Text("Файл обновлён с диска. Локальные правки перенесены в отдельную вкладку-черновик.");

    internal static string ExternalUndoStatus => Ui.Text("Файл обновлён с диска. Текст вкладки заменён: Ctrl+Z вернёт несохранённые правки, Ctrl+Y повторит обновление.");

    private async Task<bool> HasPreservedDraftAsync(WorkTab tab, TextDocument document, CancellationToken token)
    {
        var version = document.Version;
        bool Matches(WorkTab candidate) =>
            candidate is { Closing: false, Saving: false, Path: null } && candidate.Log?.HasPendingEdit != true
            && candidate.ExternalDraftSource?.TryGetTarget(out var source) == true
            && ReferenceEquals(source, version) && candidate.Format.Matches(tab.Format);

        foreach (var owner in _workspace.Windows)
        {
            if (owner._closed || owner._closing) continue;
            foreach (var draft in owner.LoadedWorkspaceTabs())
            {
                if (!Matches(draft)) continue;
                if (draft.Editor is not null) return true;
                // An unloaded editor or a draft opened as a log is backed only by its checkpoint.
                // Keep the remaining editor's version if that copy is missing or damaged.
                if ((draft.Deferred ?? draft.Recovery) is not { DraftSha256: { } hash } saved
                    || owner.FindTabWorkspace(draft) is not { } workspace) return false;
                try
                {
                    if (workspace.Storage.GetDraftPath(saved) is not { } path) return false;
                    var stamp = await FileStamp.CaptureAsync(path, token);
                    return stamp.Sha256 == hash && ReferenceEquals(document.Version, version)
                        && !owner._closed && !owner._closing && owner.FindTabWorkspace(draft) is not null
                        && Matches(draft);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    return false;
                }
            }
        }
        return false;
    }

    private void PreserveEditorDraft(WorkTab source, SessionTab view)
    {
        // The paged replacement only takes over the views not awaiting close confirmation.
        var split = DocumentViews(source, includeClosing: true).Any(view => view.Tab.Closing);
        var document = DetachEditor(source)!;
        var draft = AddExternalDraft(source, document, split);
        RestoreEditorView(draft, view);
        AnnounceDraftTransfer(source, draft);
    }

    private void PreservePageDraft(WorkTab source, string text)
    {
        if (IsOversizedEditorText(text))
        {
            var draft = AddRecoveryTab(source, adjacent: true);
            draft.DraftOriginName = source.Path is { } path ? Path.GetFileName(path) : null;
            UpdateTab(draft);
            AnnounceDraftTransfer(source, draft);
            Run(() => PersistRecoveredPageAsync(draft, text));
        }
        else
        {
            var draft = AddExternalDraft(source, new TextDocument(text));
            AnnounceDraftTransfer(source, draft);
            Run(SaveSessionAsync);
        }
    }

    private (Dictionary<long, WorkTab> Tabs, StorageService Storage)? FindTabWorkspace(WorkTab tab)
    {
        if (_tabs.TryGetValue(tab.Id, out var active) && ReferenceEquals(active, tab))
            return (_tabs, SessionStorage);
        foreach (var view in _workspaceViews.Values)
        {
            if (view.Tabs.TryGetValue(tab.Id, out var cached) && ReferenceEquals(cached, tab))
                return (view.Tabs, view.Storage);
        }
        return null;
    }

    private WorkTab AddRecoveryTab(WorkTab source, bool adjacent = false)
    {
        var (tabs, _) = FindTabWorkspace(source)
            ?? throw new InvalidOperationException(Ui.Text("Рабочее пространство исходной вкладки закрыто."));
        var sourceIndex = adjacent ? source.Group.Tabs.Items.IndexOf(source.Item) : -1;
        return AddTabTo(tabs, source.Group, id: null, select: false, sourceIndex >= 0 ? sourceIndex + 1 : null);
    }

    private WorkTab AddExternalDraft(WorkTab source, TextDocument document, bool split = false)
    {
        var draft = AddRecoveryTab(source, adjacent: true);
        draft.Format = source.Format;
        draft.RestoredDirty = draft.Dirty = true;
        draft.DraftOriginName = source.Path is { } path ? Path.GetFileName(path) : null;
        AttachEditor(draft, split ? new TextDocument(document.CreateSnapshot()) : document);
        if (split) draft.ExternalDraftSource = new(document.Version);
        return draft;
    }

    private sealed record PendingRefresh(FileStamp Stamp, TextEncodingKind? Encoding, bool WasDecoded,
        Task<EditorRefresh> Read);

    private sealed class EditorFileWatch : IDisposable
    {
        private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private readonly CancellationTokenSource _stop = new();
        private readonly FileSystemWatcher? _watcher;
        private readonly Func<EditorFileWatch, int, Task<bool>> _refresh;
        private int _pendingNotification;
        private int _attempt;
        private bool _refreshing;
        private bool _forceProbe;
        private (bool Exists, long Length, DateTime Modified)? _fallbackObservation;

        public EditorFileWatch(string path, Func<EditorFileWatch, int, Task<bool>> refresh)
        {
            Path = path;
            _refresh = refresh;
            Token = _stop.Token;
            _debounce.Tick += Tick;
            try
            {
                var watcher = new FileSystemWatcher(System.IO.Path.GetDirectoryName(path)!, System.IO.Path.GetFileName(path))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime
                };
                _watcher = watcher;
                watcher.Changed += Handle;
                watcher.Created += Handle;
                watcher.Deleted += Handle;
                watcher.Renamed += (_, _) => Notify();
                watcher.Error += (_, _) => Notify();
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _watcher?.Dispose();
                _watcher = null;
                _debounce.Interval = TimeSpan.FromSeconds(5);
                _debounce.Start();
            }
        }

        public string Path { get; }
        public CancellationToken Token { get; }
        public PendingRefresh? Pending { get; set; }

        private void Handle(object sender, FileSystemEventArgs args) => Notify();

        private void Notify()
        {
            if (Token.IsCancellationRequested || Interlocked.Exchange(ref _pendingNotification, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _pendingNotification, 0);
                Schedule(force: true);
            });
        }

        public void Schedule(bool force)
        {
            if (Token.IsCancellationRequested) return;
            if (force)
            {
                _attempt = 0;
                _forceProbe = true;
            }
            _debounce.Stop();
            _debounce.Start();
        }

        private async void Tick(object? sender, EventArgs args)
        {
            if (Token.IsCancellationRequested) return;
            if (_refreshing) return;
            _debounce.Stop();
            _refreshing = true;
            try
            {
                if (_watcher is null && !_forceProbe && _attempt == 0)
                {
                    // Poll only metadata until notifications become available again.
                    var file = new FileInfo(Path);
                    var observation = (file.Exists, file.Exists ? file.Length : 0, file.LastWriteTimeUtc);
                    if (observation == _fallbackObservation) return;
                    _fallbackObservation = observation;
                }
                _forceProbe = false;
                if (await _refresh(this, _attempt++)) Schedule(force: false);
                else _attempt = 0;
            }
            catch (Exception error) when (IsUserError(error)) { }
            finally
            {
                _refreshing = false;
                if (_watcher is null && !Token.IsCancellationRequested) _debounce.Start();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _debounce.Stop();
            _watcher?.Dispose();
            _stop.Dispose();
        }
    }
}

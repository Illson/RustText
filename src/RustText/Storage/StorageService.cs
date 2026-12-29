using System.Security.Cryptography;
using System.Text.Json;
using RustText.Demo.Logs;

namespace RustText.Demo;

internal sealed class StorageService
{
    private const int MaxRecentFiles = 10_000;
    private const int MaxClosedTabs = 100;
    private const int MaximumCheckpointCount = 2;
    private const int MaxShellHistoryEntries = 100;
    internal const int MaxShellHistoryEntryLength = 16_384;
    private readonly string _root;
    private readonly string _profileBaseDirectory;
    private readonly string _checkpoints;
    private readonly string _drafts;
    private readonly string _versions;
    private readonly bool _hasProfileOverride;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _recentGate = new(1, 1);
    private const int MaxSearchHistoryEntries = 200;
    private const int MaxSearchHistoryPatternLength = 4096;
    private readonly SemaphoreSlim _searchHistoryGate = new(1, 1);
    private readonly object _searchHistoryQueueLock = new();
    private Task _searchHistoryQueue = Task.CompletedTask;
    private readonly SemaphoreSlim _shellHistoryGate = new(1, 1);
    private readonly Dictionary<string, (long Length, long LastWriteTicks)> _verifiedBackupFiles = new(StringComparer.OrdinalIgnoreCase);
    private SessionState? _cachedSession;
    private SessionState? _blockedCheckpointFallback;
    private bool _hasCachedSession;
    private bool _cachedSessionWasLatest;
    private string? _cachedLatestPointer;
    private string? _cachedPreviousPointer;
    private Dictionary<string, (long Length, long LastWriteTicks)> _cachedFiles = new(StringComparer.OrdinalIgnoreCase);

    private StorageService(string profileBaseDirectory, bool hasProfileOverride, string? storageRoot = null)
    {
        _profileBaseDirectory = Path.GetFullPath(profileBaseDirectory);
        _root = storageRoot is null ? Path.Combine(_profileBaseDirectory, "dotnet-demo") : Path.GetFullPath(storageRoot);
        _hasProfileOverride = hasProfileOverride;
        _checkpoints = Path.Combine(_root, "session");
        _drafts = Path.Combine(_root, "drafts");
        _versions = Path.Combine(_root, "versions");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_checkpoints);
        Directory.CreateDirectory(_drafts);
        Directory.CreateDirectory(_versions);
    }

    public static StorageService OpenDefault()
    {
        var (directory, hasOverride) = DefaultProfile();
        return new StorageService(directory, hasOverride);
    }

    internal static StorageService OpenForTesting(string profileBaseDirectory) =>
        new(profileBaseDirectory, hasProfileOverride: false);

    private UsageStatistics? _statistics;
    internal UsageStatistics Statistics => _statistics ??= new(_root);

    private DraftArchiveService? _draftArchive;
    public DraftArchiveService DraftArchive => _draftArchive ??= new(_root);
    public IReadOnlyList<DraftArchiveEntry> ArchivedHistory => _draftArchive?.HistoryEntries ?? [];
    internal static StorageService OpenWorkspace(string profileBaseDirectory, string workspaceId, string windowId) =>
        workspaceId == WorkspaceCatalogStore.DefaultWorkspaceId && windowId == WorkspaceCatalogStore.PrimaryWindowId
            ? new(profileBaseDirectory, hasProfileOverride: false)
            : new(profileBaseDirectory, hasProfileOverride: true, WorkspaceRootDirectory(profileBaseDirectory, workspaceId, windowId));

    internal static string WorkspaceRootDirectory(string profileBaseDirectory, string workspaceId, string windowId)
    {
        if (workspaceId == WorkspaceCatalogStore.DefaultWorkspaceId && windowId == WorkspaceCatalogStore.PrimaryWindowId)
            return Path.Combine(profileBaseDirectory, "dotnet-demo");
        var catalog = new WorkspaceCatalogStore(profileBaseDirectory);
        var workspaceDirectory = catalog.GetWorkspaceDirectory(workspaceId);
        var windowDirectory = windowId == WorkspaceCatalogStore.PrimaryWindowId ? "primary"
            : windowId.StartsWith("window:", StringComparison.Ordinal)
                && Guid.TryParseExact(windowId.AsSpan("window:".Length), "N", out var windowGuid)
                ? windowGuid.ToString("N")
                : throw new InvalidDataException(Ui.Text("Идентификатор окна некорректен."));
        return Path.Combine(workspaceDirectory, "windows", windowDirectory, "dotnet-demo");
    }

    public string RootDirectory => _root;
    internal string ProfileBaseDirectory => _profileBaseDirectory;
    internal bool HasSessionCheckpoint => File.Exists(Path.Combine(_checkpoints, "latest.json"))
        || File.Exists(Path.Combine(_checkpoints, "previous.json"));
    internal bool CheckpointReadBlocked { get; private set; }
    internal bool LoadedLatestCheckpoint => _cachedSessionWasLatest;
    public static string GetProfileBaseDirectory() => DefaultProfile().Directory;

    private static (string Directory, bool HasOverride) DefaultProfile()
    {
        var overridePath = Environment.GetEnvironmentVariable("RUSTTEXT_PROFILE_DIR");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            if (!Path.IsPathFullyQualified(overridePath)) throw new IOException(Ui.Text("RUSTTEXT_PROFILE_DIR должен содержать абсолютный путь."));
            return (Path.GetFullPath(overridePath), true);
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) throw new IOException(Ui.Text("Папка LOCALAPPDATA недоступна."));
        return (Path.Combine(local, "RustText"), false);
    }

    private void CacheSession(SessionState? state, bool isLatest, bool readBlocked = false)
    {
        _cachedSession = state;
        CheckpointReadBlocked = readBlocked;
        _hasCachedSession = false;
        _cachedSessionWasLatest = isLatest;
        if (readBlocked)
        {
            _blockedCheckpointFallback ??= state;
            return;
        }
        // An unreadable cache dependency must not discard an already validated snapshot.
        try
        {
            _cachedLatestPointer = ReadCheckpointPointer("latest.json");
            _cachedPreviousPointer = ReadCheckpointPointer("previous.json");
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pointer in new[] { _cachedLatestPointer, _cachedPreviousPointer })
            {
                if (pointer is null || Path.GetFileName(pointer) != pointer || !pointer.StartsWith("checkpoint-", StringComparison.Ordinal)) continue;
                files.Add(Path.Combine(_checkpoints, pointer, "manifest.json"));
            }
            foreach (var tab in (state?.Tabs ?? []).Concat(state?.ClosedTabs ?? []))
            {
                if (tab.DraftRef is null) continue;
                files.Add(ResolveAnyDraftReference(tab.DraftRef));
            }
            _cachedFiles = files.ToDictionary(path => path, GetFileSignature, StringComparer.OrdinalIgnoreCase);
            _hasCachedSession = true;
        }
        catch (Exception error) when (IsInvalidCheckpointException(error)) { }
    }

    internal bool HasCommittedDraft(long id, string sha256) =>
        _cachedSessionWasLatest && _cachedSession?.Tabs.Any(tab => tab.Id == id && tab.DraftRef is not null
            && string.Equals(tab.DraftSha256, sha256, StringComparison.OrdinalIgnoreCase)) == true && CachedFilesAreUnchanged();

    internal bool HasFallbackDraft(long id, string? reference) =>
        _blockedCheckpointFallback is { } state && state.Tabs.Concat(state.ClosedTabs ?? [])
            .Any(tab => tab.Id == id && tab.DraftRef is not null && (reference is null || tab.DraftRef == reference));

    private bool CachedFilesAreUnchanged()
    {
        if (!_hasCachedSession) return false;
        try
        {
            return string.Equals(ReadCheckpointPointer("latest.json"), _cachedLatestPointer, StringComparison.Ordinal)
                && string.Equals(ReadCheckpointPointer("previous.json"), _cachedPreviousPointer, StringComparison.Ordinal)
                && _cachedFiles.All(entry => GetFileSignature(entry.Key) == entry.Value);
        }
        catch (Exception error) when (IsInvalidCheckpointException(error)) { return false; }
    }

    private string? ReadCheckpointPointer(string name)
    {
        var path = Path.Combine(_checkpoints, name);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    private static (long Length, long LastWriteTicks) GetFileSignature(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, -1);
    }

    public async Task<SessionState?> LoadSessionAsync(CancellationToken cancellationToken = default,
        Func<SessionState, Task>? showPendingTabs = null)
    {
        var current = Path.Combine(_checkpoints, "latest.json");
        var backup = Path.Combine(_checkpoints, "previous.json");
        var readBlocked = false;
        SessionState? rejectedLatest = null;
        foreach (var (path, isLatest) in new[] { (current, true), (backup, false) })
        {
            SessionState? verified;
            try
            {
                if (await ReadCheckpointAsync(path, cancellationToken).ConfigureAwait(false) is not { } state)
                {
                    if (isLatest && File.Exists(current)) readBlocked = true;
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (showPendingTabs is not null) await showPendingTabs(state).ConfigureAwait(false);
                verified = await ValidateSessionDraftsAsync(state, allowBackup: !isLatest, cancellationToken).ConfigureAwait(false);
                if (isLatest && verified is null)
                {
                    readBlocked = true;
                    rejectedLatest = state;
                }
            }
            catch (Exception error) when (IsCheckpointReadFailure(error))
            {
                readBlocked = true;
                continue;
            }
            if (verified is null) continue;
            if (rejectedLatest is not null)
                verified = await RecoverOmittedDraftsAsync(verified, rejectedLatest, cancellationToken).ConfigureAwait(false);
            CacheSession(verified, isLatest, readBlocked);
            return verified;
        }
        var legacy = readBlocked || HasSessionCheckpoint ? null : await LoadLegacySessionAsync(cancellationToken).ConfigureAwait(false);
        CacheSession(legacy, isLatest: false, readBlocked);
        return legacy;
    }

    private async Task<SessionState> RecoverOmittedDraftsAsync(SessionState fallback, SessionState rejected, CancellationToken token)
    {
        var ids = fallback.Tabs.Concat(fallback.ClosedTabs ?? []).Select(tab => tab.Id).ToHashSet();
        var closed = new List<SessionTab>(fallback.ClosedTabs ?? []);
        foreach (var tab in rejected.Tabs.Concat(rejected.ClosedTabs ?? []))
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(tab.DraftRef) || ids.Contains(tab.Id)
                || !await IsValidDraftAsync(tab, token).ConfigureAwait(false)) continue;
            ids.Add(tab.Id);
            closed.Add(tab);
        }
        return fallback with { ClosedTabs = closed };
    }

    public async Task<SessionState> SaveSessionAsync(SessionState state, IReadOnlyDictionary<long, string>? drafts = null, CancellationToken cancellationToken = default)
    {
        var readers = drafts?.ToDictionary(pair => pair.Key, pair => (Func<TextReader>)(() => new StringReader(pair.Value)));
        return await SaveSessionWithDraftReadersAsync(state, readers, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionState> SaveSessionWithDraftReadersAsync(
        SessionState state,
        IReadOnlyDictionary<long, Func<TextReader>>? drafts,
        CancellationToken cancellationToken = default,
        bool preserveAllClosedTabs = false,
        DraftDelivery? delivery = null,
        DraftDelivery? confirmation = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var writerLock = AcquireSessionLock();
        // Startup and explicit loads always validate every referenced draft. Within this process,
        // successful checkpoints are immutable and already validated, so a benign save can reuse
        // the validated manifest without reading every large draft again.
        // The rejected checkpoint may still reference good drafts that are absent from the fallback.
        var fallbackState = CheckpointReadBlocked
            || (_cachedSession is not null || !HasSessionCheckpoint) && CachedFilesAreUnchanged()
            ? _cachedSession
            : await LoadSessionAsync(cancellationToken).ConfigureAwait(false);
        if (CheckpointReadBlocked || fallbackState is null && HasSessionCheckpoint)
            throw new InvalidDataException(Ui.Text("Сохранённый сеанс не удалось проверить. Его файлы оставлены без изменений."));

        var fallbackDrafts = (fallbackState?.Tabs ?? [])
            .Concat(fallbackState?.ClosedTabs ?? [])
            .Where(tab => tab.DraftRef is not null)
            .GroupBy(tab => tab.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var checkpoint = Path.Combine(_checkpoints, $"checkpoint-{DateTime.UtcNow.Ticks:x16}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(checkpoint);
        var committed = false;
        try
        {
            var draftRefs = new Dictionary<long, (string Reference, string Hash)>();
            if (drafts is not null)
            {
                foreach (var (tabId, openReader) in drafts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (temporary, hash, _) = await WriteDraftStreamAsync(checkpoint, tabId, openReader, countLines: false, cancellationToken).ConfigureAwait(false);
                    var previousDraft = fallbackDrafts.GetValueOrDefault(tabId);
                    if (previousDraft is { DraftRef: not null, DraftSha256: not null }
                        && hash.Equals(previousDraft.DraftSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (previousDraft.DraftRef.StartsWith($"standalone/session-{tabId}-", StringComparison.Ordinal))
                        {
                            File.Delete(temporary);
                            draftRefs[tabId] = (previousDraft.DraftRef, previousDraft.DraftSha256);
                        }
                        else
                        {
                            draftRefs[tabId] = await MoveToStableDraftAsync(temporary, tabId, hash, cancellationToken).ConfigureAwait(false);
                        }
                        continue;
                    }

                    draftRefs[tabId] = await MoveToStableDraftAsync(temporary, tabId, hash, cancellationToken).ConfigureAwait(false);
                }
            }
            var tabs = new List<SessionTab>(state.Tabs.Count);
            foreach (var tab in state.Tabs)
                tabs.Add(draftRefs.TryGetValue(tab.Id, out var draft) ? tab with { DraftRef = draft.Reference, DraftSha256 = draft.Hash }
                    : await PreserveDraftReferenceAsync(tab, fallbackDrafts.GetValueOrDefault(tab.Id), cancellationToken).ConfigureAwait(false));
            var closed = new List<SessionTab>();
            var closedTabs = (state.ClosedTabs ?? []).ToList();
            if (!preserveAllClosedTabs) TrimClosedBookmarks(closedTabs, drafts);
            foreach (var tab in closedTabs)
                closed.Add(draftRefs.TryGetValue(tab.Id, out var draft) ? tab with { DraftRef = draft.Reference, DraftSha256 = draft.Hash }
                    : await PreserveDraftReferenceAsync(tab, fallbackDrafts.GetValueOrDefault(tab.Id), cancellationToken).ConfigureAwait(false));
            // Only a handoff advances the receipt. Autosaves and explicit removals inherit
            // the verified prefix, including after a rollback. A missing first pointer
            // must not let an unrelated save recreate the original receipt.
            var branch = !_cachedSessionWasLatest && fallbackState is not null
                ? Guid.NewGuid() : fallbackState?.RecoveryBranch ?? Guid.Empty;
            var accepted = fallbackState?.AcceptedHandoffs;
            var pending = fallbackState?.PendingHandoffs;
            if (delivery is not null)
            {
                if (branch == Guid.Empty) branch = Guid.NewGuid();
                accepted = accepted is null ? [] : new(accepted);
                var sequence = checked(accepted.GetValueOrDefault(branch) + 1);
                accepted[branch] = sequence;
                var received = closed.ToLookup(tab => tab.Id);
                var confirmed = new Dictionary<long, IncomingDraft>();
                foreach (var (sourceId, item) in delivery.Drafts)
                {
                    var receipt = item.Receipt;
                    if (receipt.DestinationId is not { } id || !draftRefs.TryGetValue(id, out var draft)
                        || receipt.SentSha256 is { } hash && !hash.Equals(draft.Hash, StringComparison.OrdinalIgnoreCase)
                        || !received[id].Any(tab => tab.SearchDraftId == receipt.DocumentId && tab.Path == item.Path))
                        throw new InvalidDataException(Ui.Text("Черновик изменился во время создания резервной копии."));
                    confirmed.Add(sourceId, item with
                    {
                        Receipt = receipt with { Sequence = sequence, SentSha256 = draft.Hash }
                    });
                }
                pending = pending is null ? [] : new(pending);
                pending.Add(delivery.Id, delivery with { Branch = branch, Drafts = confirmed });
            }
            // Autosaves keep the sender's batch ID until the next transfer. Explicit
            // workspace copies omit detached tracking and must not inherit the ID.
            var outgoing = state.OutgoingHandoff != Guid.Empty ? state.OutgoingHandoff
                : fallbackState?.OutgoingHandoff ?? Guid.Empty;
            var snapshot = state with
            {
                Tabs = tabs, ClosedTabs = closed,
                RecoveryBranch = branch, AcceptedHandoffs = accepted,
                PendingHandoffs = pending, OutgoingHandoff = state.DetachedDrafts is null ? Guid.Empty : outgoing,
                ConfirmedOutgoing = null,
                OutgoingDraftIds = state.DetachedDrafts is null ? null : state.OutgoingDraftIds,
                DestinationBranches = state.DetachedDrafts is null ? null : state.DestinationBranches,
                DestinationHandoffs = state.DetachedDrafts is null ? null : state.DestinationHandoffs
            };
            await using (var stream = new FileStream(Path.Combine(checkpoint, "manifest.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, StorageJsonContext.Default.SessionState, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            var latest = Path.Combine(_checkpoints, "latest.json");
            var previous = Path.Combine(_checkpoints, "previous.json");
            if (confirmation is not null)
            {
                // Seal the exact prepared batch before rotating it into the fallback. If either
                // write fails the receiver still has its pending receipt for an idempotent retry.
                if (fallbackState?.OutgoingHandoff != confirmation.Id || !CachedFilesAreUnchanged())
                    throw new InvalidDataException(Ui.Text("Не удалось проверить сеанс. История оставлена без изменений."));
                await UpdateHandoffManifestAsync(_cachedSessionWasLatest ? latest : previous,
                    original => original.OutgoingHandoff == confirmation.Id ? original with { ConfirmedOutgoing = confirmation }
                        : throw new InvalidDataException(Ui.Text("Не удалось проверить сеанс. История оставлена без изменений.")),
                    cancellationToken).ConfigureAwait(false);
            }
            if (_cachedSessionWasLatest && File.Exists(latest))
            {
                // The previous manifest can share immutable primary files with the next snapshot.
                // Give those references an independent, verified copy before rotating the pointers.
                foreach (var tab in tabs.Concat(closed))
                {
                    if (HasPrimaryDraft(tab) && fallbackDrafts.GetValueOrDefault(tab.Id)?.DraftRef == tab.DraftRef)
                        await EnsureBackupDraftAsync(tab, cancellationToken).ConfigureAwait(false);
                }
                var currentPointer = await File.ReadAllTextAsync(latest, cancellationToken).ConfigureAwait(false);
                await AtomicWriteAsync(previous, System.Text.Encoding.UTF8.GetBytes(currentPointer.Trim()), cancellationToken).ConfigureAwait(false);
            }
            await AtomicWriteAsync(latest, System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(checkpoint)), cancellationToken).ConfigureAwait(false);
            committed = true;
            var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pointer in new[] { latest, previous })
            {
                if (!File.Exists(pointer)) continue;
                var name = (await File.ReadAllTextAsync(pointer, cancellationToken).ConfigureAwait(false)).Trim();
                if (Path.GetFileName(name) == name && name.StartsWith("checkpoint-", StringComparison.Ordinal)) retained.Add(name);
            }
            foreach (var old in new DirectoryInfo(_checkpoints).GetDirectories("checkpoint-*").OrderByDescending(d => d.Name, StringComparer.Ordinal))
            {
                if (retained.Count >= MaximumCheckpointCount && !retained.Contains(old.Name))
                {
                    try { old.Delete(recursive: true); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                retained.Add(old.Name);
            }
            await PruneUnreferencedDraftsAsync(latest, previous, cancellationToken).ConfigureAwait(false);
            CacheSession(snapshot, isLatest: true);
            return snapshot;
        }
        catch
        {
            if (!committed) try { Directory.Delete(checkpoint, recursive: true); } catch { }
            throw;
        }
    }

    // Dropping a temporary receipt must not rotate away the pre-transfer fallback.
    internal async Task ClearPendingHandoffAsync(Guid id, CancellationToken token)
    {
        using var writerLock = AcquireSessionLock();
        if (_cachedSession is not { PendingHandoffs: { } receipts } state || !receipts.ContainsKey(id)
            || !CachedFilesAreUnchanged())
            throw new InvalidDataException(Ui.Text("Не удалось проверить сеанс. История оставлена без изменений."));
        // An intervening save can have carried the batch into both checkpoints. Clear
        // the fallback first, so a failed cleanup remains retryable via the active one.
        var previous = Path.Combine(_checkpoints, "previous.json");
        if (_cachedSessionWasLatest && File.Exists(previous))
            await UpdateHandoffManifestAsync(previous, Clear, token).ConfigureAwait(false);
        var pointer = _cachedSessionWasLatest ? Path.Combine(_checkpoints, "latest.json") : previous;
        var cleared = await UpdateHandoffManifestAsync(pointer, Clear, token).ConfigureAwait(false);
        CacheSession(state with { PendingHandoffs = cleared.PendingHandoffs }, _cachedSessionWasLatest);

        SessionState Clear(SessionState original)
        {
            if (original.PendingHandoffs is not { } pending || !pending.ContainsKey(id)) return original;
            var remaining = pending.Where(pair => pair.Key != id).ToDictionary();
            return original with { PendingHandoffs = remaining.Count == 0 ? null : remaining };
        }
    }

    private async Task<SessionState> UpdateHandoffManifestAsync(string pointer, Func<SessionState, SessionState> update,
        CancellationToken token)
    {
        var manifest = await FindCheckpointManifestAsync(pointer, token).ConfigureAwait(false)
            ?? throw new InvalidDataException(Ui.Text("Не удалось найти контрольную точку для очистки истории."));
        EnsureNoReparsePoints(manifest, Path.GetFullPath(_checkpoints));
        var original = await ReadSessionManifestAsync(manifest, token).ConfigureAwait(false)
            ?? throw new InvalidDataException(Ui.Text("Не удалось прочитать контрольную точку для очистки истории."));
        var updated = update(original);
        if (!ReferenceEquals(updated, original))
            await WriteJsonAsync(manifest, updated, StorageJsonContext.Default.SessionState, token).ConfigureAwait(false);
        return updated;
    }

    internal static int TrimClosedBookmarks(List<SessionTab> tabs, IReadOnlyDictionary<long, Func<TextReader>>? drafts = null)
    {
        var remaining = MaxClosedTabs;
        return tabs.RemoveAll(tab => tab.DraftRef is null && drafts?.ContainsKey(tab.Id) != true && remaining-- <= 0);
    }

    public async Task<SessionTab> ResolveCurrentDraftAsync(SessionTab tab, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tab.DraftRef)) return tab;
        try
        {
            var path = ResolveAnyDraftReference(tab.DraftRef);
            if (File.Exists(path))
            {
                if (tab.DraftSha256 is null) return tab;
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                if (hash.Equals(tab.DraftSha256, StringComparison.OrdinalIgnoreCase)) return tab;
            }
        }
        catch (Exception error) when (IsInvalidCheckpointException(error)) { }

        var latest = await LoadSessionAsync(cancellationToken).ConfigureAwait(false);
        var candidate = (latest?.Tabs ?? []).Concat(latest?.ClosedTabs ?? [])
            .FirstOrDefault(value => value.Id == tab.Id && value.DraftSha256 is not null
                && string.Equals(value.DraftSha256, tab.DraftSha256, StringComparison.OrdinalIgnoreCase));
        return candidate ?? throw new IOException(Ui.Text("Черновик больше не доступен в сохранённых контрольных точках."));
    }

    public async Task<string?> LoadDraftAsync(SessionTab tab, CancellationToken cancellationToken = default, bool fullEditor = false)
    {
        if (string.IsNullOrWhiteSpace(tab.DraftRef)) return null;
        var path = ResolveAnyDraftReference(tab.DraftRef);
        if (!fullEditor && new FileInfo(path).Length > 8L * 1024 * 1024) throw new IOException(Ui.Text("Черновик больше 8 МиБ. Используйте GetDraftPath для потокового чтения."));
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (tab.DraftSha256 is not null && !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), tab.DraftSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Ui.Text("Черновик повреждён."));
        return new System.Text.UTF8Encoding(false, true).GetString(bytes);
    }

    public string? GetDraftPath(SessionTab tab) => string.IsNullOrWhiteSpace(tab.DraftRef) ? null : ResolveAnyDraftReference(tab.DraftRef);
    public long GetDraftLength(SessionTab tab) => GetDraftPath(tab) is { } path ? new FileInfo(path).Length : 0;

    public async Task<SessionTab> SaveClosedDraftAsync(SessionTab tab, string text, CancellationToken token = default)
    {
        return await SaveClosedDraftAsync(tab, () => new StringReader(text), token).ConfigureAwait(false);
    }

    public async Task<SessionTab> SaveClosedDraftAsync(SessionTab tab, Func<TextReader> openReader, CancellationToken token = default)
    {
        var (temporary, hash, lineCount) = await Task.Run(() => WriteDraftStreamAsync(_drafts, tab.Id, openReader, countLines: true, token), token).ConfigureAwait(false);
        var name = $"closed-{tab.Id}-{hash}.txt";
        var file = Path.Combine(_drafts, name);
        try
        {
            File.Move(temporary, file, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            throw;
        }
        return tab with { DraftRef = "standalone/" + name, DraftSha256 = hash, LineCount = lineCount };
    }

    public SessionTab AdoptEditedDraft(SessionTab tab, string tempPath, string hash)
    {
        var name = $"closed-{tab.Id}-{hash}.txt";
        File.Move(tempPath, Path.Combine(_drafts, name), overwrite: true);
        return tab with { DraftRef = "standalone/" + name, DraftSha256 = hash };
    }

    public async Task SaveDraftAsync(long tabId, string content, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_drafts, $"draft-{tabId}.txt");
        await AtomicWriteAsync(path, System.Text.Encoding.UTF8.GetBytes(content), cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> LoadDraftAsync(long tabId, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_drafts, $"draft-{tabId}.txt");
        if (!File.Exists(path)) return null;
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return new System.Text.UTF8Encoding(false, true).GetString(bytes);
    }

    // Command-line registration only reads the profile. Avoid creating session and draft directories.
    internal static Task<UserSettings> LoadDefaultSettingsAsync()
    {
        var (directory, hasOverride) = DefaultProfile();
        return LoadSettingsAsync(Path.Combine(directory, "dotnet-demo"), hasOverride ? null : directory, default);
    }

    public Task<UserSettings> LoadSettingsAsync(CancellationToken cancellationToken = default) =>
        LoadSettingsAsync(_root, _hasProfileOverride ? null : _profileBaseDirectory, cancellationToken);

    private static async Task<UserSettings> LoadSettingsAsync(string root, string? legacyDirectory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, "settings.json");
        if (!File.Exists(path))
        {
            if (legacyDirectory is null) return new();
            var legacyPath = Path.Combine(legacyDirectory, "settings.json");
            if (!File.Exists(legacyPath)) return new();
            await using var legacy = File.OpenRead(legacyPath);
            try { return (await JsonSerializer.DeserializeAsync(legacy, StorageJsonContext.Default.UserSettings, cancellationToken).ConfigureAwait(false) ?? new()).Normalize(); }
            catch (JsonException ex) { throw new InvalidDataException(Ui.Text("Файл настроек RustText повреждён."), ex); }
        }
        await using var stream = File.OpenRead(path);
        try { return (await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.UserSettings, cancellationToken).ConfigureAwait(false) ?? new()).Normalize(); }
        catch (JsonException ex) { throw new InvalidDataException(Ui.Text("Файл настроек повреждён."), ex); }
    }

    public async Task SaveSettingsAsync(UserSettings settings, CancellationToken cancellationToken = default)
    {
        await _settingsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteJsonAsync(Path.Combine(_root, "settings.json"), settings.Normalize(),
                StorageJsonContext.Default.UserSettings, cancellationToken).ConfigureAwait(false);
        }
        finally { _settingsGate.Release(); }
    }

    internal async Task<List<SearchHistoryEntry>> LoadSearchHistoryAsync(CancellationToken token)
    {
        await DrainSearchHistoryAsync(token).ConfigureAwait(false);
        await _searchHistoryGate.WaitAsync(token).ConfigureAwait(false);
        try { return await ReadSearchHistoryCoreAsync(token).ConfigureAwait(false); }
        finally { _searchHistoryGate.Release(); }
    }

    internal async Task DrainSearchHistoryAsync(CancellationToken token)
    {
        Task pending;
        lock (_searchHistoryQueueLock) pending = _searchHistoryQueue;
        try { await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (Exception) when ((pending.IsFaulted || pending.IsCanceled) && !token.IsCancellationRequested)
        {
            // The individual writer reports its error. The last saved history is still readable.
        }
    }

    private async Task<List<SearchHistoryEntry>> ReadSearchHistoryCoreAsync(CancellationToken token, bool recoverCorrupt = true)
    {
        var path = Path.Combine(_root, "search-history.json");
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var history = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.ListSearchHistoryEntry, token)
                .ConfigureAwait(false) ?? [];
            var valid = new List<SearchHistoryEntry>();
            foreach (var entry in history)
            {
                if (entry?.Pattern is not { Length: > 0 and <= MaxSearchHistoryPatternLength }) continue;
                try { valid.Add(entry.Path is { } file ? entry with { Path = Path.GetFullPath(file) } : entry); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
                if (valid.Count == MaxSearchHistoryEntries) break;
            }
            return valid;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException error)
        {
            if (!recoverCorrupt)
                throw new InvalidDataException(Ui.Combine(Ui.Text("История поиска"), ": ", error.Message), error);
            return [];
        }
    }

    internal Task RecordSearchAsync(SearchHistoryEntry entry, CancellationToken token)
    {
        if (entry.Pattern.Length is 0 or > MaxSearchHistoryPatternLength) return Task.CompletedTask;
        if (entry.Path is { } file) entry = entry with { Path = Path.GetFullPath(file) };
        return QueueSearchHistoryChangeAsync(history =>
        {
            if (history.Count > 0 && history[0] == entry) return false;
            history.RemoveAll(item => item.IsFor(entry.Path, entry.DraftId) &&
                (entry.SeriesId.HasValue && item.SeriesId == entry.SeriesId ||
                    item.Pattern == entry.Pattern && item.IsRegex == entry.IsRegex && item.MatchCase == entry.MatchCase
                    && item.WholeWord == entry.WholeWord));
            history.Insert(0, entry);
            if (history.Count > MaxSearchHistoryEntries) history.RemoveAt(MaxSearchHistoryEntries);
            return true;
        }, token);
    }

    internal Task RemoveSearchHistoryAsync(IReadOnlySet<string> paths, IReadOnlySet<Guid> draftIds, CancellationToken token) =>
        QueueSearchHistoryChangeAsync(history => history.RemoveAll(item =>
            (item.Path is { } path && paths.Contains(path))
            || (item.DraftId is { } draftId && draftIds.Contains(draftId))
            || (item.OriginTabId is { } origin && draftIds.Contains(origin))) > 0, token, recoverCorrupt: false);

    private Task QueueSearchHistoryChangeAsync(Func<List<SearchHistoryEntry>, bool> change, CancellationToken token, bool recoverCorrupt = true)
    {
        lock (_searchHistoryQueueLock)
        {
            // Schedule changes in input order, including removals during encryption.
            _searchHistoryQueue = _searchHistoryQueue.ContinueWith(_ => WriteSearchHistoryAsync(change, token, recoverCorrupt),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            return _searchHistoryQueue;
        }
    }

    private async Task WriteSearchHistoryAsync(Func<List<SearchHistoryEntry>, bool> change, CancellationToken token, bool recoverCorrupt)
    {
        await _searchHistoryGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var history = await ReadSearchHistoryCoreAsync(token, recoverCorrupt).ConfigureAwait(false);
            if (!change(history)) return;
            await WriteJsonAsync(Path.Combine(_root, "search-history.json"), history,
                StorageJsonContext.Default.ListSearchHistoryEntry, token).ConfigureAwait(false);
        }
        finally { _searchHistoryGate.Release(); }
    }

    internal event Action<ShellKind, List<string>, object?>? ShellHistorySaved;

    private string ShellHistoryPath(ShellKind shell) =>
        Path.Combine(_root, shell == ShellKind.Cmd ? "cmd-history.json" : "powershell-history.json");

    internal async Task<List<string>> LoadShellHistoryAsync(ShellKind shell, CancellationToken token)
    {
        List<string> commands;
        try
        {
            await using var stream = new FileStream(ShellHistoryPath(shell), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            commands = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.ListString, token).ConfigureAwait(false) ?? [];
        }
        catch (FileNotFoundException) { return []; }
        commands.RemoveAll(command => string.IsNullOrWhiteSpace(command) || command.Length > MaxShellHistoryEntryLength);
        if (commands.Count > MaxShellHistoryEntries) commands.RemoveRange(MaxShellHistoryEntries, commands.Count - MaxShellHistoryEntries);
        return commands;
    }

    internal async Task<List<string>> RecordShellCommandAsync(ShellKind shell, string command, CancellationToken token,
        object? source = null)
    {
        await _shellHistoryGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var commands = await LoadShellHistoryAsync(shell, token).ConfigureAwait(false);
            if (commands.Count > 0 && commands[0] == command) return commands;
            commands.Insert(0, command);
            if (commands.Count > MaxShellHistoryEntries) commands.RemoveAt(MaxShellHistoryEntries);
            await WriteJsonAsync(ShellHistoryPath(shell), commands, StorageJsonContext.Default.ListString, token).ConfigureAwait(false);
            ShellHistorySaved?.Invoke(shell, commands, source);
            return commands;
        }
        finally { _shellHistoryGate.Release(); }
    }

    public async Task<IReadOnlyList<RecentFileEntry>> GetRecentFilesAsync(CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_root, "recent-files.json");
        if (!File.Exists(path))
        {
            if (_hasProfileOverride) return [];
            var legacyPath = Path.Combine(_profileBaseDirectory, "recent-files.json");
            if (!File.Exists(legacyPath)) return [];
            return await ReadLegacyRecentAsync(legacyPath, cancellationToken).ConfigureAwait(false);
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var entries = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.ListRecentFileEntry, cancellationToken).ConfigureAwait(false);
        if (entries?.Any(entry => string.IsNullOrWhiteSpace(entry?.Path)) == true)
            throw new InvalidDataException(Ui.Text("В списке недавних файлов есть запись без пути."));
        return entries ?? [];
    }

    public async Task AddRecentAsync(RecentFileEntry entry, CancellationToken cancellationToken = default)
    {
        _ = await UpdateRecentAsync(entry.Path, entry, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<RecentFileEntry>> RemoveRecentAsync(string path, CancellationToken token = default) =>
        UpdateRecentAsync(path, null, token);

    private async Task<IReadOnlyList<RecentFileEntry>> UpdateRecentAsync(string path, RecentFileEntry? replacement, CancellationToken token)
    {
        await _recentGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var entries = (await GetRecentFilesAsync(token).ConfigureAwait(false)).ToList();
            entries.RemoveAll(entry => FilePathIdentity.Comparer.Equals(entry.Path, path));
            if (replacement is not null)
            {
                entries.Insert(0, replacement with { LastWorkedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                if (entries.Count > MaxRecentFiles) entries.RemoveRange(MaxRecentFiles, entries.Count - MaxRecentFiles);
            }
            await WriteJsonAsync(Path.Combine(_root, "recent-files.json"), entries, StorageJsonContext.Default.ListRecentFileEntry, token).ConfigureAwait(false);
            return entries;
        }
        finally { _recentGate.Release(); }
    }

    public Task<JsonDocument?> ReadLegacyProfileFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (Path.GetFileName(fileName) != fileName) throw new ArgumentException(Ui.Text("Ожидалось имя файла профиля."), nameof(fileName));
        if (_hasProfileOverride) return Task.FromResult<JsonDocument?>(null);
        var path = Path.Combine(_profileBaseDirectory, fileName);
        return ReadJsonDocumentAsync(path, cancellationToken);
    }

    private static async Task<JsonDocument?> ReadJsonDocumentAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        await using var stream = File.OpenRead(path);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    private string ResolveCheckpointReference(string reference)
    {
        var full = Path.GetFullPath(Path.Combine(_checkpoints, reference.Replace('/', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(_checkpoints) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(Ui.Text("Некорректная ссылка на черновик."));
        EnsureNoReparsePoints(full, Path.GetFullPath(_checkpoints));
        return full;
    }

    private string ResolveAnyDraftReference(string reference)
    {
        if (reference.StartsWith("standalone/", StringComparison.Ordinal))
        {
            var name = reference["standalone/".Length..];
            if (Path.GetFileName(name) != name) throw new InvalidDataException(Ui.Text("Некорректная ссылка на черновик."));
            var path = Path.Combine(_drafts, name);
            EnsureNoReparsePoints(path, Path.GetFullPath(_drafts));
            return path;
        }
        if (reference.StartsWith("legacy/", StringComparison.Ordinal))
        {
            if (_hasProfileOverride) throw new InvalidDataException("Legacy profile disabled by RUSTTEXT_PROFILE_DIR.");
            var pieces = reference["legacy/".Length..].Split('/');
            if (pieces.Length != 2 || !pieces[0].StartsWith("checkpoint-", StringComparison.Ordinal)
                || !(pieces[1].StartsWith("draft-", StringComparison.Ordinal) || pieces[1].StartsWith("closed-draft-", StringComparison.Ordinal))
                || Path.GetFileName(pieces[1]) != pieces[1]) throw new InvalidDataException(Ui.Text("Некорректная legacy-ссылка на черновик."));
            var legacyRoot = Path.GetFullPath(Path.Combine(_profileBaseDirectory, "session"));
            var legacyPath = Path.GetFullPath(Path.Combine(legacyRoot, pieces[0], pieces[1]));
            EnsureNoReparsePoints(legacyPath, legacyRoot);
            return legacyPath;
        }
        return ResolveCheckpointReference(reference);
    }

    private async Task<SessionState?> ValidateSessionDraftsAsync(SessionState state, bool allowBackup, CancellationToken token)
    {
        Dictionary<SessionTab, SessionTab>? repairs = null;
        foreach (var tab in state.Tabs.Concat(state.ClosedTabs ?? []))
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(tab.DraftRef)
                || await IsValidDraftAsync(tab, token, propagateReadFailure: !allowBackup).ConfigureAwait(false)) continue;
            if (!allowBackup || !HasPrimaryDraft(tab)) return null;
            var backup = tab with { DraftRef = tab.DraftRef + ".bak" };
            if (!await IsValidDraftAsync(backup, token).ConfigureAwait(false)) return null;
            (repairs ??= [])[tab] = backup;
        }

        if (repairs is null) return state;
        SessionTab Repaired(SessionTab tab) => repairs.GetValueOrDefault(tab, tab);
        return state with { Tabs = state.Tabs.ConvertAll(Repaired), ClosedTabs = state.ClosedTabs?.ConvertAll(Repaired) };
    }

    private static bool HasPrimaryDraft(SessionTab tab) => tab.DraftSha256 is not null
        && tab.DraftRef is { } reference && reference.StartsWith("standalone/", StringComparison.Ordinal)
        && reference.EndsWith(".txt", StringComparison.Ordinal);

    private async Task<bool> IsValidDraftAsync(SessionTab tab, CancellationToken token, bool propagateReadFailure = false)
    {
        try
        {
            var path = ResolveAnyDraftReference(tab.DraftRef!);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            if (tab.DraftSha256 is null) return true;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
            return Convert.ToHexString(hash).Equals(tab.DraftSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (IsInvalidCheckpointException(error)
            && !(propagateReadFailure && IsCheckpointReadFailure(error))) { return false; }
    }

    private async Task EnsureBackupDraftAsync(SessionTab tab, CancellationToken token)
    {
        var backup = tab with { DraftRef = tab.DraftRef + ".bak" };
        var path = ResolveAnyDraftReference(backup.DraftRef!);
        var signature = GetFileSignature(path);
        if (signature.Length >= 0 && (_verifiedBackupFiles.TryGetValue(path, out var verified) && verified == signature
            || await IsValidDraftAsync(backup, token).ConfigureAwait(false)))
        {
            _verifiedBackupFiles[path] = signature;
            return;
        }

        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using var input = new FileStream(ResolveAnyDraftReference(tab.DraftRef!), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await input.CopyToAsync(output, token).ConfigureAwait(false);
                output.Flush(true);
                output.Position = 0;
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
                if (!hash.Equals(tab.DraftSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(Ui.Text("Черновик изменился во время создания резервной копии."));
            }
            File.Move(temporary, path, overwrite: true);
            _verifiedBackupFiles[path] = GetFileSignature(path);
        }
        finally { File.Delete(temporary); }
    }

    private async Task<SessionState?> ReadCheckpointAsync(string pointerPath, CancellationToken cancellationToken)
    {
        try
        {
            var manifest = await FindCheckpointManifestAsync(pointerPath, cancellationToken).ConfigureAwait(false);
            return manifest is null ? null : await ReadSessionManifestAsync(manifest, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsInvalidCheckpointException(error) && !IsCheckpointReadFailure(error))
        {
            return null;
        }
    }

    private async Task<string?> FindCheckpointManifestAsync(string pointerPath, CancellationToken token)
    {
        if (!File.Exists(pointerPath)) return null;
        var name = (await File.ReadAllTextAsync(pointerPath, token).ConfigureAwait(false)).Trim();
        return Path.GetFileName(name) == name && name.StartsWith("checkpoint-", StringComparison.Ordinal)
            ? Path.Combine(_checkpoints, name, "manifest.json") : null;
    }

    private static async Task<SessionState?> ReadSessionManifestAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var state = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.SessionState, token).ConfigureAwait(false);
        return state?.Tabs is not null ? state : null;
    }

    public async Task RemoveHistoryFromPreviousCheckpointAsync(long tabId, bool removeBackupDraft, CancellationToken token = default)
    {
        using var writerLock = AcquireSessionLock();
        var previous = Path.Combine(_checkpoints, "previous.json");
        var manifest = await FindCheckpointManifestAsync(previous, token).ConfigureAwait(false);
        if (!File.Exists(manifest)) return;
        EnsureNoReparsePoints(manifest, Path.GetFullPath(_checkpoints));
        if (await ReadSessionManifestAsync(manifest, token).ConfigureAwait(false) is not { } backup) return;

        var closed = backup.ClosedTabs?.Where(tab => tab.Id != tabId).ToList();
        var tabs = removeBackupDraft ? backup.Tabs.Where(tab => tab.Id != tabId).ToList() : backup.Tabs;
        if (tabs.Count == backup.Tabs.Count && closed?.Count == backup.ClosedTabs?.Count) return;

        var active = backup.Active - backup.Tabs.Take(backup.Active).Count(tab => removeBackupDraft && tab.Id == tabId);
        backup = backup with { Tabs = tabs, ClosedTabs = closed, Active = Math.Clamp(active, 0, Math.Max(0, tabs.Count - 1)) };
        await WriteJsonAsync(manifest, backup, StorageJsonContext.Default.SessionState, token).ConfigureAwait(false);
        await PruneUnreferencedDraftsAsync(Path.Combine(_checkpoints, "latest.json"), previous, token).ConfigureAwait(false);
        if (_cachedSessionWasLatest) CacheSession(_cachedSession, isLatest: true);
    }

    // Encryption has already committed the text elsewhere. Do not rotate an old plaintext
    // checkpoint into the fallback, and do not touch the other tabs' drafts.
    public async Task<IReadOnlyList<SessionTab>> RemoveTabHistoryAsync(IReadOnlySet<long> tabIds, Predicate<SessionTab> removeClosed,
        CancellationToken token)
    {
        using var writerLock = AcquireSessionLock();
        if (CheckpointReadBlocked)
            throw new InvalidDataException(Ui.Text("Не удалось проверить сеанс. История оставлена без изменений."));
        var latest = Path.Combine(_checkpoints, "latest.json");
        var previous = Path.Combine(_checkpoints, "previous.json");
        _hasCachedSession = _cachedSessionWasLatest = false;
        var removedDrafts = new List<SessionTab>();
        foreach (var pointer in new[] { latest, previous })
        {
            if (!File.Exists(pointer)) continue;
            var manifest = await FindCheckpointManifestAsync(pointer, token).ConfigureAwait(false)
                ?? throw new InvalidDataException(Ui.Text("Не удалось найти контрольную точку для очистки истории."));
            EnsureNoReparsePoints(manifest, Path.GetFullPath(_checkpoints));
            var state = await ReadSessionManifestAsync(manifest, token).ConfigureAwait(false)
                ?? throw new InvalidDataException(Ui.Text("Не удалось прочитать контрольную точку для очистки истории."));
            var tabs = state.Tabs.FindAll(tab => !tabIds.Contains(tab.Id));
            var closed = state.ClosedTabs?.FindAll(tab => !removeClosed(tab));
            var detached = state.DetachedDrafts?.Where(pair => !tabIds.Contains(pair.Key)).ToDictionary();
            if (tabs.Count == state.Tabs.Count && closed?.Count == state.ClosedTabs?.Count
                && detached?.Count == state.DetachedDrafts?.Count) continue;

            var active = state.Active - state.Tabs.Take(state.Active).Count(tab => tabIds.Contains(tab.Id));
            var cleaned = state with
            {
                Tabs = tabs,
                ClosedTabs = closed,
                Active = Math.Clamp(active, 0, Math.Max(0, tabs.Count - 1)),
                Layout = ForgetLayoutTabs(state.Layout),
                DetachedDrafts = detached,
                OutgoingDraftIds = state.OutgoingDraftIds?.Where(pair => !tabIds.Contains(pair.Key)).ToDictionary(),
                DestinationBranches = state.DestinationBranches?.Where(pair => !tabIds.Contains(pair.Key)).ToDictionary(),
                DestinationHandoffs = state.DestinationHandoffs?.Where(pair => !tabIds.Contains(pair.Key)).ToDictionary()
            };
            await WriteJsonAsync(manifest, cleaned, StorageJsonContext.Default.SessionState, token).ConfigureAwait(false);
            removedDrafts.AddRange(state.Tabs.Where(tab => tabIds.Contains(tab.Id) && tab.DraftSha256 is not null));
            removedDrafts.AddRange((state.ClosedTabs ?? []).Where(tab => removeClosed(tab) && tab.DraftSha256 is not null));
        }
        await PruneUnreferencedDraftsAsync(latest, previous, token, tabIds).ConfigureAwait(false);
        return removedDrafts;

        WorkspaceLayout? ForgetLayoutTabs(WorkspaceLayout? layout) => layout is null ? null : layout with
        {
            Tabs = layout.Tabs?.Where(id => !tabIds.Contains(id)).ToArray(),
            ActiveTab = layout.ActiveTab is { } id && !tabIds.Contains(id) ? id : null,
            First = ForgetLayoutTabs(layout.First),
            Second = ForgetLayoutTabs(layout.Second)
        };
    }

    private static bool IsInvalidCheckpointException(Exception error) =>
        error is IOException or InvalidDataException or JsonException or InvalidOperationException or FormatException or ArgumentException
            or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException;

    private static bool IsCheckpointReadFailure(Exception error) =>
        error is (IOException and not (FileNotFoundException or DirectoryNotFoundException))
            or UnauthorizedAccessException or System.Security.SecurityException;

    private static void EnsureNoReparsePoints(string path, string root)
    {
        var current = path;
        while (current.Length >= root.Length)
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(Ui.Text("Ссылка на черновик проходит через символьную ссылку."));
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) return;
            var parent = Path.GetDirectoryName(current);
            if (parent is null) break;
            current = parent;
        }
        throw new InvalidDataException(Ui.Text("Ссылка на черновик вышла за пределы хранилища."));
    }

    private async Task<SessionTab> PreserveDraftReferenceAsync(
        SessionTab tab,
        SessionTab? fallback,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(tab.DraftRef))
        {
            return tab;
        }

        if (fallback is { DraftRef: not null, DraftSha256: not null }
            && string.Equals(tab.DraftRef, fallback.DraftRef, StringComparison.Ordinal)
            && string.Equals(tab.DraftSha256, fallback.DraftSha256, StringComparison.OrdinalIgnoreCase)
            && HasPrimaryDraft(tab))
        {
            return tab;
        }

        if (await TryPreserveDraftAsync(tab, token).ConfigureAwait(false) is { } preserved)
        {
            return preserved;
        }

        if (fallback is not null && await TryPreserveDraftAsync(fallback, token).ConfigureAwait(false) is { } recovered)
        {
            return tab with { DraftRef = recovered.DraftRef, DraftSha256 = recovered.DraftSha256 };
        }

        throw new InvalidDataException(Ui.Text("Не удалось сохранить черновик из текущей или резервной контрольной точки."));
    }

    private static async Task<(string TemporaryPath, string Hash, long LineCount)> WriteDraftStreamAsync(
        string checkpoint,
        long tabId,
        Func<TextReader> openReader,
        bool countLines,
        CancellationToken token)
    {
        var temporary = Path.Combine(checkpoint, $"draft-{tabId}-{Guid.NewGuid():N}.tmp");
        var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var encoder = encoding.GetEncoder();
        var chars = new char[32 * 1024];
        var bytes = new byte[encoding.GetMaxByteCount(chars.Length)];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long lineBreakCount = 0;
        var hasCharacters = false;
        var lastCharacter = '\0';
        try
        {
            using var reader = openReader();
            await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
            while (true)
            {
                var read = await reader.ReadAsync(chars.AsMemory(), token).ConfigureAwait(false);
                var flush = read == 0;
                if (countLines && !flush)
                {
                    lineBreakCount += CountDraftBreaks(chars.AsSpan(0, read), lastCharacter == '\r');
                    hasCharacters = true;
                    lastCharacter = chars[read - 1];
                }
                encoder.Convert(chars, 0, read, bytes, 0, bytes.Length, flush,
                    out _, out var bytesUsed, out var completed);
                if (bytesUsed > 0)
                {
                    hash.AppendData(bytes, 0, bytesUsed);
                    await output.WriteAsync(bytes.AsMemory(0, bytesUsed), token).ConfigureAwait(false);
                }
                if (flush && completed) break;
            }
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            var lineCount = lineBreakCount + (hasCharacters && lastCharacter is not ('\r' or '\n') ? 1 : 0);
            return (temporary, Convert.ToHexString(hash.GetHashAndReset()), lineCount);
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            throw;
        }
    }

    private static int CountDraftBreaks(ReadOnlySpan<char> chunk, bool previousCarriageReturn)
    {
        if (!chunk.Contains('\r'))
            return chunk.Count('\n') - (previousCarriageReturn && chunk[0] == '\n' ? 1 : 0);

        var count = 0;
        foreach (var c in chunk)
        {
            if (c == '\r' || (c == '\n' && !previousCarriageReturn)) count++;
            previousCarriageReturn = c == '\r';
        }
        return count;
    }

    private Task<(string Reference, string Hash)> MoveToStableDraftAsync(string temporary, long tabId, string hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = $"session-{tabId}-{hash}.txt";
        File.Move(temporary, Path.Combine(_drafts, name), overwrite: true);
        return Task.FromResult(("standalone/" + name, hash));
    }

    private async Task PruneUnreferencedDraftsAsync(string latest, string previous, CancellationToken token,
        IReadOnlySet<long>? tabIds = null)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pointer in new[] { latest, previous })
        {
            if (!File.Exists(pointer)) continue;
            var checkpointName = (await File.ReadAllTextAsync(pointer, token).ConfigureAwait(false)).Trim();
            if (Path.GetFileName(checkpointName) != checkpointName || !checkpointName.StartsWith("checkpoint-", StringComparison.Ordinal)) continue;
            var manifest = Path.Combine(_checkpoints, checkpointName, "manifest.json");
            if (!File.Exists(manifest)) continue;
            await using var stream = File.OpenRead(manifest);
            var state = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.SessionState, token).ConfigureAwait(false);
            if (state is null) continue;
            foreach (var tab in (state.Tabs ?? []).Concat(state.ClosedTabs ?? []))
            {
                if (tab.DraftRef is not { } reference) continue;
                try
                {
                    var path = ResolveAnyDraftReference(reference);
                    referenced.Add(path);
                    if (pointer == previous && HasPrimaryDraft(tab)) referenced.Add(path + ".bak");
                }
                catch (Exception error) when (IsInvalidCheckpointException(error)) { }
            }
        }

        var root = Path.GetFullPath(_drafts) + Path.DirectorySeparatorChar;
        foreach (var file in new DirectoryInfo(_drafts).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            var prefix = file.Name.StartsWith("session-", StringComparison.Ordinal) ? "session-"
                : file.Name.StartsWith("closed-", StringComparison.Ordinal) ? "closed-" : null;
            if (prefix is null) continue;
            if (tabIds is not null)
            {
                var suffix = file.Name.AsSpan(prefix.Length);
                var separator = suffix.IndexOf('-');
                if (separator < 0 || !long.TryParse(suffix[..separator], out var id) || !tabIds.Contains(id)) continue;
                EnsureNoReparsePoints(file.FullName, Path.GetFullPath(_drafts));
            }
            var fullPath = Path.GetFullPath(file.FullName);
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || referenced.Contains(fullPath)) continue;
            try { file.Delete(); _verifiedBackupFiles.Remove(fullPath); }
            catch (Exception error) when (tabIds is null && error is (IOException or UnauthorizedAccessException)) { }
        }
    }

    private async Task<SessionTab?> TryPreserveDraftAsync(SessionTab tab, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(tab.DraftRef)) return null;
        string source;
        try
        {
            source = ResolveAnyDraftReference(tab.DraftRef);
            var attributes = File.GetAttributes(source);
            if ((attributes & FileAttributes.Directory) != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or ArgumentException)
        {
            return null;
        }

        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
        var sha = Convert.ToHexString(hash);
        if (tab.DraftSha256 is not null && !sha.Equals(tab.DraftSha256, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (HasPrimaryDraft(tab)) return tab;
        var name = $"session-{tab.Id}-{sha}.txt";
        var destination = Path.Combine(_drafts, name);
        var saved = tab with { DraftRef = "standalone/" + name, DraftSha256 = sha };
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return saved;

        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        input.Position = 0;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await input.CopyToAsync(output, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                output.Flush(true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            throw;
        }
        return saved;
    }

    private async Task<SessionState?> LoadLegacySessionAsync(CancellationToken token)
    {
        if (_hasProfileOverride) return null;
        var legacySession = Path.Combine(_profileBaseDirectory, "session");
        if (!Directory.Exists(legacySession)) return null;
        foreach (var directory in new DirectoryInfo(legacySession).GetDirectories("checkpoint-*", SearchOption.TopDirectoryOnly).OrderByDescending(d => d.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var path = Path.Combine(directory.FullName, "manifest.json");
            try
            {
                await using var stream = File.OpenRead(path);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                var root = document.RootElement;
                if (!root.TryGetProperty("version", out var version) || version.GetInt32() != 1 || !root.TryGetProperty("state", out var rawState)) continue;
                if (!await VerifyLegacyDraftsAsync(directory.FullName, root, "drafts", "draft-", token).ConfigureAwait(false)
                    || !await VerifyLegacyDraftsAsync(directory.FullName, root, "closed_drafts", "closed-draft-", token).ConfigureAwait(false)) continue;
                var openDrafts = GetDraftReferences(root, "drafts", "draft-");
                var closedDrafts = GetDraftReferences(root, "closed_drafts", "closed-draft-");
                var state = ParseLegacyState(rawState, directory.Name, openDrafts, closedDrafts);
                return state;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or FormatException or ArgumentException) { }
        }
        return null;
    }

    private static async Task<bool> VerifyLegacyDraftsAsync(string directory, JsonElement manifest, string property, string prefix, CancellationToken token)
    {
        if (!manifest.TryGetProperty(property, out var infos) || infos.ValueKind != JsonValueKind.Array) return true;
        var index = 0;
        foreach (var info in infos.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (info.ValueKind == JsonValueKind.Null) { index++; continue; }
            if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("bytes", out var lengthValue) || !lengthValue.TryGetInt64(out var expectedLength)) return false;
            var path = Path.Combine(directory, prefix + index + ".txt");
            if (!File.Exists(path) || new FileInfo(path).Length != expectedLength) return false;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            uint crc = 0xFFFFFFFF;
            long readTotal = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                sha.AppendData(buffer, 0, read);
                readTotal += read;
                for (var j = 0; j < read; j++)
                {
                    crc ^= buffer[j];
                    for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
                }
            }
            if (readTotal != expectedLength) return false;
            var actualSha = Convert.ToHexString(sha.GetHashAndReset());
            if (info.TryGetProperty("sha256", out var shaValue) && shaValue.ValueKind == JsonValueKind.String)
            {
                if (!string.Equals(actualSha, shaValue.GetString(), StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (info.TryGetProperty("checksum", out var checksum) && checksum.TryGetUInt32(out var expectedCrc) && ~crc != expectedCrc) return false;
            index++;
        }
        return true;
    }

    private static Dictionary<int, (string Ref, string? Hash)> GetDraftReferences(JsonElement manifest, string property, string prefix)
    {
        var result = new Dictionary<int, (string, string?)>();
        if (!manifest.TryGetProperty(property, out var items) || items.ValueKind != JsonValueKind.Array) return result;
        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var hash = item.TryGetProperty("sha256", out var digest) && digest.ValueKind == JsonValueKind.String ? digest.GetString() : null;
                result[index] = (prefix + index + ".txt", hash);
            }
            index++;
        }
        return result;
    }

    private static SessionState ParseLegacyState(JsonElement state, string checkpoint, Dictionary<int, (string Ref, string? Hash)> drafts, Dictionary<int, (string Ref, string? Hash)> closedDrafts)
    {
        var wrap = TryBool(state, "wrap");
        var tabs = ApplyLegacyLogDefaults(ParseTabs(state, "tabs", checkpoint, drafts, "draft-"), wrap);
        var closed = ApplyLegacyLogDefaults(ParseTabs(state, "closed", checkpoint, closedDrafts, "closed-draft-"), wrap);
        var active = TryInt(state, "active", 0);
        var window = state.TryGetProperty("window", out var w) ? w : default;
        var layout = state.TryGetProperty("layout", out var layoutValue) && layoutValue.ValueKind == JsonValueKind.Object ? ParseLegacyLayout(layoutValue) : null;
        var activeGroup = state.TryGetProperty("layout", out var legacyLayout) && legacyLayout.ValueKind == JsonValueKind.Object ? TryLong(legacyLayout, "focused", 0) : (long?)null;
        return new(tabs, closed, Math.Clamp(active, 0, Math.Max(0, tabs.Count - 1)), TryDouble(window, "width", 1100), TryDouble(window, "height", 760), TryBool(window, "maximized"), wrap, TryDouble(state, "font_size", 14), layout, activeGroup);
    }

    private static List<SessionTab> ApplyLegacyLogDefaults(List<SessionTab> tabs, bool wrap) =>
        tabs.Select(tab => tab.Log is { } log ? tab with { Log = log with { Encoding = tab.Encoding, WordWrap = wrap } } : tab).ToList();

    private static List<SessionTab> ParseTabs(JsonElement state, string property, string checkpoint, Dictionary<int, (string Ref, string? Hash)> drafts, string draftPrefix)
    {
        var result = new List<SessionTab>();
        if (!state.TryGetProperty(property, out var items) || items.ValueKind != JsonValueKind.Array) return result;
        foreach (var (item, index) in items.EnumerateArray().Select((value, index) => (value, index)))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var format = item.TryGetProperty("format", out var f) ? f : default;
            var encodingText = TryString(format, "encoding", "Utf8");
            var encoding = encodingText switch { "Utf8Bom" => TextEncodingKind.Utf8Bom, "Utf16Le" => TextEncodingKind.Utf16LittleEndian, "Utf16Be" => TextEncodingKind.Utf16BigEndian, "Windows1251" => TextEncodingKind.Windows1251, _ => TextEncodingKind.Utf8 };
            var endingText = TryString(format, "endings", "Lf");
            var ending = endingText switch { "CrLf" => LineEndingKind.CrLf, "Cr" => LineEndingKind.Cr, "Mixed" => LineEndingKind.Mixed, _ => LineEndingKind.Lf };
            string? file = null;
            if (item.TryGetProperty("file", out var fileValue) && fileValue.ValueKind == JsonValueKind.Object && fileValue.TryGetProperty("path", out var fp)) file = fp.GetString();
            var range = item.TryGetProperty("selection", out var selection) ? selection : default;
            var start = TryInt(range, "start", 0); var end = TryInt(range, "end", start);
            var draft = drafts.TryGetValue(index, out var d) ? d : default;
            LogTabState? logState = null;
            if (item.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    logState = JsonSerializer.Deserialize(log, StorageJsonContext.Default.LogTabState);
                }
                catch (JsonException)
                {
                }

                logState ??= new LogTabState(
                    Offset: TryLong(log, "offset", 0),
                    HiddenOffset: TryLong(log, "hidden", 0),
                    FollowEnd: TryBool(log, "follow_end"),
                    AutoRefresh: !log.TryGetProperty("auto_refresh", out var autoRefresh) || autoRefresh.ValueKind == JsonValueKind.True);
                logState = logState with { Encoding = encoding, HiddenOffset = TryLong(log, "hidden", logState.HiddenOffset) };
            }
            result.Add(new SessionTab(TryLong(item, "id", index + 1), file, encoding, start, Math.Max(0, end - start), TryBool(item, "reversed"), ReadLegacyScroll(item, 0), ReadLegacyScroll(item, 1), draft.Ref is null ? null : $"legacy/{checkpoint}/{draftPrefix}{index}.txt", draft.Hash, TryLongNullable(item, "log", "offset"), TryLongDirectNullable(item, "line_count"), TryLongDirectNullable(item, "last_worked_ms"), ending, Log: logState)
            {
                JsonValidationDisabled = TryBool(item, "json_validation_disabled"),
                LegacyStamp = ReadLegacyStamp(fileValue),
                SelectionUsesUtf8 = true
            });
        }
        return result;
    }

    private static LegacyFileStamp? ReadLegacyStamp(JsonElement file)
    {
        if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Object || TryLongDirectNullable(version, "bytes") is not { } length
            || ReadLegacyTime(version, "modified") is not { } modified)
        {
            return null;
        }

        return new LegacyFileStamp(length, modified, ReadLegacyTime(version, "created"));
    }

    private static DateTime? ReadLegacyTime(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object
            || TryLongDirectNullable(value, "secs_since_epoch") is not { } seconds)
        {
            return null;
        }

        var nanos = TryLong(value, "nanos_since_epoch", 0);
        return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(nanos / 100L);
    }

    private static WorkspaceLayout? ParseLegacyLayout(JsonElement value)
    {
        if (!value.TryGetProperty("root", out var root)) return null;
        var focused = TryLong(value, "focused", 1);
        return ConvertLayoutNode(root, focused);
    }

    private static WorkspaceLayout? ConvertLayoutNode(JsonElement node, long focused)
    {
        var id = TryLong(node, "id", focused);
        if (node.TryGetProperty("group", out var group) && group.ValueKind == JsonValueKind.Object)
        {
            var tabs = group.TryGetProperty("documents", out var docs) && docs.ValueKind == JsonValueKind.Array ? docs.EnumerateArray().Select(e => e.GetInt64()).ToArray() : [];
            long? active = group.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt64() : null;
            return new(id, tabs, active);
        }
        if (node.TryGetProperty("split", out var split) && split.ValueKind == JsonValueKind.Object)
        {
            var axis = TryString(split, "axis", "Horizontal");
            var ratio = TryDouble(split, "ratio", 0.5);
            var first = split.TryGetProperty("first", out var left) ? ConvertLayoutNode(left, focused) : null;
            var second = split.TryGetProperty("second", out var right) ? ConvertLayoutNode(right, focused) : null;
            return new(id, Split: axis, Ratio: ratio, First: first, Second: second);
        }
        return new(id);
    }

    private async Task<IReadOnlyList<RecentFileEntry>> ReadLegacyRecentAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Array) return [];
        var results = new List<RecentFileEntry>();
        foreach (var entry in json.RootElement.EnumerateArray().Take(MaxRecentFiles))
        {
            var filePath = TryString(entry, "path", ""); if (filePath.Length == 0) continue;
            TextEncodingKind? enc = TryBool(entry, "windows_1251") ? TextEncodingKind.Windows1251 : null;
            var position = entry.TryGetProperty("position", out var p) ? p : default;
            var range = position.ValueKind == JsonValueKind.Object && position.TryGetProperty("selection", out var sel) ? sel : default;
            var start = LegacyByteIndex(range, "start", 0);
            var end = LegacyByteIndex(range, "end", start);
            var length = Math.Max(0, end - start);
            var log = ReadLegacyLogBookmark(position);
            if (log is not null)
            {
                log = log with { Encoding = enc };
            }

            results.Add(new RecentFileEntry(
                filePath,
                enc,
                TryBool(entry, "view_as_log"),
                start,
                length,
                log?.Offset ?? TryLongNullable(position, "log", "offset"),
                TryLongDirectNullable(entry, "line_count"),
                TryLongDirectNullable(entry, "last_worked_ms"),
                TryBool(position, "reversed"),
                ReadLegacyScroll(position, 0),
                ReadLegacyScroll(position, 1),
                TryBool(position, "json_validation_disabled"),
                log,
                SelectionUsesUtf8: true));
        }
        return results;
    }

    private static LogTabState? ReadLegacyLogBookmark(JsonElement position)
    {
        if (position.ValueKind != JsonValueKind.Object || !position.TryGetProperty("log", out var log)
            || log.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            var state = JsonSerializer.Deserialize(log, StorageJsonContext.Default.LogTabState);
            return state is null ? null : state with { HiddenOffset = TryLong(log, "hidden", state.HiddenOffset) };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int LegacyByteIndex(JsonElement range, string name, int fallback)
    {
        var start = Math.Clamp(TryLong(range, name, fallback), 0, int.MaxValue);
        return (int)start;
    }

    private static double ReadLegacyScroll(JsonElement item, int index)
    {
        var offset = TryArrayDouble(item, "scroll", index);
        return double.IsFinite(offset) ? Math.Max(0, -offset) : 0;
    }

    private static string TryString(JsonElement element, string name, string fallback) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    private static bool TryBool(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True;
    private static int TryInt(JsonElement element, string name, int fallback) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : fallback;
    private static long TryLong(JsonElement element, string name, long fallback) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : fallback;
    private static double TryDouble(JsonElement element, string name, double fallback) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : fallback;
    private static double TryArrayDouble(JsonElement element, string name, int index) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > index ? value[index].GetDouble() : 0;
    private static long? TryLongDirectNullable(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed) ? parsed : null;
    private static long? TryLongNullable(JsonElement element, string parent, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(parent, out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var number) && number.TryGetInt64(out var parsed) ? parsed : null;

    private FileStream AcquireSessionLock()
    {
        var stream = new FileStream(Path.Combine(_checkpoints, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try { stream.Lock(0, 1); return stream; }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task WriteJsonAsync<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        await AtomicWriteAsync(path, bytes, token).ConfigureAwait(false);
    }

    internal static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new IOException(Ui.Text("Некорректный путь."));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.pending");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false); await stream.FlushAsync(token).ConfigureAwait(false); stream.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { try { File.Delete(temporary); } catch (FileNotFoundException) { } }
    }
}

internal static class SettingsExtensions
{
    internal static UserSettings Normalize(this UserSettings settings) => settings with
    {
        Language = Ui.Normalize(settings.Language),
        GlassIntensity = settings.GlassEnabled == false ? 0 : Math.Clamp(settings.GlassIntensity, 0, 100),
        GlassEnabled = null,
        UntitledTabLimit = Math.Clamp(settings.UntitledTabLimit, 1, 200),
        MaxTabRows = settings.MaxTabRows == 0 ? 0 : Math.Max(UserSettings.MinimumTabRows, settings.MaxTabRows),
        RecentFileLimit = Math.Clamp(settings.RecentFileLimit, 1, 100),
        VersionExcludedPaths = settings.VersionExcludedPaths is { Length: > 0 } paths
            ? paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(FilePathIdentity.Comparer).ToArray() : null,
        VersionFileLimitBytes = Math.Clamp(settings.VersionFileLimitBytes, 0, 50 * 1024 * 1024),
        VersionTotalLimitBytes = Math.Clamp(settings.VersionTotalLimitBytes, 0, 1024L * 1024 * 1024),
        ArchiveClosedDraftAfterMinutes = Math.Clamp(settings.ArchiveClosedDraftAfterMinutes, 0, 525_600),
        ArchivedDraftRetentionDays = Math.Clamp(settings.ArchivedDraftRetentionDays, 0, 3650),
        FontSize = settings.FontSize is { } fontSize ? Math.Clamp(fontSize, 8, 48) : null,
        WorkspaceStartupMode = Enum.IsDefined(settings.WorkspaceStartupMode) ? settings.WorkspaceStartupMode : WorkspaceStartupMode.LastUsed,
        WorkspaceHistoryLimit = settings.WorkspaceHistoryLimit < -1
            ? UserSettings.DefaultWorkspaceHistoryLimit
            : Math.Clamp(settings.WorkspaceHistoryLimit, -1, UserSettings.MaximumWorkspaceHistoryLimit),
        StartupWorkspaceId = string.IsNullOrWhiteSpace(settings.StartupWorkspaceId) ? null : settings.StartupWorkspaceId
    };
}

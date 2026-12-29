using System.IO.Compression;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RustText.Demo;

internal sealed class DraftArchiveService
{
    private const string DraftPayloadName = "draft.txt";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _archiveDirectory;
    private readonly string _draftDirectory;
    private readonly string _indexPath;
    private readonly SemaphoreSlim _gate;
    // Only index metadata. Reading history must never extract a draft.
    public IReadOnlyList<DraftArchiveEntry> HistoryEntries => _historyEntries;
    private volatile DraftArchiveEntry[] _historyEntries = [];

    public DraftArchiveService(string profileRoot)
    {
        _archiveDirectory = Path.Combine(profileRoot, "drafts-archive");
        _draftDirectory = Path.Combine(profileRoot, "drafts");
        _indexPath = Path.Combine(_archiveDirectory, "index.json");
        _gate = Gates.GetOrAdd(_archiveDirectory, static _ => new SemaphoreSlim(1, 1));
        Directory.CreateDirectory(_archiveDirectory);
        Directory.CreateDirectory(_draftDirectory);
    }

    public async Task<IReadOnlyList<DraftArchiveEntry>> GetEntriesAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return _historyEntries = (await ReadIndexAsync(token).ConfigureAwait(false)).Entries.ToArray(); }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<DraftArchiveEntry>> GetLocalEntriesAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            return index.Entries.Where(entry => index.ImportedIds?.Contains(entry.Id) != true).ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<DraftArchiveEntry> ArchiveAsync(
        SessionTab tab,
        string draftPath,
        CancellationToken token = default)
    {
        if (tab.Path is not null || tab.DraftRef is null)
            throw new InvalidDataException(Ui.Text("Архивировать можно только закрытый черновик с сохранённым текстом."));

        await _gate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        string? archivePath = null;
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            var entries = index.Entries;
            bool SameLocalDraft(DraftArchiveEntry candidate) => index.ImportedIds?.Contains(candidate.Id) != true
                && candidate.Tab.Id == tab.Id && candidate.Tab.SearchDraftId == tab.SearchDraftId
                && candidate.ClosedAtMs == tab.ClosedAtMs
                && (tab.DraftSha256 is null || candidate.Sha256.Equals(tab.DraftSha256, StringComparison.OrdinalIgnoreCase));
            var existing = entries.FirstOrDefault(SameLocalDraft);
            if (existing is not null && await IsValidArchiveAsync(existing, token).ConfigureAwait(false))
            {
                var sourceHash = await HashFileAsync(draftPath, token).ConfigureAwait(false);
                if (!sourceHash.Equals(existing.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(Ui.Text("Сохранённый черновик изменился после архивации. Исходный текст оставлен в истории."));
                return existing;
            }

            var id = Guid.NewGuid().ToString("N");
            archivePath = Path.Combine(_archiveDirectory, id + ".zip");
            temporary = Path.Combine(_archiveDirectory, id + ".tmp");
            var (bytes, hash) = await WriteArchiveAsync(draftPath, temporary, token).ConfigureAwait(false);
            if (tab.DraftSha256 is not null && !hash.Equals(tab.DraftSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Ui.Text("Контрольная сумма черновика не совпала. Исходный текст сохранён."));

            var entry = new DraftArchiveEntry(id, tab, tab.ClosedAtMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                bytes, hash, ReadDisplayName(draftPath, tab), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (!await VerifyArchiveFileAsync(temporary, entry.Bytes, entry.Sha256, token).ConfigureAwait(false))
                throw new InvalidDataException(Ui.Text("Проверка сжатого архива не пройдена. Исходный текст сохранён."));
            File.Move(temporary, archivePath);
            temporary = null;
            var staleArchives = entries.Where(SameLocalDraft).ToArray();
            entries.RemoveAll(candidate => staleArchives.Any(stale => stale.Id == candidate.Id));
            entries.Insert(0, entry);
            await WriteIndexAsync(index, token).ConfigureAwait(false);
            foreach (var stale in staleArchives) TryDelete(ArchivePath(stale.Id));
            return entry;
        }
        catch
        {
            if (temporary is not null) TryDelete(temporary);
            if (archivePath is not null) TryDelete(archivePath);
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task CopyEntryToAsync(
        DraftArchiveEntry entry,
        DraftArchiveService destination,
        CancellationToken token = default,
        bool handoff = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(destination);
        string? temporary = null;
        DraftArchiveEntry source;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var entries = (await ReadIndexAsync(token).ConfigureAwait(false)).Entries;
            source = entries.FirstOrDefault(candidate => candidate.Id == entry.Id)
                ?? throw new FileNotFoundException(Ui.Text("Архивный черновик уже удалён."));
            if (source.Bytes != entry.Bytes
                || !source.Sha256.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Ui.Text("Архивный черновик изменился после открытия списка."));
            if (source.Tab.Path is not null || source.Tab.DraftRef is null)
                throw new InvalidDataException(Ui.Text("Запись архива не содержит закрытый черновик."));

            temporary = Path.Combine(destination._archiveDirectory, $"copy-{Guid.NewGuid():N}.tmp");
            await CopyFileAsync(ArchivePath(source.Id), temporary, token).ConfigureAwait(false);
        }
        catch
        {
            if (temporary is not null) TryDelete(temporary);
            throw;
        }
        finally { _gate.Release(); }

        try
        {
            if (!await VerifyArchiveFileAsync(temporary!, source.Bytes, source.Sha256, token).ConfigureAwait(false))
                throw new InvalidDataException(Ui.Text("Копия архивного черновика не прошла проверку."));
            var receipt = await destination.CommitCopiedEntryAsync(source, temporary!, handoff, token).ConfigureAwait(false);
            if (receipt is not null)
            {
                if (receipt != source.DeliveredTo)
                    await RecordDeliveryAsync(source, receipt, token).ConfigureAwait(false);
                await destination.ClearReceiptAsync(source.Id, receipt, token).ConfigureAwait(false);
            }
        }
        finally { TryDelete(temporary!); }
    }

    // The receiving index and the sender's acknowledgement are separate commits.
    // Never hold both archive gates at the same time.
    private async Task RecordDeliveryAsync(DraftArchiveEntry source, ArchiveRevision receipt, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            var slot = index.Entries.FindIndex(entry => entry.Id == source.Id);
            if (slot < 0 || !SameArchiveContent(index.Entries[slot], source)) return;
            index.Entries[slot] = source with { DeliveredTo = receipt };
            await WriteIndexAsync(index, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task ClearReceiptAsync(string id, ArchiveRevision receipt, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            if (index.Revision?.ArchiveId != receipt.ArchiveId || index.PendingReceipts is not { } pending
                || pending.GetValueOrDefault(id) != receipt.Sequence) return;
            pending.Remove(id);
            await WriteIndexAsync(index with { PendingReceipts = pending.Count == 0 ? null : pending }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<ArchiveRevision?> CommitCopiedEntryAsync(
        DraftArchiveEntry copied,
        string stagedArchive,
        bool handoff,
        CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        var archivePath = ArchivePath(copied.Id);
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            var entries = index.Entries;
            var existing = entries.FirstOrDefault(candidate => candidate.Id == copied.Id);
            if (existing is not null && (!SameArchiveContent(existing, copied)
                || !await IsValidArchiveAsync(existing, token).ConfigureAwait(false)))
                throw new InvalidDataException(Ui.Text("В целевом архиве уже есть другой черновик с таким идентификатором."));

            // A restore, deletion or expiry can consume the ZIP before the sender
            // acknowledges it. Resume that exact commit, even after a restart.
            if (handoff && index.Revision is { } current)
            {
                if (index.PendingReceipts?.TryGetValue(copied.Id, out var sequence) == true)
                    return current with { Sequence = sequence };
                if (copied.DeliveredTo is { } sent && sent.ArchiveId == current.ArchiveId
                    && (current.Sequence > sent.Sequence || existing is not null && current.Sequence == sent.Sequence))
                    return null;
            }
            if (existing is not null)
                return handoff ? await WriteIndexAsync(index, token, copied.Id).ConfigureAwait(false) : null;

            if (File.Exists(archivePath))
            {
                if (!await VerifyArchiveFileAsync(archivePath, copied.Bytes, copied.Sha256, token).ConfigureAwait(false))
                    throw new InvalidDataException(Ui.Text("В целевом архиве уже есть файл с таким идентификатором."));
            }
            else
            {
                File.Move(stagedArchive, archivePath);
            }

            entries.Insert(0, copied with { DeliveredTo = null });
            index = index with { ImportedIds = index.ImportedIds ?? [] };
            index.ImportedIds.Add(copied.Id);
            var revision = await WriteIndexAsync(index, token, handoff ? copied.Id : null).ConfigureAwait(false);
            return handoff ? revision : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool SameArchiveContent(DraftArchiveEntry left, DraftArchiveEntry right) =>
        left.Id == right.Id
        && left.ClosedAtMs == right.ClosedAtMs
        && left.ArchivedAtMs == right.ArchivedAtMs
        && left.Bytes == right.Bytes
        && left.Sha256.Equals(right.Sha256, StringComparison.OrdinalIgnoreCase)
        && left.DisplayName == right.DisplayName
        && JsonSerializer.SerializeToUtf8Bytes(left.Tab, StorageJsonContext.Default.SessionTab)
            .AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right.Tab, StorageJsonContext.Default.SessionTab));

    private static async Task CopyFileAsync(string source, string destination, CancellationToken token)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await input.CopyToAsync(output, 64 * 1024, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
        output.Flush(true);
    }

    public async Task<string> ReadPreviewAsync(DraftArchiveEntry entry, CancellationToken token)
    {
        await using var archiveStream = new FileStream(ArchivePath(entry.Id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read);
        var draft = zip.GetEntry(DraftPayloadName);
        if (draft is null || draft.Length != entry.Bytes)
            throw new InvalidDataException(Ui.Text("Архив не содержит ожидаемый текст черновика."));
        await using var input = draft.Open();
        return await DocumentFiles.ReadPreviewAsync(input, TextEncodingKind.Utf8, token).ConfigureAwait(false);
    }

    public async Task<SessionTab> RestoreAsync(DraftArchiveEntry entry, CancellationToken token = default) =>
        (await RestoreWithOriginAsync(entry, token).ConfigureAwait(false)).Tab;

    public async Task<(SessionTab Tab, bool Local)> RestoreWithOriginAsync(DraftArchiveEntry entry, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            var current = index.Entries.FirstOrDefault(candidate => candidate.Id == entry.Id)
                ?? throw new FileNotFoundException(Ui.Text("Черновик уже удалён из архива."));

            var source = ArchivePath(entry.Id);
            temporary = Path.Combine(_draftDirectory, $"restore-{Guid.NewGuid():N}.tmp");
            var (bytes, hash) = await ExtractAndVerifyAsync(source, temporary, entry.Bytes, token).ConfigureAwait(false);
            if (bytes != entry.Bytes || !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase) || !SameArchiveContent(current, entry))
                throw new InvalidDataException(Ui.Text("Архив повреждён или контрольная сумма не совпадает. Остальные черновики не затронуты."));

            var name = $"closed-{entry.Tab.Id}-{hash}.txt";
            var target = Path.Combine(_draftDirectory, name);
            if (File.Exists(target))
            {
                var existingHash = await HashFileAsync(target, token).ConfigureAwait(false);
                if (!existingHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    target = Path.Combine(_draftDirectory, $"closed-{entry.Tab.Id}-{Guid.NewGuid():N}-{hash}.txt");
            }
            File.Move(temporary, target, overwrite: File.Exists(target));
            temporary = null;
            var tab = entry.Tab with
            {
                DraftRef = "standalone/" + Path.GetFileName(target),
                DraftSha256 = hash,
                ClosedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            return (tab, index.ImportedIds?.Contains(entry.Id) != true);
        }
        finally
        {
            if (temporary is not null) TryDelete(temporary);
            _gate.Release();
        }
    }

    public async Task RemoveAsync(DraftArchiveEntry entry, CancellationToken token = default, bool requireDeletion = false,
        bool localOnly = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        string? tombstone = null;
        var archivePath = ArchivePath(entry.Id);
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            var entries = index.Entries;
            if (localOnly && index.ImportedIds?.Contains(entry.Id) == true) return;
            if (entries.RemoveAll(candidate => candidate.Id == entry.Id && (!localOnly || SameArchiveContent(candidate, entry))) == 0) return;
            if (File.Exists(archivePath))
            {
                tombstone = archivePath + ".delete";
                File.Move(archivePath, tombstone, overwrite: true);
            }
            try { await WriteIndexAsync(index, token).ConfigureAwait(false); }
            catch
            {
                if (tombstone is not null && File.Exists(tombstone)) File.Move(tombstone, archivePath, overwrite: true);
                throw;
            }
            if (tombstone is not null)
            {
                if (requireDeletion) File.Delete(tombstone);
                else TryDelete(tombstone);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<int> PruneExpiredAsync(int retentionDays, CancellationToken token = default)
    {
        if (retentionDays <= 0) return 0;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = await ReadIndexAsync(token).ConfigureAwait(false);
            var entries = index.Entries;
            var initialCount = entries.Count;
            var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeMilliseconds();
            var expired = entries.Where(entry => entry.ArchivedAtMs <= cutoff).ToArray();
            var tombstones = new List<(DraftArchiveEntry Entry, string Path)>();
            foreach (var entry in expired)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var path = ArchivePath(entry.Id);
                    if (File.Exists(path))
                    {
                        var tombstone = path + ".delete";
                        File.Move(path, tombstone, overwrite: true);
                        tombstones.Add((entry, tombstone));
                    }
                    entries.RemoveAll(candidate => candidate.Id == entry.Id);
                }
                catch (FileNotFoundException) { entries.RemoveAll(candidate => candidate.Id == entry.Id); }
                catch (DirectoryNotFoundException) { entries.RemoveAll(candidate => candidate.Id == entry.Id); }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            var removed = initialCount - entries.Count;
            if (removed == 0) return 0;
            try { await WriteIndexAsync(index, token).ConfigureAwait(false); }
            catch
            {
                foreach (var (entry, path) in tombstones)
                {
                    var original = ArchivePath(entry.Id);
                    if (File.Exists(path)) File.Move(path, original, overwrite: true);
                }
                throw;
            }
            foreach (var (_, path) in tombstones) TryDelete(path);
            return removed;
        }
        finally { _gate.Release(); }
    }

    private async Task<DraftArchiveIndex> ReadIndexAsync(CancellationToken token)
    {
        if (!File.Exists(_indexPath)) return new([]);
        try
        {
            await using var stream = File.OpenRead(_indexPath);
            var index = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.DraftArchiveIndex, token)
                .ConfigureAwait(false);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (index?.Entries is not { } entries || !ValidRevision(index.Revision)
                || index.PendingReceipts is { } pending && (index.Revision is null || pending.Any(pair =>
                    !Guid.TryParseExact(pair.Key, "N", out _) || pair.Value <= 0 || pair.Value > index.Revision.Sequence))
                || entries.Any(entry => entry is null || entry.Tab is not { Path: null } || !ValidRevision(entry.DeliveredTo)
                || !Guid.TryParseExact(entry.Id, "N", out _) || !ids.Add(entry.Id) || entry.Bytes < 0
                || entry.Sha256 is not { Length: 64 } || !entry.Sha256.All(char.IsAsciiHexDigit)
                || !ValidTimestamp(entry.ClosedAtMs) || !ValidTimestamp(entry.ArchivedAtMs)))
                throw new InvalidDataException(Ui.Text("Индекс архива черновиков повреждён. Файлы архива не удалены."));
            RecoverDeleteTransactions(entries);
            return index;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(Ui.Text("Индекс архива черновиков повреждён. Файлы архива не удалены."), error);
        }
    }

    private static bool ValidRevision(ArchiveRevision? revision) => revision is null
        || revision.ArchiveId != Guid.Empty && revision.Sequence is > 0 and < long.MaxValue;

    private static bool ValidTimestamp(long value) =>
        value >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && value <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private void RecoverDeleteTransactions(IReadOnlyList<DraftArchiveEntry> entries)
    {
        var activeIds = entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var archive = ArchivePath(entry.Id);
            var tombstone = archive + ".delete";
            if (!File.Exists(archive) && File.Exists(tombstone))
            {
                try { File.Move(tombstone, archive); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        foreach (var tombstone in Directory.EnumerateFiles(_archiveDirectory, "*.zip.delete"))
        {
            var id = Path.GetFileName(tombstone)[..^".zip.delete".Length];
            if (!activeIds.Contains(id)) TryDelete(tombstone);
        }
    }

    private async Task<ArchiveRevision> WriteIndexAsync(DraftArchiveIndex index, CancellationToken token, string? receivedId = null)
    {
        var revision = index.Revision is { } previous && previous.Sequence < long.MaxValue - 1
            ? previous with { Sequence = previous.Sequence + 1 } : new ArchiveRevision(Guid.NewGuid(), 1);
        if (index.Revision?.ArchiveId != revision.ArchiveId) index = index with { PendingReceipts = null };
        if (index.ImportedIds is { } imported)
        {
            imported.IntersectWith(index.Entries.Select(entry => entry.Id));
            if (imported.Count == 0) index = index with { ImportedIds = null };
        }
        if (receivedId is not null)
        {
            // Publish the receipt and ZIP entry in the same atomic index replacement.
            var pending = index.PendingReceipts ?? new();
            pending[receivedId] = revision.Sequence;
            index = index with { PendingReceipts = pending };
        }
        var temporary = _indexPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, index with { Revision = revision },
                    StorageJsonContext.Default.DraftArchiveIndex, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temporary, _indexPath, overwrite: true);
            _historyEntries = index.Entries.ToArray();
            return revision;
        }
        finally { TryDelete(temporary); }
    }

    private string ArchivePath(string id)
    {
        if (id.Length != 32 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException(Ui.Text("Недопустимый идентификатор архива."));
        return Path.Combine(_archiveDirectory, id + ".zip");
    }

    private async Task<(long Bytes, string Hash)> WriteArchiveAsync(string inputPath, string outputPath, CancellationToken token)
    {
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var entry = zip.CreateEntry(DraftPayloadName, CompressionLevel.Optimal);
        await using var compressed = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long bytes = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            await compressed.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            bytes += read;
        }
        await compressed.FlushAsync(token).ConfigureAwait(false);
        return (bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private async Task<(long Bytes, string Hash)> ExtractAndVerifyAsync(string archivePath, string outputPath, long maximumBytes, CancellationToken token)
    {
        await using var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read);
        var entry = zip.GetEntry(DraftPayloadName) ?? throw new InvalidDataException(Ui.Text("В архиве отсутствует текст черновика."));
        await using var input = entry.Open();
        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long bytes = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (bytes + read > maximumBytes) throw new InvalidDataException(Ui.Text("Распакованный архив превышает сохранённый размер."));
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            bytes += read;
        }
        await output.FlushAsync(token).ConfigureAwait(false);
        output.Flush(true);
        return (bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private async Task<bool> IsValidArchiveAsync(DraftArchiveEntry entry, CancellationToken token)
    {
        try
        {
            var path = ArchivePath(entry.Id);
            if (!File.Exists(path)) return false;
            return await VerifyArchiveFileAsync(path, entry.Bytes, entry.Sha256, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool> VerifyArchiveFileAsync(string path, long expectedBytes, string expectedHash, CancellationToken token)
    {
        await using var archiveStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read);
        var draft = zip.GetEntry(DraftPayloadName);
        if (draft is null) return false;
        await using var input = draft.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long bytes = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (bytes + read > expectedBytes) return false;
            hash.AppendData(buffer, 0, read);
            bytes += read;
        }
        return bytes == expectedBytes
            && Convert.ToHexString(hash.GetHashAndReset()).Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    private static string ReadDisplayName(string path, SessionTab tab)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var prefix = new StringBuilder(40);
        for (var index = 0; index < 40; index++)
        {
            var character = reader.Read();
            if (character < 0 || character is '\r' or '\n') break;
            prefix.Append((char)character);
        }
        return prefix.Length == 0 ? tab.UntitledName ?? string.Empty : prefix.ToString();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

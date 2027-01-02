namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    // Keep the pre-save preference with this view, not with the path. Explicit
    // reopens with a user-selected encoding create a view without this override.
    internal LogReadPreference? OriginalLogRead { get; init; }

    internal static SavedFileRevision? CaptureSavedRevision(string path, RustText.Demo.FileStamp stamp)
    {
        using var file = DocumentFiles.OpenForRead(path);
        if (file.Length != stamp.Length || File.GetLastWriteTimeUtc(file.SafeFileHandle) != stamp.LastWriteUtc
            || ReadFileIdentity(file.SafeFileHandle) is not { } identity) return null;
        return new(identity, stamp.Length, Array.ConvertAll(LogDataReader.ComputeBookmarkDigest(file, stamp.Length), b => (int)b));
    }

    internal static bool SameBookmarkRevision(LogTabState left, LogTabState right) =>
        left.Encoding == right.Encoding && left.Size == right.Size
        && left.Identity is { } a && right.Identity is { } b && IdentityEquals(a, b)
        && left.Fingerprint is { } first && right.Fingerprint is { } second
        && FileRevision.HasLogDigest(left.Size, first.Digest) && first.Digest.AsSpan().SequenceEqual(second.Digest);

    internal static SavedFileRevision? DiskRevision(RecentFileEntry entry) =>
        entry.Log is { Identity: { } id, Fingerprint: { } proof } log
            ? new SavedFileRevision(id, log.Size, proof.Digest) : entry.SavedRevision;

    internal static bool MatchesRevision(LogTabState log, SavedFileRevision revision) =>
        log.Size == revision.Size && log.Identity is { } id && IdentityEquals(id, revision.Identity)
        && log.Fingerprint is { } proof && FileRevision.HasLogDigest(log.Size, proof.Digest)
        && proof.Digest.AsSpan().SequenceEqual(revision.Digest);

    // Called only for a newly opened handle, never for a paused view on close.
    // A different decoder or an append alone does not supersede another tab's choice.
    internal bool ReplacesRevision(SavedFileRevision previous)
    {
        if (_bookmarkFingerprint is null) return false;
        var sameIdentity = FileRevision.SameIdentity(previous.Identity, _bookmarkIdentity);
        var samples = previous.Size == _fileStamp.Length ? _observedDigest : null;
        if (sameIdentity == true && previous.Size >= 0 && previous.Size < _fileStamp.Length)
            samples = TryReadObservedDigest(previous.Size);
        var change = FileRevision.CompareLog(previous.Size, _fileStamp.Length, sameIdentity,
            FileRevision.SameSamples(previous.Digest, samples));
        return change is RevisionChange.Rotated or RevisionChange.Truncated or RevisionChange.Rewritten;
    }

    internal static (bool UseRecent, LogTabState? Replacement) ResolveBookmark(FileStream file, LogTabState previous,
        RecentFileEntry? recent, bool modifiedLater, bool readingLog, bool borrowedDecoder)
    {
        if (previous.Identity is null || ReadFileIdentity(file.SafeFileHandle) is not { } current) return default;
        if (FileRevision.SameIdentity(previous.Identity, current) is not { } sameFile) return default;
        // Closing the writer advances LastWorkedMs even after an external rewrite.
        // Prefer evidence about the bytes at the saved extent over that timestamp.
        var revision = recent is null ? null : DiskRevision(recent);
        if (revision is null && !borrowedDecoder && recent is not null)
            return (!sameFile && !modifiedLater && (recent.Log?.Identity is not { } known
                || IdentityEquals(known, current) && recent.Log.Size == file.Length), null);
        var recentMatches = revision is not null && IdentityEquals(revision.Identity, current)
            && CompareExtent(revision.Size, revision.Digest, true) is RevisionChange.Same or RevisionChange.Appended;
        if (!recentMatches && !readingLog) return default;

        var change = CompareExtent(previous.Size, previous.Fingerprint?.Digest, sameFile);
        if (change == RevisionChange.Insufficient) return default;
        var replaced = change is RevisionChange.Rotated or RevisionChange.Truncated or RevisionChange.Rewritten;
        if (recentMatches) return (replaced, null);

        // A paused view is not a new observation. Only a new read (including
        // reopening in an existing tab) can supersede the old disk revision.
        if (!replaced) return (false, borrowedDecoder ? null : previous);
        var length = file.Length;
        var digest = Array.ConvertAll(LogDataReader.ComputeBookmarkDigest(file, length), b => (int)b);
        return (false, previous with
        {
            Offset = 0, HiddenOffset = 0, Identity = current, Size = length,
            Fingerprint = new LogFingerprint(GetFileModifiedTime(file.SafeFileHandle), digest)
        });

        RevisionChange CompareExtent(long size, int[]? digest, bool sameIdentity)
        {
            var currentLength = file.Length;
            bool? sameSamples = null;
            if (sameIdentity && size <= currentLength && FileRevision.HasLogDigest(size, digest))
            {
                // An empty prefix proves neither a rewrite nor that a recent decoder still applies.
                if (size > 0) sameSamples = FileRevision.SameSamples(digest, LogDataReader.ComputeBookmarkDigest(file, size));
                else if (!modifiedLater && currentLength == 0) sameSamples = true;
            }
            return FileRevision.CompareLog(size, currentLength, sameIdentity, sameSamples);
        }
    }

    private static bool PageStillMatches(LogDataReader reader, LogPage? visible, CancellationToken token)
    {
        if (visible is not { Rows.Count: > 0 }) return true;
        // Check the old extent so appending to a partial last line is still safe.
        var bytes = (int)Math.Clamp(visible.NextOffset - visible.StartOffset, 4, LogDataReader.MaximumPageBytes);
        var page = reader.ReadPage(visible.StartOffset, visible.Rows.Count,
            Math.Min(bytes, LogDataReader.DefaultFrameBytes), bytes, token, visible.FileLength);
        return page.Rows.SequenceEqual(visible.Rows);
    }

    internal static async Task VerifyWorkspaceTransferAsync(FileStream file, LogView? source, LogTabState state,
        CancellationToken token)
    {
        var expected = source is null ? state.Identity : ReadFileIdentity(source._file.SafeFileHandle);
        var actual = ReadFileIdentity(file.SafeFileHandle);
        if (expected is null || actual is null || !IdentityEquals(expected, actual)
            || file.Length < state.Size || source is not null && !source.CanRestoreBookmark(state))
            throw new IOException(Ui.Text("Исходный файл вкладки заменён или его не удалось проверить. Вкладка оставлена открытой."));
        if (source is null) return;

        var reader = source._reader;
        var visible = source._page;
        var filtered = source.SearchLevels == LogLevel.All ? null : source._filteredPage;
        if (!await Task.Run(Matches, token))
            throw new IOException(Ui.Text("Содержимое вкладки изменилось."));

        bool Matches()
        {
            if (!PageStillMatches(reader, visible, token)) return false;
            if (filtered is null) return true;
            // Filtered rows can be far apart. Read only their original byte ranges.
            foreach (var row in filtered.Rows)
            {
                var page = reader.ReadPage(row.StartOffset, 1, cancellationToken: token, endOffset: row.EndOffset);
                if (page.Rows is not [var current] || current.StartOffset != row.StartOffset
                    || current.EndOffset != row.EndOffset || current.StartsWithinLine != row.Continuation
                    || current.Text != row.Text) return false;
            }
            return true;
        }
    }
}

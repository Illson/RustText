namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    // Keep the pre-save preference with this view, not with the path. Explicit
    // reopens with a user-selected encoding create a view without this override.
    internal LogReadPreference? OriginalLogRead { get; init; }

    internal static SavedFileRevision? CaptureSavedRevision(string path, RustText.Demo.FileStamp stamp)
    {
        using var file = DocumentFiles.OpenForRead(path);
        return CaptureSavedRevision(file, stamp);
    }

    internal static SavedFileRevision? CaptureSavedRevision(FileStream file, RustText.Demo.FileStamp stamp)
    {
        if (file.Length != stamp.Length || File.GetLastWriteTimeUtc(file.SafeFileHandle) != stamp.LastWriteUtc
            || ReadFileIdentity(file.SafeFileHandle) is not { } identity) return null;
        return new(identity, stamp.Length, Array.ConvertAll(LogDataReader.ComputeBookmarkDigest(file, stamp.Length), b => (int)b));
    }

    internal static bool SameBookmarkRevision(LogTabState left, LogTabState right) =>
        left.Encoding == right.Encoding && left.Size == right.Size
        && left.Identity is { } a && right.Identity is { } b && IdentityEquals(a, b)
        && left.Fingerprint is { } first && right.Fingerprint is { } second
        && first.Digest.AsSpan().SequenceEqual(second.Digest);

    // Older and partially written profiles can lack any of these fields, even
    // when the containing object exists. Never pair a log with an editor's proof.
    internal static SavedFileRevision? DiskRevision(RecentFileEntry entry)
    {
        var revision = entry.Log switch
        {
            { Identity: { } id, Fingerprint: { } proof } log => new SavedFileRevision(id, log.Size, proof.Digest),
            null when !entry.ViewAsLog && entry.LogOffset is null => entry.SavedRevision,
            _ => null
        };
        return revision is { Size: >= 0 } && HasBytes(revision.Identity?.Id, 16) && HasBytes(revision.Digest, 32)
            ? revision : null;
    }

    private static bool HasBytes(int[]? bytes, int length) =>
        bytes?.Length == length && Array.TrueForAll(bytes, value => (uint)value <= byte.MaxValue);

    internal static bool SameRevision(SavedFileRevision left, SavedFileRevision right) =>
        left.Size == right.Size && IdentityEquals(left.Identity, right.Identity)
        && left.Digest.AsSpan().SequenceEqual(right.Digest);

    internal static bool MatchesRevision(LogTabState log, SavedFileRevision revision) =>
        log.Size == revision.Size && log.Identity is { } id && IdentityEquals(id, revision.Identity)
        && log.Fingerprint is { } proof && proof.Digest.AsSpan().SequenceEqual(revision.Digest);

    // Called only for a newly opened handle, never for a paused view on close.
    // A different decoder or an append alone does not supersede another tab's choice.
    internal bool ReplacesRevision(SavedFileRevision previous)
    {
        if (_bookmarkIdentity is null || _bookmarkFingerprint is null || previous.Size < 0) return false;
        if (!IdentityEquals(previous.Identity, _bookmarkIdentity) || _fileStamp.Length < previous.Size) return true;
        if (_fileStamp.Length == previous.Size)
            return !_bookmarkFingerprint.Digest.AsSpan().SequenceEqual(previous.Digest);
        return TryReadObservedDigest(previous.Size) is { } digest
            && !digest.Select(b => (int)b).SequenceEqual(previous.Digest);
    }

    // No evidence is not a mismatch. Only a known difference can retire
    // another reader's bookmark; only a known match can authorize borrowing.
    internal static bool? MatchesFile(FileStream file, SavedFileRevision revision)
    {
        if (revision.Size <= 0 || ReadFileIdentity(file.SafeFileHandle) is not { } current) return null;
        return file.Length >= revision.Size && IdentityEquals(revision.Identity, current)
            && LogDataReader.ComputeBookmarkDigest(file, revision.Size).Select(b => (int)b).SequenceEqual(revision.Digest);
    }

    internal enum BookmarkAction { Keep, UseRecent, PublishCurrent, Replaced, Reanchor, VerifyOnly }

    internal static (BookmarkAction Action, LogTabState? Observation) ResolveBookmark(FileStream file,
        LogTabState previous, RecentFileEntry? recent, bool modifiedLater, bool readingLog)
    {
        if (ReadFileIdentity(file.SafeFileHandle) is not { } current) return default;
        // A verified Recent does not prove a change to a bookmark with no ID
        // or incomplete samples. Only a proven mismatch can override that view.
        var matches = MatchesPrevious();
        // Closing the writer advances LastWorkedMs even after an external rewrite.
        // Prefer evidence about the bytes at the saved extent over that timestamp.
        var revision = recent is null ? null : DiskRevision(recent);
        var recentMatches = revision is not null && IdentityEquals(revision.Identity, current)
            && MatchesExtent(revision.Size, revision.Digest);
        if (recentMatches && matches is not null)
            return matches == false ? (BookmarkAction.UseRecent, null) : default;

        // A paused view is not a new observation. Only a new read (including
        // reopening in an existing tab) can supersede the old disk revision.
        if (!readingLog) return default;
        // A stale or unverified Recent may need correcting even when the file
        // still matches this bookmark. Keep the decoder and its original choice.
        if (matches == true) return (BookmarkAction.PublishCurrent, previous);

        var length = file.Length;
        var digest = Array.ConvertAll(LogDataReader.ComputeBookmarkDigest(file, length), b => (int)b);
        // An incomplete old bookmark needs a fresh position and proof, but
        // only a known mismatch can end a borrowed decoding preference.
        // A second view can still verify its own pending save independently
        // without replacing a valid bookmark already published by the first.
        var action = recentMatches ? BookmarkAction.VerifyOnly
            : matches == false ? BookmarkAction.Replaced : BookmarkAction.Reanchor;
        return (action, previous with
        {
            Offset = 0, HiddenOffset = 0, Identity = current, Size = length,
            Fingerprint = new LogFingerprint(GetFileModifiedTime(file.SafeFileHandle), digest)
        });

        bool? MatchesPrevious()
        {
            if (previous.Identity is not { } id || !HasBytes(id.Id, 16)) return null;
            if (!IdentityEquals(id, current) || file.Length < previous.Size) return false;
            if (previous.Size < 0 || previous.Fingerprint is not { } proof || !HasBytes(proof.Digest, 32)) return null;
            return MatchesExtent(previous.Size, proof.Digest);
        }

        bool MatchesExtent(long size, int[] digest)
        {
            if (file.Length < size) return false;
            if (size == 0) return !modifiedLater && file.Length == size;
            return LogDataReader.ComputeBookmarkDigest(file, size).Select(b => (int)b).SequenceEqual(digest);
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

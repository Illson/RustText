namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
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
        && first.Digest.AsSpan().SequenceEqual(second.Digest);

    internal static (bool UseRecent, LogTabState? Replacement) ResolveBookmark(FileStream file, LogTabState previous,
        RecentFileEntry recent, bool modifiedLater, bool deferred)
    {
        if (previous.Identity is null || ReadFileIdentity(file.SafeFileHandle) is not { } current) return default;
        var sameFile = IdentityEquals(previous.Identity, current);
        // Closing the writer advances LastWorkedMs even after an external rewrite.
        // Prefer evidence about the bytes at the saved extent over that timestamp.
        var revision = recent.Log is { Identity: { } id, Fingerprint: { } proof } log
            ? new SavedFileRevision(id, log.Size, proof.Digest) : recent.SavedRevision;
        if (revision is null)
            return (!sameFile && !modifiedLater && (recent.Log?.Identity is not { } known
                || IdentityEquals(known, current) && recent.Log.Size == file.Length), null);
        if (IdentityEquals(revision.Identity, current) && MatchesExtent(revision.Size, revision.Digest))
            return (!sameFile || previous.Fingerprint is { } old && !MatchesExtent(previous.Size, old.Digest), null);

        // A paused view is not a new observation. Only a deferred reader will
        // actually use the replacement. Never carry offsets across revisions.
        if (!deferred) return default;
        if (sameFile && previous.Fingerprint is { } original && MatchesExtent(previous.Size, original.Digest))
            return (false, previous);
        var length = file.Length;
        var digest = Array.ConvertAll(LogDataReader.ComputeBookmarkDigest(file, length), b => (int)b);
        return (false, previous with
        {
            Offset = 0, HiddenOffset = 0, Identity = current, Size = length,
            Fingerprint = new LogFingerprint(GetFileModifiedTime(file.SafeFileHandle), digest)
        });

        bool MatchesExtent(long size, int[]? digest)
        {
            if (size < 0 || file.Length < size) return false;
            if (size == 0 || digest is null) return !modifiedLater && file.Length == size;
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

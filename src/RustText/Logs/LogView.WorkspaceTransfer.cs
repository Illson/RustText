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

    internal static bool BookmarkWasReplaced(FileStream file, LogFileIdentity previous, RecentFileEntry recent,
        bool modifiedLater)
    {
        if (ReadFileIdentity(file.SafeFileHandle) is not { } current || IdentityEquals(previous, current)) return false;
        // Closing the writer advances LastWorkedMs even after an external rewrite.
        // Prefer evidence about the bytes at the saved extent over that timestamp.
        if (recent.Log is { Identity: { } id } log)
            return IdentityEquals(id, current) && MatchesExtent(log.Size, log.Fingerprint?.Digest);
        if (recent.SavedRevision is { Identity: { } identity } revision)
            return IdentityEquals(identity, current) && MatchesExtent(revision.Size, revision.Digest);
        return !modifiedLater; // Older ordinary editor entries have no file identity.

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

namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    internal static bool BookmarkWasReplaced(FileStream file, LogFileIdentity previous, LogFileIdentity? recent) =>
        ReadFileIdentity(file.SafeFileHandle) is { } current && !IdentityEquals(previous, current)
        && (recent is null || IdentityEquals(recent, current));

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

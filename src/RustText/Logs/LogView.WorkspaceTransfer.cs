namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    private static bool PageStillMatches(LogDataReader reader, LogPage? visible, CancellationToken token)
    {
        if (visible is not { Rows.Count: > 0 }) return true;
        // Check the old extent so appending to a partial last line is still safe.
        var bytes = (int)Math.Clamp(visible.NextOffset - visible.StartOffset, 4, LogDataReader.MaximumPageBytes);
        var page = reader.ReadPage(visible.StartOffset, visible.Rows.Count,
            Math.Min(bytes, LogDataReader.DefaultFrameBytes), bytes, token, visible.FileLength);
        return page.Rows.SequenceEqual(visible.Rows);
    }

    internal static async Task<FileStream> OpenWorkspaceTransferFileAsync(string path, LogView? source, LogTabState state,
        CancellationToken token)
    {
        // Tail writers may keep appending, but Windows must not rotate the file between
        // validating the source and committing both sessions.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            var expected = source is null ? state.Identity : ReadFileIdentity(source._file.SafeFileHandle);
            var actual = ReadFileIdentity(file.SafeFileHandle);
            if (expected is null || actual is null || !IdentityEquals(expected, actual)
                || file.Length < state.Size || source is not null && !source.CanRestoreBookmark(state))
                throw new IOException(Ui.Text("Исходный файл вкладки заменён или его не удалось проверить. Вкладка оставлена открытой."));
            if (source?._page is { } visible)
            {
                var reader = source._reader;
                if (!await Task.Run(() => PageStillMatches(reader, visible, token), token))
                    throw new IOException(Ui.Text("Содержимое вкладки изменилось."));
            }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

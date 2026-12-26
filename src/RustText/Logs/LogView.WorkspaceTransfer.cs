namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    internal static FileStream OpenWorkspaceTransferFile(string path, LogView? source, LogTabState state)
    {
        // Tail writers may keep appending, but Windows must not rotate the file between
        // validating the source and committing both sessions.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            var expected = source is null ? state.Identity : ReadFileIdentity(source._file.SafeFileHandle);
            var actual = ReadFileIdentity(file.SafeFileHandle);
            if (expected is null || actual is null || !IdentityEquals(expected, actual))
                throw new IOException(Ui.Text("Исходный файл вкладки заменён или его не удалось проверить. Вкладка оставлена открытой."));
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

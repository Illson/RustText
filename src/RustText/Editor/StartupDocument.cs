using AvaloniaEdit.Document;
using RustText.Demo.Logs;

namespace RustText.Demo.Editor;

// Decode while the window starts. Only an editor request may build the line tree:
// the saved session or recent files can select log mode even for plain text.
internal sealed class StartupDocument : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task<OpenedFileText?>? _pending;
    private readonly string _path;

    private StartupDocument(string path)
    {
        _path = path;
        var token = _stop.Token;
        _pending = Task.Run(() => PrepareAsync(token), token);
    }

    internal static StartupDocument? Start(string[] paths)
    {
        if (paths is not [var path] || !Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var full = Path.GetFullPath(path);
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? null : new(full);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    private async Task<OpenedFileText?> PrepareAsync(CancellationToken token)
    {
        try
        {
            var info = new FileInfo(_path);
            if (new DriveInfo(info.Directory!.Root.FullName).DriveType != DriveType.Fixed
                || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || info.Length is < OpenedFileText.StreamingThresholdBytes or > DocumentFiles.MaximumDocumentBytes
                || LogLevels.HasLogRecords(_path, null, token)) return null;

            return await OpenedFileText.ReadForPreparationAsync(_path, null, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidDataException or NotSupportedException) { return null; }
    }

    internal async Task<(OpenedFileText File, TextDocument Document)?> TakeAsync(string path, CancellationToken token)
    {
        // A restored tab can keep loading past OnOpened. The taker now owns cancellation.
        if (path != _path || Interlocked.Exchange(ref _pending, null) is not { } pending) return null;
        using var stop = _stop;
        using var registration = token.Register(stop.Cancel);
        token.ThrowIfCancellationRequested();
        var owner = Thread.CurrentThread;
        if (await pending.WaitAsync(token).ConfigureAwait(false) is not { } file) return null;
        var document = await file.BuildDocumentAsync(owner, token).ConfigureAwait(false);
        return await Task.Run(() => file.MatchesFileAsync(path, token), token).ConfigureAwait(false)
            ? (file, document) : null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _pending, null) is null) return;
        _stop.Cancel();
        _stop.Dispose();
    }
}

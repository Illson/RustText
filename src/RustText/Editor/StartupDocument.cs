using AvaloniaEdit.Document;
using RustText.Demo.Logs;

namespace RustText.Demo.Editor;

// Only the primary instance speculates. The normal open request still decides the mode and identity.
internal sealed class StartupDocument : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task<(OpenedFileText File, TextDocument Document)?>? _pending;
    private readonly string _path;

    private StartupDocument(string path)
    {
        _path = path;
        var owner = Thread.CurrentThread;
        var token = _stop.Token;
        _pending = Task.Run(() => PrepareAsync(owner, token), token);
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

    private async Task<(OpenedFileText, TextDocument)?> PrepareAsync(Thread owner, CancellationToken token)
    {
        try
        {
            var info = new FileInfo(_path);
            if (new DriveInfo(info.Directory!.Root.FullName).DriveType != DriveType.Fixed
                || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || info.Length is < OpenedFileText.StreamingThresholdBytes or > DocumentFiles.MaximumDocumentBytes
                || LogLevels.HasLogRecords(_path, null, token)) return null;

            var file = await OpenedFileText.ReadAsync(_path, null, token);
            return (file, await file.BuildDocumentAsync(owner, token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidDataException or NotSupportedException) { return null; }
    }

    internal async Task<(OpenedFileText File, TextDocument Document)?> TakeAsync(string path, CancellationToken token)
    {
        if (_pending is not { } pending || path != _path) return null;
        _pending = null;
        using var registration = token.Register(_stop.Cancel);
        token.ThrowIfCancellationRequested();
        if (await pending.WaitAsync(token) is not { } ready) return null;
        // A replace during startup can preserve both the size and the timestamp.
        var info = new FileInfo(path);
        if (info.Length != ready.File.Stamp.Length || info.LastWriteTimeUtc != ready.File.Stamp.LastWriteUtc)
            return null;
        return await DocumentFiles.GetStampAsync(path, token) == ready.File.Stamp ? ready : null;
    }

    public void Dispose()
    {
        _pending = null;
        if (!_stop.IsCancellationRequested) _stop.Cancel();
        _stop.Dispose();
    }
}

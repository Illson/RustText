using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RustText.Demo.Logs;

internal sealed partial class LogDataReader
{
    private const int IndexReadBytes = 4 * IndexBufferBytes;
    private const int IndexReadDepth = 4;

    [LibraryImport("kernel32.dll")]
    private static partial SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, FileOptions options);

    // Keep the page reader's random-access handle and reopen the same file object,
    // even if the logger has already moved it and created a new file at the path.
    public async Task<LogLineCheckpoint> ScanIndexAsync(LogLineCheckpoint start, long end,
        Action<LogLineCheckpoint> checkpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || Math.Min(end, _file.Length) - start.Offset < IndexReadDepth * IndexReadBytes)
            return ValidateEnd(start, ScanLineBreaks(start, end, checkpoint, token));

        const uint genericRead = 0x80000000;
        using var handle = ReOpenFile(_file.SafeFileHandle, genericRead, FileShare.ReadWrite | FileShare.Delete,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (handle.IsInvalid) return ValidateEnd(start, ScanLineBreaks(start, end, checkpoint, token));

        var (offset, lines) = PrepareScan(start, ref end, out var previousCr, token);
        var next = offset;
        var buffers = new byte[IndexReadDepth][];
        var pending = new ValueTask<int>[IndexReadDepth];
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            for (var i = 0; i < IndexReadDepth && next < end; i++)
            {
                buffers[i] = ArrayPool<byte>.Shared.Rent(IndexReadBytes);
                Schedule(i);
            }

            // Completions can be out of order. Only consume a contiguous prefix.
            for (var slot = 0; offset < end; slot = (slot + 1) % IndexReadDepth)
            {
                var buffer = buffers[slot];
                var request = (int)Math.Min(IndexReadBytes, end - offset);
                var read = pending[slot];
                pending[slot] = default;
                var filled = await read.ConfigureAwait(false);
                while (filled > 0 && filled < request)
                {
                    var more = await RandomAccess.ReadAsync(handle, buffer.AsMemory(filled, request - filled),
                        offset + filled, reads.Token).ConfigureAwait(false);
                    if (more == 0) break;
                    filled += more;
                }

                for (var i = 0; i < filled; i += IndexBufferBytes)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(IndexBufferBytes, filled - i);
                    // A previous callback may have outlived a truncation. Pending reads
                    // can still contain the old tail, even within this 1 MiB buffer.
                    var length = RandomAccess.GetLength(handle);
                    if (length - offset < count)
                    {
                        if (length < offset) throw new EndOfStreamException("Лог укоротился во время индексации.");
                        var prefix = new LogLineCheckpoint(offset, lines);
                        return ValidateEnd(prefix, ScanLineBreaks(prefix, length, checkpoint, token));
                    }
                    lines += CountLineBreaks(buffer.AsSpan(i, count), ref previousCr);
                    offset += count;
                    checkpoint(new(offset, lines));
                }
                token.ThrowIfCancellationRequested();
                if (filled < request) break;
                if (next < end) Schedule(slot);
            }
            return ValidateEnd(start, new(offset, lines));
        }
        finally
        {
            // On truncation, cancellation or callback failure the OS may still
            // be writing into later buffers. Drain them before returning to the pool.
            reads.Cancel();
            for (var i = 0; i < buffers.Length; i++)
            {
                try { await pending[i].ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                if (buffers[i] is { } buffer) ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        LogLineCheckpoint ValidateEnd(LogLineCheckpoint from, LogLineCheckpoint result)
        {
            // A shorter file invalidates the line count of any checkpoint past EOF.
            if (result.Offset < from.Offset || result.Offset > _file.Length)
                throw new EndOfStreamException("Лог укоротился во время индексации.");
            return result;
        }

        void Schedule(int slot)
        {
            var count = (int)Math.Min(IndexReadBytes, end - next);
            pending[slot] = RandomAccess.ReadAsync(handle, buffers[slot].AsMemory(0, count), next, reads.Token);
            next += count;
        }
    }
}

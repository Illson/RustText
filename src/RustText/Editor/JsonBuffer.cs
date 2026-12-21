using System.Buffers;
using AvaloniaEdit.Document;

namespace RustText.Demo.Editor;

internal sealed class JsonBuffer : IDisposable
{
    private char[]? _rented;
    internal ReadOnlyMemory<char> Memory { get; private set; }

    internal static Task<JsonBuffer> ReadAsync(TextDocument document, CancellationToken token)
    {
        var snapshot = document.CreateSnapshot();
        return Task.Run(() => new JsonBuffer(snapshot, token), token);
    }

    internal static async Task ReleaseAfterAnalysisAsync(Task<JsonBuffer> text, Task folding, Task validation)
    {
        // Either consumer can be cancelled independently while the other is still reading.
        try { await Task.WhenAll(folding, validation).ConfigureAwait(false); }
        finally { if (text.IsCompletedSuccessfully) text.Result.Dispose(); }
    }

    private JsonBuffer(ITextSource snapshot, CancellationToken token)
    {
        var length = snapshot.TextLength;
        // Avoid pooling small strings and retaining arrays larger than 32 MiB.
        if (length is < 64 * 1024 or > 16 * 1024 * 1024 || snapshot is not RopeTextSource source)
        {
            Memory = snapshot.Text.AsMemory();
            token.ThrowIfCancellationRequested();
            return;
        }

        var rope = source.GetRope();
        _rented = ArrayPool<char>.Shared.Rent(length);
        try
        {
            const int block = 64 * 1024;
            for (var start = 0; start < length; start += block)
            {
                token.ThrowIfCancellationRequested();
                rope.CopyTo(start, _rented, start, Math.Min(block, length - start));
            }
            Memory = _rented.AsMemory(0, length);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Memory = default;
        if (_rented is not null) ArrayPool<char>.Shared.Return(_rented, clearArray: true);
        _rented = null;
    }
}

using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;

namespace RustText.Demo.Editor;

internal sealed class JsonFolding(TextEditor editor, JsonColorizer colorizer) : IDisposable
{
    private FoldingManager? _manager;
    private CancellationTokenSource? _pending;

    public (Task<JsonBuffer> Text, Task Folding)? Schedule(string? path)
    {
        _pending?.Cancel();
        var document = editor.Document;
        if (!colorizer.Enabled || document.LineCount < 2 || TextOperations.IsJsonLinesPath(path))
        {
            RemoveManager();
            return null;
        }

        var source = new CancellationTokenSource();
        _pending = source;
        var textTask = ReadTextAsync(document, source.Token);
        return (textTask, UpdateAsync(textTask, source));
    }

    private static async Task<JsonBuffer> ReadTextAsync(TextDocument document, CancellationToken token)
    {
        await Task.Delay(200, token);
        return await JsonBuffer.ReadAsync(document, token);
    }

    private async Task UpdateAsync(Task<JsonBuffer> textTask, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            var text = await textTask;
            token.ThrowIfCancellationRequested();
            var ranges = await Task.Run(() => JsonFoldRanges.Create(text.Memory.Span, token), token);
            token.ThrowIfCancellationRequested();

            if (ranges.Count == 0)
            {
                RemoveManager();
                return;
            }

            _manager ??= FoldingManager.Install(editor.TextArea);
            _manager.UpdateFoldings(ranges, firstErrorOffset: -1);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_pending, source)) _pending = null;
            source.Dispose();
        }
    }

    internal static FoldingSection? FindCollapsed(FoldingManager? manager, int offset)
    {
        if (manager is null) return null;
        FoldingSection? outermost = null;
        foreach (var section in manager.GetFoldingsContaining(offset))
        {
            if (section.IsFolded && offset < section.EndOffset
                && (outermost is null || section.StartOffset < outermost.StartOffset))
                outermost = section;
        }
        return outermost;
    }

    public void Reveal(int offset)
    {
        if (_manager is null) return;
        foreach (var section in _manager.GetFoldingsContaining(offset))
        {
            if (section.IsFolded && offset < section.EndOffset) section.IsFolded = false;
        }
    }

    public void Dispose()
    {
        _pending?.Cancel();
        RemoveManager();
    }

    private void RemoveManager()
    {
        if (_manager is null) return;
        FoldingManager.Uninstall(_manager);
        _manager = null;
    }
}

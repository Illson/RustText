using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;

namespace RustText.Demo.Editor;

internal sealed class JsonFolding(TextEditor editor, JsonColorizer colorizer) : IDisposable
{
    private FoldingManager? _manager;
    private CancellationTokenSource? _pending;

    public Task<string?>? Schedule(string? path)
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
        _ = UpdateAsync(textTask, source);
        return textTask;
    }

    private static async Task<string?> ReadTextAsync(TextDocument document, CancellationToken token)
    {
        await Task.Delay(200, token);
        return await ReadDocumentTextAsync(document, token);
    }

    internal static Task<string> ReadDocumentTextAsync(TextDocument document, CancellationToken token)
    {
        var snapshot = document.CreateSnapshot();
        return Task.Run(() =>
        {
            var text = snapshot.Text;
            token.ThrowIfCancellationRequested();
            return text;
        }, token);
    }

    private async Task UpdateAsync(Task<string?> textTask, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            var text = await textTask;
            token.ThrowIfCancellationRequested();
            if (text is null) return;

            var ranges = await Task.Run(() => JsonFoldRanges.Create(text, token), token);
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

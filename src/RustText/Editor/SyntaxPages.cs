using System.Text.RegularExpressions;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;
using SpanStack = System.Collections.Immutable.ImmutableStack<AvaloniaEdit.Highlighting.HighlightingSpan>;

namespace RustText.Demo.Editor;

// Cache tokens only near the viewport. An immutable span stack per page is enough
// to resume a multiline string or comment when scrolling back to an evicted page.
internal sealed class SyntaxPages : IDisposable
{
    private const int PageSize = 64;
    private const int MaxPages = 16;
    private const int MaxScanPages = 64;
    private const int MaxLineLength = 4096;
    private const int MaxSections = 512;
    private readonly TextView _view;
    private readonly TextDocument _document;
    private readonly IHighlightingDefinition _definition;
    private readonly Action<bool> _showChoice;
    private readonly List<SpanStack> _starts = [SpanStack.Empty];
    private readonly Dictionary<int, IList<HighlightedSection>?[]> _pages = [];
    private readonly HashSet<int> _requested = [];
    private CancellationTokenSource? _work;
    private bool _failed;

    internal SyntaxPages(IHighlightingDefinition definition, TextView view, TextDocument document, Action<bool> showChoice)
    {
        _definition = definition;
        _view = view;
        _document = document;
        _showChoice = showChoice;
        _document.Changed += Changed;
        _view.VisualLinesChanged += ViewportChanged;
    }

    internal IList<HighlightedSection>? GetSections(DocumentLine line)
    {
        if (_failed) return null;
        var index = line.LineNumber - 1;
        var page = index / PageSize;
        if (_pages.TryGetValue(page, out var cached)) return cached[index % PageSize];

        _requested.Add(page);
        if (_work is null)
        {
            _work = new CancellationTokenSource();
            _ = LoadAsync(_work);
        }
        return null;
    }

    private async Task LoadAsync(CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            _ = WarnIfSlowAsync(token);
            // Collect the lines requested by this layout before taking a snapshot.
            await Task.Yield();
            while (!token.IsCancellationRequested && _requested.Count > 0)
            {
                var page = _requested.First();
                var start = Math.Min(page, _starts.Count - 1);
                var end = Math.Min(page, start + MaxScanPages - 1);
                var first = _document.GetLineByNumber(start * PageSize + 1);
                var last = _document.GetLineByNumber(Math.Min((end + 1) * PageSize, _document.LineCount));
                var snapshot = _document.CreateSnapshot(first.Offset, last.EndOffset - first.Offset);
                var stack = _starts[start];
                var result = await Task.Run(() => Read(new TextDocument(snapshot), page - start, stack, token), token);
                if (token.IsCancellationRequested) return;
                if (start == _starts.Count - 1) _starts.AddRange(result.Starts);
                if (end != page) continue;
                if (_pages.Count >= MaxPages) _pages.Remove(_pages.Keys.MaxBy(p => Math.Abs(p - page)));
                _pages[page] = result.Lines;
                _requested.Remove(page);
                // Uncoloured lines (especially long, wrapped ones) are already laid out.
                var from = Array.FindIndex(result.Lines, sections => sections is not null);
                if (from < 0) continue;
                var to = Array.FindLastIndex(result.Lines, sections => sections is not null);
                var offset = _document.GetLineByNumber(page * PageSize + from + 1).Offset;
                var endOffset = _document.GetLineByNumber(page * PageSize + to + 1).EndOffset;
                _view.Redraw(offset, endOffset - offset);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is RegexMatchTimeoutException or InvalidOperationException)
        {
            // A broken grammar must never prevent access to the document.
            if (!token.IsCancellationRequested)
            {
                _failed = true;
                _view.Redraw();
            }
        }
        finally
        {
            if (ReferenceEquals(_work, source)) Cancel();
            source.Dispose();
        }
    }

    private async Task WarnIfSlowAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            if (!token.IsCancellationRequested) _showChoice(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private sealed record Batch(List<SpanStack> Starts, IList<HighlightedSection>?[] Lines);

    private Batch Read(TextDocument document, int skipPages, SpanStack stack, CancellationToken token)
    {
        var main = _definition.MainRuleSet;
        var engine = new HighlightingEngine(main) { CurrentSpanStack = stack };
        var bash = _definition.Name == "Bash";
        var markdown = _definition.Name == "Markdown";
        var starts = new List<SpanStack>();
        var lines = new IList<HighlightedSection>?[PageSize];
        var target = skipPages * PageSize;
        for (var i = 0; i < document.LineCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = document.GetLineByNumber(i + 1);
            bool highlight = i >= target && line.Length <= MaxLineLength;
            HighlightedLine? result = null;
            if (bash)
                result = BashHereDocument.Process(engine, document, line, highlight, token);
            else if (markdown)
                result = MarkdownFences.Process(engine, document, line, highlight, token);
            else if (highlight)
                result = engine.HighlightLine(document, line);
            else if (line.Length > MaxLineLength)
                LongLineHighlighting.Scan(engine, main, document, line, token);
            else
                engine.ScanLine(document, line);

            if (result?.Sections is { Count: > 0 and <= MaxSections } sections)
            {
                foreach (var section in sections) section.Offset -= line.Offset;
                lines[i % PageSize] = sections;
            }
            if ((i + 1) % PageSize == 0) starts.Add(engine.CurrentSpanStack);
        }
        return new Batch(starts, lines);
    }

    private void Changed(object? sender, DocumentChangeEventArgs e)
    {
        Cancel();
        var page = (_document.GetLineByOffset(e.Offset).LineNumber - 1) / PageSize;
        if (page + 1 < _starts.Count) _starts.RemoveRange(page + 1, _starts.Count - page - 1);
        foreach (var key in _pages.Keys)
            if (key >= page) _pages.Remove(key);
        _view.Redraw();
    }

    private void ViewportChanged(object? sender, EventArgs e)
    {
        if (_work is null || !_view.VisualLinesValid || _view.VisualLines.Count == 0) return;
        var visible = _view.VisualLines;
        var first = (visible[0].FirstDocumentLine.LineNumber - 1) / PageSize;
        var last = (visible[^1].LastDocumentLine.LineNumber - 1) / PageSize;
        _requested.RemoveWhere(page => page < first || page > last);
        if (_requested.Count == 0) Cancel();
    }

    private void Cancel()
    {
        if (_work is null) return;
        _work.Cancel();
        _work = null;
        _requested.Clear();
        _showChoice(false);
    }

    public void Dispose()
    {
        _document.Changed -= Changed;
        _view.VisualLinesChanged -= ViewportChanged;
        Cancel();
    }
}

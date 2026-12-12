using System.Buffers;
using System.Diagnostics;
using System.Text.RegularExpressions;
using AvaloniaEdit.Document;

namespace RustText.Demo.Editor;

internal sealed record SearchSnapshot(ITextSource Source)
{
    internal const int BlockSize = 16 * 1024;
    public ITextSourceVersion Version => Source.Version;
    public Lazy<string> Text { get; } = new(() => Source.Text);
    private SearchOptions? Query { get; init; }
    private List<int>? Anchors { get; init; }
    private List<int>? ExactOffsets { get; init; }

    public SearchSnapshot WithNavigationIndex(SearchSummary result, List<int>? anchors)
    {
        if (result.TimedOut) return this;
        // The minimap already owns every non-overlapping hit for small result sets.
        // A sample (or a disabled minimap) cannot answer arbitrary navigation requests.
        return this with
        {
            Query = result.LiteralOptions,
            Anchors = anchors,
            ExactOffsets = result.LiteralOptions is not null && result.MinimapOffsets.Count == result.Count
                ? result.MinimapOffsets as List<int> : null
        };
    }

    private bool UseBlocks(SearchOptions options) => !Text.IsValueCreated && Source is RopeTextSource
        && Source.TextLength > BlockSize && !options.IsRegex
        && options.Pattern.Length <= 2 * BlockSize;

    public SearchSummary Find(SearchOptions options, Regex query, int resultLimit, CancellationToken token,
        int caretLimit, int lineCount, List<int>? anchors, Action<SearchHit>? onFirst = null)
    {
        token.ThrowIfCancellationRequested();
        var matcher = new TextMatcher(options, query);
        return UseBlocks(options)
            ? TextOperations.Find(Blocks(options.Pattern.Length, 0, Source.TextLength), Source.TextLength, matcher, resultLimit,
                token, caretLimit, lineCount, anchors, onFirst)
            : TextOperations.Find(Text.Value, matcher, resultLimit, token, caretLimit, lineCount, anchors, onFirst);
    }

    // Include both neighbours for whole-word checks, even for a match starting at End - 1.
    internal IEnumerable<SearchBlock> Blocks(int length, int start, int end, bool backward = false)
    {
        if (start >= end) yield break;
        var rope = ((RopeTextSource)Source).GetRope();
        // Grow the step for large Ctrl+D selections so the same overlap isn't copied many times.
        var step = length <= 2 * BlockSize ? BlockSize : length;
        var tail = Math.Max(length, SearchBlock.PreviewLength - 1);
        var size = Math.Min(rope.Length, SearchBlock.PreviewBefore + Math.Min(step, end - start) + tail);
        var pooled = size <= 1024 * 1024;
        var buffer = pooled ? ArrayPool<char>.Shared.Rent(size) : GC.AllocateUninitializedArray<char>(size);
        try
        {
            while (start < end)
            {
                var count = Math.Min(step, end - start);
                var first = backward ? end - count : start;
                var offset = Math.Max(0, first - SearchBlock.PreviewBefore);
                var copied = Math.Min(rope.Length, first + count + tail) - offset;
                rope.CopyTo(offset, buffer, 0, copied);
                yield return new(buffer.AsMemory(0, copied), offset, first, first + count);
                if (backward) end -= count;
                else start += count;
            }
        }
        finally
        {
            if (pooled) ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal void CollectHighlights(TextMatcher matcher, int start, (int Offset, int Length)[] spans,
        List<TextMatch> matches, CancellationToken token)
    {
        var end = Math.Min(Source.TextLength, spans[^1].Offset + spans[^1].Length + 1);
        var blocks = Source is RopeTextSource
            ? Blocks(matcher.Options.Pattern.Length, start, end)
            : [new SearchBlock(Text.Value.AsMemory(), 0, start, end)];
        var line = 0;
        var next = start;
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            if (next >= block.End) continue;
            foreach (var local in matcher.EnumerateDocument(block.Text.Span, Math.Max(next, block.Start) - block.Offset))
            {
                var index = block.Offset + local.Index;
                if (index >= block.End) break;
                token.ThrowIfCancellationRequested();
                next = index + local.Length;
                while (line < spans.Length && index > spans[line].Offset + spans[line].Length) line++;
                if (line == spans.Length) return;
                if (next <= spans[line].Offset) continue;
                matches.Add(new(index, local.Length));
                if (matches.Count == TextOperations.MaximumHighlights) return;
            }
        }
    }

    public TextMatch? FindNext(SearchOptions options, Regex query, int offset, bool backward, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var matcher = new TextMatcher(options, query);
        var length = options.Pattern.Length;
        var indexed = Query == options;
        var anchors = indexed ? Anchors : null;
        if (indexed && ExactOffsets is { } offsets)
        {
            if (offsets.Count == 0) return null;
            var index = offsets.BinarySearch(offset);
            if (index < 0) index = ~index;
            if (backward) return new(index == 0 ? offsets[^1] : offsets[index - 1], length);
            // F3 from inside a match can find an overlapping hit absent from the full scan.
            if (index == 0 || offset >= offsets[index - 1] + length)
                return new(index == offsets.Count ? offsets[0] : offsets[index], length);
        }
        if (!UseBlocks(options))
            return TextOperations.FindNext(Text.Value, matcher, offset, backward, anchors, token);
        if (backward && !matcher.CanReverseLiteral)
        {
            var start = TextOperations.PreviousStart(anchors, offset);
            return TextOperations.FindPrevious(Blocks(length, start, Source.TextLength), matcher, offset, token);
        }

        var limit = Source.TextLength - length + 1;
        if (limit <= 0) return null;
        var split = Math.Clamp(offset, 0, limit);
        return backward ? Scan(0, split) ?? Scan(split, limit) : Scan(split, limit) ?? Scan(0, split);

        // Partition possible start positions, including enough following characters for the last one.
        TextMatch? Scan(int start, int end)
        {
            var started = Stopwatch.GetTimestamp();
            foreach (var block in Blocks(length, start, end, backward))
            {
                token.ThrowIfCancellationRequested();
                if (matcher.Expression is not null && Stopwatch.GetElapsedTime(started) >= query.MatchTimeout)
                    throw new RegexMatchTimeoutException();
                if (backward)
                {
                    var span = block.Text.Span.Slice(block.Start - block.Offset, block.End - block.Start + length - 1);
                    var last = span.LastIndexOf(options.Pattern, StringComparison.Ordinal);
                    if (last >= 0) return new(block.Start + last, length);
                }
                else
                {
                    var matches = matcher.EnumerateDocument(block.Text.Span, block.Start - block.Offset);
                    if (matches.MoveNext() && block.Offset + matches.Current.Index < block.End)
                        return new(block.Offset + matches.Current.Index, length);
                }
            }
            return null;
        }
    }
}

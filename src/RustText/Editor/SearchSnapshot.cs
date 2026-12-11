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
    public SearchOptions? Query { get; init; }
    public List<int>? Anchors { get; init; }

    private bool UseBlocks(SearchOptions options) => !Text.IsValueCreated && Source is RopeTextSource
        && Source.TextLength > BlockSize && !options.IsRegex && !options.WholeWord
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

    // The overlap supplies context for a preview and any match starting before End.
    private IEnumerable<SearchBlock> Blocks(int length, int start, int end, bool backward = false)
    {
        var rope = ((RopeTextSource)Source).GetRope();
        var tail = Math.Max(length, SearchBlock.PreviewLength) - 1;
        var buffer = ArrayPool<char>.Shared.Rent(SearchBlock.PreviewBefore + BlockSize + tail);
        try
        {
            while (start < end)
            {
                var count = Math.Min(BlockSize, end - start);
                var first = backward ? end - count : start;
                var offset = Math.Max(0, first - SearchBlock.PreviewBefore);
                var size = Math.Min(rope.Length, first + count + tail) - offset;
                rope.CopyTo(offset, buffer, 0, size);
                yield return new(buffer.AsMemory(0, size), offset, first, first + count);
                if (backward) end -= count;
                else start += count;
            }
        }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
    }

    public TextMatch? FindNext(SearchOptions options, Regex query, int offset, bool backward, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var matcher = new TextMatcher(options, query);
        var length = options.Pattern.Length;
        var anchors = Query == options ? Anchors : null;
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
                var span = block.Text.Span.Slice(block.Start - block.Offset, block.End - block.Start + length - 1);
                if (backward)
                {
                    var last = span.LastIndexOf(options.Pattern, StringComparison.Ordinal);
                    if (last >= 0) return new(block.Start + last, length);
                }
                else
                {
                    var matches = matcher.Enumerate(span);
                    if (matches.MoveNext()) return new(block.Start + matches.Current.Index, length);
                }
            }
            return null;
        }
    }
}

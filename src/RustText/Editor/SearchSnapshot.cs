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

    public TextMatch? FindNext(SearchOptions options, Regex query, int offset, bool backward, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var matcher = new TextMatcher(options, query);
        var length = options.Pattern.Length;
        if (Text.IsValueCreated || Source is not RopeTextSource source || source.TextLength <= BlockSize
            || options.IsRegex || options.WholeWord || length > 2 * BlockSize
            || backward && !matcher.CanReverseLiteral)
        {
            return TextOperations.FindNext(Text.Value, matcher, offset, backward, Query == options ? Anchors : null, token);
        }

        var limit = source.TextLength - length + 1;
        if (limit <= 0) return null;
        var split = Math.Clamp(offset, 0, limit);
        var rope = source.GetRope();
        var buffer = ArrayPool<char>.Shared.Rent(BlockSize + length - 1);
        try
        {
            return backward ? Scan(0, split) ?? Scan(split, limit) : Scan(split, limit) ?? Scan(0, split);
        }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }

        // Partition possible start positions, including enough following characters for the last one.
        TextMatch? Scan(int start, int end)
        {
            var started = Stopwatch.GetTimestamp();
            while (start < end)
            {
                token.ThrowIfCancellationRequested();
                if (matcher.Expression is not null && Stopwatch.GetElapsedTime(started) >= query.MatchTimeout)
                    throw new RegexMatchTimeoutException();
                var count = Math.Min(BlockSize, end - start);
                var index = backward ? end - count : start;
                var span = buffer.AsSpan(0, count + length - 1);
                rope.CopyTo(index, span, 0, span.Length);
                if (backward)
                {
                    var last = span.LastIndexOf(options.Pattern, StringComparison.Ordinal);
                    if (last >= 0) return new(index + last, length);
                    end -= count;
                }
                else
                {
                    var matches = matcher.Enumerate(span);
                    if (matches.MoveNext()) return new(index + matches.Current.Index, length);
                    start += count;
                }
            }
            return null;
        }
    }
}

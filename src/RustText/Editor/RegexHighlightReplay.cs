using System.Diagnostics;
using System.Text.RegularExpressions;

namespace RustText.Demo.Editor;

internal sealed class RegexHighlightReplay(Regex regex, List<int> checkpoints)
{
    // The count may stop far before the viewport. Only one viewport worker at a time
    // extends this index, and a new search gets its own copy even for the same summary.
    private const int CheckpointStride = 8192;
    internal readonly record struct Checkpoint(int Offset, bool AfterEmpty = false) : IComparable<Checkpoint>
    {
        public int CompareTo(Checkpoint other) => Offset.CompareTo(other.Offset);
    }

    private readonly List<Checkpoint> _starts = checkpoints.ConvertAll(offset => new Checkpoint(offset));
    private readonly bool _hasStartAnchor = regex.ToString().Contains(@"\G", StringComparison.Ordinal);
    private readonly int _literalWidth = NonOverlappingWidth(regex);
    private Regex? _resumeEmpty;

    private static int NonOverlappingWidth(Regex expression)
    {
        // A plain literal with a unique leading character cannot overlap an earlier match.
        // With case folding only a single code unit is unconditionally safe.
        var pattern = expression.ToString();
        if (pattern.Length is 0 or > 256 || Regex.Escape(pattern) != pattern) return 0;
        if (pattern.Length == 1) return 1;
        return (expression.Options & RegexOptions.IgnoreCase) == 0 && !pattern.AsSpan(1).Contains(pattern[0])
            ? pattern.Length : 0;
    }

    internal Checkpoint StartAt(int offset)
    {
        var index = _starts.BinarySearch(new(offset));
        return _starts[index >= 0 ? index : ~index - 1];
    }

    public async Task CollectAsync(string text, (int Offset, int Length)[] spans, List<TextMatch> matches,
        CancellationToken token)
    {
        if (_literalWidth > 0)
        {
            var next = 0;
            foreach (var (offset, length) in spans)
            {
                token.ThrowIfCancellationRequested();
                var from = Math.Max(next, offset - _literalWidth + 1);
                var to = Math.Min(text.Length, offset + length + _literalWidth);
                if (from >= to) continue;
                foreach (var match in regex.EnumerateMatches(text.AsSpan(from, to - from)))
                {
                    token.ThrowIfCancellationRequested();
                    matches.Add(new(from + match.Index, match.Length));
                    if (matches.Count == TextOperations.MaximumHighlights) return;
                    next = from + match.Index + match.Length;
                }
            }
            return;
        }
        var start = StartAt(spans[0].Offset);
        var line = 0;
        while (!CollectSlice(text, spans, matches, ref start, ref line, token))
            await Task.Yield();
    }

    private bool CollectSlice(string text, (int Offset, int Length)[] spans, List<TextMatch> matches,
        ref Checkpoint start, ref int line, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        var count = 0;
        var last = StartAt(start.Offset).Offset;
        // Keep both sides of the viewport available for lookaround and multiline matches.
        var enumerator = regex.EnumerateMatches(text, start.Offset);
        var resumeEmpty = start.AfterEmpty;
        if (resumeEmpty)
        {
            // After an empty match Regex advances one character without moving \G.
            // Replay that empty step at the old position. The extra alternative cannot
            // fire again until a nonempty match, when we switch back to the original.
            _resumeEmpty ??= new Regex(@"\G|" + regex, regex.Options, regex.MatchTimeout);
            enumerator = _resumeEmpty.EnumerateMatches(text, start.Offset - 1);
            enumerator.MoveNext();
        }
        while (enumerator.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            var match = enumerator.Current;
            while (line < spans.Length && match.Index > spans[line].Offset + spans[line].Length) line++;
            if (line == spans.Length) return true;
            var end = match.Index + match.Length;
            if (match.Length > 0 && end > spans[line].Offset)
            {
                matches.Add(new(match.Index, match.Length));
                if (matches.Count == TextOperations.MaximumHighlights) return true;
            }

            if (resumeEmpty && match.Length > 0)
            {
                enumerator = regex.EnumerateMatches(text, end);
                resumeEmpty = false;
            }
            var shouldYield = (++count & 63) == 0
                && (count >= 65536 || Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 25);
            if (!shouldYield && end - last < CheckpointStride) continue;
            if (match.Length == 0 && end == text.Length) return true;
            var next = match.Length == 0 ? new Checkpoint(end + 1, _hasStartAnchor) : new Checkpoint(end);
            if (next.Offset - last >= CheckpointStride)
            {
                var index = _starts.BinarySearch(next);
                if (index < 0 && next.Offset - _starts[~index - 1].Offset >= CheckpointStride
                    && (~index == _starts.Count || _starts[~index].Offset - next.Offset >= CheckpointStride))
                    _starts.Insert(~index, next);
                last = next.Offset;
            }
            if (shouldYield)
            {
                start = next;
                return false;
            }
        }
        return true;
    }
}

using System.Text.RegularExpressions;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace RustText.Demo.Editor;

internal static class LongLineHighlighting
{
    // Only the span stack survives a skipped line. Reuse lookahead across nested
    // rule sets so repeated substitutions don't each scan the rest of the line.
    internal static void Scan(HighlightingEngine engine, HighlightingRuleSet main, TextDocument document,
        DocumentLine line, CancellationToken token, Action<HighlightingSpan, ReadOnlySpan<char>>? onSpanStart = null)
    {
        token.ThrowIfCancellationRequested();
        var text = document.GetText(line);
        var stack = engine.CurrentSpanStack;
        var position = 0;
        var cache = new Dictionary<Regex, (int Index, int Length)>();
        HashSet<HighlightingSpan>? emptyStarts = null;

        (int Index, int Length) Find(Regex expression)
        {
            if (cache.TryGetValue(expression, out var match) && match.Index >= position) return match;
            token.ThrowIfCancellationRequested();
            var matches = expression.EnumerateMatches(text.AsSpan(), position);
            return cache[expression] = matches.MoveNext()
                ? (matches.Current.Index, matches.Current.Length)
                : (int.MaxValue, 0);
        }

        while (true)
        {
            var rules = stack.IsEmpty ? main : stack.Peek().RuleSet;
            HighlightingSpan? opening = null;
            var next = (Index: int.MaxValue, Length: 0);
            if (rules is not null)
            {
                var spans = rules.Spans;
                for (var i = 0; i < spans.Count && next.Index > position; i++)
                {
                    var match = Find(spans[i].StartExpression);
                    if (match.Index >= next.Index) continue;
                    next = match;
                    opening = spans[i];
                }
            }

            // AvaloniaEdit gives a nested start precedence over a simultaneous end.
            if (!stack.IsEmpty && next.Index > position)
            {
                var end = Find(stack.Peek().EndExpression);
                if (end.Index < next.Index)
                {
                    next = end;
                    opening = null;
                }
            }
            if (next.Index == int.MaxValue) break;

            if (next.Index != position || next.Length != 0) emptyStarts?.Clear();
            if (opening is not null && next.Length == 0 && !(emptyStarts ??= []).Add(opening))
                throw new InvalidOperationException("A highlighting span reopened without consuming text.");
            if (opening is not null) onSpanStart?.Invoke(opening, text.AsSpan(next.Index));
            stack = opening is null ? stack.Pop() : stack.Push(opening);
            position = next.Index + next.Length;
        }
        token.ThrowIfCancellationRequested();
        engine.CurrentSpanStack = stack;
    }
}

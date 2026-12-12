using System.Buffers;
using System.Diagnostics;
using System.Text.RegularExpressions;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

// A rope-backed result can be applied and undone as one TextDocument change.
internal sealed record SnapshotReplacement(ITextSource Text, int Count, IReadOnlyList<LineEndingKind>? MixedEndings)
{
    internal static SnapshotReplacement ReplaceAll(SearchSnapshot snapshot, SearchOptions options, Regex query,
        string replacement, CancellationToken token, IReadOnlyList<LineEndingKind>? originalEndings = null)
    {
        token.ThrowIfCancellationRequested();
        var matcher = new TextMatcher(options, query);
        if (options.IsRegex || options.Pattern.Length > 2 * SearchSnapshot.BlockSize
            || snapshot.Source is not RopeTextSource source || source.TextLength <= SearchSnapshot.BlockSize
            || originalEndings is not null && NeedsRemapping(source, options.Pattern, replacement))
        {
            var result = TextOperations.ReplaceAll(snapshot.Text.Value, matcher, replacement, options.IsRegex,
                token, originalEndings);
            return new(new StringTextSource(result.Text), result.Count, result.MixedEndings);
        }

        var started = Stopwatch.GetTimestamp();
        var input = source.GetRope();
        var output = new Rope<char>();
        var maximum = Math.Max(input.Length, TextOperations.MaximumEditorCharacters);
        var count = 0;
        var copied = 0;
        var buffered = 0;
        var buffer = ArrayPool<char>.Shared.Rent(SearchSnapshot.BlockSize);
        try
        {
            foreach (var block in snapshot.Blocks(options.Pattern.Length, 0, input.Length))
            {
                TextOperations.CheckReplacementBudget(started, token);
                var start = Math.Max(copied, block.Start);
                if (start >= block.End) continue;
                var text = block.Text.Span;
                foreach (var match in matcher.EnumerateDocument(text, start - block.Offset))
                {
                    var index = block.Offset + match.Index;
                    if (index >= block.End) break;
                    if ((count++ & 63) == 0) TextOperations.CheckReplacementBudget(started, token);
                    TextOperations.CheckReplacementLength(input.Length + (long)count * (replacement.Length - match.Length), maximum);

                    if (copied < block.Start) ShareUntil(block.Start);
                    Append(text.Slice(copied - block.Offset, index - copied));
                    Append(replacement);
                    copied = index + match.Length;
                }
                // Copy only the remainder of a changed block. Unchanged runs are shared at the next hit.
                if (copied > start && copied < block.End)
                {
                    Append(text.Slice(copied - block.Offset, block.End - copied));
                    copied = block.End;
                }
            }

            if (count != 0) ShareUntil(input.Length);
            TextOperations.CheckReplacementBudget(started, token);
            return new(count == 0 ? source : new RopeTextSource(output), count, originalEndings);
        }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }

        void ShareUntil(int end)
        {
            Flush();
            if (end > copied) output.AddRange(input.GetRange(copied, end - copied));
            copied = end;
        }

        void Append(ReadOnlySpan<char> value)
        {
            while (!value.IsEmpty)
            {
                var take = Math.Min(value.Length, buffer.Length - buffered);
                value[..take].CopyTo(buffer.AsSpan(buffered));
                value = value[take..];
                buffered += take;
                if (buffered == buffer.Length) Flush();
            }
        }

        void Flush()
        {
            if (buffered == 0) return;
            TextOperations.CheckReplacementBudget(started, token);
            output.AddRange(buffer, 0, buffered);
            buffered = 0;
        }
    }

    // Deletion can join an existing CR and LF, except in the editor's usual LF-normalized input.
    private static bool NeedsRemapping(ITextSource source, string pattern, string replacement) =>
        pattern.AsSpan().ContainsAny('\r', '\n') || replacement.AsSpan().ContainsAny('\r', '\n')
        || replacement.Length == 0 && source.IndexOf('\r', 0, source.TextLength) >= 0;
}

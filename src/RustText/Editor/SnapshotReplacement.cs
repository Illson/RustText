using System.Buffers;
using System.Diagnostics;
using System.Text.RegularExpressions;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

// A rope-backed result can be applied and undone as one TextDocument change.
internal sealed record SnapshotReplacement(ITextSource Text, int Count, IReadOnlyList<LineEndingKind>? MixedEndings)
{
    internal static (string? Text, MixedLineEndings? Endings) ReplaceSelection(SearchSnapshot snapshot,
        SearchOptions options, Regex query, string replacement, int offset, int length, MixedLineEndings? original,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        Match? match = null;
        IReadOnlyList<ReplacementLineEndings.Reference> references = [];
        var inserted = replacement;
        if (options.IsRegex)
        {
            // Restarting at the selection would move \G and could change the winning capture.
            var start = TextOperations.HasContiguousAnchor(options) ? 0 : offset;
            match = query.Match(snapshot.Text.Value, start);
            while (match.Success && match.Index < offset)
            {
                CheckOperation();
                match = match.NextMatch();
            }
            if (!match.Success || match.Index != offset || match.Length != length) return default;
            if (replacement.Contains('$'))
            {
                // Repeated prefix/suffix references can exceed the CLR string limit before Result returns.
                const int maxStringLength = 0x3FFFFFDF;
                var template = ReplacementLineEndings.Analyze(query, replacement, CheckOperation);
                references = template.References;
                long expandedLength = template.LiteralLength;
                foreach (var reference in references)
                {
                    var range = reference.Source(match, snapshot.Source.TextLength);
                    expandedLength += range.End.Value - range.Start.Value;
                    TextOperations.CheckReplacementLength(expandedLength, maxStringLength);
                }
                CheckOperation();
                inserted = match.Result(replacement);
            }
        }
        else
        {
            if (length != options.Pattern.Length) return default;
            var left = options.WholeWord && offset > 0 ? 1 : 0;
            var right = options.WholeWord && offset + length < snapshot.Source.TextLength ? 1 : 0;
            var context = snapshot.Source.GetTextAsMemory(offset - left, left + length + right);
            var matches = query.EnumerateMatches(context.Span, left);
            if (!matches.MoveNext() || matches.Current.Index != left) return default;
        }

        CheckOperation();
        if (original is null) return (inserted, null);
        var removed = match is null ? options.Pattern.AsSpan() : match.ValueSpan;
        if (!removed.ContainsAny('\r', '\n') && !inserted.AsSpan().ContainsAny('\r', '\n')
            && (offset == 0 || snapshot.Source.GetCharAt(offset - 1) != '\r'))
            return (inserted, null);

        var text = snapshot.Text.Value;
        var endings = new ReplacementLineEndings(text, original, replacement, references, CheckOperation);
        endings.AppendSource(0, offset);
        if (match is null) endings.AppendLiteralReplacement(offset, length, inserted);
        else endings.AppendReplacement(match, inserted);
        endings.AppendSource(offset + length, text.Length);
        CheckOperation();
        return (inserted, endings.Result.Build());

        void CheckOperation() => TextOperations.CheckReplacementBudget(started, token);
    }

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

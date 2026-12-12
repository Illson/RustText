using System.Text;

namespace RustText.Demo.Editor;

internal static partial class TextOperations
{
    public static (string? Text, MixedLineEndings? MixedEndings) TryRemoveDuplicateLines(
        string text, MixedLineEndings? originalEndings, int firstLineIndex, bool followedByLf, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
        StringBuilder? result = null;
        List<LineEndingKind>? endings = null;
        var changedStart = firstLineIndex;
        var lineIndex = firstLineIndex;
        var lastEndingLength = 0;
        for (var offset = 0; offset < text.Length;)
        {
            token.ThrowIfCancellationRequested();
            var input = text.AsMemory(offset);
            var consumed = ReadLine(input, out var line);
            var endingLength = consumed - line.Length;
            if (seen.Add(line.Span))
            {
                if (result is not null)
                {
                    // A removed row can bring a bare CR and LF together; keep the two breaks.
                    if (result[^1] == '\r' && input.Span[0] == '\n') result.Append('\n');
                    result.Append(input.Span[..consumed]);
                    if (endingLength != 0) endings?.Add(originalEndings![lineIndex]);
                }
                lastEndingLength = endingLength;
            }
            else if (result is null)
            {
                result = new StringBuilder().Append(text.AsSpan(0, offset));
                changedStart = lineIndex;
                if (originalEndings is not null) endings = [];
            }
            if (endingLength != 0) lineIndex++;
            offset += consumed;
        }

        if (result is null) return (null, null);
        if (lastEndingLength != 0 && text[^1] is not ('\r' or '\n'))
        {
            result.Length -= lastEndingLength;
            if (endings is { Count: > 0 }) endings.RemoveAt(endings.Count - 1);
            else changedStart--; // The last retained delimiter was in the unchanged prefix.
        }
        if (followedByLf && result[^1] == '\r') result.Append('\n');
        return (result.ToString(), originalEndings?.ReplaceRange(changedStart, lineIndex - changedStart, endings!));
    }
}

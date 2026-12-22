using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace RustText.Demo.Editor;

internal static class MarkdownFences
{
    // XSHD cannot use a begin capture as the end pattern of a later line.
    private sealed class Fence(char marker, int length, int indent) : HighlightingSpan
    {
        internal bool Continues(ReadOnlySpan<char> line, out bool closes)
        {
            var text = line;
            var spaces = SkipIndent(ref text, 0);
            var count = 0;
            while (count < text.Length && text[count] == marker) count++;
            closes = spaces <= indent + 3 && count >= length && text[count..].Trim().IsEmpty;
            return spaces >= indent || text.Trim().IsEmpty;
        }
    }

    private static int SkipIndent(ref ReadOnlySpan<char> text, int column)
    {
        while (!text.IsEmpty && text[0] is ' ' or '\t')
        {
            column += text[0] == '\t' ? 4 - column % 4 : 1;
            text = text[1..];
        }
        return column;
    }

    private static Fence? Open(ReadOnlySpan<char> text)
    {
        var column = SkipIndent(ref text, 0);
        if (column > 3 || text.Length < 3) return null;
        var indent = 0;
        while (text[0] is not ('`' or '~'))
        {
            var markerLength = 1;
            if (text[0] is not ('-' or '+' or '*'))
            {
                var digits = text[..Math.Min(10, text.Length)].IndexOfAnyExceptInRange('0', '9');
                if (digits < 1 || text[digits] is not ('.' or ')')) return null;
                markerLength += digits;
            }
            text = text[markerLength..];
            var start = column + markerLength;
            column = SkipIndent(ref text, start);
            if (column - start is < 1 or > 4 || text.Length < 3) return null;
            indent = column;
        }
        var marker = text[0];
        var length = 1;
        while (length < text.Length && text[length] == marker) length++;
        if (length < 3 || marker == '`' && text[length..].Contains('`')) return null;
        return new Fence(marker, length, indent);
    }

    internal static HighlightedLine? Process(HighlightingEngine engine, TextDocument document,
        DocumentLine line, bool highlight, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var text = document.GetTextAsMemory(line.Offset, line.Length).Span;
        if (!engine.CurrentSpanStack.IsEmpty && engine.CurrentSpanStack.Peek() is Fence open)
        {
            var continues = open.Continues(text, out var closes);
            if (closes || !continues) engine.CurrentSpanStack = engine.CurrentSpanStack.Pop();
            if (continues) return highlight ? Colored() : null;
        }

        if (Open(text) is { } fence)
        {
            engine.CurrentSpanStack = engine.CurrentSpanStack.Push(fence);
            return highlight ? Colored() : null;
        }
        if (highlight) return engine.HighlightLine(document, line);
        if (line.Length > 4096)
            LongLineHighlighting.Scan(engine, ScriptHighlighting.ForExtension(".md")!.MainRuleSet, document, line, token);
        else engine.ScanLine(document, line);
        return null;

        HighlightedLine Colored()
        {
            var result = new HighlightedLine(document, line);
            if (line.Length > 0) result.Sections.Add(new HighlightedSection
            {
                Offset = line.Offset, Length = line.Length,
                Color = ScriptHighlighting.ForExtension(".md")!.GetNamedColor("Code")
            });
            return result;
        }
    }
}

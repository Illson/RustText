using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace RustText.Demo.Editor;

internal static class MarkdownFences
{
    // XSHD cannot use a begin capture as the end pattern of a later line.
    private sealed class Fence(char marker, int length) : HighlightingSpan
    {
        internal bool Closes(ReadOnlySpan<char> line) => IsClosing(line, marker, length);
    }

    internal static bool IsClosing(ReadOnlySpan<char> line, char marker, int length)
    {
        var text = line.TrimStart(' ');
        if (line.Length - text.Length > 3) return false;
        var count = 0;
        while (count < text.Length && text[count] == marker) count++;
        return count >= length && text[count..].Trim().IsEmpty;
    }

    internal static bool TryOpen(ReadOnlySpan<char> text, out char marker, out int length)
    {
        var prefix = text.TrimStart(' ');
        marker = prefix.IsEmpty ? '\0' : prefix[0];
        length = 0;
        if (text.Length - prefix.Length > 3 || marker is not ('`' or '~')) return false;
        while (length < prefix.Length && prefix[length] == marker) length++;
        return length >= 3 && (marker != '`' || !prefix[length..].Contains('`'));
    }

    internal static HighlightedLine? Process(HighlightingEngine engine, TextDocument document,
        DocumentLine line, bool highlight, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stack = engine.CurrentSpanStack;
        var text = document.GetTextAsMemory(line.Offset, line.Length).Span;
        if (!stack.IsEmpty && stack.Peek() is Fence open)
        {
            if (open.Closes(text)) engine.CurrentSpanStack = stack.Pop();
            return highlight ? Colored() : null;
        }

        if (TryOpen(text, out var marker, out var length))
        {
            engine.CurrentSpanStack = stack.Push(new Fence(marker, length));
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

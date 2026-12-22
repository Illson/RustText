using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace RustText.Demo.Editor;

internal static class MarkdownFences
{
    // XSHD cannot use a begin capture as the end pattern of a later line.
    private sealed class Fence(char marker, int length) : HighlightingSpan
    {
        internal bool Closes(ReadOnlySpan<char> text)
        {
            var count = 0;
            while (count < text.Length && text[count] == marker) count++;
            return count >= length && text[count..].Trim().IsEmpty;
        }
    }

    // Pages resume with the enclosing list widths, from outside in. Zero denotes a quote.
    private sealed class Containers(int[] widths, bool paragraph) : HighlightingSpan
    {
        internal readonly int[] Widths = widths;
        internal readonly bool Paragraph = paragraph;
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

    private static void SkipQuote(ref ReadOnlySpan<char> text, ref int column, out int indent)
    {
        text = text[1..];
        indent = column + 1;
        column = SkipIndent(ref text, indent);
        if (column > indent) indent++;
    }

    private static int ListMarker(ReadOnlySpan<char> text)
    {
        if (text[0] is '-' or '+' or '*') return 1;
        var digits = text[..Math.Min(10, text.Length)].IndexOfAnyExceptInRange('0', '9');
        return digits > 0 && text[digits] is '.' or ')' ? digits + 1 : 0;
    }

    private static bool IsSeparator(ReadOnlySpan<char> text) =>
        text.Length >= 3 && text[0] is '-' or '_' or '*'
        && !text.ContainsAnyExcept(text[0], ' ', '\t') && text.Count(text[0]) >= 3;

    private static bool IsHeading(ReadOnlySpan<char> text, bool paragraph)
    {
        if (paragraph && text[0] is '-' or '=' && !text.TrimEnd().ContainsAnyExcept(text[0])) return true;
        var hashes = 0;
        while (hashes < text.Length && text[hashes] == '#') hashes++;
        return hashes is >= 1 and <= 6 && (hashes == text.Length || text[hashes] is ' ' or '\t');
    }

    private static Fence? Open(ReadOnlySpan<char> text)
    {
        if (text.Length < 3 || text[0] is not ('`' or '~')) return null;
        var marker = text[0];
        var length = 1;
        while (length < text.Length && text[length] == marker) length++;
        if (length < 3 || marker == '`' && text[length..].Contains('`')) return null;
        return new Fence(marker, length);
    }

    private static bool ReadFence(HighlightingEngine engine, ReadOnlySpan<char> text)
    {
        var stack = engine.CurrentSpanStack;
        var open = stack.IsEmpty ? null : stack.Peek() as Fence;
        if (open is not null) stack = stack.Pop();
        var previous = stack.IsEmpty ? null : stack.Peek() as Containers;
        var column = SkipIndent(ref text, 0);
        var indent = 0;
        var depth = 0;
        ReadOnlySpan<int> widths = previous?.Widths;
        foreach (var width in widths)
        {
            if (width == 0)
            {
                if (column - indent > 3 || text.IsEmpty || text[0] != '>') break;
                SkipQuote(ref text, ref column, out indent);
            }
            else
            {
                if (column < indent + width && !text.IsEmpty) break;
                indent += width;
            }
            depth++;
        }
        if (open is not null && depth == widths.Length)
        {
            if (column - indent <= 3 && open.Closes(text)) engine.CurrentSpanStack = stack;
            return true;
        }

        // Match the preview's nesting limit and never mutate a cached page start.
        Span<int> levels = stackalloc int[32];
        widths[..depth].CopyTo(levels);
        var matched = depth;
        var paragraph = previous?.Paragraph == true;
        while (depth < levels.Length && column - indent <= 3 && !text.IsEmpty)
        {
            if (text[0] == '>')
            {
                SkipQuote(ref text, ref column, out indent);
                levels[depth++] = 0;
                continue;
            }
            if (IsSeparator(text))
            {
                text = default;
                break;
            }
            var marker = ListMarker(text);
            if (marker == 0 || marker < text.Length && text[marker] is not (' ' or '\t')) break;
            // Only a nonempty item, numbered 1 if ordered, can interrupt a paragraph.
            if (paragraph && depth == matched && matched == widths.Length && (text[marker..].TrimStart().IsEmpty
                || marker > 1 && !text[..(marker - 1)].TrimStart('0').SequenceEqual("1"))) break;
            var start = column + marker;
            text = text[marker..];
            column = SkipIndent(ref text, start);
            var content = column - start is >= 1 and <= 4 ? column : start + 1;
            levels[depth++] = content - indent;
            indent = content;
        }
        var fence = column - indent <= 3 ? Open(text) : null;
        var nextParagraph = fence is null && !text.IsEmpty && !IsHeading(text, paragraph)
            && (column - indent <= 3 || paragraph && depth == matched);
        // A lazy continuation of a paragraph can omit the list indent or quote prefix.
        if (nextParagraph && paragraph && depth == matched && depth < widths.Length) return false;
        if (!levels[..depth].SequenceEqual(widths) || paragraph != nextParagraph)
        {
            if (previous is not null) stack = stack.Pop();
            if (depth > 0 || nextParagraph) stack = stack.Push(new Containers(levels[..depth].ToArray(), nextParagraph));
        }
        engine.CurrentSpanStack = fence is null ? stack : stack.Push(fence);
        return fence is not null;
    }

    internal static HighlightedLine? Process(HighlightingEngine engine, TextDocument document,
        DocumentLine line, bool highlight, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ReadFence(engine, document.GetTextAsMemory(line.Offset, line.Length).Span))
        {
            if (!highlight) return null;
            var result = new HighlightedLine(document, line);
            if (line.Length > 0) result.Sections.Add(new HighlightedSection
            {
                Offset = line.Offset, Length = line.Length,
                Color = ScriptHighlighting.ForExtension(".md")!.GetNamedColor("Code")
            });
            return result;
        }

        // The Markdown grammar has only single-line rules. Keep container state out of XSHD.
        if (!highlight) return null;
        var stack = engine.CurrentSpanStack;
        if (!stack.IsEmpty) engine.CurrentSpanStack = stack.Pop();
        var highlighted = engine.HighlightLine(document, line);
        engine.CurrentSpanStack = stack;
        return highlighted;
    }
}

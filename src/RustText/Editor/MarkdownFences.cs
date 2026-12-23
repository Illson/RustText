using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using Markdig.Helpers;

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
            if (count < length) return false;
            foreach (var c in text[count..])
                if (!CharHelper.IsWhitespace(c)) return false;
            return true;
        }
    }

    private enum Block { None, Paragraph, Definitions, Table }

    // Outside in: zero denotes a quote, a negative width an item that started empty.
    private sealed class Containers(int[] widths, Block block, int cells) : HighlightingSpan
    {
        internal readonly int[] Widths = widths;
        internal readonly Block Content = block;
        internal readonly int Cells = cells;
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

    // GFM splits on unescaped pipes before inline parsing. Keep only the header width across pages.
    private static int TableColumns(ReadOnlySpan<char> text, bool delimiter)
    {
        const string spaces = " \t\v\f";
        if (delimiter && (text[0] is not ('|' or '-' or ':' or '\v' or '\f') || text.IndexOfAny("|:\v\f") < 0))
            return 0;
        if (!delimiter && !text.Contains('|')) return 1;
        if (text[0] == '|') text = text[1..].TrimStart(spaces);
        var columns = 0;
        while (!text.IsEmpty)
        {
            var end = 0;
            while (end < text.Length && text[end] != '|')
            {
                if (text[end] == '\\' && end + 1 < text.Length && text[end + 1] == '|') end++;
                end++;
            }
            if (delimiter)
            {
                var cell = text[..end].Trim(spaces);
                if (cell.StartsWith(':')) cell = cell[1..];
                if (cell.EndsWith(':')) cell = cell[..^1];
                if (cell.IsEmpty || cell.ContainsAnyExcept('-')) return 0;
            }
            columns++;
            if (end == text.Length) break;
            text = text[(end + 1)..].TrimStart(spaces);
        }
        return columns;
    }

    private static (Block, int) ReadContent(ReadOnlySpan<char> text, Containers? previous, bool canStartTable)
    {
        if (previous?.Content is Block.Paragraph or Block.Definitions)
        {
            // Markdig attempts a valid delimiter only once per paragraph, even on a width mismatch.
            if (previous.Cells < 0) return (Block.Paragraph, -1);
            var delimiter = canStartTable ? TableColumns(text, delimiter: true) : 0;
            if (delimiter > 0) return delimiter == previous.Cells ? (Block.Table, 0) : (Block.Paragraph, -1);
        }
        var cells = TableColumns(text, delimiter: false);
        if (previous?.Content == Block.Table && cells > 0) return (Block.Table, 0);
        if (previous?.Content is not (Block.Paragraph or Block.Table) && IsLinkDefinition(text))
            return (Block.Definitions, cells);
        return (Block.Paragraph, cells);
    }

    private static bool IsLinkDefinition(ReadOnlySpan<char> text)
    {
        // shortcut: check single-line definitions up to 4096 characters, extend if fence tracking needs multiline definitions.
        if (text[0] != '[' || text.Length > 4096 || !text.Contains("]:", StringComparison.Ordinal)) return false;
        var slice = new StringSlice(text.ToString());
        return LinkHelper.TryParseLinkReferenceDefinition(ref slice, out _, out _, out _, out _, out _, out _);
    }

    private static bool IsHeading(ReadOnlySpan<char> text, bool paragraph)
    {
        if (paragraph && text[0] is '-' or '=' && !text.TrimEnd(" \t").ContainsAnyExcept(text[0])) return true;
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
                if (text.IsEmpty && width < 0 && open is null) break;
                if (column < indent + Math.Abs(width) && !text.IsEmpty) break;
                indent += Math.Abs(width);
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
        var block = previous?.Content ?? Block.None;
        var paragraph = block is Block.Paragraph or Block.Definitions;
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
            if (paragraph && depth == matched && matched == widths.Length && (text[marker..].TrimStart(" \t").IsEmpty
                || marker > 1 && !text[..(marker - 1)].TrimStart('0').SequenceEqual("1"))) break;
            var start = column + marker;
            text = text[marker..];
            column = SkipIndent(ref text, start);
            var content = !text.IsEmpty && column - start is >= 1 and <= 4 ? column : start + 1;
            levels[depth++] = text.IsEmpty ? indent - content : content - indent;
            indent = content;
        }
        var fence = column - indent <= 3 ? Open(text) : null;
        var same = depth == matched && matched == widths.Length;
        var next = Block.None;
        var cells = 0;
        // Definitions keep the paragraph open for list interruption but supply no text for a Setext heading.
        if (fence is null && !text.IsEmpty && !(column - indent <= 3 && IsHeading(text, block == Block.Paragraph && same))
            && (column - indent <= 3 || paragraph && depth == matched))
        {
            // A lazy continuation can supply the table header, but not its delimiter.
            var lazy = paragraph && depth == matched && matched < widths.Length;
            if (lazy)
            {
                widths.CopyTo(levels);
                depth = widths.Length;
            }
            (next, cells) = ReadContent(text, same || lazy ? previous : null, same && column - indent <= 3);
        }
        if (!levels[..depth].SequenceEqual(widths) || block != next || (previous?.Cells ?? 0) != cells)
        {
            if (previous is not null) stack = stack.Pop();
            if (depth > 0 || next != Block.None) stack = stack.Push(new Containers(levels[..depth].ToArray(), next, cells));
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

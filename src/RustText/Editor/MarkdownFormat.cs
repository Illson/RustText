using System.Text.RegularExpressions;
using AvaloniaEdit.Document;

namespace RustText.Demo.Editor;

internal static partial class MarkdownFormat
{
    internal static readonly string[] Extensions = [".md", ".markdown", ".mdx", ".mdwn", ".mdc"];

    internal static bool IsExtension(string? extension) =>
        Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    internal static bool DetectByContent(string? extension) =>
        string.IsNullOrEmpty(extension) || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);

    // Called while typing. Only inspect the start of a message, never parse the whole buffer here.
    internal static bool LooksLikeMarkdown(TextDocument document)
    {
        var text = document.GetTextAsMemory(0, Math.Min(document.TextLength, 4096)).Span;
        while (!text.IsEmpty && (text[0] == '\uFEFF' || char.IsWhiteSpace(text[0])))
            text = text[1..];
        if (text.IsEmpty || text[0] == '{' || text.StartsWith("//") || text.StartsWith("/*")) return false;
        if (text[0] == '[') return StartsWithLink(text);
        if (text.IndexOfAny("#`*_~[|>+-.)") < 0) return false;

        var items = 0;
        foreach (var line in text.EnumerateLines())
        {
            if (Markup().IsMatch(line)) return true;
            if (ListItem().IsMatch(line) && ++items == 2) return true;
        }
        return false;
    }

    private static bool StartsWithLink(ReadOnlySpan<char> text)
    {
        if (text[1..].TrimStart() is ['/', '/' or '*', ..] || !Link().IsMatch(text)) return false;
        if (!TextOperations.IsJsonContainerPrefix(text)) return true;

        // Only a comment that crosses the apparent label end can hide it.
        var labelEnd = text.IndexOf(']');
        var commentEnd = 1;
        while (commentEnd < labelEnd
            && JsonLexing.FindComment(text[commentEnd..labelEnd], default) is var offset && offset >= 0)
        {
            var commentStart = commentEnd + offset;
            commentEnd = commentStart + JsonLexing.CommentLength(text[commentStart..], out _);
        }
        if (commentEnd <= labelEnd) return true;

        var rest = JsonLexing.SkipTrivia(text[commentEnd..]);
        var arrayEnd = rest.IndexOf(']');
        return arrayEnd < 0 || rest[(arrayEnd + 1)..].StartsWith('(');
    }

    private const string InlineLink = """\[[^\[\]"\r\n]+\]\([^\r\n)]+\)""";

    [GeneratedRegex("^" + InlineLink)]
    private static partial Regex Link();

    [GeneratedRegex(@"^ {0,3}(?:#{1,6}\s+\S|`{3,}|~{3,}|>\s+\S|\|?\s*:?-{3,}:?\s*\||[-+*]\s+\[[ xX]\])"
        + @"|\*\*[^\s*][^*]*\*\*|(?<!\w)__[^\s_][^_]*__(?!\w)|(?<!\w)\*[^\s*][^*]*?(?<!\s)\*(?!\w)"
        + @"|`[^`]+`|~~[^~]+~~|" + InlineLink)]
    private static partial Regex Markup();

    [GeneratedRegex(@"^\s*(?:[-+*]|\d{1,9}[.)])\s+\S")]
    private static partial Regex ListItem();
}

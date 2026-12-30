using System.Runtime.CompilerServices;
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

    private const int ProbeLength = 4096;
    private static readonly ConditionalWeakTable<TextDocument, Probe> Probes = new();

    // Shared views use the same result. Invalidate on each change, including inside a batched update.
    private sealed class Probe
    {
        public bool? Result;

        public Probe(TextDocument document)
        {
            document.Changed += (_, change) =>
            {
                if (change.Offset < ProbeLength) Result = null;
            };
        }
    }

    // Called while typing. Only inspect the start of a message, never parse the whole buffer here.
    internal static bool LooksLikeMarkdown(TextDocument document, Action? onPrefixRead = null)
    {
        var length = Math.Min(document.TextLength, ProbeLength);
        var probe = Probes.GetValue(document, static doc => new Probe(doc));
        return probe.Result ??= CheckPrefix(document, length, onPrefixRead);
    }

    private static bool CheckPrefix(TextDocument document, int length, Action? onPrefixRead)
    {
        Span<char> prefix = stackalloc char[length];
        document.CopyTextTo(0, prefix);
        onPrefixRead?.Invoke();
        ReadOnlySpan<char> text = prefix;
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
        return !HasJsonContinuation(text, text.IndexOf(']'));
    }

    private static bool HasJsonContinuation(ReadOnlySpan<char> text, int labelEnd)
    {
        // shortcut: require the outer ']' inside the probe; revisit if incomplete arrays need to win over links.
        var depth = 1;
        var labelInComment = false;
        for (var index = 1; index < text.Length && (index < labelEnd || labelInComment);)
        {
            var rest = text[index..];
            switch (rest[0])
            {
                case '/' when JsonLexing.CommentLength(rest, out _) is var length && length > 0:
                    labelInComment |= index < labelEnd && index + length > labelEnd;
                    index += length;
                    continue;
                case '"':
                    index += JsonLexing.StringLength(rest, out _);
                    continue;
                case '[' or '{':
                    depth++;
                    break;
                case '}' when depth > 1:
                case ']':
                    if (--depth == 0) return labelInComment && rest[1..] is not ['(', ..];
                    break;
                case ',' or ':':
                case var c when char.IsWhiteSpace(c):
                    break;
                // Leave number syntax and incomplete literals to JSON diagnostics.
                case '-' or '+' or '.' or >= '0' and <= '9':
                    index++;
                    while (index < text.Length && text[index] is '-' or '+' or '.' or 'e' or 'E' or >= '0' and <= '9')
                        index++;
                    continue;
                case 't' or 'f' or 'n':
                    var wordEnd = rest.IndexOfAnyExceptInRange('a', 'z');
                    var word = wordEnd < 0 ? rest : rest[..wordEnd];
                    if (!"true".AsSpan().StartsWith(word, StringComparison.Ordinal)
                        && !"false".AsSpan().StartsWith(word, StringComparison.Ordinal)
                        && !"null".AsSpan().StartsWith(word, StringComparison.Ordinal)) return false;
                    index += word.Length;
                    continue;
                default:
                    return false;
            }
            index++;
        }
        return false;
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

using System.Xml;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using AvaloniaEdit.Rendering;

namespace RustText.Demo.Editor;

internal enum JsonTokenKind { Key, String, Number, Literal, Punctuation, Comment }

internal readonly record struct JsonToken(int Start, int Length, JsonTokenKind Kind);

internal sealed class JsonColorizer : HighlightingColorizer
{
    private const int MaxColoredLineLength = 4096;
    private const int MaxColoredTokensPerLine = 512;

    // AvaloniaEdit keeps the block-comment state current across edits, folds and scrolling.
    private static readonly Lazy<IHighlightingDefinition> CommentSpans = new(() =>
    {
        using var markup = XmlReader.Create(new StringReader("""
            <SyntaxDefinition name="JSON comments" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
                <RuleSet>
                    <Span begin="//" end="$" />
                    <Span begin="/\*" end="\*/" multiline="true" />
                    <Span begin="&quot;(?:[^&quot;\\]|\\.)*(?:&quot;|\\?$)" end="(?=)" />
                </RuleSet>
            </SyntaxDefinition>
            """));
        return HighlightingLoader.Load(markup, null);
    });

    private readonly IBrush[] _palette =
    [
        FocusTheme.JsonKey,
        FocusTheme.JsonString,
        FocusTheme.JsonNumber,
        FocusTheme.JsonLiteral,
        FocusTheme.Text,
        FocusTheme.Muted
    ];
    private DocumentHighlighter? _commentState;
    private bool _allowComments;

    public bool Enabled { get; private set; }

    internal bool SetMode(TextView view, bool enabled, bool allowComments)
    {
        view.SyntaxColorsOnWrap = enabled;
        if (Enabled == enabled && _allowComments == allowComments) return false;
        if (_allowComments != allowComments)
        {
            DeregisterServices(view);
            _allowComments = allowComments;
            _commentState = null;
            RegisterServices(view);
        }
        Enabled = enabled;
        return true;
    }

    protected override IHighlighter CreateHighlighter(TextView view, TextDocument document) =>
        _allowComments ? _commentState = new DocumentHighlighter(document, CommentSpans.Value) : null!;

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!Enabled)
        {
            return;
        }

        // shortcut: skip long or dense lines until AvaloniaEdit can style them without rescanning runs.
        if (line.Length > MaxColoredLineLength) return;

        base.ColorizeLine(line);
        var document = CurrentContext.Document;
        var inBlockComment = StartsInBlockComment(line);
        var tokens = Tokenize(document.GetText(line),
            index => NextNonTrivia(document, line.Offset + index, _allowComments) == ':', _allowComments, inBlockComment);
        if (line.Length > MaxColoredTokensPerLine)
        {
            var boundedTokens = tokens.Take(MaxColoredTokensPerLine + 1).ToArray();
            if (boundedTokens.Length > MaxColoredTokensPerLine) return;
            tokens = boundedTokens;
        }

        foreach (var token in tokens)
        {
            ChangeLinePart(line.Offset + token.Start, line.Offset + token.Start + token.Length,
                element => element.TextRunProperties.SetForegroundBrush(_palette[(int)token.Kind]));
        }
    }

    internal static bool Applies(string? path, TextDocument document) => path is null
        ? NextNonTrivia(document, 0, allowComments: true) is '{' or '['
        : TextOperations.IsJsonPath(path);

    private bool StartsInBlockComment(DocumentLine line) =>
        _commentState?.GetSpanStack(line.LineNumber - 1).IsEmpty == false;

    internal bool IsCodeAt(TextDocument document, int offset)
    {
        var line = document.GetLineByOffset(offset);
        var prefix = document.GetTextAsMemory(line.Offset, offset - line.Offset).Span;
        if (StartsInBlockComment(line))
        {
            var end = prefix.IndexOf("*/", StringComparison.Ordinal);
            if (end < 0) return false;
            prefix = prefix[(end + 2)..];
        }

        while (prefix.IndexOfAny('"', '/') is var start && start >= 0)
        {
            prefix = prefix[start..];
            var complete = true;
            var length = prefix[0] == '"' ? JsonLexing.StringLength(prefix, out complete)
                : _allowComments ? JsonLexing.CommentLength(prefix, out complete) : 0;
            if (length == 0)
            {
                prefix = prefix[1..];
                continue;
            }
            if (!complete || prefix is ['/', '/', ..]) return false;
            prefix = prefix[length..];
        }
        return true;
    }

    internal static IEnumerable<JsonToken> Tokenize(string line, Func<int, bool>? colonAfter = null,
        bool allowComments = true, bool inBlockComment = false)
    {
        var index = 0;
        if (inBlockComment)
        {
            var end = line.IndexOf("*/", StringComparison.Ordinal);
            index = end >= 0 ? end + 2 : line.Length;
            if (index > 0) yield return new JsonToken(0, index, JsonTokenKind.Comment);
        }

        while (index < line.Length)
        {
            var start = index++;
            var character = line[start];
            if (character == '"')
            {
                yield return new JsonToken(start, 1, JsonTokenKind.Punctuation);
                var valueStart = index;
                var length = JsonLexing.StringLength(line.AsSpan(start), out var closed);
                index = start + length - (closed ? 1 : 0);
                var kind = closed && IsKey(line, index + 1, colonAfter, allowComments)
                    ? JsonTokenKind.Key : JsonTokenKind.String;
                if (index > valueStart)
                {
                    yield return new JsonToken(valueStart, index - valueStart, kind);
                }
                if (closed)
                {
                    yield return new JsonToken(index++, 1, JsonTokenKind.Punctuation);
                }
            }
            else if (allowComments && character == '/'
                && JsonLexing.CommentLength(line.AsSpan(start), out _) is var length && length > 0)
            {
                yield return new JsonToken(start, length, JsonTokenKind.Comment);
                index = start + length;
            }
            else if (character is '{' or '}' or '[' or ']' or ':' or ',')
            {
                yield return new JsonToken(start, 1, JsonTokenKind.Punctuation);
            }
            else if (char.IsAsciiDigit(character) || character == '-' && index < line.Length && char.IsAsciiDigit(line[index]))
            {
                while (index < line.Length && (char.IsAsciiDigit(line[index]) || line[index] is '.' or 'e' or 'E' or '+' or '-'))
                {
                    index++;
                }
                yield return new JsonToken(start, index - start, JsonTokenKind.Number);
            }
            else if (char.IsAsciiLetter(character))
            {
                while (index < line.Length && (char.IsAsciiLetterOrDigit(line[index]) || line[index] == '_'))
                {
                    index++;
                }

                if (line.AsSpan(start, index - start) is "true" or "false" or "null")
                {
                    yield return new JsonToken(start, index - start, JsonTokenKind.Literal);
                }
            }
        }
    }

    private static bool IsKey(string line, int index, Func<int, bool>? colonAfter, bool allowComments)
    {
        var rest = line.AsSpan(index);
        rest = allowComments ? JsonLexing.SkipTrivia(rest) : rest.TrimStart();
        return rest.IsEmpty ? colonAfter?.Invoke(index) == true : rest[0] == ':';
    }

    internal static char? NextNonTrivia(TextDocument document, int start, bool allowComments, int? endOffset = null)
    {
        var limit = endOffset ?? document.TextLength;
        for (var index = start; index < limit; index++)
        {
            var character = document.GetCharAt(index);
            if (character == '\uFEFF' || char.IsWhiteSpace(character)) continue;
            if (allowComments && character == '/' && index + 1 < limit)
            {
                var next = document.GetCharAt(index + 1);
                if (next == '/')
                {
                    var end = document.GetLineByOffset(index).EndOffset;
                    if (end >= limit) return '/';
                    index = end - 1;
                    continue;
                }
                if (next == '*')
                {
                    // The string overload copies the entire search range; the char overload scans rope leaves.
                    index += 2;
                    do
                    {
                        var star = document.IndexOf('*', index, limit - index);
                        if (star < 0 || star == limit - 1) return '/';
                        index = star + 1;
                    } while (document.GetCharAt(index) != '/');
                    continue;
                }
            }
            return character;
        }
        return null;
    }
}

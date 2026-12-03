using System.Buffers;

namespace RustText.Demo.Editor;

internal static class JsonLexing
{
    private static readonly SearchValues<char> StringSpecial = SearchValues.Create("\"\\\r\n");

    internal static int StringLength(ReadOnlySpan<char> text, out bool complete, CancellationToken token = default)
    {
        complete = false;
        for (var index = 1; index < text.Length;)
        {
            token.ThrowIfCancellationRequested();
            var special = text[index..].IndexOfAny(StringSpecial);
            if (special < 0) break;
            index += special;
            if (text[index] == '"')
            {
                complete = true;
                return index + 1;
            }
            if (text[index] is '\r' or '\n') return index;
            index += index + 1 < text.Length && text[index + 1] is not ('\r' or '\n') ? 2 : 1;
        }

        return text.Length;
    }

    internal static int CommentLength(ReadOnlySpan<char> text, out bool complete)
    {
        complete = true;
        if (text is ['/', '/', ..])
        {
            var newline = text.IndexOfAny('\r', '\n');
            return newline < 0 ? text.Length : newline;
        }
        if (text is not ['/', '*', ..]) return 0;

        var end = text[2..].IndexOf("*/", StringComparison.Ordinal);
        complete = end >= 0;
        return complete ? end + 4 : text.Length;
    }

    internal static ReadOnlySpan<char> SkipTrivia(ReadOnlySpan<char> text)
    {
        while (true)
        {
            text = text.TrimStart();
            var length = CommentLength(text, out _);
            if (length == 0) return text;
            text = text[length..];
        }
    }

    internal static int FindComment(ReadOnlySpan<char> text, CancellationToken token)
    {
        if (!text.Contains('/')) return -1;
        for (var index = 0; index < text.Length;)
        {
            token.ThrowIfCancellationRequested();
            var next = text[index..].IndexOfAny('"', '/');
            if (next < 0) break;
            index += next;
            if (text[index] == '"')
                index += StringLength(text[index..], out _, token);
            else if (text[index..] is ['/', '/' or '*', ..])
                return index;
            else
                index++;
        }
        return -1;
    }
}

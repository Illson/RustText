using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RustText.Demo.Editor;

internal static class JsonFormatting
{
    private const int MaxFastInput = 2 * 1024 * 1024;
    private const int MaxFastOutput = 4 * 1024 * 1024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly byte[] Newline = Encoding.UTF8.GetBytes(Environment.NewLine);
    private static readonly JsonReaderOptions ReaderOptions = new() { MaxDepth = 128 };
    private static readonly SearchValues<char> ValueEnd = SearchValues.Create(" \t\r\n,]}/");

    internal static void Validate(ReadOnlySpan<char> input, int byteCount, CancellationToken token, bool allowComments)
    {
        if (byteCount < 0) byteCount = Encoding.UTF8.GetByteCount(input);
        var rented = byteCount is > 512 and <= MaxFastOutput ? ArrayPool<byte>.Shared.Rent(byteCount) : null;
        Span<byte> utf8 = byteCount <= 512 ? stackalloc byte[byteCount] : rented ?? GC.AllocateUninitializedArray<byte>(byteCount);
        try
        {
            var length = Encode(input, utf8);
            if (allowComments) MaskComments(input, utf8[..length], token);
            var reader = new Utf8JsonReader(utf8[..length], ReaderOptions);
            var tokens = 0;
            while (reader.Read())
                if ((tokens++ & 255) == 0) token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private static void MaskComments(ReadOnlySpan<char> input, Span<byte> utf8, CancellationToken token)
    {
        // The reader expects ':' immediately after a property name. Mask trivia without shifting diagnostics.
        while (JsonLexing.FindComment(input, token) is var start && start >= 0)
        {
            var length = JsonLexing.CommentLength(input[start..], out var complete);
            if (!complete) break;

            var commentStart = StrictUtf8.GetByteCount(input[..start]);
            var commentLength = StrictUtf8.GetByteCount(input.Slice(start, length));
            var comment = utf8.Slice(commentStart, commentLength);
            for (var index = 0; index < comment.Length; index++)
            {
                if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                if (comment[index] is not ((byte)'\r' or (byte)'\n')) comment[index] = (byte)' ';
            }
            input = input[(start + length)..];
            utf8 = utf8[(commentStart + commentLength)..];
        }
    }

    internal static string FormatWithComments(ReadOnlySpan<char> input, int byteCount, int limit, CancellationToken token)
    {
        Validate(input, byteCount, token, allowComments: true);
        var result = new StringBuilder(Math.Min(input.Length, 64 * 1024));
        var depth = 0;
        var previous = '\0';
        var afterLineComment = false;
        while (!input.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var rest = input.TrimStart();
            if (rest.IsEmpty) break;

            var current = rest[0];
            var isComment = current == '/';
            var closes = current is '}' or ']';
            var afterOpen = previous is '{' or '[';
            if (closes) depth--;
            if (previous != '\0')
            {
                var commentOnOwnLine = isComment && input[..(input.Length - rest.Length)].ContainsAny('\r', '\n');
                var startsContent = !isComment && current is not (':' or ',');
                var breakBeforeContent = closes ? !afterOpen : afterOpen || previous is ',' or '/';
                if (afterLineComment || commentOnOwnLine || startsContent && breakBeforeContent)
                    result.AppendLine().Append(' ', depth * 2);
                else if (isComment || previous == ':')
                    result.Append(' ');
            }

            var length = current switch
            {
                '/' => JsonLexing.CommentLength(rest, out _),
                '"' => JsonLexing.StringLength(rest, out _, token),
                '{' or '[' or '}' or ']' or ':' or ',' => 1,
                _ => rest.IndexOfAny(ValueEnd) is var end && end >= 0 ? end : rest.Length
            };
            if ((long)result.Length + length > limit)
                throw new InvalidDataException(Ui.Text("Форматированный JSON превышает 64 МиБ."));
            result.Append(rest[..length]);
            if (current is '{' or '[') depth++;
            afterLineComment = rest is ['/', '/', ..];
            previous = current;
            input = rest[length..];
        }
        return result.ToString();
    }

    // Use validated token spans directly as long as the writer would not
    // re-encode a string. Escapes or large outputs take the full writer path.
    internal static string? TryFormat(ReadOnlySpan<char> input, int byteCount, CancellationToken token)
    {
        if (byteCount > MaxFastInput) return null;
        var utf8 = ArrayPool<byte>.Shared.Rent(byteCount);
        byte[]? output = null;
        try
        {
            output = ArrayPool<byte>.Shared.Rent(Math.Min(MaxFastOutput, byteCount + byteCount / 2 + 256));
            var length = Encode(input, utf8);
            var reader = new Utf8JsonReader(utf8.AsSpan(0, length), ReaderOptions);
            var previous = JsonTokenType.None;
            var written = 0;
            var tokens = 0;

            while (reader.Read())
            {
                if ((tokens++ & 255) == 0) token.ThrowIfCancellationRequested();
                var current = reader.TokenType;
                var value = reader.ValueSpan;
                var quoted = current is JsonTokenType.String or JsonTokenType.PropertyName;
                if (quoted && (reader.ValueIsEscaped || JavaScriptEncoder.UnsafeRelaxedJsonEscaping.FindFirstCharacterToEncodeUtf8(value) >= 0))
                    return null;

                var punctuation = current switch
                {
                    JsonTokenType.StartObject => (byte)'{',
                    JsonTokenType.StartArray => (byte)'[',
                    JsonTokenType.EndObject => (byte)'}',
                    JsonTokenType.EndArray => (byte)']',
                    _ => (byte)0
                };
                var closes = current is JsonTokenType.EndObject or JsonTokenType.EndArray;
                var afterOpen = previous is JsonTokenType.StartObject or JsonTokenType.StartArray;
                var indent = previous is not (JsonTokenType.None or JsonTokenType.PropertyName) && (!closes || !afterOpen);
                var comma = indent && !closes && !afterOpen;
                var property = current == JsonTokenType.PropertyName;
                var required = written + (comma ? 1 : 0)
                    + (indent ? Newline.Length + reader.CurrentDepth * 2 : 0)
                    + (punctuation != 0 ? 1 : value.Length + (quoted ? 2 : 0) + (property ? 2 : 0));
                if (required > MaxFastOutput) return null;
                if (required > output.Length)
                {
                    var grown = ArrayPool<byte>.Shared.Rent(Math.Min(MaxFastOutput, Math.Max(required, output.Length * 2)));
                    output.AsSpan(0, written).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(output, clearArray: true);
                    output = grown;
                }

                if (comma) output[written++] = (byte)',';
                if (indent)
                {
                    Newline.CopyTo(output.AsSpan(written));
                    written += Newline.Length;
                    var spaces = reader.CurrentDepth * 2;
                    output.AsSpan(written, spaces).Fill((byte)' ');
                    written += spaces;
                }
                if (punctuation != 0)
                {
                    output[written++] = punctuation;
                }
                else
                {
                    if (quoted) output[written++] = (byte)'"';
                    value.CopyTo(output.AsSpan(written));
                    written += value.Length;
                    if (quoted) output[written++] = (byte)'"';
                    if (property)
                    {
                        output[written++] = (byte)':';
                        output[written++] = (byte)' ';
                    }
                }
                previous = current;
            }

            token.ThrowIfCancellationRequested();
            return Encoding.UTF8.GetString(output.AsSpan(0, written));
        }
        finally
        {
            if (output is not null) ArrayPool<byte>.Shared.Return(output, clearArray: true);
            ArrayPool<byte>.Shared.Return(utf8, clearArray: true);
        }
    }

    private static int Encode(ReadOnlySpan<char> input, Span<byte> output)
    {
        try { return StrictUtf8.GetBytes(input, output); }
        catch (EncoderFallbackException error)
        {
            // Match the UTF-16 input contract of JsonDocument.Parse.
            throw new ArgumentException(Ui.Text("JSON содержит недопустимую последовательность UTF-16."), error);
        }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustText.Demo.Logs;

namespace RustText.Demo.Editor;

internal sealed record SearchOptions(string Pattern, bool IsRegex, bool MatchCase, bool WholeWord);
internal readonly record struct SearchHit(int Offset, int Length, int Line, string Preview);
// Text starts at Offset and may include preview context outside the owned match starts [Start, End).
internal readonly record struct SearchBlock(ReadOnlyMemory<char> Text, int Offset, int Start, int End)
{
    public const int PreviewBefore = 40;
    public const int PreviewLength = 180;
}
internal sealed record SearchSummary(IReadOnlyList<SearchHit> Hits, int Count, bool TimedOut,
    IReadOnlyList<CaretRange>? Carets, IReadOnlyList<int> MinimapOffsets, IReadOnlyList<TextMatch>? RegexRanges)
{
    public List<int>? HighlightCheckpoints { get; init; }
    public SearchOptions? LiteralOptions { get; init; }
    public bool RegexTimedOut { get; init; }
    // Sampled or timed-out offsets cannot stand in for all non-overlapping hits.
    public IReadOnlyList<int>? ExactLiteralOffsets =>
        !TimedOut && LiteralOptions is not null && MinimapOffsets.Count == Count ? MinimapOffsets : null;
}
internal sealed record JsonProblem(int Offset, int Line, int Column, string Message);
internal sealed record ListComparison(string Common, string LeftOnly, string RightOnly);
internal sealed record ReplaceAllResult(string Text, int Count, IReadOnlyList<LineEndingKind>? MixedEndings = null);

internal static partial class TextOperations
{
    internal const int JsonByteLimit = 64 * 1024 * 1024;
    internal const int MaximumEditorCharacters = 8 * 1024 * 1024;
    internal const int MaximumHighlights = 5000;
    internal const long AutomaticSearchMaxBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan SearchBudget = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan BulkOperationBudget = TimeSpan.FromSeconds(10);

    public static Regex BuildRegex(SearchOptions options, bool multiline = true)
    {
        if (options.Pattern.Length == 0)
        {
            throw new ArgumentException(Ui.Text("Введите текст для поиска."));
        }

        var pattern = options.IsRegex ? options.Pattern : Regex.Escape(options.Pattern);
        if (options.WholeWord)
        {
            pattern = @"(?<![\p{L}\p{N}\p{M}\p{Pc}])(?:" + pattern + @")(?![\p{L}\p{N}\p{M}\p{Pc}])";
        }

        var flags = RegexOptions.CultureInvariant;
        if (multiline) flags |= RegexOptions.Multiline;
        if (!options.MatchCase)
        {
            flags |= RegexOptions.IgnoreCase;
        }

        return new Regex(pattern, flags, SearchBudget);
    }

    public static SearchSummary Find(string text, TextMatcher matcher, int resultLimit, CancellationToken cancellationToken,
        int caretLimit = 0, int minimapLineCount = 0, List<int>? anchors = null, Action<SearchHit>? onFirst = null) =>
        Find([new(text.AsMemory(), 0, 0, text.Length)], text.Length, matcher, resultLimit, cancellationToken,
            caretLimit, minimapLineCount, anchors, onFirst);

    internal static SearchSummary Find(IEnumerable<SearchBlock> blocks, int textLength, TextMatcher matcher, int resultLimit,
        CancellationToken cancellationToken, int caretLimit, int minimapLineCount, List<int>? anchors, Action<SearchHit>? onFirst)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hits = new List<SearchHit>(Math.Min(resultLimit, 256));
        // A multiline expression cannot in general be replayed one visible line at a time.
        var regexRanges = matcher.IsRegex ? new List<TextMatch>() : null;
        var checkpoints = matcher.IsRegex || matcher.Options.Pattern.AsSpan().ContainsAny('\r', '\n')
            ? new List<int> { 0 } : null;
        var carets = caretLimit > 0 ? new List<CaretRange>() : null;
        var budget = carets is null ? SearchBudget : BulkOperationBudget;
        const int bucketsPerDimension = 1024;
        const int maxMinimapMarkers = 2 * bucketsPerDimension;
        var minimapOffsets = new List<int>();
        var sampledOffsets = new List<int>();
        var sampleMinimap = false;
        // When markers exceed the limit, keep coverage across physical rows and long wrapped rows.
        var linesPerMarker = Math.Max(1, (minimapLineCount - 1) / bucketsPerDimension + 1);
        var charsPerMarker = Math.Max(1, (textLength - 1) / bucketsPerDimension + 1);
        var lastLineBucket = -1;
        var lastOffsetBucket = -1;
        var count = 0;
        var line = 1;
        var lineStart = 0;
        var scanned = 0;
        var next = 0;
        var started = Stopwatch.GetTimestamp();
        try
        {
            foreach (var block in blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(started) >= budget || !Scan(block)) return Summary(timedOut: true);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return Summary(timedOut: true) with { RegexTimedOut = true };
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Summary(Stopwatch.GetElapsedTime(started) >= budget);

        bool Scan(SearchBlock block)
        {
            var text = block.Text.Span;
            foreach (var local in matcher.EnumerateDocument(text, Math.Max(next, block.Start) - block.Offset))
            {
                var match = new TextMatch(block.Offset + local.Index, local.Length);
                if (match.Index >= block.End && match.Length > 0) break;
                next = match.Index + match.Length;
                if ((count & 63) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(started) >= budget) return false;
                }

                if ((count & 255) == 0 && anchors is { Count: < 65536 }) anchors.Add(match.Index);
                if (checkpoints is not null && match.Length > 0)
                {
                    if (regexRanges?.Count == MaximumHighlights) regexRanges = null;
                    regexRanges?.Add(match);
                    // Restart after a real nonempty match. This preserves non-overlap and \G
                    // while bounding the index to one offset per 8 Ki UTF-16 code units.
                    if (next - checkpoints[^1] >= 8192) checkpoints.Add(next);
                }
                count++;
                if (carets is not null && carets.Count < caretLimit)
                    carets.Add(new CaretRange(match.Index, match.Index + match.Length));
                var showInResults = hits.Count < resultLimit;
                var showOnMinimap = minimapLineCount > 0 && match.Length > 0;
                if (!showInResults && !showOnMinimap) continue;

                AdvanceLines(block, match.Index);

                if (showOnMinimap)
                {
                    if (minimapOffsets.Count < maxMinimapMarkers) minimapOffsets.Add(match.Index);
                    else sampleMinimap = true;

                    var lineBucket = (line - 1) / linesPerMarker;
                    var offsetBucket = match.Index / charsPerMarker;
                    if (lineBucket != lastLineBucket || offsetBucket != lastOffsetBucket)
                    {
                        sampledOffsets.Add(match.Index);
                        lastLineBucket = lineBucket;
                        lastOffsetBucket = offsetBucket;
                    }
                }

                if (!showInResults) continue;
                var begin = Math.Max(lineStart, match.Index - SearchBlock.PreviewBefore) - block.Offset;
                var preview = text[begin..Math.Min(text.Length, begin + SearchBlock.PreviewLength)];
                var newline = preview.IndexOf('\n');
                if (newline >= 0) preview = preview[..newline];
                hits.Add(new SearchHit(match.Index, match.Length, line, preview.ToString()));
                if (hits.Count == 1) onFirst?.Invoke(hits[0]);
            }
            if (block.End < textLength && (hits.Count < resultLimit || minimapLineCount > 0))
                AdvanceLines(block, block.End);
            return true;
        }

        void AdvanceLines(SearchBlock block, int until)
        {
            var skipped = block.Text.Span[(scanned - block.Offset)..(until - block.Offset)];
            scanned = until;
            var breaks = skipped.Count('\n');
            if (breaks == 0) return;
            line += breaks;
            if (hits.Count < resultLimit) lineStart = until - skipped.Length + skipped.LastIndexOf('\n') + 1;
        }

        SearchSummary Summary(bool timedOut) =>
            new(hits, count, timedOut, carets, sampleMinimap ? sampledOffsets : minimapOffsets, regexRanges)
            {
                HighlightCheckpoints = regexRanges is null || timedOut ? checkpoints : null,
                LiteralOptions = matcher.IsRegex ? null : matcher.Options
            };
    }

    internal static bool HasContiguousAnchor(SearchOptions options)
    {
        if (!options.IsRegex) return false;
        var pattern = options.Pattern.AsSpan();
        while (pattern.IndexOf('\\') is var slash && slash >= 0 && slash + 1 < pattern.Length)
        {
            var escape = pattern[slash + 1];
            if (escape == 'G')
            {
                if (!options.Pattern.Contains('#')) return true;
                // Let the same parser handle (?#...), scoped (?x) and escaped '#'.
                // In an already valid pattern an invalid escape is ignored only in a
                // comment or after an escaped backslash. Never execute this expression.
                try
                {
                    _ = BuildRegex(options with { Pattern = options.Pattern.Replace(@"\G", @"\q") });
                    return false;
                }
                catch (RegexParseException) { return true; }
            }
            pattern = pattern[(slash + 2)..]; // Skip escaped backslashes, including the literal \\G.
            // \cX consumes X even when it is a backslash (\c\ is U+001C).
            if (escape == 'c' && !pattern.IsEmpty) pattern = pattern[1..];
        }
        return false;
    }

    public static TextMatch? FindNext(string text, TextMatcher matcher, int offset, bool backward,
        List<int>? anchors = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (HasContiguousAnchor(matcher.Options))
        {
            // Neither the caret nor a saved hit is necessarily the end of the previous match.
            // Replay the same chain as Find and Replace All, including the step after empty matches.
            if (backward) return FindPrevious([new(text.AsMemory(), 0, 0, text.Length)], matcher, offset, token);
            var started = Stopwatch.GetTimestamp();
            TextMatch? first = null;
            var count = 0;
            foreach (var match in matcher.Enumerate(text))
            {
                if ((count++ & 63) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    CheckBudget(started, SearchBudget);
                }
                if (match.Index >= offset) return match;
                first ??= match;
            }
            return first;
        }
        if (!backward)
        {
            var next = matcher.Enumerate(text, Math.Clamp(offset, 0, text.Length));
            if (next.MoveNext()) return next.Current;
            next = matcher.Enumerate(text);
            return next.MoveNext() ? next.Current : null;
        }

        if (matcher.Literal is { } literal && matcher.CanReverseLiteral)
        {
            var start = Math.Clamp(offset, 0, text.Length);
            var end = (int)Math.Min(text.Length, (long)start + literal.Length - 1);
            var previousIndex = start > 0 ? text.AsSpan(0, end).LastIndexOf(literal, StringComparison.Ordinal) : -1;
            if (previousIndex >= 0) return new(previousIndex, literal.Length);
            var wrapIndex = text.AsSpan(start).LastIndexOf(literal, StringComparison.Ordinal);
            return wrapIndex >= 0 ? new(start + wrapIndex, literal.Length) : null;
        }

        return FindPrevious([new(text.AsMemory(), 0, PreviousStart(anchors, offset), text.Length)], matcher, offset, token);
    }

    internal static int PreviousStart(List<int>? anchors, int offset)
    {
        if (anchors is not { Count: > 0 }) return 0;
        // Restart at a known non-overlapping hit, never at an arbitrary block boundary.
        var index = anchors.BinarySearch(offset);
        var before = (index < 0 ? ~index : index) - 1;
        return before < 0 ? anchors[^1] : anchors[before];
    }

    internal static TextMatch? FindPrevious(IEnumerable<SearchBlock> blocks, TextMatcher matcher, int offset,
        CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        TextMatch? previous = null;
        TextMatch? last = null;
        var next = 0;
        var count = 0;
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            CheckBudget(started, SearchBudget);
            foreach (var local in matcher.EnumerateDocument(block.Text.Span, Math.Max(next, block.Start) - block.Offset))
            {
                var match = new TextMatch(block.Offset + local.Index, local.Length);
                if (match.Index >= block.End && match.Length > 0) break;
                next = match.Index + match.Length;
                if ((count++ & 63) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    CheckBudget(started, SearchBudget);
                }
                if (match.Index < offset) previous = match;
                else if (previous is not null) return previous;
                last = match;
            }
            if (block.End >= offset && previous is not null) return previous;
        }

        return previous ?? last;
    }

    public static ReplaceAllResult ReplaceAll(string text, TextMatcher matcher, string replacement, bool expandGroups,
        CancellationToken cancellationToken = default, IReadOnlyList<LineEndingKind>? originalEndings = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        if (matcher.Literal is not null && originalEndings is null && !expandGroups)
            return ReplaceOrdinal(text, matcher, replacement, started, cancellationToken);

        StringBuilder? builder = null;
        ReplacementLineEndings? endings = null;
        var maxLength = Math.Max(text.Length, MaximumEditorCharacters);
        var count = 0;
        var previousEnd = 0;
        var (literalLength, references) = expandGroups
            ? ReplacementLineEndings.Analyze(matcher.Expression!, replacement, CheckOperation)
            : (replacement.Length, []);
        if (expandGroups)
        {
            for (var match = matcher.Expression!.Match(text); match.Success; match = match.NextMatch())
            {
                CheckOperation();
                var length = (long)literalLength;
                foreach (var reference in references)
                {
                    var range = reference.Source(match, text.Length);
                    length += range.End.Value - range.Start.Value;
                    CheckLength(length);
                }
                CheckLength((long)(builder?.Length ?? 0) + match.Index - previousEnd + length);
                var inserted = match.Result(replacement);
                Append(match.Index, match.Length, inserted);
                endings?.AppendReplacement(match, inserted);
            }
        }
        else
        {
            foreach (var match in matcher.Enumerate(text))
            {
                CheckOperation();
                Append(match.Index, match.Length, replacement);
                endings?.AppendLiteralReplacement(match.Index, match.Length, replacement);
            }
        }

        CheckOperation();
        if (builder is null) return new ReplaceAllResult(text, 0, originalEndings);
        CheckLength((long)builder.Length + text.Length - previousEnd);
        builder.Append(text.AsSpan(previousEnd));
        endings?.AppendSource(previousEnd, text.Length);
        return new ReplaceAllResult(builder.ToString(), count, endings?.Result.Build() ?? originalEndings);

        void Append(int index, int length, string inserted)
        {
            CheckLength((long)(builder?.Length ?? 0) + index - previousEnd + inserted.Length);
            builder ??= new StringBuilder(text.Length);
            builder.Append(text.AsSpan(previousEnd, index - previousEnd));
            builder.Append(inserted);
            if (endings is not null)
                endings.AppendSource(previousEnd, index);
            else if (originalEndings is not null && (text.AsSpan(index, length).ContainsAny('\r', '\n')
                || inserted.AsSpan().ContainsAny('\r', '\n') || index > 0 && text[index - 1] == '\r'))
            {
                // Earlier matches left the delimiters intact. An edit after CR can join or split CRLF.
                endings = new ReplacementLineEndings(text, originalEndings, replacement, references, CheckOperation);
                endings.AppendSource(0, index);
            }
            previousEnd = index + length;
            count++;
        }

        void CheckLength(long length) => CheckReplacementLength(length, maxLength);

        void CheckOperation() => CheckReplacementBudget(started, cancellationToken);
    }

    private static ReplaceAllResult ReplaceOrdinal(string text, TextMatcher matcher, string replacement, long started,
        CancellationToken token)
    {
        var count = 0;
        foreach (var _ in matcher.Enumerate(text))
        {
            if ((count++ & 63) != 0) continue;
            CheckReplacementBudget(started, token);
        }
        token.ThrowIfCancellationRequested();
        if (count == 0) return new(text, 0);

        var length = text.Length + (long)count * (replacement.Length - matcher.Literal!.Length);
        CheckReplacementLength(length, Math.Max(text.Length, MaximumEditorCharacters));
        var result = string.Create((int)length, (text, matcher, replacement, started, token), static (destination, state) =>
        {
            var previousEnd = 0;
            var written = 0;
            foreach (var match in state.matcher.Enumerate(state.text))
            {
                if ((written++ & 63) == 0)
                {
                    CheckReplacementBudget(state.started, state.token);
                }
                var unchanged = state.text.AsSpan(previousEnd, match.Index - previousEnd);
                unchanged.CopyTo(destination);
                state.replacement.AsSpan().CopyTo(destination[unchanged.Length..]);
                destination = destination[(unchanged.Length + state.replacement.Length)..];
                previousEnd = match.Index + match.Length;
            }
            state.text.AsSpan(previousEnd).CopyTo(destination);
        });
        CheckReplacementBudget(started, token);
        return new(result, count);
    }

    internal static void CheckReplacementBudget(long started, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckBudget(started, BulkOperationBudget);
    }

    internal static void CheckReplacementLength(long length, int maximum)
    {
        if (length > maximum)
            throw new InvalidDataException(Ui.Text("Результат замены превышает лимит редактора. Замените текст частями."));
    }

    private static void CheckBudget(long started, TimeSpan budget)
    {
        if (Stopwatch.GetElapsedTime(started) >= budget)
        {
            throw new TimeoutException(Ui.Text("Лимит времени операции истёк."));
        }
    }

    public static bool IsJsonPath(string? path) => IsJsonDocumentPath(path) || IsJsonLinesPath(path);

    private static bool IsJsonDocumentPath(string? path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jsonc", StringComparison.OrdinalIgnoreCase);
    }

    public static bool LooksLikeJson(string text, string? path) => LooksLikeJson(text.AsMemory(), path);

    internal static bool LooksLikeJson(ReadOnlyMemory<char> text, string? path)
    {
        if (path is null)
            return JsonLexing.SkipTrivia(text.Span.TrimStart().TrimStart('\uFEFF')) is ['{' or '[', ..];
        if (!LogLevels.IsLogPath(path)) return IsJsonPath(path);

        var input = JsonInput(text);
        if (!UsesJsonLines(input, path)) return false;
        var consumed = ReadLine(input, out _);
        _ = ReadLine(input[consumed..], out var nextRecord);
        return IsJsonContainerPrefix(nextRecord.Span);
    }

    internal static bool IsJsonContainerPrefix(ReadOnlySpan<char> record)
    {
        record = record.TrimStart().TrimStart('\uFEFF').TrimStart();
        if (record.IsEmpty) return false;
        var opener = record[0];
        if (opener is not ('{' or '[')) return false;

        var value = record[1..].TrimStart();
        if (value.IsEmpty) return true;
        return opener == '{'
            ? value[0] is '"' or '}'
            : value[0] is '"' or '{' or '[' or ']' or '-' or >= '0' and <= '9' or 't' or 'f' or 'n';
    }

    public static JsonProblem? ValidateJson(string text, string? path, CancellationToken cancellationToken = default) =>
        ValidateJson(text.AsMemory(), path, cancellationToken);

    internal static JsonProblem? ValidateJson(ReadOnlyMemory<char> text, string? path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = JsonInput(text);
        var utf8Length = CheckJsonSize(input);
        var start = text.Length - input.Length;
        if (!UsesJsonLines(input, path))
        {
            return ValidateJsonValue(input, start, 1, cancellationToken, utf8Length, allowComments: true);
        }

        for (var line = 1; !input.IsEmpty; line++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var consumed = ReadLine(input, out var record);
            if (ValidateJsonValue(record, start, line, cancellationToken) is { } problem)
            {
                return problem;
            }

            input = input[consumed..];
            start += consumed;
        }

        return null;
    }

    private static JsonProblem? ValidateJsonValue(ReadOnlyMemory<char> input, int start, int lineNumber,
        CancellationToken cancellationToken = default, int utf8Length = -1, bool allowComments = false)
    {
        try
        {
            JsonFormatting.Validate(input.Span, utf8Length, cancellationToken, allowComments);
            return null;
        }
        catch (JsonException exception)
        {
            var line = (int)(exception.LineNumber ?? 0);
            var bytes = exception.BytePositionInLine ?? 0;
            var rest = input.Span;
            for (var i = 0; i < line; i++)
            {
                var separator = rest.IndexOf('\n');
                if (separator < 0)
                {
                    break;
                }

                start += separator + 1;
                rest = rest[(separator + 1)..];
            }

            var column = 0;
            foreach (var rune in rest.EnumerateRunes())
            {
                if (rune.Value == '\n' || bytes < rune.Utf8SequenceLength)
                {
                    break;
                }

                bytes -= rune.Utf8SequenceLength;
                column += rune.Utf16SequenceLength;
            }

            return new JsonProblem(start + column, lineNumber + line, column + 1, exception.Message);
        }
    }

    public static string FormatJson(string text, string? path, string? containingText = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = JsonInput(text.AsMemory());
        var utf8Length = CheckJsonSize(input);
        var jsonLines = UsesJsonLines(containingText is null ? input : JsonInput(containingText.AsMemory()), path);
        if (!jsonLines)
        {
            if (JsonLexing.FindComment(input.Span, cancellationToken) >= 0)
            {
                var withComments = JsonFormatting.FormatWithComments(input.Span, utf8Length, JsonByteLimit, cancellationToken);
                CheckFormattedJsonSize(Encoding.UTF8.GetByteCount(withComments));
                return withComments;
            }
            if (JsonFormatting.TryFormat(input.Span, utf8Length, cancellationToken) is { } formatted)
                return formatted;
        }

        using var memory = new MemoryStream();
        using var writer = new Utf8JsonWriter(memory, new JsonWriterOptions
        {
            Indented = !jsonLines,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            MaxDepth = 128
        });

        if (jsonLines)
        {
            while (!input.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var consumed = ReadLine(input, out var record);
                using var document = ParseJson(record);
                document.WriteTo(writer);
                writer.Flush();
                foreach (var separator in input.Span[record.Length..consumed])
                {
                    memory.WriteByte((byte)separator);
                }

                CheckFormattedJsonSize(memory.Length);
                writer.Reset();
                input = input[consumed..];
            }
        }
        else
        {
            using var document = ParseJson(input);
            document.WriteTo(writer);
            writer.Flush();
            CheckFormattedJsonSize(memory.Length);
        }

        return Encoding.UTF8.GetString(memory.GetBuffer().AsSpan(0, (int)memory.Length));
    }

    internal static bool IsJsonLinesPath(string? path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ndjson", StringComparison.OrdinalIgnoreCase);
    }

    private static bool UsesJsonLines(ReadOnlyMemory<char> input, string? path)
    {
        if (IsJsonLinesPath(path))
        {
            return true;
        }

        if (IsJsonDocumentPath(path))
        {
            return false;
        }

        var consumed = ReadLine(input, out var first);
        if (first.Span.Trim() is not ['{' or '[', .., '}' or ']']) return false;
        var next = input.Span[consumed..].TrimStart();
        return !next.IsEmpty && next is not ['/', '/' or '*', ..]
            && Encoding.UTF8.GetByteCount(first.Span) <= JsonByteLimit
            && ValidateJsonValue(first, 0, 1) is null;
    }

    private static int ReadLine(ReadOnlyMemory<char> input, out ReadOnlyMemory<char> line)
    {
        var span = input.Span;
        var separator = span.IndexOfAny('\r', '\n');
        if (separator < 0)
        {
            line = input;
            return input.Length;
        }

        line = input[..separator];
        return separator + (span[separator..] is ['\r', '\n', ..] ? 2 : 1);
    }

    private static ReadOnlyMemory<char> JsonInput(ReadOnlyMemory<char> text) =>
        text[(text.Length - text.Span.TrimStart('\uFEFF').Length)..];

    private static JsonDocument ParseJson(ReadOnlyMemory<char> input) =>
        JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 128 });

    private static int CheckJsonSize(ReadOnlyMemory<char> input)
    {
        var bytes = Encoding.UTF8.GetByteCount(input.Span);
        if (bytes > JsonByteLimit)
        {
            throw new InvalidDataException(Ui.Text("JSON превышает 64 МиБ."));
        }
        return bytes;
    }

    private static void CheckFormattedJsonSize(long length)
    {
        if (length > JsonByteLimit)
        {
            throw new InvalidDataException(Ui.Text("Форматированный JSON превышает 64 МиБ."));
        }
    }

    public static string? TryShuffleLines(string text, CancellationToken token)
    {
        var lines = new List<Range>();
        var input = text.AsMemory();
        while (!input.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var consumed = ReadLine(input, out var line);
            var offset = text.Length - input.Length;
            if (!line.IsEmpty) lines.Add(offset..(offset + line.Length));
            input = input[consumed..];
        }
        if (lines.Count < 2 || lines.All(line => text.AsSpan(line).SequenceEqual(text.AsSpan(lines[0])))) return null;

        return string.Create(text.Length, (text, lines, token), static (destination, state) =>
        {
            do
            {
                Random.Shared.Shuffle(CollectionsMarshal.AsSpan(state.lines));
                var input = state.text.AsMemory();
                var output = destination;
                var index = 0;
                while (!input.IsEmpty)
                {
                    state.token.ThrowIfCancellationRequested();
                    var consumed = ReadLine(input, out var line);
                    var content = line.IsEmpty ? line.Span : state.text.AsSpan(state.lines[index++]);
                    var delimiter = input.Span[line.Length..consumed];
                    content.CopyTo(output);
                    delimiter.CopyTo(output[content.Length..]);
                    output = output[(content.Length + delimiter.Length)..];
                    input = input[consumed..];
                }
            } while (destination.SequenceEqual(state.text));
        });
    }

    public static ListComparison CompareLists(string left, string right, CancellationToken token)
    {
        var (a, inA) = DistinctLines(left, token);
        var (b, inB) = DistinctLines(right, token);
        return new ListComparison(
            string.Join('\n', a.Where(line => Contains(inB, line))),
            string.Join('\n', a.Where(line => !Contains(inB, line))),
            string.Join('\n', b.Where(line => !Contains(inA, line))));

        bool Contains(HashSet<string> set, string line)
        {
            token.ThrowIfCancellationRequested();
            return set.Contains(line);
        }
    }

    private static (List<string> Lines, HashSet<string> Set) DistinctLines(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var set = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (set.Add(line))
            {
                lines.Add(line);
            }
        }

        return (lines, set);
    }
}

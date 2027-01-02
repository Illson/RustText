using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RustText.Demo.Editor;

namespace RustText.Demo.Logs;

internal sealed record LogSearchCursor(long Offset, int MatchIndex, bool SkipLine = false,
    long LineOffset = -1, string PendingText = "", int? RegexStart = null);
internal sealed record LogSearchHit(long Offset, long? LineNumber, string Preview, int MatchIndex, int MatchLength,
    int LineLengthBytes, string LineDigest, bool WasIncomplete)
{
    // The UI can refine the displayed number after indexing without replacing a selected hit.
    public long? LineNumber { get; set; } = LineNumber;
}
internal sealed record LogSearchPage(IReadOnlyList<LogSearchHit> Hits, LogSearchCursor? NextCursor, bool HasMore, string? Message)
{
    public bool FileChanged { get; init; }
}

internal sealed partial class LogDataReader
{
    internal const int MaximumSearchLineBytes = 1024 * 1024;

    internal LogSearchPage Search(SearchOptions options, LogSearchCursor cursor, long end, long? lineNumber,
        int maxResults, long maxScanBytes, CancellationToken token, Predicate<ReadOnlySpan<char>>? includeLine = null,
        PageRead? pageRead = null)
    {
        token.ThrowIfCancellationRequested();
        // There is no newline inside a logical log line. Without Multiline,
        // .NET can anchor a search such as \d{12}$ at the end of its input.
        var matcher = new TextMatcher(options, multiline: false);
        var usesSearchStart = options.IsRegex && options.Pattern.Contains(@"\G", StringComparison.Ordinal);
        var needle = CreateSearchPrefilter(options);
        var results = new List<LogSearchHit>(Math.Min(maxResults, 32));
        var offset = Math.Max(cursor.Offset, _bomLength);
        var available = _file.Length;
        pageRead?.ObserveLength(available);
        end = Math.Min(end, available);
        if (offset >= end) return new(results, null, false, null);

        var budgetEnd = offset + Math.Min(maxScanBytes, end - offset);
        offset = AlignOffset(offset, end, pageRead);
        var handle = _file.SafeFileHandle;
        var continued = offset > _bomLength && !IsNewlineBefore(handle, offset, pageRead);
        var cursorLineStart = cursor.LineOffset >= 0 ? cursor.LineOffset : offset;
        var lineStart = cursorLineStart;
        var skipLine = cursor.SkipLine;
        StringBuilder? pending = cursor.PendingText.Length == 0 ? null : new(cursor.PendingText);
        string? notice = null;
        char[]? buffer = null;
        using var scan = pageRead?.BeginSequentialScan(budgetEnd) ?? BeginSequentialScan(readAheadEnd: budgetEnd);
        try
        {
            while (offset < end)
            {
                token.ThrowIfCancellationRequested();
                var pageBytes = (int)Math.Clamp(budgetEnd - offset, 4, DefaultPageBytes);
                var request = (int)Math.Min(pageBytes + LookaheadBytes, end - offset);
                var bytes = scan.ReadWindow(handle, offset, request, end, token);
                if (pageRead?.WasTruncated == true) break;
                var pageEnd = Math.Min(bytes.Length, pageBytes);
                var position = 0;
                var canMoveTail = pageEnd == DefaultPageBytes && offset + pageEnd < budgetEnd;

                // Skip only complete lines, never a continuation or a line split
                // by the I/O window. A window cannot contain an over-limit line.
                if (!continued && !needle.IsEmpty && pageEnd >= 1024)
                {
                    var last = bytes[..pageEnd].LastIndexOfAny((byte)'\r', (byte)'\n');
                    if (last >= 0)
                    {
                        var skip = last + 1;
                        if (bytes[last] == '\r')
                        {
                            // Do not guess whether a CR beyond the last observed byte has an LF.
                            if (skip == bytes.Length && offset + skip < end) skip = 0;
                            else if (skip < bytes.Length && bytes[skip] == '\n') skip++;
                        }
                        if (skip > 0 && !needle.MayMatch(bytes[..skip]))
                        {
                            if (lineNumber.HasValue) lineNumber += CountByteLineBreaks(bytes[..skip]);
                            position = skip;
                        }
                    }
                }

                while (position < pageEnd)
                {
                    token.ThrowIfCancellationRequested();
                    var limit = Math.Min(DefaultFrameBytes, pageEnd - position);
                    var frame = ReadFrame(bytes, position, limit, end - offset);
                    if (frame.ConsumedBytes == 0) break;
                    // Start the next read window at the last complete line. A
                    // short fragment at its tail then needs no decoded buffer.
                    if (canMoveTail && !continued && position > 0 && frame.Truncated && limit < DefaultFrameBytes) break;
                    var content = bytes.Slice(position, frame.TextBytes);
                    if (!continued)
                    {
                        lineStart = offset + position;
                        pending?.Clear();
                        skipLine = false;
                    }
                    position += frame.ConsumedBytes;
                    var next = offset + position;
                    var matchIndex = lineStart == cursorLineStart ? cursor.MatchIndex : 0;
                    var regexStart = lineStart == cursorLineStart ? cursor.RegexStart : null;
                    if (!skipLine && next - lineStart > MaximumSearchLineBytes)
                    {
                        skipLine = true;
                        pending?.Clear();
                        notice = Ui.Format($"Пропущена строка длиннее лимита поиска в {MaximumSearchLineBytes:N0} байт.");
                    }
                    if (frame.Truncated)
                    {
                        continued = true;
                        if (!skipLine) (pending ??= new()).Append(DecodeSearchFrame(content, ref buffer));
                        if (next >= budgetEnd && next < end)
                        {
                            var resume = skipLine ? new LogSearchCursor(next, 0, SkipLine: true)
                                : new LogSearchCursor(next, matchIndex, LineOffset: lineStart,
                                    PendingText: pending?.ToString() ?? "", RegexStart: regexStart);
                            return new(results, resume, true, notice);
                        }
                        continue;
                    }

                    if (!skipLine && (continued || needle.MayMatch(content)))
                    {
                        var text = DecodeSearchFrame(content, ref buffer);
                        if (pending is { Length: > 0 }) text = pending.Append(text).ToString().AsSpan();
                        if (includeLine is null || includeLine(text))
                        {
                            var matches = matcher.Enumerate(text, Math.Clamp(regexStart ?? matchIndex, 0, text.Length));
                            string? digest = null;
                            while (matches.MoveNext())
                            {
                                token.ThrowIfCancellationRequested();
                                var match = matches.Current;
                                // \G depends on where the previous search started, not
                                // necessarily where it found a hit. Replay empty matches
                                // from the last non-empty match end so .NET bumps them itself.
                                if (match.Index < matchIndex) continue;
                                if (usesSearchStart && match.Length > 0) regexStart = match.Index + match.Length;
                                digest ??= SearchLineDigest(text);
                                results.Add(new(lineStart, lineNumber, ClipMatch(text, match.Index), match.Index,
                                    match.Length, checked((int)(next - lineStart)), digest, !frame.Terminated));
                                if (results.Count < maxResults) continue;
                                var resume = matches.MoveNext() ? new LogSearchCursor(lineStart, matches.Current.Index,
                                        RegexStart: usesSearchStart ? regexStart ?? 0 : null)
                                    : next < end ? new LogSearchCursor(next, 0) : null;
                                return new(results, resume, resume is not null, notice);
                            }
                        }
                    }
                    continued = false;
                    lineNumber++;
                    if (next >= budgetEnd) break;
                }
                if (position == 0) break;
                offset += position;
                if (offset >= budgetEnd)
                {
                    var resume = offset < end ? new LogSearchCursor(offset, 0) : null;
                    return new(results, resume, resume is not null, notice);
                }
            }
            return new(results, null, false, notice);
        }
        finally
        {
            if (buffer is not null) ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private ReadOnlySpan<char> DecodeSearchFrame(ReadOnlySpan<byte> bytes, ref char[]? buffer)
    {
        if (bytes.IsEmpty) return [];
        var required = _decoder.GetMaxCharCount(bytes.Length);
        if (buffer is null || required > buffer.Length)
        {
            var next = ArrayPool<char>.Shared.Rent(Math.Max(4096, required));
            if (buffer is not null) ArrayPool<char>.Shared.Return(buffer);
            buffer = next;
        }
        return buffer.AsSpan(0, _decoder.GetChars(bytes, buffer));
    }

    internal static string SearchLineDigest(ReadOnlySpan<char> text)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(text), digest);
        return Convert.ToHexString(digest);
    }

    private static string ClipMatch(ReadOnlySpan<char> text, int matchIndex)
    {
        const int maxLength = 160;
        if (text.Length <= maxLength) return text.ToString();
        var begin = Math.Max(0, matchIndex - 40);
        var prefix = begin > 0 ? "…" : "";
        var end = Math.Min(text.Length, begin + maxLength - prefix.Length);
        var suffix = end < text.Length ? "…" : "";
        return string.Concat(prefix, text[begin..(end - suffix.Length)], suffix);
    }

    private SearchPrefilter CreateSearchPrefilter(SearchOptions options)
    {
        if (Encoding is not (TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom)) return default;
        var literal = options.IsRegex ? RequiredRegexLiteral(options.Pattern) : options.Pattern.AsSpan();
        if (literal.IsEmpty || literal.Contains('\uFFFD')) return default;
        if (!options.MatchCase && !Ascii.IsValid(literal)) return default;

        var chars = literal;
        while (!chars.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(chars, out _, out var read) != OperationStatus.Done) return default;
            chars = chars[read..];
        }
        var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(literal)];
        System.Text.Encoding.UTF8.GetBytes(literal, bytes);
        // For ASCII IDs without letters, case folding cannot add matches even in a Unicode log.
        var foldCase = !options.MatchCase
            && (literal.ContainsAnyInRange('A', 'Z') || literal.ContainsAnyInRange('a', 'z'));
        return new(bytes, foldCase);
    }

    private record struct SearchPrefilter(byte[]? Bytes, bool IgnoreCase)
    {
        private int? _probe;

        public bool IsEmpty => Bytes is null;
        public bool MayMatch(ReadOnlySpan<byte> input)
        {
            if (Bytes is null) return true;
            if (!IgnoreCase) return input.IndexOf(Bytes) >= 0;
            // Unicode invariant folding is not ASCII folding (for example K/K).
            // Let the original regex decide on non-ASCII input.
            if (!Ascii.IsValid(input)) return true;
            if (input.Length < Bytes.Length) return false;
            var probe = _probe ??= ChooseProbe(input, Bytes);
            var first = Bytes[probe];
            var other = first is >= (byte)'a' and <= (byte)'z' ? (byte)(first - 32)
                : first is >= (byte)'A' and <= (byte)'Z' ? (byte)(first + 32) : first;
            // A repetitive line can defeat the sample. Bound the total candidate bytes
            // compared before deferring to the normal decoder and matcher.
            var remaining = input.Length * 2;
            while (input.Length >= Bytes.Length)
            {
                var index = input.Slice(probe, input.Length - Bytes.Length + 1).IndexOfAny(first, other);
                if (index < 0) break;
                remaining -= Bytes.Length;
                if (remaining < 0) return true;
                if (Ascii.EqualsIgnoreCase(input.Slice(index, Bytes.Length), Bytes)) return true;
                input = input[(index + 1)..];
            }
            return false;
        }

        private static int ChooseProbe(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern)
        {
            if (pattern.Length == 1) return 0;
            // Sample once per search. A poor estimate only costs extra full comparisons.
            Span<int> counts = stackalloc int[128];
            counts.Clear();
            foreach (var b in input[..Math.Min(input.Length, 4096)]) counts[b | 32]++;
            var best = pattern.Length - 1;
            for (var i = 0; i < Math.Min(pattern.Length - 1, 64); i++)
                if (counts[pattern[i] | 32] < counts[pattern[best] | 32]) best = i;
            return best;
        }
    }

    // Prove a mandatory literal only in a small grammar: concatenated atoms,
    // anchors, selected shorthand escapes and simple quantifiers. Otherwise
    // defer to .NET: groups can alter case/whitespace rules, and classes,
    // alternation, backreferences and numeric escapes need a full parser.
    private static ReadOnlySpan<char> RequiredRegexLiteral(ReadOnlySpan<char> pattern)
    {
        var best = ReadOnlySpan<char>.Empty;
        var run = 0;
        for (var i = 0; i < pattern.Length;)
        {
            var atom = i++;
            var value = pattern[atom];
            var literal = value is >= ' ' and <= '~' && value is not ('.' or '^' or '$' or '\\');
            if (value is '(' or ')' or '[' or ']' or '{' or '}' or '|' or '*' or '+' or '?') return [];
            if (value == '\\' && (i == pattern.Length || !"dDwWsSbBAZzG".Contains(pattern[i++]))) return [];
            if (i < pattern.Length && pattern[i] is '?' or '+' or '*')
            {
                literal = false;
                i++;
                if (i < pattern.Length && pattern[i] == '?') i++;
            }
            run = literal ? run + 1 : 0;
            if (run > best.Length) best = pattern.Slice(i - run, run);
        }
        return best.Length >= 2 ? best : [];
    }
}

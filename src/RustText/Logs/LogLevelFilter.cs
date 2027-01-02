using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RustText.Demo.Logs;

internal readonly record struct FilterRecordStart(long Offset, byte[] Digest,
    (long Start, long End, byte[] Digest)? Predecessor, (long Start, long End, long Lines)? Gap = null)
{
    public static FilterRecordStart Capture(List<FilterRow> rows, int first)
    {
        // A whole run of duplicates can move by exactly one record. Keep the nearest
        // different predecessor as a second witness, without crossing gaps in the filter.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var offset = rows[first].StartOffset;
        var digest = new byte[SHA256.HashSizeInBytes];
        HashFrames(first, rows.Count, digest);
        Span<byte> candidate = stackalloc byte[SHA256.HashSizeInBytes];
        var end = first;
        while (end > 0 && rows[end - 1].EndOffset == rows[end].StartOffset)
        {
            var start = end - 1;
            while (start > 0 && rows[start].Continuation) start--;
            if (rows[start].Continuation || offset - rows[start].StartOffset > LogDataReader.DefaultPageBytes) break;
            HashFrames(start, end, candidate);
            if (!candidate.SequenceEqual(digest))
                return new(offset, digest, (rows[start].StartOffset, rows[end].StartOffset, candidate.ToArray()));
            end = start;
        }
        // A hidden record can shrink by the exact width of a duplicate. Certify the
        // physical line count in the adjacent gap only if it fits the lookbehind.
        if (end > 0 && rows[end - 1].EndOffset < rows[end].StartOffset
            && offset - rows[end - 1].EndOffset <= LogDataReader.DefaultPageBytes)
            return new(offset, digest, null, (rows[end - 1].EndOffset, rows[end].StartOffset,
                rows[end].RelativeLine - rows[end - 1].RelativeLine - 1));
        return new(offset, digest, null);

        // A sequential read can split the same record into different frames.
        void HashFrames(int from, int to, Span<byte> destination)
        {
            for (var i = from; i < to; i++)
                hash.AppendData(MemoryMarshal.AsBytes(rows[i].Text.AsSpan()));
            hash.GetHashAndReset(destination);
        }
    }

    public bool Matches(LogDataReader reader, long end, CancellationToken token)
    {
        return MatchesRecord(Offset, end, Digest)
            && (Predecessor is not { } previous || MatchesRecord(previous.Start, previous.End, previous.Digest))
            && (Gap is not { } gap || reader.IsLineStart(gap.Start) && reader.IsLineStart(gap.End)
                && reader.ScanLineBreaks(new(gap.Start, 0), gap.End, null, token).Lines == gap.Lines);

        bool MatchesRecord(long start, long stop, byte[] expected)
        {
            token.ThrowIfCancellationRequested();
            if (stop - start is <= 0 or > LogDataReader.MaximumPageBytes || !reader.IsLineStart(start)) return false;
            var text = reader.ReadTerminatedLineText(start, (int)(stop - start));
            return text is not null && SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())).AsSpan().SequenceEqual(expected);
        }
    }
}

internal sealed record FilterBoundary(long AnchorOffset, long EndOffset, long RelativeLine, long LinesBeforeLast,
    bool StartsWithinLine, bool Continues, FilterRecordStart? LastRecord = null);
internal readonly record struct FilterCursor(long Offset, LogLevel ContinuedLevel = LogLevel.Other,
    long? SourceLine = null, long RelativeLine = 0, FilterBoundary? Previous = null)
{
    // Keep only offsets in the navigation history, never the text of the previous page.
    public FilterCursor After(List<FilterRow> rows)
    {
        if (rows.Count == 0) return this;
        // A new line break can move into any visible frame of the last record.
        var index = rows.Count - 1;
        while (index > 0 && rows[index].Continuation) index--;
        var first = rows[index];
        // The last record itself can move if an earlier record shrinks. Keep a bounded
        // lookbehind even when the filter skips gigabytes between matching rows.
        var anchor = first;
        for (var i = index - 1; i >= 0 && first.StartOffset - rows[i].StartOffset <= LogDataReader.DefaultPageBytes; i--)
            if (!rows[i].Continuation) anchor = rows[i];
        var continues = RelativeLine == first.RelativeLine;
        return this with { Previous = new(anchor.StartOffset, rows[^1].EndOffset, first.RelativeLine,
            first.RelativeLine - anchor.RelativeLine, anchor.Continuation, continues,
            continues ? null : FilterRecordStart.Capture(rows, index)) };
    }
}
internal readonly record struct FilterRow(string Text, LogLevel Level, bool Continuation, long? SourceLine,
    long RelativeLine, long StartOffset, long EndOffset);
internal sealed record FilterPage(List<FilterRow> Rows, FilterCursor? Next, FilterCursor Tail = default);

internal static class LogLevelFilter
{
    internal const int PageRows = 100;

    internal static FilterPage Read(Func<long, CancellationToken, IEnumerable<LogRow>> read,
        FilterCursor start, LogLevel levels, CancellationToken token, List<FilterRow>? prefix = null,
        int maxRows = PageRows, int maxCharacters = LogDataReader.DefaultPageBytes)
    {
        var rows = prefix ?? [];
        var current = start.ContinuedLevel;
        var sourceLine = start.SourceLine;
        var relativeLine = start.RelativeLine;
        var isFirstRow = true;
        var characters = prefix?.Sum(row => row.Text.Length) ?? 0;
        var tail = start;
        foreach (var row in read(start.Offset, token))
        {
            token.ThrowIfCancellationRequested();
            if (!isFirstRow && !row.StartsWithinLine)
            {
                relativeLine++;
                if (sourceLine is not null) sourceLine++;
            }
            isFirstRow = false;
            if (!row.StartsWithinLine) current = LogLevels.Classify(row.Text);
            tail = new FilterCursor(row.StartOffset, current, sourceLine, relativeLine);
            if ((levels & current) == 0) continue;
            if (rows.Count >= maxRows || characters >= maxCharacters)
                return new(rows, tail.After(rows));
            rows.Add(new FilterRow(row.Text, current, row.StartsWithinLine, sourceLine, relativeLine,
                row.StartOffset, row.EndOffset));
            characters += row.Text.Length;
        }
        return new(rows, null, tail);
    }

    internal static List<FilterRow> ReadBefore(LogDataReader reader, long lower, FilterCursor end,
        LogLevel levels, CancellationToken token)
    {
        var recent = new Queue<FilterRow>();
        while (end.Offset > lower)
        {
            var offset = Math.Max(lower, reader.GetPreviousPageOffset(end.Offset, token, fullBlock: true));
            if (offset >= end.Offset) break;
            // GetPreviousPageOffset can land inside a long record. Read its header before filtering any continuation.
            while (offset > lower && offset > reader.PreambleLength && !reader.IsNewlineBefore(offset))
            {
                var previous = Math.Max(lower, reader.GetPreviousPageOffset(offset, token, fullBlock: true));
                if (previous >= offset) return [];
                offset = previous;
            }

            IEnumerable<LogRow> Rows(long from, CancellationToken ct) => FileRows(reader, from, end.Offset, ct);
            var characters = 0;
            var cursor = new FilterCursor(offset);
            FilterPage chunk;
            while (true)
            {
                chunk = Read(Rows, cursor, levels, token);
                foreach (var row in chunk.Rows)
                {
                    while (recent.Count >= PageRows || (recent.Count != 0
                        && characters + row.Text.Length > LogDataReader.DefaultPageBytes))
                        characters -= recent.Dequeue().Text.Length;
                    recent.Enqueue(row);
                    characters += row.Text.Length;
                }
                if (chunk.Next is not { } next) break;
                cursor = next;
            }
            var distance = chunk.Tail.RelativeLine + (reader.IsNewlineBefore(end.Offset) ? 1 : 0);
            var relativeStart = end.RelativeLine - distance;
            long? sourceStart = end.SourceLine - distance;
            if (recent.Count > 0)
                return recent.Select(row => row with
                {
                    RelativeLine = relativeStart + row.RelativeLine,
                    SourceLine = sourceStart + row.RelativeLine
                }).ToList();
            end = new FilterCursor(offset, SourceLine: sourceStart, RelativeLine: relativeStart);
        }
        return [];
    }

    internal static IEnumerable<LogRow> FileRows(LogDataReader reader, long offset, long length, CancellationToken token,
        LogDataReader.PageRead? request = null)
    {
        using var scan = reader.BeginSequentialScan(32 * 1024, length, request);
        while (offset < length)
        {
            var page = scan.ReadPage(offset, token, endOffset: length);
            var next = page.NextOffset;
            foreach (var row in page.Rows)
            {
                if (row.StartOffset >= length) yield break;
                // A scan boundary can split a severity token. Read the header from the start
                // of the next page before assigning a level to this line and its continuations.
                if (page.HasMore && row.IsTruncated && !row.StartsWithinLine
                    && row.Text.Length < LogLevels.ClassificationPrefixLength && row.StartOffset > offset)
                {
                    next = row.StartOffset;
                    break;
                }
                yield return row;
            }
            if (!page.HasMore || next <= offset) yield break;
            offset = next;
        }
    }

    internal static IEnumerable<LogRow> EditorRows(string text, long offset, CancellationToken token)
    {
        var start = checked((int)offset);
        while (start < text.Length)
        {
            token.ThrowIfCancellationRequested();
            var length = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = length < 0 ? text.Length : start + length;
            var next = end;
            if (next < text.Length && text[next] == '\r') next++;
            if (next < text.Length && text[next] == '\n') next++;
            yield return new LogRow(start, next, text[start..end], false, false);
            start = next;
        }
    }
}

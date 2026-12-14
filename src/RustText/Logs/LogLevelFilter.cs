namespace RustText.Demo.Logs;

internal readonly record struct FilterRecordStart(long Offset, long? PreviousOffset, int PrefixLength, int PrefixHash)
{
    // Keep a bounded hint for distinguishing equal-width records, never the text of the page.
    public static FilterRecordStart Capture(FilterRow row, long? previousOffset)
    {
        var prefix = row.Text.AsSpan(0, Math.Min(row.Text.Length, 256));
        return new(row.StartOffset, previousOffset, prefix.Length, string.GetHashCode(prefix, StringComparison.Ordinal));
    }

    public bool Matches(LogDataReader reader, long end, CancellationToken token)
    {
        if (!reader.IsLineStart(Offset)) return false;
        if (PreviousOffset is { } previous && (!reader.IsLineStart(previous)
            || reader.ScanLineBreaks(new(previous, 0), Offset, null, token).Lines != 1)) return false;

        // The sequential scan can split the first frame early. Compare only the saved
        // prefix, then check that no new line break appeared anywhere in the record.
        var page = reader.ReadPage(Offset, 1, 1024, 1024, token, end);
        if (page.Rows is not [var row] || row.Text.Length < PrefixLength
            || string.GetHashCode(row.Text.AsSpan(0, PrefixLength), StringComparison.Ordinal) != PrefixHash) return false;
        return row.EndOffset == end || reader.ScanLineBreaks(new(Offset, 0), end, null, token).Lines == 1;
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
        long? previousStart = index > 0 && !rows[index - 1].Continuation && rows[index - 1].EndOffset == first.StartOffset
            ? rows[index - 1].StartOffset : null;
        return this with { Previous = new(anchor.StartOffset, rows[^1].EndOffset, first.RelativeLine,
            first.RelativeLine - anchor.RelativeLine, anchor.Continuation, continues,
            continues ? null : FilterRecordStart.Capture(first, previousStart)) };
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

    internal static IEnumerable<LogRow> FileRows(LogDataReader reader, long offset, long length, CancellationToken token)
    {
        using var scan = reader.BeginSequentialScan(32 * 1024);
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

namespace RustText.Demo;

internal enum VersionDiffKind { Context, Added, Removed, Info }

internal sealed record VersionDiffLine(VersionDiffKind Kind, string Text, int? LineNumber = null);

internal static class VersionDiff
{
    private const long MaxMatrixCells = 1_500_000;
    private const int MaxSparseEdits = 256;
    private const int MaxOutputLines = 2_000;
    private const int MaxLineCharacters = 512;

    // Added and context line numbers refer to the current text; removed line numbers refer to the snapshot.
    internal static IReadOnlyList<VersionDiffLine> Compare(string currentText, string snapshotText) =>
        Compare(currentText, snapshotText, out _, includeEditorEndRow: true);

    internal static IReadOnlyList<VersionDiffLine> Compare(string currentText, string snapshotText,
        out (int Added, int Removed, bool Exact) summary) =>
        Compare(currentText, snapshotText, out summary, includeEditorEndRow: false);

    private static IReadOnlyList<VersionDiffLine> Compare(string currentText, string snapshotText,
        out (int Added, int Removed, bool Exact) summary, bool includeEditorEndRow)
    {
        ArgumentNullException.ThrowIfNull(currentText);
        ArgumentNullException.ThrowIfNull(snapshotText);

        var current = SplitLines(currentText, includeEditorEndRow);
        var snapshot = SplitLines(snapshotText, includeEditorEndRow);
        var prefix = 0;
        while (prefix < current.Length && prefix < snapshot.Length
            && string.Equals(current[prefix], snapshot[prefix], StringComparison.Ordinal)) prefix++;

        var suffix = 0;
        while (suffix < current.Length - prefix && suffix < snapshot.Length - prefix
            && string.Equals(current[^(suffix + 1)], snapshot[^(suffix + 1)], StringComparison.Ordinal)) suffix++;

        var output = new DiffOutput(Math.Min(current.Length + snapshot.Length, MaxOutputLines));
        var currentLength = current.Length - prefix - suffix;
        var snapshotLength = snapshot.Length - prefix - suffix;
        if (currentLength == 0 && snapshotLength == 0)
        {
            Add(output, VersionDiffKind.Info, Ui.Text("Отличий нет."));
        }
        else
        {
            AddCommonContext(output, current, 0, prefix);
            if (currentLength == 0)
            {
                for (var index = prefix; index < prefix + snapshotLength; index++) AddLine(output, VersionDiffKind.Removed, snapshot, index);
            }
            else if (snapshotLength == 0)
            {
                for (var index = prefix; index < prefix + currentLength; index++) AddLine(output, VersionDiffKind.Added, current, index);
            }
            else if ((long)currentLength * snapshotLength <= MaxMatrixCells)
            {
                AppendLcsDiff(current, snapshot, prefix, currentLength, snapshotLength, output);
            }
            else if (!TryAppendSparseDiff(current, snapshot, prefix, currentLength, snapshotLength, output))
            {
                output.Exact = false;
                Add(output, VersionDiffKind.Info, Ui.Text("Превышен лимит построчного сравнения. Изменения показаны одним блоком."));
                for (var index = prefix; index < prefix + snapshotLength; index++) AddLine(output, VersionDiffKind.Removed, snapshot, index);
                for (var index = prefix; index < prefix + currentLength; index++) AddLine(output, VersionDiffKind.Added, current, index);
            }
            AddCommonContext(output, current, current.Length - suffix, suffix);
        }
        if (output.Lines.Count > MaxOutputLines)
        {
            output.Lines.RemoveRange(MaxOutputLines - 1, output.Lines.Count - MaxOutputLines + 1);
            output.Lines.Add(new(VersionDiffKind.Info, Ui.Text("Показана только начальная часть сравнения.")));
        }
        summary = (output.Added, output.Removed, output.Exact);
        return output.Lines;
    }

    private static ReadOnlySpan<string> SplitLines(string text, bool includeEditorEndRow)
    {
        var lines = text.Split('\n').AsSpan();
        return !includeEditorEndRow && (text.Length == 0 || text[^1] == '\n') ? lines[..^1] : lines;
    }

    private sealed class DiffOutput(int capacity)
    {
        internal List<VersionDiffLine> Lines { get; } = new(capacity);
        internal int Added { get; set; }
        internal int Removed { get; set; }
        internal bool Exact { get; set; } = true;
    }

    private static void AddCommonContext(DiffOutput output, ReadOnlySpan<string> lines, int start, int count)
    {
        const int contextCount = 3;
        if (count <= contextCount * 2)
        {
            for (var index = start; index < start + count; index++) AddLine(output, VersionDiffKind.Context, lines, index);
            return;
        }

        for (var index = start; index < start + contextCount; index++) AddLine(output, VersionDiffKind.Context, lines, index);
        Add(output, VersionDiffKind.Info, Ui.Format($"… {count - contextCount * 2:N0} неизменённых строк скрыто …"));
        for (var index = start + count - contextCount; index < start + count; index++) AddLine(output, VersionDiffKind.Context, lines, index);
    }

    private static void AppendLcsDiff(ReadOnlySpan<string> current, ReadOnlySpan<string> snapshot, int start,
        int currentLength, int snapshotLength, DiffOutput output)
    {
        var lcs = new int[currentLength + 1, snapshotLength + 1];
        for (var i = currentLength - 1; i >= 0; i--)
        {
            for (var j = snapshotLength - 1; j >= 0; j--)
            {
                lcs[i, j] = string.Equals(current[start + i], snapshot[start + j], StringComparison.Ordinal)
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var currentIndex = 0;
        var snapshotIndex = 0;
        while (currentIndex < currentLength && snapshotIndex < snapshotLength)
        {
            if (string.Equals(current[start + currentIndex], snapshot[start + snapshotIndex], StringComparison.Ordinal))
            {
                var matchStart = currentIndex;
                do
                {
                    currentIndex++;
                    snapshotIndex++;
                }
                while (currentIndex < currentLength && snapshotIndex < snapshotLength
                    && string.Equals(current[start + currentIndex], snapshot[start + snapshotIndex], StringComparison.Ordinal));
                AddCommonContext(output, current, start + matchStart, currentIndex - matchStart);
            }
            else if (lcs[currentIndex + 1, snapshotIndex] >= lcs[currentIndex, snapshotIndex + 1])
            {
                AddLine(output, VersionDiffKind.Added, current, start + currentIndex++);
            }
            else
            {
                AddLine(output, VersionDiffKind.Removed, snapshot, start + snapshotIndex++);
            }
        }
        while (currentIndex < currentLength) AddLine(output, VersionDiffKind.Added, current, start + currentIndex++);
        while (snapshotIndex < snapshotLength) AddLine(output, VersionDiffKind.Removed, snapshot, start + snapshotIndex++);
    }

    private static bool TryAppendSparseDiff(ReadOnlySpan<string> current, ReadOnlySpan<string> snapshot, int start,
        int currentLength, int snapshotLength, DiffOutput output)
    {
        if (Math.Abs(currentLength - snapshotLength) > MaxSparseEdits) return false;

        // shortcut: Large ranges use bounded Myers search; revisit if exact previews need to cover dense rewrites.
        var comparisonsLeft = MaxMatrixCells + 8L * Math.Max(currentLength, snapshotLength);
        // Each row stores the furthest current index on each diagonal. The common prefix is already trimmed.
        var trace = new List<int[]> { new[] { 0 } };
        for (var distance = 1; distance <= MaxSparseEdits; distance++)
        {
            var previous = trace[^1];
            var ends = new int[distance + 1];
            for (var path = 0; path <= distance; path++)
            {
                var diagonal = 2 * path - distance;
                var currentIndex = TakesSnapshotLine(previous, path) ? previous[path] : previous[path - 1] + 1;
                var snapshotIndex = currentIndex - diagonal;
                while (currentIndex < currentLength && snapshotIndex < snapshotLength)
                {
                    if (--comparisonsLeft < 0) return false;
                    if (!string.Equals(current[start + currentIndex], snapshot[start + snapshotIndex], StringComparison.Ordinal)) break;
                    currentIndex++;
                    snapshotIndex++;
                }

                if (currentIndex == currentLength && snapshotIndex == snapshotLength)
                {
                    AppendSparseDiff(current, snapshot, start, currentLength, snapshotLength, trace, output);
                    return true;
                }
                ends[path] = currentIndex;
            }
            trace.Add(ends);
        }
        return false;
    }

    private static bool TakesSnapshotLine(int[] previous, int path) =>
        path == 0 || path < previous.Length && previous[path - 1] < previous[path];

    private static void AppendSparseDiff(ReadOnlySpan<string> current, ReadOnlySpan<string> snapshot, int start,
        int currentLength, int snapshotLength, List<int[]> trace, DiffOutput output)
    {
        var edits = new (int CurrentIndex, int SnapshotIndex, bool Removed)[trace.Count];
        var currentIndex = currentLength;
        var snapshotIndex = snapshotLength;
        for (var distance = trace.Count; distance > 0; distance--)
        {
            var previous = trace[distance - 1];
            var diagonal = currentIndex - snapshotIndex;
            var path = (diagonal + distance) / 2;
            var removed = TakesSnapshotLine(previous, path);
            currentIndex = previous[removed ? path : path - 1];
            var previousDiagonal = removed ? diagonal + 1 : diagonal - 1;
            snapshotIndex = currentIndex - previousDiagonal;
            edits[distance - 1] = (currentIndex, snapshotIndex, removed);
        }

        var contextStart = 0;
        foreach (var edit in edits)
        {
            AddCommonContext(output, current, start + contextStart, edit.CurrentIndex - contextStart);
            if (edit.Removed)
                AddLine(output, VersionDiffKind.Removed, snapshot, start + edit.SnapshotIndex);
            else
                AddLine(output, VersionDiffKind.Added, current, start + edit.CurrentIndex);
            contextStart = edit.CurrentIndex + (edit.Removed ? 0 : 1);
        }
        AddCommonContext(output, current, start + contextStart, currentLength - contextStart);
    }

    private static void AddLine(DiffOutput output, VersionDiffKind kind, ReadOnlySpan<string> source, int index) =>
        Add(output, kind, source[index], index + 1);

    private static void Add(DiffOutput output, VersionDiffKind kind, string text, int? lineNumber = null)
    {
        if (kind == VersionDiffKind.Added) output.Added++;
        if (kind == VersionDiffKind.Removed) output.Removed++;
        if (output.Lines.Count < MaxOutputLines + 1)
        {
            if (text.Length > MaxLineCharacters) text = string.Concat(text.AsSpan(0, MaxLineCharacters - 1), "…");
            output.Lines.Add(new(kind, text, lineNumber));
        }
    }
}

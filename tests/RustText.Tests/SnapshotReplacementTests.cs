using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;
using static RustText.Demo.LineEndingKind;

namespace RustText.Tests;

public sealed class SnapshotReplacementTests
{
    private const int Block = SearchSnapshot.BlockSize;

    [Theory]
    [InlineData(@"aa(?#\G)")]
    [InlineData(@"(?x)aa # \G")]
    [InlineData("(?x:aa # \\G\n)")]
    [InlineData(@"aa|\c\G")]
    public void InactiveAnchorDoesNotChangeTheSearchOrReplacementStart(string pattern)
    {
        var snapshot = new SearchSnapshot(new StringTextSource("aaa"));
        var options = new SearchOptions(pattern, true, true, false);
        var regex = TextOperations.BuildRegex(options);
        Assert.Equal(new TextMatch(1, 2), snapshot.FindNext(options, regex, 1, false, default));
        var (inserted, _) = SnapshotReplacement.ReplaceSelection(snapshot, options, regex, "ok", 1, 2, null, default);
        Assert.Equal("ok", inserted);
    }

    [Theory]
    [InlineData(@"(?#\G)\Gaa")]
    [InlineData("(?x)# comment\n(?-x:\\Gaa)")]
    [InlineData(@"[#]|\Gaa")]
    [InlineData(@"aa|\c\\G")]
    public void RealAnchorStillReplaysTheChainAfterCommentsOrEscapes(string pattern)
    {
        var options = new SearchOptions(pattern, true, true, false);
        var snapshot = new SearchSnapshot(new StringTextSource("aaa"));
        Assert.Equal(new TextMatch(0, 2), snapshot.FindNext(options, TextOperations.BuildRegex(options), 1, false, default));
    }

    [Fact]
    public void SingleLiteralReplacementKeepsTheSameOrdinalEndingsAsReplaceAll()
    {
        var snapshot = new SearchSnapshot(new TextDocument("before\nA\nB\nafter\n").CreateSnapshot());
        var options = new SearchOptions("A\nB\n", false, true, false);
        var query = TextOperations.BuildRegex(options);
        var original = new MixedLineEndings([Lf, CrLf, Cr, Lf]);
        var (inserted, endings) = SnapshotReplacement.ReplaceSelection(snapshot, options, query, "B\n",
            "before\n".Length, options.Pattern.Length, original, default);

        Assert.Equal("B\n", inserted);
        Assert.Equal(new[] { Lf, CrLf, Lf }, endings);
        Assert.Equal(new[] { Lf, CrLf, Cr, Lf }, original);
    }

    [Fact]
    public void SingleReplaceReplaysThePreviousMatchBeforeEvaluatingTheContiguousAnchor()
    {
        var snapshot = new SearchSnapshot(new StringTextSource("x x"));
        var options = new SearchOptions(@"(\Gx)|(x)", true, true, false);
        var (inserted, _) = SnapshotReplacement.ReplaceSelection(snapshot, options, TextOperations.BuildRegex(options),
            "$2!", 2, 1, null, default);
        Assert.Equal("x!", inserted);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void LiteralMatchesAndReplacementsAgreeWithSingleStringAcrossBlockEdges(bool matchCase, bool wholeWord)
    {
        var longest = "A" + new string('b', 2 * Block - 2) + "C";
        foreach (var (pattern, body, replacement) in new[]
        {
            ("aba", "ababa aBa ABA aba_ aba! aba", "$&"),
            ("к😀\n!", "К😀\n! к😀\n! к😀\n!", "я"),
            ("k", "K K k k\u0301 xK _k", "new\r\nline"),
            ("--", "x--- ---- -----", ""),
            (longest, longest + "_" + longest + " " + longest, "short"),
            ("word", "WORD word word", new string('z', Block + 1))
        })
        {
            var text = new string('.', Block - 1) + body + new string(' ', 3 * Block) + body;
            var options = new SearchOptions(pattern, false, matchCase, wholeWord);
            var query = TextOperations.BuildRegex(options);
            var expected = TextOperations.ReplaceAll(text, new TextMatcher(options, query), replacement, false);
            var snapshot = new SearchSnapshot(new TextDocument(text).CreateSnapshot());

            var actual = SnapshotReplacement.ReplaceAll(snapshot, options, query, replacement, default);

            Assert.Equal(expected.Count, actual.Count);
            Assert.Equal(expected.Text, actual.Text.Text);
            Assert.False(snapshot.Text.IsValueCreated);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SparseReplacementSharesUnchangedTextAndUndoRestoresIt(bool matchCase)
    {
        var padding = new string(' ', 64 * Block);
        var original = padding + "notes" + padding;
        var document = new TextDocument(original);
        var snapshot = new SearchSnapshot(document.CreateSnapshot());
        var options = new SearchOptions(matchCase ? "notes" : "NOTES", false, matchCase, false);
        var query = TextOperations.BuildRegex(options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = SnapshotReplacement.ReplaceAll(snapshot, options, query, "items", default);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, result.Count);
        Assert.IsType<RopeTextSource>(result.Text);
        Assert.False(snapshot.Text.IsValueCreated);
        Assert.True(allocated < 512 * 1024, $"Allocated {allocated:N0} bytes on one sparse match.");
        document.Replace(0, document.TextLength, result.Text);
        Assert.Equal(padding + "items" + padding, document.Text);
        document.UndoStack.Undo();
        Assert.Equal(original, document.Text);
        document.UndoStack.Redo();
        Assert.Equal("items", document.GetText(padding.Length, 5));
    }

    [Theory]
    [InlineData("value")]
    [InlineData("")]
    public void DenseReplacementKeepsTheOriginalMixedEndingMapAndCanBeUndone(string replacement)
    {
        var source = string.Concat(Enumerable.Repeat("x X\n", 2 * Block));
        var document = new TextDocument(source);
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, LineEndingKind.Mixed,
            Enumerable.Range(0, 2 * Block).Select(i => i % 2 == 0 ? LineEndingKind.CrLf : LineEndingKind.Cr));
        var history = DocumentFormatHistory.For(document, format);
        var snapshot = new SearchSnapshot(document.CreateSnapshot());
        var options = new SearchOptions("x", false, false, false);
        var result = SnapshotReplacement.ReplaceAll(snapshot, options, TextOperations.BuildRegex(options),
            replacement, default, format.MixedEndings);

        Assert.Equal(4 * Block, result.Count);
        Assert.Same(format.MixedEndings, result.MixedEndings);
        Assert.False(snapshot.Text.IsValueCreated);
        history.Restore(result.Text, EditorFileFormat.From(format.Encoding, format.Ending, result.MixedEndings));
        Assert.Equal(string.Concat(Enumerable.Repeat(replacement + " " + replacement + "\n", 2 * Block)), document.Text);
        document.UndoStack.Undo();
        Assert.Equal(source, document.Text);
        Assert.Equal(format, history.Current);
    }

    [Fact]
    public void RegexReplacingOnlyTextReusesTheMixedMapWithoutIndexingEveryLine()
    {
        var source = "first!" + string.Concat(Enumerable.Repeat("x\ny\n", 8 * Block));
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, Mixed,
            Enumerable.Range(0, 16 * Block).Select(i => i % 2 == 0 ? CrLf : Lf));
        var snapshot = new SearchSnapshot(new StringTextSource(source));
        var options = new SearchOptions("(first)!", true, true, false);
        var query = TextOperations.BuildRegex(options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = SnapshotReplacement.ReplaceAll(snapshot, options, query, "$1?", default, format.MixedEndings);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, result.Count);
        Assert.StartsWith("first?", result.Text.Text);
        Assert.Same(format.MixedEndings, result.MixedEndings);
        // Allow the StringBuilder and output string, but no per-line index or duplicate map.
        Assert.True(allocated < 4 * source.Length + 512 * 1024, $"Allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void LaterMultilineMatchRemapsCapturesBeforeApplyingAndPreservesSavedBytesAcrossUndo()
    {
        var document = new TextDocument("keep\none\ntwo\nthree\nlast\n");
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, Mixed, [CrLf, Cr, Lf, CrLf, Cr]);
        var history = DocumentFormatHistory.For(document, format);
        var options = new SearchOptions(@"keep|(two\n)(three\n)", true, true, false);
        var result = SnapshotReplacement.ReplaceAll(new SearchSnapshot(document.CreateSnapshot()), options,
            TextOperations.BuildRegex(options), "X$2$1", default, format.MixedEndings);

        Assert.Equal(2, result.Count);
        var updated = EditorFileFormat.From(format.Encoding, format.Ending, result.MixedEndings);
        Assert.Same(result.MixedEndings, updated.MixedEndings);
        history.Restore(result.Text, updated);
        var expected = "X\r\none\rXthree\r\ntwo\nlast\r"u8.ToArray();
        Assert.Equal(expected, SavedBytes());
        document.UndoStack.Undo();
        Assert.Same(format.MixedEndings, history.Current.MixedEndings);
        Assert.Equal("keep\r\none\rtwo\nthree\r\nlast\r"u8.ToArray(), SavedBytes());
        document.UndoStack.Redo();
        Assert.Equal(expected, SavedBytes());

        byte[] SavedBytes() => DocumentFiles.Encode(document.Text, history.Current.Encoding,
            history.Current.Ending, [.. history.Current.MixedEndings!]);
    }

    [Fact]
    public void ZeroWidthRegexInsertionBetweenCrAndLfSplitsTheDelimiter()
    {
        var snapshot = new SearchSnapshot(new StringTextSource("a\r\nb\nc"));
        var options = new SearchOptions(@"(?=\nb)", true, true, false);
        var result = SnapshotReplacement.ReplaceAll(snapshot, options, TextOperations.BuildRegex(options),
            "x", default, [CrLf, Cr]);

        Assert.Equal("a\rx\nb\nc", result.Text.Text);
        Assert.Equal([CrLf, CrLf, Cr], result.MixedEndings!);
    }

    [Fact]
    public void DeletionBetweenCrAndLfCombinesTwoDelimitersInTheMixedMap()
    {
        var padding = new string('.', Block);
        var snapshot = new SearchSnapshot(new TextDocument(padding + "\rx\n").CreateSnapshot());
        var options = new SearchOptions("x", false, true, false);

        var result = SnapshotReplacement.ReplaceAll(snapshot, options, TextOperations.BuildRegex(options),
            "", default, [LineEndingKind.Cr, LineEndingKind.Lf]);

        Assert.Equal(padding + "\r\n", result.Text.Text);
        Assert.Equal(LineEndingKind.Cr, Assert.Single(result.MixedEndings!));
    }

    [Fact]
    public void MissCancellationAndLimitDoNotMaterializeOrMutateTheInput()
    {
        var text = new string('a', 2 * 1024 * 1024);
        var snapshot = new SearchSnapshot(new TextDocument(text).CreateSnapshot());
        var options = new SearchOptions("absent", false, false, false);
        var query = TextOperations.BuildRegex(options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var miss = SnapshotReplacement.ReplaceAll(snapshot, options, query, "ignored", default);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, miss.Count);
        Assert.Same(snapshot.Source, miss.Text);
        Assert.True(allocated < 512 * 1024, $"Allocated {allocated:N0} bytes on a miss.");
        Assert.Throws<OperationCanceledException>(() =>
            SnapshotReplacement.ReplaceAll(snapshot, options, query, "ignored", new(true)));
        var hit = new SearchOptions("a", false, true, false);
        var expansion = new string('b', TextOperations.MaximumEditorCharacters);
        before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() =>
            SnapshotReplacement.ReplaceAll(snapshot, hit, TextOperations.BuildRegex(hit), expansion, default));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 512 * 1024);
        Assert.False(snapshot.Text.IsValueCreated);
        Assert.Equal(text, snapshot.Source.Text);
    }
}

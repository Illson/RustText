using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class WholeWordSnapshotTests
{
    private const int Block = SearchSnapshot.BlockSize;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WholeWordsKeepBothNeighboursWhenCountingAndNavigating(bool matchCase)
    {
        // A match starting at a block's last character needs the character after its entire tail.
        var longest = "Q" + new string('a', 2 * Block - 2) + "Z";
        foreach (var (word, body) in new[]
        {
            ("key", "xkey key_ key2 key key! KEY?"),
            ("k", "K k\u0301 \u203Fk k\u00B2 яk K k."),
            ("Ж", "жЖ Ж\u0903 ж Ж \u2160Ж\nЖ"),
            ("😀\n!", "😀\n!x 😀\n! 😀\n!"),
            ("--", "x--- ---- -----"),
            (longest, longest + "_" + longest + " " + longest)
        })
        {
            var text = new string(' ', Block - 1) + body + "\n" + new string('.', Block) + " " + word;
            var document = new TextDocument(text);
            var snapshot = new SearchSnapshot(document.CreateSnapshot());
            var options = new SearchOptions(word, false, matchCase, true);
            var query = TextOperations.BuildRegex(options);
            var anchors = new List<int>();
            var summary = snapshot.Find(options, query, 100, default, 100, document.LineCount, anchors);
            var expected = query.Matches(text).Select(m => m.Index).ToArray();
            Assert.False(summary.TimedOut);
            Assert.Equal(expected, summary.Hits.Select(h => h.Offset));
            Assert.Equal(expected, summary.MinimapOffsets);
            Assert.Equal(expected, summary.Carets!.Select(c => c.Start));
            Assert.Equal(expected.Length, summary.Count);

            foreach (var offset in new[] { 0, Block - 1, Block, Block + 1, text.Length - word.Length, text.Length })
            {
                var next = query.Match(text, offset);
                Assert.Equal(new TextMatch(next.Success ? next.Index : expected[0], word.Length),
                    snapshot.FindNext(options, query, offset, false, default));
                var previous = new TextMatch(expected.LastOrDefault(i => i < offset, expected[^1]), word.Length);
                Assert.Equal(previous, snapshot.FindNext(options, query, offset, true, default));
                var indexed = snapshot with { Query = options, Anchors = anchors };
                Assert.Equal(previous, indexed.FindNext(options, query, offset, true, default));
            }
            Assert.False(snapshot.Text.IsValueCreated);
        }
    }

    [Fact]
    public void WholeWordAnchorsPreserveOverlapsAndWrapAcrossDenseBlocks()
    {
        var text = new string('x', Block - 3) + string.Concat(Enumerable.Repeat("x--- ---- -----\n", 1024));
        var options = new SearchOptions("--", false, true, true);
        var query = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(new TextDocument(text).CreateSnapshot());
        var anchors = new List<int>();
        var summary = snapshot.Find(options, query, 0, default, 0, 0, anchors);
        var expected = query.Matches(text).Select(m => m.Index).ToArray();
        Assert.False(summary.TimedOut);
        Assert.Equal(expected.Length, summary.Count);
        Assert.Equal(expected.Where((_, i) => i % 256 == 0), anchors);

        snapshot = snapshot with { Query = options, Anchors = anchors };
        foreach (var offset in anchors.Prepend(0).Append(text.Length))
        {
            var previous = expected.LastOrDefault(i => i < offset, expected[^1]);
            Assert.Equal(new TextMatch(previous, options.Pattern.Length),
                snapshot.FindNext(options, query, offset, true, default));
        }
        Assert.False(snapshot.Text.IsValueCreated);
    }

    [Fact]
    public void WholeWordMissAndNavigationUseBoundedMemory()
    {
        var snapshot = new SearchSnapshot(new TextDocument(new string('a', 2 * 1024 * 1024)).CreateSnapshot());
        var options = new SearchOptions("aaab", false, false, true);
        var query = TextOperations.BuildRegex(options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var summary = snapshot.Find(options, query, 0, default, 0, 0, null);
        var next = snapshot.FindNext(options, query, Block, false, default);
        var previous = snapshot.FindNext(options, query, Block, true, default);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(summary.TimedOut);
        Assert.Equal(0, summary.Count);
        Assert.Null(next);
        Assert.Null(previous);
        Assert.True(allocated < 512 * 1024, $"Allocated {allocated:N0} bytes on a whole-word miss.");
        Assert.False(snapshot.Text.IsValueCreated);
    }

    [Fact]
    public void WholeWordSearchCanBeCancelledAfterFirstHit()
    {
        using var stop = new CancellationTokenSource();
        var snapshot = new SearchSnapshot(new TextDocument("word " + new string('x', 2 * Block)).CreateSnapshot());
        var options = new SearchOptions("word", false, false, true);
        Assert.Throws<OperationCanceledException>(() => snapshot.Find(options, TextOperations.BuildRegex(options),
            1, stop.Token, 0, 0, null, _ => stop.Cancel()));
        Assert.False(snapshot.Text.IsValueCreated);
    }
}

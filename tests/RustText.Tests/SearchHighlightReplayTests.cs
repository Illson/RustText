using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Folding;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SearchHighlightReplayTests
{
    [Theory]
    [InlineData(100, false, false)]
    [InlineData(101, true, false)]
    [InlineData(2048, true, false)]
    [InlineData(2049, true, false)]
    [InlineData(101, false, false)]
    [InlineData(101, true, true)]
    public Task OnlyCompleteLiteralOffsetsCanSupplyHighlightsBeforePaint(int count, bool minimap, bool timeout)
        => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat("aBaBa ", count)) };
        var options = new SearchOptions("aba", false, false, false);
        var regex = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        var result = snapshot.Find(options, regex, 100, default, 0, minimap ? 1 : 0, null);
        Assert.False(result.TimedOut);
        Assert.Equal(count, result.Count);
        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result with { TimedOut = timeout }, snapshot.Text);
        if (!timeout && (count <= 100 || minimap && count <= 2048))
            Assert.Equal(Enumerable.Range(0, count).Select(i => new TextMatch(i * 6, 3)), highlights.Ranges);
        else
            Assert.Empty(highlights.Ranges);
        editor.Document.Insert(0, "!");
        Assert.Empty(highlights.Ranges);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("term\nterm\n", "term\nterm", 5001)]
    [InlineData("hit ", "hit", 5000)]
    public Task LiteralHighlightsSurviveLongLinesAndMultilineSelections(string unit, string pattern, int count)
        => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat(unit, count)) };
        var options = new SearchOptions(pattern, false, false, true);
        var regex = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        var result = snapshot.Find(options, regex, 0, default, 0, 0, null);
        Assert.Equal(count, result.Count);
        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result, snapshot.Text);
        var next = unit.Contains('\n') ? (count - 1) * unit.Length : unit.Length;
        await CheckScrollAsync(editor, highlights, new(0, pattern.Length), new(next, pattern.Length));
        Assert.False(snapshot.Text.IsValueCreated);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(false, false, "אבג ")]
    [InlineData(false, true, "אבג ")]
    [InlineData(false, false, "", " אבג z")]
    [InlineData(false, true, "", " אבג z")]
    [InlineData(false, false, "", " אבג")]
    [InlineData(false, true, "", " אבג")]
    [InlineData(false, false, "אבג ", " אבג")]
    [InlineData(false, true, "אבג ", " אבג")]
    [InlineData(false, false, "z ", " z", "א")]
    [InlineData(false, true, "z ", " z", "א")]
    [InlineData(false, false, "z ", " z", "אא")]
    [InlineData(false, true, "z ", " z", "אא")]
    public Task DenseLineHighlightsFollowTheViewport(bool wrap, bool isRegex, string prefix = "", string suffix = "",
        string pattern = "aa")
        => HeadlessTests.RunAsync(async _ =>
    {
        var rtl = pattern[0] == 'א';
        var line = prefix + new string(pattern[0], 12001) + suffix;
        var last = 12001 / pattern.Length * pattern.Length - pattern.Length;
        var editor = new TextEditor { Text = wrap ? line : line + "\n" + line, WordWrap = wrap };
        var options = new SearchOptions(pattern, isRegex, true, false);
        var regex = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        var result = snapshot.Find(options, regex, 100, default, 0, 0, null);
        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result, snapshot.Text);
        var window = new Window { Content = editor, Width = 1000, Height = 240 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var view = editor.TextArea.TextView;
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            using var bitmap = new RenderTargetBitmap(new PixelSize(1000, 240));
            await CheckAsync(prefix.Length + (rtl ? last : 0));
            if (!wrap)
            {
                scroll.Offset = new Vector((scroll.Extent.Width - scroll.Viewport.Width) / 2, 0);
                await CheckAsync(prefix.Length + 6000);
            }
            scroll.Offset = wrap ? new Vector(0, scroll.Extent.Height) : new Vector(scroll.Extent.Width, 0);
            await CheckAsync(prefix.Length + (rtl ? 0 : last));
            Assert.All(highlights.Ranges, range => Assert.Equal(0, range.Index % pattern.Length));
            Task CheckAsync(int offset) => HeadlessTests.WaitForAsync(() =>
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                using var context = bitmap.CreateDrawingContext();
                highlights.Draw(view, context);
                return highlights.Ranges.Contains(new TextMatch(offset, pattern.Length))
                    && (wrap || highlights.Ranges.Contains(new TextMatch(offset + line.Length + 1, pattern.Length)));
            });
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false, "a")]
    [InlineData(true, "a")]
    [InlineData(true, "a+?")]
    [InlineData(false, "a", 12001)]
    [InlineData(true, "a", 12001)]
    [InlineData(true, "a+?", 12001)]
    [InlineData(false, "a", 12001, true)]
    [InlineData(true, "a", 12001, true)]
    [InlineData(true, "a+?", 12001, true)]
    public Task FoldedJsonDoesNotExhaustTheVisibleHighlightBudget(bool isRegex, string pattern,
        int tailLength = 2, bool wrap = false)
        => HeadlessTests.RunAsync(async _ =>
    {
        var nested = "[\"" + new string('a', 1500) + "\",\n0],";
        var text = "[" + string.Concat(Enumerable.Repeat(nested, 4)) + "\"" + new string('a', tailLength) + "\"]";
        var editor = new TextEditor { Text = text, WordWrap = wrap };
        var folding = FoldingManager.Install(editor.TextArea);
        var options = new SearchOptions(pattern, isRegex, true, false);
        var regex = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        var result = snapshot.Find(options, regex, 100, default, 0, 0, null);
        Assert.Equal(6000 + tailLength, result.Count);
        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result, snapshot.Text);
        var window = new Window { Content = editor, Width = 1000, Height = 240 };
        window.Show();
        try
        {
            window.UpdateLayout();
            folding.UpdateFoldings(JsonFoldRanges.Create(text, default), -1);
            foreach (var section in folding.AllFoldings.Where(f => f.StartOffset > 0).ToArray())
                section.IsFolded = true;
            var view = editor.TextArea.TextView;
            using var bitmap = new RenderTargetBitmap(new PixelSize(1000, 240));
            var last = text.LastIndexOf('a');
            var first = last - tailLength + 1;
            await CheckAsync(first);
            if (tailLength == 2)
            {
                Assert.Equal(new[] { new TextMatch(first, 1), new TextMatch(last, 1) }, highlights.Ranges);
                return;
            }

            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            if (wrap)
            {
                scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) / 2);
                await CheckAsync(first + tailLength / 2);
                Assert.DoesNotContain(new TextMatch(first, 1), highlights.Ranges);
                Assert.DoesNotContain(new TextMatch(last, 1), highlights.Ranges);
            }
            scroll.Offset = wrap ? new Vector(0, scroll.Extent.Height) : new Vector(scroll.Extent.Width, 0);
            await CheckAsync(last);
            Assert.DoesNotContain(new TextMatch(first, 1), highlights.Ranges);
            scroll.Offset = default;
            await CheckAsync(first);

            Task CheckAsync(int offset) => HeadlessTests.WaitForAsync(() =>
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                using var context = bitmap.CreateDrawingContext();
                highlights.Draw(view, context);
                return highlights.Ranges.Contains(new TextMatch(offset, 1));
            });
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task HighlightBudgetIsSharedBetweenVisibleRows(bool isRegex) => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat(new string('a', 500) + "\n", 12)),
            WordWrap = false, FontSize = 10 };
        var options = new SearchOptions("a", isRegex, true, false);
        var regex = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, snapshot.Find(options, regex, 100, default, 0, 0, null), snapshot.Text);
        await CheckScrollAsync(editor, highlights, new(0, 1), new(11 * 501, 1));
    });

    [Theory]
    [InlineData(5000)]
    [InlineData(5001)]
    public Task MultilineMatchesSurviveTheRangeLimitAndScrolling(int count) => HeadlessTests.RunAsync(async _ =>
    {
        var text = string.Concat(Enumerable.Repeat("term\nterm\n", count));
        var options = new SearchOptions(@"term\nterm", true, true, false);
        var regex = TextOperations.BuildRegex(options);
        var editor = new TextEditor { Text = text };
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        var result = snapshot.Find(options, regex, 100, default, 0, 0, null);
        Assert.Equal(count, result.Count);
        Assert.False(result.TimedOut);
        if (count > TextOperations.MaximumHighlights)
        {
            Assert.Null(result.RegexRanges);
            Assert.InRange(result.HighlightCheckpoints!.Count, 2, 1 + text.Length / 8192);
        }

        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result, snapshot.Text);
        await CheckScrollAsync(editor, highlights, new(0, 9), new((count - 1) * 10, 9), new(25000, 9));
        editor.Document.Insert(0, "!");
        Assert.Empty(highlights.Ranges);
    });

    [Fact]
    public Task NewQueryStartsBeforeThePreviousViewportCanPublish() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat("ab\n", 1200)) };
        var highlights = new SearchHighlights(editor);
        var regex = TextOperations.BuildRegex(new("a", true, true, false));
        highlights.SetResults(regex, new([], 0, true, null, [], null) { HighlightCheckpoints = [0] });
        var window = new Window { Content = editor, Width = 480, Height = 240 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            using var bitmap = new RenderTargetBitmap(new PixelSize(480, 240));
            using (var context = bitmap.CreateDrawingContext())
            {
                highlights.Draw(view, context);
                var literal = TextOperations.BuildRegex(new("b", false, true, false));
                highlights.SetResults(literal, new([], 1200, false, null, [], null));
                highlights.Draw(view, context);
            }
            // Both draws happened in one dispatcher turn. No third paint should be needed.
            await HeadlessTests.WaitForAsync(() => highlights.Ranges.Count > 0);
            Assert.Equal(new TextMatch(1, 1), highlights.Ranges[0]);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("abc", "abcabcabc", 4, true, 3)]
    [InlineData("aa", "aaaaaaa", 4, true, 4)]
    [InlineData("aA", "aaaaaaa", 4, false, 4)]
    [InlineData("a", "AAAAAAA", 4, false, 4)]
    [InlineData("a.c", "abcabcabc", 4, true, 3)]
    public async Task RegexViewportKeepsCrossingMatchesAndPreservesNonOverlap(string pattern, string text,
        int left, bool matchCase, int expected)
    {
        var regex = TextOperations.BuildRegex(new(pattern, true, matchCase, false));
        var replay = new RegexHighlightReplay(regex, [0]);
        var matches = new List<TextMatch>();
        await replay.CollectAsync(text, [(left, 1)], matches, default);
        Assert.Equal(expected, matches[0].Index);
    }

    [Theory]
    [InlineData(@"aa|b\nb")]
    [InlineData(@"(?=a)|b\nb")]
    [InlineData(@"(?=a)|\Gb|b\nb")]
    [InlineData(@"\G[ab]|(?=a)|b\nb")]
    public async Task PartialRegexCountExtendsItsIndexAcrossSlicesAndScrolls(string pattern)
    {
        const int offset = 210001;
        var text = "x" + new string('a', offset - 1) + "b\nb\nb\nb";
        var regex = TextOperations.BuildRegex(new(pattern, true, true, false));
        var replay = new RegexHighlightReplay(regex, [0]);
        var matches = new List<TextMatch>();
        await replay.CollectAsync(text, [(offset, 1)], matches, default);
        Assert.Equal(new TextMatch(offset, 3), Assert.Single(matches));
        Assert.InRange(replay.StartAt(offset + 4).Offset, offset - 8192, offset);
        matches.Clear();
        await replay.CollectAsync(text, [(offset + 4, 1)], matches, default);
        Assert.Equal(new TextMatch(offset + 4, 3), Assert.Single(matches));
    }

    [Fact]
    public Task EmptyMatchesYieldAndObserveCancellationBeforeReachingTheViewport() => HeadlessTests.RunAsync(async _ =>
    {
        var regex = TextOperations.BuildRegex(new("(?=a)", true, true, false));
        var replay = new RegexHighlightReplay(regex, [0]);
        using var request = new CancellationTokenSource();
        var pending = replay.CollectAsync(new string('a', 250000), [(240000, 1)], [], request.Token);
        // The continuation cannot run on this dispatcher until this turn returns.
        Assert.False(pending.IsCompleted);
        request.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    });

    [Fact]
    public Task PartialLiteralCountStillHighlightsBeyondThePreviewList() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat("hit\n", 1200)) };
        var options = new SearchOptions("hit", false, true, false);
        var regex = TextOperations.BuildRegex(options);
        var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
        // Model the scan stopping after 200 hits, independent of CPU speed.
        var result = TextOperations.Find(editor.Document.GetText(0, 800), new TextMatcher(options), 100, default)
            with { TimedOut = true };
        Assert.Equal(200, result.Count);
        Assert.Equal(100, result.Hits.Count);
        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result, snapshot.Text);
        await CheckScrollAsync(editor, highlights, new(0, 3), new(600, 3), new(4400, 3));
        Assert.False(snapshot.Text.IsValueCreated);
    });

    private static async Task CheckScrollAsync(TextEditor editor, SearchHighlights highlights, params TextMatch[] targets)
    {
        var window = new Window { Content = editor, Width = 480, Height = 240 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            using var bitmap = new RenderTargetBitmap(new PixelSize(480, 240));
            window.UpdateLayout();
            view.EnsureVisualLines();
            foreach (var target in targets)
            {
                var line = editor.Document.GetLineByOffset(target.Index).LineNumber;
                editor.ScrollToLine(line);
                await HeadlessTests.WaitForAsync(() =>
                {
                    window.UpdateLayout();
                    view.EnsureVisualLines();
                    using var context = bitmap.CreateDrawingContext();
                    highlights.Draw(view, context);
                    return view.VisualLines.Any(visual => visual.FirstDocumentLine.LineNumber == line)
                        && highlights.Ranges.Contains(target);
                });
                Assert.InRange(highlights.Ranges.Count, 1, TextOperations.MaximumHighlights);
            }
        }
        finally { window.Close(); }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using AvaloniaEdit;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SearchHighlightReplayTests
{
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
            Assert.InRange(result.RegexCheckpoints!.Count, 2, 1 + text.Length / 8192);
        }

        var highlights = new SearchHighlights(editor);
        highlights.SetResults(regex, result, snapshot.Text);
        await CheckScrollAsync(editor, highlights, new(0, 9), new((count - 1) * 10, 9), new(25000, 9));
        editor.Document.Insert(0, "!");
        Assert.Empty(highlights.Ranges);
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

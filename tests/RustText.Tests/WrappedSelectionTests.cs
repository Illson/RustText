using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WrappedSelectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, "\"😀\"")]
    [InlineData(false, false, "\"e\u0301\"")]
    [InlineData(false, false, "null\t")]
    public Task JsonWrapDoesNotMoveWhenSelectionChanges(bool array, bool cyrillicValue, string error = "null") => HeadlessTests.RunAsync(_ =>
    {
        const string json = """{"timestamp":"2026-01-02T03:04:05.1234567+03:00","SearchPattern":"https://example.test/channel/clip/LongestExampleClipIdentifier-ABCDEFGHIJKLMN","clipId":"LongestExampleClipIdentifier-ABCDEFGHIJKLMN","exists":false,"commentsCount":null,"settings":null,"error":null}""";
        var text = cyrillicValue ? json.Replace("null,\"error\"", "\"Журнал\",\"error\"") : json;
        text = text.Replace("\"error\":null", "\"error\":" + error);
        if (array) text = "[\n\"Ж\",\n" + text + "\n]";
        const string clip = "LongestExampleClipIdentifier";
        var editor = new TextEditor { Text = text, WordWrap = true, FontSize = 14, Foreground = FocusTheme.Text };
        var area = editor.TextArea;
        var view = area.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        area.SelectionForeground = FocusTheme.Text;
        EditorSelection.Attach(area);
        var window = new Window { Content = editor, Width = 760, Height = 400 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            var lineNumber = array ? 3 : 1;
            VisualLine Layout() => view.VisualLines.Single(line => line.FirstDocumentLine.LineNumber == lineNumber);
            int[] Breaks() => Layout().TextLines.Select(row => row.Length).ToArray();
            var before = Breaks();
            var visual = Layout();
            Assert.True(before.Length > 2);
            Assert.Contains(visual.Elements, e => e is VisualLineLinkText);
            var start = text.IndexOf(clip, text.IndexOf("\"clipId\"", StringComparison.Ordinal), StringComparison.Ordinal);
            editor.Select(start, clip.Length);
            view.EnsureVisualLines();
            Assert.Equal(before, Breaks());
            if (error == "null") Assert.Same(visual, Layout());
            view.Redraw();
            view.EnsureVisualLines();
            Assert.Equal(before, Breaks());
            window.UpdateLayout();
            visual = Layout();
            Assert.Equal(clip, editor.SelectedText);
            var relativeStart = start - visual.FirstDocumentLine.Offset;
            Assert.Equal(FocusTheme.JsonString.Color, ((ISolidColorBrush)visual.Elements.Single(e =>
                e.RelativeTextOffset <= relativeStart && relativeStart < e.RelativeTextOffset + e.DocumentLength).TextRunProperties.ForegroundBrush!).Color);
            editor.Select(start + 5, 12);
            view.EnsureVisualLines();
            Assert.Equal(before, Breaks());
            if (error == "null") Assert.Same(visual, Layout());
            if (array)
            {
                var otherStart = text.IndexOf('Ж');
                area.Selection = Selection.Create(area, otherStart, otherStart + 1);
                view.EnsureVisualLines();
                Assert.Same(visual, Layout());
                Assert.Equal("Ж", editor.SelectedText);
                area.Selection = Selection.Create(area, start, start + clip.Length);
                view.EnsureVisualLines();
                Assert.Same(visual, Layout());
            }
            Assert.Equal(text, editor.Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task HighlightLayerChangesDoNotRemeasureWrappedText() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = new string('x', 10000), WordWrap = true };
        var window = new Window { Content = editor, Width = 260, Height = 180 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            EditorSelection.Attach(editor.TextArea);
            window.UpdateLayout();
            view.EnsureVisualLines();
            var wrapped = view.VisualLines[0];
            Assert.True(wrapped.TextLines.Count > 128);
            var marker = new JsonErrorMarker(view);
            marker.SetOffset(30);
            Assert.True(view.IsMeasureValid);
            window.UpdateLayout();
            Assert.Same(wrapped, view.VisualLines[0]);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task LongWrappedSearchHighlightsOnlyBuildVisibleGeometry() => HeadlessTests.RunAsync(_ =>
    {
        var text = new string('a', 24000);
        var editor = new TextEditor { Text = text, WordWrap = true, FontSize = 14 };
        var window = new Window { Content = editor, Width = 260, Height = 180 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            window.UpdateLayout();
            view.EnsureVisualLines();
            var line = view.VisualLines[0];
            var rows = line.TextLines;
            Assert.True(rows.Count > 128);
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var options = new SearchOptions("a+", true, true, false);
            var pattern = TextOperations.BuildRegex(options);
            var highlights = new SearchHighlights(editor);
            highlights.SetResults(pattern, TextOperations.Find(text, new TextMatcher(options, pattern), 100, default));
            Assert.Equal(new TextMatch(0, text.Length), Assert.Single(highlights.Ranges));

            Check();
            ScrollAndCheck(rows.Count / 2);
            ScrollAndCheck(rows.Count - 2);

            void ScrollAndCheck(int index)
            {
                var previous = view.ScrollOffset.Y;
                scroll.Offset = new Vector(0, line.GetTextLineVisualYPosition(rows[index], VisualYPosition.LineTop));
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.True(view.ScrollOffset.Y > previous);
                Check();
            }

            void Check()
            {
                var expected = EditorSelection.GetViewportSelectionRectangles(view, new SelectionSegment(0, text.Length), false)
                    .Where(rect => rect.Height > 0).ToArray();
                Assert.NotEmpty(expected);
                foreach (var active in new[] { false, true })
                {
                    highlights.OnlyCurrent = active;
                    highlights.Current = active ? (0, text.Length) : null;
                    // Inspect the geometry before clipping. A bitmap would hide off-screen work.
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open()) highlights.Draw(view, context);
                    var bounds = drawing.GetBounds();
                    Assert.True(bounds.Width > 0);
                    Assert.InRange(bounds.Top, expected[0].Top - 2, expected[0].Top + 2);
                    Assert.InRange(bounds.Bottom, expected[^1].Bottom - 2, expected[^1].Bottom + 2);
                }
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task LongWrappedSelectionMatchesVisibleStockRectangles() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor
        {
            Text = string.Concat(Enumerable.Repeat("before  אבג  123  after           deliberately-long-word ", 450)) + "\nshort line",
            WordWrap = true,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 14
        };
        var window = new Window { Content = editor, Width = 260, Height = 180 };
        window.SetRenderScaling(1.25);
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().Single();
            view.EnsureVisualLines();
            var line = view.VisualLines[0];
            var rows = line.TextLines;
            Assert.True(rows.Count > 128);

            var full = new SelectionSegment(0, editor.Document.TextLength);
            Check(full);
            Check(new SelectionSegment(2, 45));

            var middleRow = rows.Count / 2;
            var middleOffset = rows.Take(middleRow).Sum(row => row.Length);
            ScrollTo(line.GetTextLineVisualYPosition(rows[middleRow], VisualYPosition.LineTop) + 2);
            Check(full, virtualSpace: true);
            Check(new SelectionSegment(middleOffset - 10, middleOffset + 70));
            Check(new SelectionSegment(middleOffset, middleOffset + rows[middleRow].Length));
            Assert.Empty(EditorSelection.GetViewportSelectionRectangles(view, new SelectionSegment(2, 45), false));

            ScrollTo(line.GetTextLineVisualYPosition(rows[^2], VisualYPosition.LineTop));
            Check(full);
            var lineEnd = editor.Document.Lines[0].EndOffset;
            var visualEnd = line.VisualLengthWithEndOfLineMarker;
            Check(new SelectionSegment(lineEnd - 5, lineEnd));
            Check(new SelectionSegment(lineEnd, visualEnd + 2, lineEnd, visualEnd + 5), virtualSpace: true);

            void ScrollTo(double y)
            {
                scroll.Offset = new Vector(0, y);
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.True(view.ScrollOffset.Y > 0);
            }

            void Check(SelectionSegment segment, bool virtualSpace = false)
            {
                var height = view.DefaultLineHeight;
                var expected = BackgroundGeometryBuilder.GetRectsForSegment(view, segment, virtualSpace)
                    .Where(rect => rect.Height > 0 && rect.Bottom >= -height && rect.Top <= view.Bounds.Height + height)
                    .ToArray();
                var actual = EditorSelection.GetViewportSelectionRectangles(view, segment, virtualSpace)
                    .Where(rect => rect.Height > 0).ToArray();
                var firstRow = EditorSelection.FirstWrappedRow(view);
                var reused = EditorSelection.GetViewportSelectionRectangles(view, segment, virtualSpace, firstRow)
                    .Where(rect => rect.Height > 0).ToArray();
                Assert.Equal(actual, reused);

                Assert.NotEmpty(expected);
                Assert.Equal(expected.Length, actual.Length);
                for (var index = 0; index < expected.Length; index++)
                {
                    Assert.Equal(expected[index].Left, actual[index].Left, 6);
                    Assert.Equal(expected[index].Top, actual[index].Top, 6);
                    Assert.Equal(expected[index].Width, actual[index].Width, 6);
                    Assert.Equal(expected[index].Height, actual[index].Height, 6);
                }
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}

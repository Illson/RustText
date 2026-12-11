using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WrappedSelectionTests
{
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

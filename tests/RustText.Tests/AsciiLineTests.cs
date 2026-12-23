using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class AsciiLineTests
{
    private const string Record = """{"name":"sample frame","samples":[1,2,3]},""";

    [Theory]
    [InlineData(true, 12.88, 483)]
    [InlineData(false, 10.964, 106)]
    public Task FractionalFontUsesFormatterGeometry(bool wrap, double fontSize, double x) => HeadlessTests.RunAsync(_ =>
    {
        var text = new string('x', 65536);
        using var normal = new Sample(text, wrap, false);
        using var fast = new Sample(text, wrap, true);
        normal.Editor.FontFamily = fast.Editor.FontFamily = new FontFamily("Cascadia Mono");
        normal.Editor.FontSize = fast.Editor.FontSize = fontSize;
        if (wrap)
        {
            normal.Window.UpdateLayout();
            normal.Window.Width = fast.Window.Width = 483 + normal.Window.Bounds.Width - normal.View.Bounds.Width;
            Assert.Equal(64, normal.Line.TextLines[0].Length);
        }
        else Assert.Equal(17, normal.Line.GetVisualColumn(normal.Line.TextLines[0], x, false));
        Assert.Equal(normal.Line.TextLines.Select(row => row.Length), fast.Line.TextLines.Select(row => row.Length));
        Assert.Equal(normal.Line.GetVisualColumn(normal.Line.TextLines[0], x, false),
            fast.Line.GetVisualColumn(fast.Line.TextLines[0], x, false));
        Assert.False(fast.Virtual);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(112, 524)]
    [InlineData(112, 525)]
    [InlineData(112, 526)]
    [InlineData(224, 524)]
    [InlineData(224, 525)]
    [InlineData(224, 526)]
    public Task WidthBoundaryMatchesTheFormatterAtFractionalDpi(int dpi, int physicalWidth) => HeadlessTests.RunAsync(_ =>
    {
        var scale = dpi / 96d;
        var text = new string('x', 65536);
        using var normal = new Sample(text, true, false, physicalWidth / scale, scale);
        using var fast = new Sample(text, true, true, physicalWidth / scale, scale);
        Assert.True(fast.Virtual);
        var expected = normal.Line.TextLines;
        var actual = fast.Line.TextLines;
        Assert.Equal(expected.Select(row => row.Length), actual.Select(row => row.Length));
        Assert.Equal(expected[0].HasOverflowed, actual[0].HasOverflowed);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true, 65535)]
    [InlineData(true, 65536)]
    [InlineData(true, 65537)]
    [InlineData(false, 65536)]
    public Task GeometryMatchesTheNormalFormatter(bool wrap, int length) => HeadlessTests.RunAsync(_ =>
    {
        var text = string.Concat(Enumerable.Repeat(Record, length / Record.Length + 1))[..length];
        using var normal = new Sample(text, wrap, false);
        using var fast = new Sample(text, wrap, true);
        Compare(normal, fast);
        normal.Window.Width = fast.Window.Width = 485;
        Compare(normal, fast);
        normal.Editor.FontSize = fast.Editor.FontSize = 17;
        Compare(normal, fast);
        return Task.CompletedTask;
    });

    [Fact]
    public Task SpacesBeforeClosingBracketKeepFormatterBreaks() => HeadlessTests.RunAsync(_ =>
    {
        var spaces = new string(' ', 65536);
        var text = "[[0" + spaces + "], [0," + spaces + "1], [" + spaces + "2]]";
        using var normal = new Sample(text, true, false);
        using var fast = new Sample(text, true, true);
        Compare(normal, fast);
        Assert.Equal(normal.Line.TextLines.Select(r => r.TrailingWhitespaceLength),
            fast.Line.TextLines.Select(r => r.TrailingWhitespaceLength));

        var timer = System.Diagnostics.Stopwatch.StartNew();
        fast.Editor.Text = "[0" + new string(' ', 1024 * 1024) + "]";
        Assert.True(fast.Virtual);
        var rows = fast.Line.TextLines;
        // Rescanning the remaining spaces per row used to stall the UI for about a minute.
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8), timer.Elapsed.ToString());
        var columns = rows[0].Length;
        Assert.All(rows.SkipLast(1), row => Assert.Equal(columns, row.Length));
        Assert.Equal(fast.Editor.Text.Length + 1, rows.Sum(row => row.Length));
        return Task.CompletedTask;
    });

    [Fact]
    public Task RebuildingOneMiBDoesNotAllocateGlyphsForTheWholeLine() => HeadlessTests.RunAsync(_ =>
    {
        var text = "{\"profiles\":[" + string.Concat(Enumerable.Repeat(Record, 24966)) + "null]}";
        Assert.Equal(1048591, text.Length);
        using var sample = new Sample(text, true, true);
        Assert.True(sample.Virtual);
        var original = sample.Line;
        var before = GC.GetAllocatedBytesForCurrentThread();
        sample.View.Redraw();
        var rebuilt = sample.Line;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotSame(original, rebuilt);
        Assert.Equal(text.Length + 1, rebuilt.TextLines.Sum(row => row.Length));
        // A single GlyphInfo per character would already cost 32 MiB before pooling.
        Assert.InRange(allocated, 0, 16 * 1024 * 1024);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RowEndHitsAndBoundsMatchTheFormatter(bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var text = new string('x', 65536);
        using var normal = new Sample(text, wrap, false);
        using var fast = new Sample(text, wrap, true);
        Assert.False(normal.Virtual);
        Assert.True(fast.Virtual);
        Assert.Equal(normal.Line.TextLines.Select(r => r.Length), fast.Line.TextLines.Select(r => r.Length));
        foreach (var (a, b) in normal.Line.TextLines.Zip(fast.Line.TextLines))
        {
            var end = a.FirstTextSourceIndex + a.Length;
            foreach (var hit in new CharacterHit[] { new(end - 2), new(end - 2, 1), new(end - 1), new(end - 1, 1), new(end) })
            {
                Assert.Equal(a.GetNextCaretCharacterHit(hit), b.GetNextCaretCharacterHit(hit));
                Assert.Equal(a.GetPreviousCaretCharacterHit(hit), b.GetPreviousCaretCharacterHit(hit));
                Assert.Equal(a.GetBackspaceCaretCharacterHit(hit), b.GetBackspaceCaretCharacterHit(hit));
                Assert.Equal(a.GetDistanceFromCharacterHit(hit), b.GetDistanceFromCharacterHit(hit), 4);
            }
            foreach (var (start, length) in new[] { (end - 1, 1), (end - 2, 2), (end, 1) })
            {
                var expected = a.GetTextBounds(start, length).Single();
                var actual = b.GetTextBounds(start, length).Single();
                Assert.Equal(expected.Rectangle, actual.Rectangle);
                Assert.Equal(expected.TextRunBounds.Select(Describe), actual.TextRunBounds.Select(Describe));
            }
        }
        return Task.CompletedTask;

        static (int, int, bool, Rect) Describe(TextRunBounds run) =>
            (run.TextSourceCharacterIndex, run.Length, run.TextRun is TextEndOfParagraph, run.Rectangle);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("Consolas")]
    [InlineData("Lucida Console")]
    public Task PunctuationSpacesAndLongWordsKeepTheSameBreaks(string? family) => HeadlessTests.RunAsync(_ =>
    {
        var random = new Random(186);
        var text = "  " + new string(Enumerable.Range(0, 66000).Select(_ => (char)random.Next(32, 127)).ToArray())
            + new string('x', 5000) + new string(' ', 5000) + "next   ";
        using var normal = new Sample(text, true, false);
        using var fast = new Sample(text, true, true);
        if (family != null) normal.Editor.FontFamily = fast.Editor.FontFamily = new FontFamily(family);
        Compare(normal, fast);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ScrollingPaintsOnlyTheViewportAndKeepsTheSamePixels(bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var text = string.Concat(Enumerable.Range(0, 5000).Select(i => $"item-{i:D4} {Record}")) + "END";
        using var normal = new Sample(text, wrap, false);
        using var fast = new Sample(text, wrap, true);
        var line = fast.Line;
        Assert.True(fast.Virtual);
        foreach (var fraction in new[] { 0, .5, 1 })
        {
            var before = normal.Render(fraction);
            var after = fast.Render(fraction);
            Assert.False(normal.Virtual);
            Assert.Same(line, fast.Line);
            Assert.Equal(before, after);

            // A clipped bitmap alone would not detect drawing thousands of off-screen rows.
            var drawing = new DrawingGroup();
            var visual = fast.View.GetVisualDescendants().OfType<Control>()
                .Single(c => c.GetType().Name == "VisualLineDrawingVisual");
            using (var context = drawing.Open()) visual.Render(context);
            var bounds = drawing.GetBounds();
            Assert.InRange(bounds.Width, 1, fast.View.Bounds.Width + fast.View.WideSpaceWidth * 4);
            Assert.InRange(bounds.Height, 1, fast.View.Bounds.Height + fast.View.DefaultLineHeight * 4);
        }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SelectionEditingAndUndoAtTheEnd(bool wrap) => HeadlessTests.RunAsync(async _ =>
    {
        var text = new string('x', 65536) + " END";
        using var sample = new Sample(text, wrap, true);
        var editor = sample.Editor;
        var area = editor.TextArea;
        sample.Window.Activate();
        area.Focus();
        editor.CaretOffset = text.Length - 3;
        area.Caret.BringCaretToView();
        var initial = sample.Line;
        Assert.True(sample.Virtual);
        for (var i = 0; i < 3; i++)
        {
            EditingCommands.SelectRightByCharacter.Execute(null, area);
            Assert.Same(initial, sample.Line);
        }
        Assert.Equal("END", editor.SelectedText);
        ApplicationCommands.Copy.Execute(null, area);
        Assert.Equal("END", await sample.Window.Clipboard!.TryGetTextAsync());
        area.PerformTextInput("Ж");
        Assert.False(sample.Virtual);
        Assert.True(editor.Undo());
        Assert.Equal(text, editor.Text);
        Assert.True(sample.Virtual);

        var point = sample.View.TranslatePoint(new Point(18, 8), sample.Window)!.Value;
        sample.Window.MouseDown(point, MouseButton.Left);
        sample.Window.MouseMove(point + new Vector(65, 0), RawInputModifiers.LeftMouseButton);
        sample.Window.MouseUp(point + new Vector(65, 0), MouseButton.Left);
        Assert.True(editor.SelectionLength > 0);
        Assert.Equal(text.Substring(editor.SelectionStart, editor.SelectionLength), editor.SelectedText);
    });

    [Theory]
    [InlineData(true, "\n")]
    [InlineData(false, "\n")]
    [InlineData(true, "\r\n")]
    [InlineData(false, "\r\n")]
    public Task SelectionThroughDelimiterKeepsVirtualLine(bool wrap, string delimiter) => HeadlessTests.RunAsync(_ =>
    {
        var text = new string('x', 65536) + delimiter + "next";
        using var sample = new Sample(text, wrap, true);
        var first = sample.Line;
        sample.Editor.Select(65536 - 7, 7 + delimiter.Length);
        Assert.Equal("xxxxxxx" + delimiter, sample.Editor.SelectedText);
        Assert.Same(first, sample.Line);
        sample.Window.Width -= 40;
        sample.View.Redraw();
        Assert.True(sample.Virtual);
        Assert.Equal("xxxxxxx" + delimiter, sample.Editor.SelectedText);
        sample.Editor.TextArea.ClearSelection();
        Assert.True(sample.Virtual);
        sample.Editor.Select(65536 - 7, 8 + delimiter.Length);
        Assert.False(sample.Virtual);
        Assert.Equal("xxxxxxx" + delimiter + "n", sample.Editor.SelectedText);
        Assert.Equal(text, sample.Editor.Text);
        sample.Editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#Monocraft");
        sample.Editor.Select(65536 - 7, 7 + delimiter.Length);
        sample.View.Redraw();
        Assert.Contains(sample.Line.Elements, e => e.DocumentLength == 7);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ShortUnicodeSelectionDoesNotCopyTextInColorizer(bool includeDelimiter) => HeadlessTests.RunAsync(_ =>
    {
        const int length = 65536;
        var text = "[\"" + new string('x', length - 6) + "😀\"]\n";
        using var sample = new Sample(text, true, true, 870);
        var transformers = sample.View.LineTransformers;
        var colorizer = transformers.Single(t => t.GetType().Name == "SelectionColorizer");
        var probe = new SelectionAllocationProbe(colorizer);
        transformers[transformers.IndexOf(colorizer)] = probe;
        Assert.False(sample.Virtual);

        foreach (var count in new[] { 8, 9, 10 })
        {
            var start = includeDelimiter ? text.Length - count : 25;
            probe.Allocated = -1;
            sample.Editor.Select(start, count);
            Assert.False(sample.Virtual);
            Assert.Equal(text.Substring(start, count), sample.Editor.SelectedText);
            // Testing for ASCII should not allocate a 128 KiB copy of the line.
            Assert.InRange(probe.Allocated, 0, 64 * 1024);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task LigaturesAndMixedStylesStayWithTheFormatter() => HeadlessTests.RunAsync(_ =>
    {
        using var sample = new Sample("!=" + new string('a', 65536), true, true);
        sample.Editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#JetBrains Mono");
        Assert.False(sample.Virtual);
        sample.Editor.FontFamily = FocusTheme.DefaultEditorFont;
        Assert.True(sample.Virtual);
        sample.Editor.TextArea.SelectionForeground = Brushes.Red;
        sample.Editor.Select(5, 4);
        Assert.False(sample.Virtual);
        Assert.Contains(sample.Line.Elements, e => Equals(e.TextRunProperties.ForegroundBrush, Brushes.Red));
        return Task.CompletedTask;
    });

    private static void Compare(Sample normal, Sample fast)
    {
        var expected = normal.Line;
        var actual = fast.Line;
        Assert.False(normal.Virtual);
        Assert.Equal(fast.Editor.Document.TextLength >= 65536, fast.Virtual);
        Assert.Equal(expected.Height, actual.Height, 4);
        Assert.Equal(expected.TextLines.Select(r => r.Length), actual.TextLines.Select(r => r.Length));
        foreach (var i in new[] { 0, actual.TextLines.Count / 2, actual.TextLines.Count - 1 })
        {
            var a = expected.TextLines[i];
            var b = actual.TextLines[i];
            Assert.Equal(a.FirstTextSourceIndex, b.FirstTextSourceIndex);
            Assert.Equal(a.TrailingWhitespaceLength, b.TrailingWhitespaceLength);
            Assert.Equal(a.WidthIncludingTrailingWhitespace, b.WidthIncludingTrailingWhitespace, 4);
            Assert.Equal(a.Width, b.Width, 4);
            Assert.Equal(a.Baseline, b.Baseline, 5);
            foreach (var column in new[] { 0, b.Length / 2, b.Length - 1 })
            {
                var hit = new CharacterHit(b.FirstTextSourceIndex + column);
                var x = a.GetDistanceFromCharacterHit(hit);
                Assert.Equal(x, b.GetDistanceFromCharacterHit(hit), 4);
                Assert.Equal(expected.GetVisualColumn(a, x + 1, false), actual.GetVisualColumn(b, x + 1, false));
            }
            var bounds = a.GetTextBounds(a.FirstTextSourceIndex, 3).Single().Rectangle;
            var rect = b.GetTextBounds(b.FirstTextSourceIndex, 3).Single().Rectangle;
            Assert.Equal(bounds.Left, rect.Left, 5);
            Assert.Equal(bounds.Right, rect.Right, 5);
        }
    }

    private sealed class SelectionAllocationProbe(IVisualLineTransformer colorizer) : IVisualLineTransformer
    {
        public long Allocated { get; set; }

        public void Transform(ITextRunConstructionContext context, IList<VisualLineElement> elements)
        {
            var line = context.VisualLine.FirstDocumentLine;
            if (line.LineNumber != 1)
            {
                colorizer.Transform(context, elements);
                return;
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            colorizer.Transform(context, elements);
            Allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    private sealed class Sample : IDisposable
    {
        public readonly TextEditor Editor;
        public readonly Window Window;
        public TextView View => Editor.TextArea.TextView;
        public VisualLine Line
        {
            get
            {
                Window.UpdateLayout();
                View.EnsureVisualLines();
                return View.VisualLines[0];
            }
        }
        public bool Virtual => Line.TextLines[0].TextRuns[0] is TextCharacters;

        public byte[] Render(double fraction)
        {
            Window.UpdateLayout();
            var scroll = Editor.GetVisualDescendants().OfType<ScrollViewer>().Single();
            scroll.Offset = scroll.ScrollBarMaximum * fraction;
            Window.UpdateLayout();
            View.EnsureVisualLines();
            if (fraction > 0) Assert.True(Editor.WordWrap ? View.ScrollOffset.Y > 0 : View.ScrollOffset.X > 0);
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)View.Bounds.Width, (int)View.Bounds.Height));
            bitmap.Render(View);
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return stream.ToArray();
        }

        public Sample(string text, bool wrap, bool fast, double width = 720, double scale = 1)
        {
            Editor = new TextEditor
            {
                Text = text, WordWrap = wrap, Foreground = FocusTheme.Text, FontFamily = FocusTheme.DefaultEditorFont,
                FontSize = 12, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
            };
            if (fast) EditorSelection.Attach(Editor.TextArea);
            Editor.TextArea.SelectionForeground = Editor.Foreground;
            Window = new Window { Content = Editor, Width = width, Height = 410 };
            if (scale != 1) Window.SetRenderScaling(scale);
            Window.Show();
        }

        public void Dispose() => Window.Close();
    }
}

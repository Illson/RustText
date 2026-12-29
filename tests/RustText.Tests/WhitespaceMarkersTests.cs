using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Folding;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WhitespaceMarkersTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 0.5)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(false, 0, true)]
    [InlineData(false, 0.5, true)]
    [InlineData(false, 1, true)]
    public Task EditorDrawsOnlyVisibleMixedDirectionSpaces(bool selection, double horizontalFraction, bool embeddedNumbers = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "whitespace-bidi.txt");
        // The independent caret oracle is quadratic. Keep the 12k line for the disjoint selection.
        var text = embeddedNumbers ? "abc " + string.Concat(Enumerable.Repeat("אבג 123 אבג\t", 128)) + "אבג xyz"
            : "abc " + string.Concat(Enumerable.Repeat("אבג ", selection ? 3000 : 512)) + "אבג xyz";
        await File.WriteAllTextAsync(path, text);
        var window = new MainWindow([path]) { Width = 1040, Height = 500 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            editor.WordWrap = false;
            var view = editor.TextArea.TextView;
            var overlay = Assert.Single(view.Layers.OfType<EditorSelection>());
            window.SetValue(WhitespaceMarkers.ModeProperty, selection ? WhitespaceMode.Selection : WhitespaceMode.All);
            // Select disjoint logical ranges on both sides of the gap between the visible LTR and RTL pieces.
            (int Start, int End)[] ranges = selection ? [(1, 4), (text.Length - 100, text.Length - 25)] : [(0, text.Length)];
            if (selection)
            {
                var multi = Assert.Single(view.BackgroundRenderers.OfType<MultiCaretEditing>());
                multi.SelectMatches(ranges.Select(range => new CaretRange(range.Start, range.End)).ToArray());
            }
            window.UpdateLayout();
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(scroll.ScrollBarMaximum.X > 10 * view.Bounds.Width);
            scroll.Offset = new Vector(scroll.ScrollBarMaximum.X * horizontalFraction, 0);
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Equal(scroll.Offset.X, view.ScrollOffset.X, precision: 3);
            if (horizontalFraction > 0) Assert.True(view.ScrollOffset.X > 0);
            var row = Assert.Single(Assert.Single(view.VisualLines).TextLines);
            AssertVisibleSpaces(overlay, row, text, -view.ScrollOffset.X, view.Bounds.Width, ranges);
            Assert.Equal(text, editor.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 0, true)]
    [InlineData(true, 0.5, true)]
    public Task LogDrawsOnlyVisibleMixedDirectionSpaces(bool selection, double horizontalFraction, bool embeddedNumbers = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "whitespace-bidi.log");
        var text = embeddedNumbers ? "abc " + string.Concat(Enumerable.Repeat("אבג 123 אבג\t", 128)) + "אבג xyz"
            : "abc " + string.Concat(Enumerable.Repeat("אבג ", 512)) + "אבג xyz";
        await File.WriteAllTextAsync(path, text);
        using var log = new LogView(path, state: new LogTabState(WordWrap: false, AutoRefresh: false));
        var window = new Window { Content = log, Width = 900, Height = 500 };
        window.Show();
        try
        {
            var box = (TextBox)Field(log, "_logText");
            var overlay = (LogLevelBands)Field(log, "_levelBands");
            await HeadlessTests.WaitForAsync(() => box.Text == text
                && Field(log, "_logScrollViewer") is ScrollViewer { ScrollBarMaximum.X: > 0 });
            var scroll = (ScrollViewer)Field(log, "_logScrollViewer");
            var presenter = Assert.Single(box.GetVisualDescendants().OfType<TextPresenter>());
            window.SetValue(WhitespaceMarkers.ModeProperty, selection ? WhitespaceMode.Selection : WhitespaceMode.All);
            var center = embeddedNumbers ? (horizontalFraction > 0 ? text.Length / 2 : 42) : text.Length - 62;
            var start = selection ? center - 38 : 0;
            var end = selection ? center + 37 : text.Length;
            if (selection)
            {
                box.SelectionStart = end;
                box.SelectionEnd = start;
            }
            Assert.True(scroll.ScrollBarMaximum.X > 10 * overlay.Bounds.Width);
            scroll.Offset = new Vector(scroll.ScrollBarMaximum.X * horizontalFraction, 0);
            window.UpdateLayout();
            var origin = presenter.TranslatePoint(default, overlay)!.Value;
            if (horizontalFraction > 0) Assert.True(origin.X < 0);
            AssertVisibleSpaces(overlay, Assert.Single(presenter.TextLayout.TextLines), text, origin.X, overlay.Bounds.Width, [(start, end)]);
            Assert.Equal(text, box.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task EditorMixedDirectionMarkersSkipFoldedText() => HeadlessTests.RunAsync(async profile =>
    {
        const string prefix = "abc אבג 12 אבג ";
        const string hidden = "  folded text \t with markers  ";
        var suffix = " 123 אבג\t " + string.Concat(Enumerable.Repeat("xyz אבג 123 ", 128));
        var text = prefix + hidden + suffix;
        var path = Path.Combine(profile, "whitespace-folded.txt");
        await File.WriteAllTextAsync(path, text);
        var window = new MainWindow([path]) { Width = 1040, Height = 500 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            editor.WordWrap = false;
            var folding = FoldingManager.Install(editor.TextArea);
            folding.CreateFolding(prefix.Length, prefix.Length + hidden.Length).IsFolded = true;
            try
            {
                window.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.All);
                window.UpdateLayout();
                var view = editor.TextArea.TextView;
                view.EnsureVisualLines();
                var visual = Assert.Single(view.VisualLines);
                var row = Assert.Single(visual.TextLines);
                Assert.Contains(row.TextRuns, run => run is AvaloniaEdit.Rendering.FormattedTextRun);
                var visibleText = prefix + "\uFFFC" + suffix;
                var overlay = Assert.Single(view.Layers.OfType<EditorSelection>());
                AssertVisibleSpaces(overlay, row, visibleText, -view.ScrollOffset.X, view.Bounds.Width, [(0, visibleText.Length)]);
                Assert.Equal(text, editor.Text);
            }
            finally { FoldingManager.Uninstall(folding); }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(FlowDirection.LeftToRight)]
    [InlineData(FlowDirection.RightToLeft)]
    public Task LogMixedDirectionMarkersUseWrappedRowOffsets(FlowDirection flow) => HeadlessTests.RunAsync(_ =>
    {
        const double width = 300;
        var text = string.Concat(Enumerable.Repeat("abc אבג 12 אבג \u0301 xyz  ", 6));
        var box = new TextBox { Text = text };
        box.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.All);
        using var layout = new TextLayout(text, new Typeface("Consolas"), 14, Brushes.Black,
            textWrapping: TextWrapping.Wrap, flowDirection: flow, maxWidth: width);
        Assert.True(layout.TextLines.Count > 1);
        foreach (var row in layout.TextLines.Skip(1))
        {
            Assert.True(row.FirstTextSourceIndex > 0);
            var end = Math.Min(text.Length, row.FirstTextSourceIndex + row.Length);
            AssertVisibleSpaces(context => WhitespaceMarkers.DrawLogRow(context, box, row, 0, 0, width),
                row, text, 0, width, [(row.FirstTextSourceIndex, end)]);
        }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("\u0301", "אבג")]
    [InlineData("\u200D", "אבג")]
    [InlineData("\u0301", "xyz")]
    [InlineData("\u200D", "xyz")]
    public Task SpaceWithinClusterUsesItsOwnSelectionAndTheWholeAdvance(string suffix, string tail) => HeadlessTests.RunAsync(_ =>
    {
        var text = "a " + suffix + "b c " + tail;
        var box = new TextBox { Text = text };
        using var layout = new TextLayout(text, new Typeface("Consolas"), 14, Brushes.Black);
        var row = Assert.Single(layout.TextLines);
        box.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.All);
        Assert.Equal(3, Draw().Count);
        box.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.Selection);
        box.SelectionStart = 1;
        box.SelectionEnd = 2;
        var dot = Assert.IsType<GeometryDrawing>(Assert.Single(Draw()));
        var left = row.GetDistanceFromCharacterHit(new CharacterHit(1));
        var right = row.GetDistanceFromCharacterHit(new CharacterHit(3));
        Assert.Equal((left + right) / 2, dot.Geometry!.Bounds.Center.X, 2);
        box.SelectionStart = 2;
        box.SelectionEnd = 3;
        Assert.Empty(Draw());
        return Task.CompletedTask;

        DrawingCollection Draw()
        {
            var drawing = new DrawingGroup();
            using (var context = drawing.Open()) WhitespaceMarkers.DrawLogRow(context, box, row, 0, 0, 800);
            return drawing.Children;
        }
    });

    [Theory]
    [InlineData(2, 105000)] // Each row alone exceeds the strong cache budget.
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    public Task ScrollingManyBidiRowsDoesNotRebuildTheWholeCache(int count, int repetitions = 4096) => HeadlessTests.RunAsync(_ =>
    {
        var text = "abc " + string.Concat(Enumerable.Repeat("אבג 123 ", repetitions)) + "xyz";
        var box = new TextBox { Text = text };
        box.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.All);
        var layouts = Enumerable.Range(0, count).Select(_ => new TextLayout(text, new Typeface("Consolas"), 14, Brushes.Black)).ToArray();
        try
        {
            var rows = layouts.Select(layout => new ObservedTextLine(Assert.Single(layout.TextLines))).ToArray();
            object?[]? oversizedIndexes = null;
            if (count == 2)
            {
                // Oversized indexes are weakly cached. Root each one as it is built: even
                // warming the second row can collect the first. Draws still use the cache.
                var getIndex = typeof(WhitespaceMarkers).GetMethod("GetBidiIndex", BindingFlags.NonPublic | BindingFlags.Static)!;
                oversizedIndexes = rows.Select(row => getIndex.Invoke(null, [row, null])).ToArray();
                var storage = getIndex.ReturnType.GetProperty("StorageBytes", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert.All(oversizedIndexes, index => Assert.True((long)storage.GetValue(index)! > 2 * 1024 * 1024));
            }
            Render(0);
            var initial = rows.Sum(row => row.Runs.Reads);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 1; i <= 4; i++) Render(i * 30);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            GC.KeepAlive(oversizedIndexes);
            var reads = rows.Sum(row => row.Runs.Reads) - initial;
            Console.WriteLine($"{count} rows: {reads} reads, {bytes} bytes, {timer.Elapsed.TotalMilliseconds:F2} ms");
            // At 26 rows the compressed indices exceed 2 MiB. Keep most of each pass warm.
            Assert.InRange(reads, 1, count == 26 ? initial : count * 512);

            void Render(double scroll)
            {
                foreach (var row in rows)
                {
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open()) WhitespaceMarkers.DrawLogRow(context, box, row, -scroll, 0, 800);
                    Assert.InRange(drawing.Children.Count, 10, 100);
                }
            }
        }
        finally { foreach (var layout in layouts) layout.Dispose(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public Task RepeatedMixedDirectionRendersStayViewportBounded(int fragments) => HeadlessTests.RunAsync(_ =>
    {
        const double width = 800;
        var text = "abc " + string.Concat(Enumerable.Repeat("אבג 123 ", fragments)) + "xyz";
        var box = new TextBox { Text = text };
        box.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.All);
        using var layout = new TextLayout(text, new Typeface("Consolas"), 14, Brushes.Black);
        using var row = new ObservedTextLine(Assert.Single(layout.TextLines));
        Assert.True(row.TextRuns.Count > 2048);

        // Warm up the drawing path on a different row, leaving the measured row cold.
        using var warmup = new TextLayout("abc אבג 123 xyz", new Typeface("Consolas"), 14, Brushes.Black);
        Render(Assert.Single(warmup.TextLines), 0);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Render(row, 0);
        var initialBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var initialMs = timer.Elapsed.TotalMilliseconds;
        var initialReads = row.Runs.Reads;
        timer.Restart();
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i <= 8; i++) Render(row, (row.Width - width) * i / 8);
        var repeatBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var repeatMs = timer.Elapsed.TotalMilliseconds;
        var repeatReads = row.Runs.Reads - initialReads;
        Console.WriteLine($"Bidi render ({row.TextRuns.Count} runs): initial {initialMs:0.00} ms / {initialBytes:N0} B / {initialReads} run reads; "
            + $"eight scrolled renders {repeatMs:0.00} ms / {repeatBytes:N0} B / {repeatReads} run reads.");
        Assert.Equal(0, row.BoundsQueries);
        Assert.Equal(0, row.HitTests);
        Assert.InRange(repeatReads, 8, 1024);
        Assert.True(repeatBytes < 512 * 1024, $"Eight scrolled renders allocated {repeatBytes:N0} bytes.");
        return Task.CompletedTask;

        void Render(TextLine line, double scroll)
        {
            var drawing = new DrawingGroup();
            using (var context = drawing.Open()) WhitespaceMarkers.DrawLogRow(context, box, line, -scroll, 0, width);
            if (ReferenceEquals(line, row)) Assert.InRange(drawing.Children.Count, 10, 100);
        }
    });

    private static void AssertVisibleSpaces(Control overlay, TextLine row, string text, double origin, double width,
        (int Start, int End)[] ranges) => AssertVisibleSpaces(overlay.Render, row, text, origin, width, ranges);

    private static void AssertVisibleSpaces(Action<DrawingContext> render, TextLine row, string text, double origin, double width,
        (int Start, int End)[] ranges)
    {
        var dots = new List<double>();
        var arrows = new List<double>();
        foreach (var (start, end) in ranges)
        {
            for (var index = start; index < end; index++)
            {
                if (text[index] is not (' ' or '\t')) continue;
                var leading = row.GetDistanceFromCharacterHit(new CharacterHit(index));
                var span = System.Globalization.StringInfo.GetNextTextElementLength(text, index);
                var trailing = row.GetDistanceFromCharacterHit(new CharacterHit(index, span));
                var x = origin + (leading + trailing) * 0.5;
                if (trailing != leading && x >= 0 && x < width) (text[index] == ' ' ? dots : arrows).Add(x);
            }
        }
        Assert.NotEmpty(dots);
        Assert.True(dots.Count < 100, $"Unexpectedly wide viewport: {dots.Count} visible spaces.");

        var drawing = new DrawingGroup();
        using (var context = drawing.Open()) render(context);
        var shapes = drawing.Children.OfType<GeometryDrawing>().ToArray();
        var color = FocusTheme.Muted.Color;
        Check(dots, shapes.Where(shape => (shape.Brush as ISolidColorBrush)?.Color == color), "dots");
        Check(arrows, shapes.Where(shape => (shape.Pen?.Brush as ISolidColorBrush)?.Color == color
            && shape.Geometry!.Bounds.Height == 0), "tab shafts");

        void Check(List<double> expected, IEnumerable<GeometryDrawing> drawings, string kind)
        {
            var actual = drawings.Select(shape => shape.Geometry!.Bounds.Center.X).ToArray();
            var missing = expected.Count(center => !actual.Any(x => Math.Abs(center - x) < 0.01));
            var offscreen = actual.Count(x => x < 0 || x >= width);
            Assert.True(missing == 0 && offscreen == 0 && expected.Count == actual.Length,
                $"Expected {expected.Count} visible {kind}; drew {actual.Length}, missing {missing}, offscreen {offscreen} (origin {origin:0.##}).");
        }
    }

    // A real Avalonia line with only its public work boundaries observed. Do not
    // use elapsed time as the gate: the old bounds path is quadratic even when
    // the machine can complete the test quickly.
    private sealed class ObservedTextLine(TextLine inner) : TextLine
    {
        public ObservedRuns Runs { get; } = new(inner.TextRuns);
        public int BoundsQueries { get; private set; }
        public int HitTests { get; private set; }
        public override IReadOnlyList<TextRun> TextRuns => Runs;
        public override int FirstTextSourceIndex => inner.FirstTextSourceIndex;
        public override int Length => inner.Length;
        public override TextLineBreak? TextLineBreak => inner.TextLineBreak;
        public override double Baseline => inner.Baseline;
        public override double Extent => inner.Extent;
        public override bool HasCollapsed => inner.HasCollapsed;
        public override bool HasOverflowed => inner.HasOverflowed;
        public override double Height => inner.Height;
        public override int NewLineLength => inner.NewLineLength;
        public override double OverhangAfter => inner.OverhangAfter;
        public override double OverhangLeading => inner.OverhangLeading;
        public override double OverhangTrailing => inner.OverhangTrailing;
        public override double Start => inner.Start;
        public override int TrailingWhitespaceLength => inner.TrailingWhitespaceLength;
        public override double Width => inner.Width;
        public override double WidthIncludingTrailingWhitespace => inner.WidthIncludingTrailingWhitespace;
        public override TextLine Collapse(params TextCollapsingProperties?[] properties) => inner.Collapse(properties);
        public override void Draw(DrawingContext context, Point origin) => inner.Draw(context, origin);
        public override void Justify(JustificationProperties properties) => inner.Justify(properties);
        public override CharacterHit GetNextCaretCharacterHit(CharacterHit hit) => inner.GetNextCaretCharacterHit(hit);
        public override CharacterHit GetPreviousCaretCharacterHit(CharacterHit hit) => inner.GetPreviousCaretCharacterHit(hit);
        public override CharacterHit GetBackspaceCaretCharacterHit(CharacterHit hit) => inner.GetBackspaceCaretCharacterHit(hit);
        public override void Dispose() { } // TextLayout owns the line.
        public override CharacterHit GetCharacterHitFromDistance(double distance)
        {
            HitTests++;
            return inner.GetCharacterHitFromDistance(distance);
        }
        public override double GetDistanceFromCharacterHit(CharacterHit hit)
        {
            HitTests++;
            return inner.GetDistanceFromCharacterHit(hit);
        }
        public override IReadOnlyList<TextBounds> GetTextBounds(int start, int length)
        {
            BoundsQueries++;
            return inner.GetTextBounds(start, length);
        }
    }

    private sealed class ObservedRuns(IReadOnlyList<TextRun> inner) : IReadOnlyList<TextRun>
    {
        public int Reads { get; private set; }
        public int Count => inner.Count;
        public TextRun this[int index]
        {
            get { Reads++; return inner[index]; }
        }
        public IEnumerator<TextRun> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
}

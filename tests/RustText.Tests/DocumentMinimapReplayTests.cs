using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class DocumentMinimapReplayTests
{
    [Fact]
    public Task OffscreenWrapsFollowReplacementWidthAndWrapMode() => HeadlessTests.RunAsync(async _ =>
    {
        const int lines = 80;
        var editor = new TextEditor
        {
            Text = string.Join('\n', Enumerable.Repeat("short", lines)), WordWrap = true,
            FontFamily = new FontFamily("Consolas"), FontSize = 14
        };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 900, Height = 520 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            await Ready();
            Assert.Equal(2 * lines, minimap.PreviewHeight);
            var length = (int)(view.Bounds.Width / view.WideSpaceWidth * 1.6);
            editor.Document.Text = string.Join('\n', Enumerable.Repeat(new string('x', length), lines));
            await Ready();
            Assert.Equal(4 * lines, minimap.PreviewHeight);
            window.Width = 430;
            await Ready();
            Assert.Equal(minimap.Bounds.Height - 6, minimap.PreviewHeight);
            Assert.Null(view.GetVisualLine(lines));
            editor.WordWrap = false;
            await Ready();
            Assert.Equal(2 * lines, minimap.PreviewHeight);
            editor.WordWrap = true;
            await Ready();
            Assert.Equal(minimap.Bounds.Height - 6, minimap.PreviewHeight);
            window.Width = 900;
            await Ready();
            Assert.Equal(4 * lines, minimap.PreviewHeight);
            var last = editor.Document.GetLineByNumber(lines);
            editor.Document.Replace(last.Offset, last.Length, "short");
            await Ready();
            Assert.Equal(4 * lines - 2, minimap.PreviewHeight);
            editor.Document.UndoStack.Undo();
            await Ready();
            Assert.Equal(4 * lines, minimap.PreviewHeight);
            editor.Document.Insert(editor.Document.TextLength, new string('\n', 2049 - lines));
            editor.WordWrap = false;
            await Ready();
            Assert.Equal(2049, Math.Round(view.DocumentHeight / view.DefaultLineHeight));
            editor.WordWrap = true;
            await Ready();
            editor.Document.UndoStack.Undo();
            await Ready();
            Assert.Equal(4 * lines, minimap.PreviewHeight);

            async Task Ready()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                await HeadlessTests.WaitForAsync(() => window.Bounds.Width == window.Width
                    && view.IsMeasureValid && view.VisualLinesValid);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task LocalTypingReusesUnchangedRowsAndMatchesFullPreview() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat("row \tline\n", 1200)), WordWrap = true };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 600, Height = 400 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            window.UpdateLayout();
            view.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => view.IsMeasureValid && view.VisualLinesValid);
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var preview = typeof(DocumentMinimap).GetField("_preview", flags)!;
            var dirty = typeof(DocumentMinimap).GetField("_previewDirty", flags)!;
            var original = Capture();
            // A full repaint would overwrite a sentinel far below the edited first row.
            const int sentinel = unchecked((int)0xffff00ff);
            using (var pixels = Pixels()) Marshal.WriteInt32(pixels.Address + 100 * pixels.RowBytes, sentinel);
            var doc = editor.Document;
            doc.Insert(0, "!");
            var partial = Capture();
            using (var pixels = Pixels())
            {
                Assert.Equal(sentinel, Marshal.ReadInt32(pixels.Address + 100 * pixels.RowBytes));
                original.AsSpan(100 * pixels.RowBytes, 4).CopyTo(partial.AsSpan(100 * pixels.RowBytes));
            }
            Assert.NotEqual(original, partial);
            AssertFresh(partial);
            doc.Replace(0, 1, " ");
            AssertFresh(Capture());
            doc.Remove(0, 1);
            Assert.Equal(original, Capture());
            doc.Insert(2, new string('w', 240));
            AssertFresh(Capture());
            doc.Insert(3, "\n\n");
            AssertFresh(Capture());
            using (doc.RunUpdate())
            {
                doc.Replace(0, 2, "\t");
                doc.Insert(doc.TextLength, "last");
            }
            AssertFresh(Capture());
            doc.UndoStack.Undo();
            AssertFresh(Capture());
            editor.Document = new TextDocument(editor.Text.Replace("row", "  !"));
            AssertFresh(Capture());

            ILockedFramebuffer Pixels() => Assert.IsType<WriteableBitmap>(preview.GetValue(minimap)).Lock();

            byte[] Capture()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                bitmap.Render(minimap);
                using var pixels = Pixels();
                var result = new byte[pixels.RowBytes * pixels.Size.Height];
                Marshal.Copy(pixels.Address, result, 0, result.Length);
                return result;
            }

            void AssertFresh(byte[] actual)
            {
                dirty.SetValue(minimap, true);
                Assert.Equal(Capture(), actual);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TallPreviewBoundsItsSamplesAndReleasesThemWhileDetached() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat("row\n", 3000)) + "last" };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 600, Height = 450 };
        window.Show();
        try
        {
            var field = typeof(DocumentMinimap).GetField("_previewSamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var rows in new[] { 511, 512, 513 })
            {
                await RenderAtHeight(6 + 2 * rows);
                AssertSamples(Math.Min(rows, 512));
            }
            grid.Children.Remove(minimap);
            Assert.Empty(Samples());
            grid.Children.Add(minimap);
            await RenderAtHeight(64);
            AssertSamples(29);

            async Task RenderAtHeight(int height)
            {
                minimap.Height = height;
                var view = editor.TextArea.TextView;
                window.UpdateLayout();
                view.EnsureVisualLines();
                await HeadlessTests.WaitForAsync(() => minimap.Bounds.Height == height && view.VisualLinesValid);
                using var bitmap = new RenderTargetBitmap(new PixelSize((int)minimap.Bounds.Width, height));
                bitmap.Render(minimap);
            }

            (int Offset, int Length)[] Samples() => Assert.IsType<(int, int)[]>(field.GetValue(minimap));

            void AssertSamples(int expected)
            {
                var samples = Samples();
                Assert.Equal(expected, samples.Length);
                Assert.Equal((0, 3), samples[0]);
                Assert.Equal((editor.Document.TextLength - 4, 4), samples[^1]);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SwitchingBetweenEqualHeightFoldsRepaintsThePreview() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor
        {
            Text = "[\nabc\n]\n        [\n        xyz\n        ]" + string.Concat(Enumerable.Repeat("\nend", 40)),
            FontFamily = new FontFamily("Consolas"), FontSize = 16
        };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 600, Height = 300 };
        window.Show();
        var folding = FoldingManager.Install(editor.TextArea);
        try
        {
            var view = editor.TextArea.TextView;
            var doc = editor.Document;
            var first = folding.CreateFolding(0, doc.GetLineByNumber(3).EndOffset);
            var second = folding.CreateFolding(doc.GetLineByNumber(4).Offset, doc.GetLineByNumber(6).EndOffset);
            first.IsFolded = true;
            await Ready(4);
            var foldedHeight = view.DocumentHeight;
            Assert.False(SecondRowStartsWithInk());
            first.IsFolded = false;
            second.IsFolded = true;
            await Ready(2);
            Assert.Equal(foldedHeight, view.DocumentHeight, 6);
            Assert.True(SecondRowStartsWithInk());

            async Task Ready(int secondVisibleLine)
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                await HeadlessTests.WaitForAsync(() => view.IsMeasureValid && view.VisualLinesValid
                    && view.GetDocumentLineByVisualTop(view.DefaultLineHeight * 1.5).LineNumber == secondVisibleLine);
            }

            bool SecondRowStartsWithInk()
            {
                var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
                using var bitmap = new RenderTargetBitmap(size);
                using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using var frame = pixels.Lock();
                bitmap.Render(minimap);
                bitmap.CopyPixels(frame);
                var row = frame.Address + 5 * frame.RowBytes;
                return Marshal.ReadInt32(row, 4 * 4) != Marshal.ReadInt32(row, 30 * 4);
            }
        }
        finally
        {
            FoldingManager.Uninstall(folding);
            window.Close();
        }
    });

    [Fact]
    public Task SearchSpanningMoreThan128RowsReusesTheDecisionToSkipReplay() => HeadlessTests.RunAsync(async _ =>
    {
        const string row = "needle content\n";
        const int rowCount = 129;
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat(row, rowCount)), FontSize = 13 };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 900, Height = 600 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            window.UpdateLayout();
            view.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => view.IsMeasureValid && view.VisualLinesValid);
            var offsets = Enumerable.Range(0, rowCount).Select(i => i * row.Length).ToArray();
            minimap.SetSearchOffsets(offsets);
            minimap.ShowSearch(true, false, (0, 6));
            var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size);
            var field = typeof(DocumentMinimap).GetField("_searchMarkerReplay",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            bitmap.Render(minimap);
            var rejected = field.GetValue(minimap);
            Assert.NotNull(rejected);
            Assert.Null(rejected.GetType().GetProperty("Positions")!.GetValue(rejected));
            for (var frame = 0; frame < 3; frame++)
            {
                bitmap.Render(minimap);
                Assert.Same(rejected, field.GetValue(minimap));
            }
            minimap.SetSearchOffsets(offsets[..128]);
            bitmap.Render(minimap);
            var accepted = field.GetValue(minimap);
            Assert.NotNull(accepted);
            Assert.NotSame(rejected, accepted);
            Assert.NotNull(accepted.GetType().GetProperty("Positions")!.GetValue(accepted));
            minimap.SetSearchOffsets(offsets[..127]);
            bitmap.Render(minimap);
            Assert.NotNull(accepted.GetType().GetProperty("Positions")!.GetValue(field.GetValue(minimap)));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task MarkerReplayMatchesFreshRenderingAndReleasesOldState() => HeadlessTests.RunAsync(async _ =>
    {
        const string match = "needle ";
        var offsets = Enumerable.Range(0, 600).Select(i => i * match.Length).ToArray();
        var text = string.Concat(Enumerable.Repeat(match, offsets.Length)) + "\n"
            + string.Concat(Enumerable.Repeat("second row\n", 120));
        var editor = new TextEditor { Document = new TextDocument(text), WordWrap = true, FontSize = 13 };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 900, Height = 600 };
        var view = editor.TextArea.TextView;
        var replayField = typeof(DocumentMinimap).GetField("_searchMarkerReplay",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var markerOpacity = FocusTheme.MatchMarker.Opacity;
        window.Show();
        try
        {
            await Ready();
            // Exercise both sides of the marker budget while every offset belongs to one logical line.
            foreach (var (count, eligible) in new[] { (63, false), (64, true), (65, true), (2047, true), (2048, true), (2049, false) })
            {
                minimap.SetSearchOffsets(Enumerable.Range(0, count).ToArray());
                minimap.ShowSearch(true, false, null);
                var fresh = Capture();
                var decision = replayField.GetValue(minimap);
                Assert.Equal(eligible, decision is not null);
                if (eligible)
                    Assert.Equal(count, Assert.IsType<List<double>>(decision!.GetType().GetProperty("Positions")!.GetValue(decision)).Count);
                Assert.Equal(fresh, Capture());
            }
            minimap.SetSearchOffsets(offsets);
            minimap.ShowSearch(true, false, (0, match.Length - 1));
            var initial = AssertReplayMatchesFreshFrame();

            var replay = replayField.GetValue(minimap);
            Assert.NotNull(replay);
            minimap.ShowSearch(true, false, (offsets[^1], match.Length - 1));
            var activeChanged = Capture();
            Assert.Same(replay, replayField.GetValue(minimap));
            Assert.False(initial.AsSpan().SequenceEqual(activeChanged));
            Assert.Equal(activeChanged, AssertReplayMatchesFreshFrame());

            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            var firstLine = view.GetVisualLine(1);
            Assert.NotNull(firstLine);
            var beforeScroll = replayField.GetValue(minimap);
            var linesChanged = false;
            view.VisualLinesChanged += (_, _) => linesChanged = true;
            scroll.Offset = new Vector(0, view.DefaultLineHeight * 3);
            await Ready();
            Assert.True(linesChanged);
            Assert.True(view.ScrollOffset.Y > 0);
            Assert.Same(firstLine, view.GetVisualLine(1));
            var scrolled = Capture();
            Assert.Same(beforeScroll, replayField.GetValue(minimap));
            Assert.Equal(scrolled, AssertReplayMatchesFreshFrame());

            // A wrapped line outside the viewport uses an estimate until formatted again.
            var visible = replayField.GetValue(minimap);
            scroll.Offset = new Vector(0, view.GetVisualTopByDocumentLine(2) + view.DefaultLineHeight * 2);
            await Ready();
            Assert.Null(view.GetVisualLine(1));
            var hidden = Capture();
            Assert.NotSame(visible, replayField.GetValue(minimap));
            Assert.Equal(hidden, AssertReplayMatchesFreshFrame());

            var estimated = replayField.GetValue(minimap);
            scroll.Offset = default;
            await Ready();
            Assert.NotNull(view.GetVisualLine(1));
            Assert.Equal(activeChanged, Capture());
            Assert.NotSame(estimated, replayField.GetValue(minimap));

            var oldWidth = view.Bounds.Width;
            window.Width = 650;
            window.Height = 510;
            await HeadlessTests.WaitForAsync(() => view.Bounds.Width < oldWidth);
            await Ready();
            AssertReplayMatchesFreshFrame();

            editor.FontSize = 17;
            editor.FontFamily = new FontFamily("Courier New");
            await Ready();
            AssertReplayMatchesFreshFrame();

            window.SetRenderScaling(1.5);
            await Ready();
            Assert.Equal(1.5, window.RenderScaling);
            AssertReplayMatchesFreshFrame();

            var folding = FoldingManager.Install(editor.TextArea);
            try
            {
                folding.CreateFolding(editor.Document.GetLineByNumber(2).Offset,
                    editor.Document.GetLineByNumber(62).EndOffset).IsFolded = true;
                await Ready();
                AssertReplayMatchesFreshFrame();
            }
            finally { FoldingManager.Uninstall(folding); }

            editor.WordWrap = false;
            FocusTheme.Apply(AppTheme.Neon);
            FocusTheme.MatchMarker.Opacity = .38;
            await Ready();
            AssertReplayMatchesFreshFrame();

            editor.Document = new TextDocument(text);
            Assert.Null(replayField.GetValue(minimap));
            await Ready();
            minimap.SetSearchOffsets(offsets);
            minimap.ShowSearch(true, false, (0, match.Length - 1));
            AssertReplayMatchesFreshFrame();
            grid.Children.Remove(minimap);
            Assert.Null(replayField.GetValue(minimap));
            editor.Document.Replace(0, match.Length, new string('x', match.Length));
            grid.Children.Add(minimap);
            await Ready();
            var afterEdit = Capture();
            minimap.ShowSearch(false, false, null);
            Assert.Equal(Capture(), afterEdit);
        }
        finally
        {
            FocusTheme.MatchMarker.Opacity = markerOpacity;
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
        }

        async Task Ready()
        {
            window.UpdateLayout();
            view.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => view.IsMeasureValid && view.VisualLinesValid
                && minimap.Bounds.Height > 0);
        }

        byte[] AssertReplayMatchesFreshFrame()
        {
            Capture();
            var prepared = replayField.GetValue(minimap);
            Assert.NotNull(prepared);
            Assert.NotNull(prepared.GetType().GetProperty("Positions")!.GetValue(prepared));
            var cached = Capture();
            Assert.Same(prepared, replayField.GetValue(minimap));
            replayField.SetValue(minimap, null);
            Assert.Equal(cached, Capture());
            return cached;
        }

        byte[] Capture()
        {
            var scale = window.RenderScaling;
            var size = new PixelSize((int)Math.Ceiling(minimap.Bounds.Width * scale),
                (int)Math.Ceiling(minimap.Bounds.Height * scale));
            var dpi = new Vector(scale * 96, scale * 96);
            using var bitmap = new RenderTargetBitmap(size, dpi);
            using var pixels = new WriteableBitmap(size, dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = pixels.Lock();
            bitmap.Render(minimap);
            bitmap.CopyPixels(frame);
            var buffer = new byte[frame.RowBytes * size.Height];
            Marshal.Copy(frame.Address, buffer, 0, buffer.Length);
            return buffer;
        }
    });

    [Fact]
    public Task MarkerReplayResumesWhenFoldingCountReturnsToItsBudget() => HeadlessTests.RunAsync(async _ =>
    {
        const string row = "abc def\n";
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat(row, 150)) };
        using var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(minimap, 1);
        grid.Children.Add(editor);
        grid.Children.Add(minimap);
        var window = new Window { Content = grid, Width = 600, Height = 400 };
        window.Show();
        var folding = FoldingManager.Install(editor.TextArea);
        try
        {
            for (var i = 0; i < 128; i++) folding.CreateFolding(i * row.Length, i * row.Length + 3);
            minimap.SetSearchOffsets(Enumerable.Range(0, 64).Select(i => i * row.Length + 4).ToArray());
            minimap.ShowSearch(true, false, null);
            var view = editor.TextArea.TextView;
            var field = typeof(DocumentMinimap).GetField("_searchMarkerReplay", BindingFlags.Instance | BindingFlags.NonPublic)!;
            window.UpdateLayout();
            view.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => view.IsMeasureValid && view.VisualLinesValid);
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height));
            Assert.NotNull(Positions());
            var extra = folding.CreateFolding(128 * row.Length, 128 * row.Length + 3);
            Assert.Null(Positions());
            var rejected = field.GetValue(minimap);
            Assert.Null(Positions());
            Assert.Same(rejected, field.GetValue(minimap));
            folding.RemoveFolding(extra);
            Assert.NotNull(Positions());

            var preview = Assert.IsType<WriteableBitmap>(typeof(DocumentMinimap)
                .GetField("_preview", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(minimap));
            // A rewritten preview replaces this pixel even when the resulting image looks identical.
            const int sentinel = unchecked((int)0xffff00ff);
            using (var pixels = preview.Lock()) Marshal.WriteInt32(pixels.Address, sentinel);
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            scroll.Offset = new Vector(0, 100);
            await HeadlessTests.WaitForAsync(() => view.ScrollOffset.Y > 0);
            Assert.NotNull(Positions());
            using (var pixels = preview.Lock()) Assert.Equal(sentinel, Marshal.ReadInt32(pixels.Address));

            object? Positions()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                bitmap.Render(minimap);
                var decision = field.GetValue(minimap);
                Assert.NotNull(decision);
                return decision.GetType().GetProperty("Positions")!.GetValue(decision);
            }
        }
        finally
        {
            FoldingManager.Uninstall(folding);
            window.Close();
        }
    });
}

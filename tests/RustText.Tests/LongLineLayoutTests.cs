using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;
using Xunit.Abstractions;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LongLineLayoutTests
{
    private readonly ITestOutputHelper _output;

    public LongLineLayoutTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(true, 1.25)]
    [InlineData(false, 1.5)]
    public Task StableSelectionReusesOnlyTheUniformLine(bool wrap, double scale) => HeadlessTests.RunAsync(async _ =>
    {
        var editor = Create(new string('a', 20000) + "\nshort", wrap);
        var area = editor.TextArea;
        var window = new Window { Content = editor, Width = 580, Height = 430 };
        window.SetRenderScaling(scale);
        window.Show();
        try
        {
            window.Activate();
            area.Focus();
            editor.CaretOffset = 100;
            var before = Layout();
            EditingCommands.SelectRightByCharacter.Execute(null, area);
            Assert.Same(before, Layout());
            Assert.Equal("a", editor.SelectedText);
            editor.Select(100, 4);
            Assert.Same(before, Layout());
            var request = new TextInputMethodClientRequestedEventArgs
                { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
            area.RaiseEvent(request);
            Assert.NotNull(request.Client);
            Assert.Equal(20000, request.Client.SurroundingText.Length);
            Assert.Equal(4, request.Client.Selection.End - request.Client.Selection.Start);
            ApplicationCommands.Copy.Execute(null, area);
            Assert.Equal("aaaa", await window.Clipboard!.TryGetTextAsync());
            area.ClearSelection();
            Assert.Same(before, Layout());

            var point = area.TextView.TranslatePoint(new Point(40, 8), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point + new Vector(65, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(point + new Vector(65, 0), MouseButton.Left);
            Assert.True(editor.SelectionLength > 0);
            Assert.Same(before, Layout());
            var original = editor.Text;
            area.PerformTextInput("X");
            Assert.NotSame(before, Layout());
            editor.Undo();
            Assert.Equal(original, editor.Text);

            area.ClearSelection();
            area.SelectionForeground = Brushes.Red;
            before = Layout();
            editor.Select(1, 5);
            Assert.NotSame(before, Layout());
            Assert.Contains(Layout().Elements, e => Equals(e.TextRunProperties.ForegroundBrush, Brushes.Red));
        }
        finally { window.Close(); }

        VisualLine Layout()
        {
            window.UpdateLayout();
            area.TextView.EnsureVisualLines();
            return area.TextView.GetVisualLine(1)!;
        }
    });

    [Theory]
    [InlineData("abc مرحبا بالعالم xyz ", true)]
    [InlineData("abc مرحبا بالعالم xyz ", false)]
    [InlineData("abc Пример 👨‍👩‍👧‍👦 ", true)]
    [InlineData("abc\tdefg", true)]
    public Task ComplexLinesKeepNormalFormatting(string sample, bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(string.Concat(Enumerable.Repeat(sample, 1100)), wrap);
        var window = new Window { Content = editor, Width = 640, Height = 430 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            var before = view.VisualLines[0];
            editor.Select(5, 2);
            view.EnsureVisualLines();
            Assert.Equal(sample.Substring(5, 2), editor.SelectedText);
            Assert.NotSame(before, view.VisualLines[0]);
            Assert.Null(Runs(view));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ContinuingSelectionAfterRewrapKeepsTheNewLayout() => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(new string('a', 20000), true);
        var view = editor.TextArea.TextView;
        var window = new Window { Content = editor, Width = 760, Height = 400 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            var initial = view.VisualLines[0];
            var runs = Runs(view);
            Assert.NotNull(runs);
            editor.Select(100, 3);
            editor.CaretOffset = 103;
            window.Width = 430;
            window.UpdateLayout();
            view.EnsureVisualLines();
            var wrapped = view.VisualLines[0];
            Assert.NotSame(initial, wrapped);
            Assert.Same(runs, Runs(view));
            for (var length = 4; length <= 8; length++)
            {
                EditingCommands.SelectRightByCharacter.Execute(null, editor.TextArea);
                view.EnsureVisualLines();
                Assert.Equal(length, editor.SelectionLength);
                Assert.Same(wrapped, view.VisualLines[0]);
            }
            editor.TextArea.SelectionForeground = Brushes.Red;
            view.EnsureVisualLines();
            Assert.Contains(view.VisualLines[0].Elements, e => Equals(e.TextRunProperties.ForegroundBrush, Brushes.Red));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SelectionBuiltBeforeFirstLayoutCanBeExtended(bool wrap) => HeadlessTests.RunAsync(async _ =>
    {
        var text = "[" + string.Join(",", Enumerable.Repeat(
            "{\"name\":\"frame\",\"file\":\"demo.cs\",\"line\":42,\"column\":3}", 20000)) + "]";
        Assert.Equal(1100001, text.Length);
        var editor = Create(text, wrap);
        var area = editor.TextArea;
        editor.CaretOffset = text.Length / 2;
        editor.Select(editor.CaretOffset, 3);
        var window = new Window { Content = editor, Width = 1080, Height = 500 };
        window.Show();
        try
        {
            var view = area.TextView;
            window.UpdateLayout();
            view.EnsureVisualLines();
            var initial = view.VisualLines[0];
            for (var i = 4; i <= 8; i++)
            {
                EditingCommands.SelectRightByCharacter.Execute(null, area);
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.Same(initial, view.VisualLines[0]);
                Assert.Equal(i, editor.SelectionLength);
                Assert.Equal(text.Substring(text.Length / 2, i), editor.SelectedText);
            }
            ApplicationCommands.Copy.Execute(null, area);
            Assert.Equal(editor.SelectedText, await window.Clipboard!.TryGetTextAsync());
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true, 550000)]
    [InlineData(false, 550000)]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    public Task RestoredMainWindowSelectionKeepsItsVisualLine(bool wrap, int start) => HeadlessTests.RunAsync(async profile =>
    {
        var text = "[" + string.Join(",", Enumerable.Repeat(
            "{\"name\":\"frame\",\"file\":\"demo.cs\",\"line\":42,\"column\":3}", 20000)) + "]";
        var path = Path.Combine(profile, "long.json");
        await File.WriteAllTextAsync(path, text);
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = wrap });
        var window = new MainWindow([path]) { Width = 1080, Height = 700 };
        window.Show();
        window.Activate();
        try
        {
            await HeadlessTests.WaitForAsync(() => Restored(window));
            var editor = ActiveEditor(window);
            Assert.Equal(wrap, editor.WordWrap);
            editor.CaretOffset = start;
            for (var i = 0; i < 3; i++)
                EditingCommands.SelectRightByCharacter.Execute(null, editor.TextArea);
            Assert.Equal(3, editor.SelectionLength);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }

        window = new MainWindow { Width = 1080, Height = 700 };
        window.Show();
        window.Activate();
        try
        {
            await HeadlessTests.WaitForAsync(() => Restored(window) && ActiveEditor(window).Text == text);
            var editor = ActiveEditor(window);
            Assert.Equal(wrap, editor.WordWrap);
            await HeadlessTests.WaitForAsync(() => JsonFinished(window) && editor.TextArea.IsLoaded);
            var view = editor.TextArea.TextView;
            Assert.Single(view.Layers.OfType<EditorSelection>());
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Equal(start, editor.SelectionStart);
            Assert.Equal(3, editor.SelectionLength);
            var visual = view.GetVisualLine(1)!;
            var reused = 0;
            var durations = new List<double>();
            for (var length = 4; length <= 8; length++)
            {
                var timer = Stopwatch.StartNew();
                EditingCommands.SelectRightByCharacter.Execute(null, editor.TextArea);
                window.UpdateLayout();
                view.EnsureVisualLines();
                timer.Stop();
                durations.Add(timer.Elapsed.TotalMilliseconds);
                if (ReferenceEquals(visual, view.GetVisualLine(1))) reused++;
                visual = view.GetVisualLine(1)!;
                Assert.Equal(start, editor.SelectionStart);
                Assert.Equal(length, editor.SelectionLength);
                Assert.Equal(text.Substring(start, length), editor.SelectedText);
                Assert.Contains($"Выделено {length} симв.", window.FindControl<TextBlock>("FormatText")!.Text);
            }
            _output.WriteLine($"restore wrap={wrap}: retained={reused}/5, ms={string.Join("; ", durations.Select(v => v.ToString("F3")))}");
            Assert.Equal(5, reused);
            ApplicationCommands.Copy.Execute(null, editor.TextArea);
            Assert.Equal(editor.SelectedText, await window.Clipboard!.TryGetTextAsync());
            editor.SelectedText = "X";
            Assert.True(editor.Undo());
            Assert.Equal(text, editor.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }

        static object ActiveTab(MainWindow window) =>
            typeof(MainWindow).GetProperty("ActiveTab", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        static TextEditor ActiveEditor(MainWindow window) =>
            (TextEditor)ActiveTab(window).GetType().GetProperty("Editor")!.GetValue(ActiveTab(window))!;
        static bool Restored(MainWindow window) =>
            typeof(MainWindow).GetField("_restoreFinished", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window) is true;
        static bool JsonFinished(MainWindow window) =>
            ActiveTab(window).GetType().GetProperty("JsonCancellation")!.GetValue(ActiveTab(window)) is null;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MainWindowZoomKeepsOnlyTheResizedLine(bool wrap) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "zoom.json");
        await File.WriteAllTextAsync(path, "[\"" + new string('a', 20000) + "\"]");
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = wrap, FontSize = 12 });
        var window = new MainWindow([path]) { Width = 1080, Height = 700 };
        window.Show();
        window.Activate();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => e.Document.TextLength == 20004 && e.TextArea.IsLoaded));
            var editor = window.GetVisualDescendants().OfType<DocumentEditor>().Single();
            var area = editor.TextArea;
            var view = area.TextView;
            area.Focus();
            editor.CaretOffset = 100;
            for (var i = 0; i < 3; i++)
                EditingCommands.SelectRightByCharacter.Execute(null, area);
            window.UpdateLayout();
            window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "");
            window.KeyRelease(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "");
            window.UpdateLayout();
            view.EnsureVisualLines();
            var resized = view.GetVisualLine(1)!;
            Assert.Equal(13, editor.FontSize);
            Assert.Equal(editor.FontSize, resized.Elements[0].TextRunProperties.FontRenderingEmSize);
            for (var length = 4; length <= 8; length++)
            {
                EditingCommands.SelectRightByCharacter.Execute(null, area);
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.Same(resized, view.GetVisualLine(1));
                Assert.Equal(length, editor.SelectionLength);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("", false, "e-")]
    [InlineData("Ж", false, "e-")]
    [InlineData("", true, "[\n\"abcde-")]
    [InlineData("", false, "e-", "jetbrains_mono")]
    [InlineData("Ж", false, "e-", "jetbrains_mono")]
    [InlineData("", false, "e-", "monocraft")]
    [InlineData("Ж", false, "e-", "monocraft")]
    [InlineData("", false, null, "default", "Ж")]
    [InlineData("", false, null, "jetbrains_mono", "Ж")]
    [InlineData("", false, null, "monocraft", "Ж")]
    [InlineData("", false, null, "default", "é")]
    [InlineData("", false, null, "jetbrains_mono", "é")]
    [InlineData("", false, null, "monocraft", "é")]
    [InlineData("", false, null, "default", "aaaaі")]
    [InlineData("", false, null, "jetbrains_mono", "aaaaі")]
    [InlineData("", false, null, "monocraft", "aaaaі")]
    [InlineData("", false, null, "monocraft", "é!=")]
    [InlineData("", false, null, "monocraft", "e\u0301")]
    [InlineData("", false, null, "default", "aaaa€")]
    [InlineData("", false, null, "default", "aaaa©")]
    [InlineData("", false, null, "default", "aaaa→")]
    [InlineData("", false, null, "default", "aaaa×")]
    [InlineData("", false, null, "default", "aaaaµ")]
    [InlineData("", false, null, "default", "aaaa中")]
    [InlineData("", false, null, "default", "aaaa🙂")]
    [InlineData("", false, null, "default", "aaaa\u00A0")]
    [InlineData("", false, null, "default", "aaaa\u05D0")]
    [InlineData("", false, null, "default", "aaaa\u0633")]
    [InlineData("\u05D0", false, null, "default", "aaaa€")]
    [InlineData("", false, null, "default", "€")]
    [InlineData("", false, null, "default", "中")]
    [InlineData("", false, null, "jetbrains_mono", "aaaa→")]
    [InlineData("", false, null, "monocraft", "aaaa©")]
    [InlineData("", false, null, "jetbrains_mono", "", "https://example.com/")]
    public Task HighlightedLongSelectionKeepsLineEndRegardlessOfZoomOrder(
        string suffix, bool crossesLine, string? expected, string font = "default", string afterDash = "", string linkPrefix = "") => HeadlessTests.RunAsync(async profile =>
    {
        var repetitions = crossesLine ? 65536 : linkPrefix.Length == 0 ? 5000 : 128;
        var content = linkPrefix + "abcde-" + afterDash + new string('a', repetitions) + suffix;
        var text = (crossesLine ? "[\n\"" : "[\"") + content + "\"]\n";
        var path = Path.Combine(profile, "zoom-selection.json");
        await File.WriteAllTextAsync(path, text);
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = 12, EditorFont = font });
        var window = new MainWindow([path]) { Width = 870, Height = 690 };
        window.Show();
        window.Activate();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => e.Text == text && e.TextArea.IsLoaded));
            var editor = window.GetVisualDescendants().OfType<DocumentEditor>().Single();
            var area = editor.TextArea;
            var view = area.TextView;
            if (linkPrefix.Length != 0) editor.Options.EnableHyperlinks = true;
            if (crossesLine)
                await HeadlessTests.WaitForAsync(() => view.GetService(typeof(FoldingManager)) is FoldingManager manager
                    && manager.AllFoldings.Any());
            area.Focus();
            var lineNumber = crossesLine ? 2 : 1;
            var allocated = TrackSelectionAllocations(view, lineNumber);
            StartSelection();
            window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "");
            window.KeyRelease(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "");
            Assert.Equal(13, editor.FontSize);
            var duringZoom = FinishSelection();
            StartSelection();
            var afterZoom = FinishSelection();
            _output.WriteLine($"First row: {duringZoom.Rows[0]}/{afterZoom.Rows[0]}; selection: "
                + $"{duringZoom.Selected.Length}/{afterZoom.Selected.Length}; SelectionColorizer: {duringZoom.Allocated} bytes");
            Assert.Equal(afterZoom.Selected, duringZoom.Selected);
            if (expected is not null) Assert.Equal(expected, duringZoom.Selected);
            Assert.Equal(afterZoom.Rows, duringZoom.Rows);
            Assert.Equal(afterZoom.RowType, duringZoom.RowType);
            if (linkPrefix.Length == 0) Assert.InRange(duringZoom.Allocated, 0, 4096);
            var selection = area.Selection.SurroundingSegment;
            Assert.Equal(text.Substring(selection.Offset, selection.Length), editor.SelectedText);
            editor.SelectedText = "X";
            Assert.Equal(text[..selection.Offset] + "X" + text[selection.EndOffset..], editor.Text);
            editor.Undo();
            Assert.Equal(text, editor.Text);

            void Layout()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
            }

            void StartSelection()
            {
                area.ClearSelection();
                editor.CaretOffset = crossesLine ? 0 : 6 + linkPrefix.Length;
                view.Redraw();
                Layout();
                for (var i = 0; i < (crossesLine ? 8 : 1); i++)
                {
                    EditingCommands.SelectRightByCharacter.Execute(null, area);
                    Layout();
                }
                Assert.Equal(crossesLine ? "[\n\"abcde" : "e", editor.SelectedText);
            }

            (int[] Rows, Type RowType, string Selected, long Allocated) FinishSelection()
            {
                Layout();
                var line = view.GetVisualLine(lineNumber)!;
                if (linkPrefix.Length != 0)
                {
                    var link = Assert.Single(line.Elements.OfType<VisualLineLinkText>());
                    Assert.Equal(content, link.NavigateUri.OriginalString);
                    Assert.Equal(((ISolidColorBrush)view.LinkTextForegroundBrush).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(link.TextRunProperties.ForegroundBrush).Color);
                }
                var rows = line.TextLines;
                var lengths = rows.Select(row => row.Length).ToArray();
                var rowType = rows[0].GetType();
                var bytes = allocated();
                EditingCommands.SelectToLineEnd.Execute(null, area);
                return (lengths, rowType, editor.SelectedText, bytes);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("")]
    [InlineData("Ж")]
    [InlineData("", "<-------------------------------")]
    public Task HighlightedLongSelectionSplitsLigatureAfterChangingTypeface(string suffix, string ligature = "!=") => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("[\"abcd" + ligature + new string('a', 5000) + suffix + "\"]", true);
        editor.FontFamily = FocusTheme.DefaultEditorFont;
        editor.FontSize = 12;
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var allocated = TrackSelectionAllocations(view, 1);
        var window = new Window { Content = editor, Width = 870, Height = 690 };
        window.Show();
        try
        {
            var original = Layout();
            editor.Select(6, 1);
            Assert.Same(original, Layout());
            editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#Monocraft");
            var changed = Layout();
            Assert.Equal(ligature[..1], editor.SelectedText);
            var face = new Typeface(editor.FontFamily).GlyphTypeface;
            Assert.Equal(face.CharacterToGlyphMap[ligature[0]], Glyph(changed, 6));
            if (ligature == "!=") Assert.Equal(face.CharacterToGlyphMap['='], Glyph(changed, 7));
            Assert.InRange(allocated(), 0, 4096);
            editor.TextArea.ClearSelection();
            Assert.NotEqual(face.CharacterToGlyphMap[ligature[0]], Glyph(Layout(), 6));
        }
        finally { window.Close(); }
        return Task.CompletedTask;

        static ushort Glyph(VisualLine line, int index) => line.TextLines[0].TextRuns.OfType<ShapedTextRun>()
            .SelectMany(run => run.ShapedBuffer).ElementAt(index).GlyphIndex;

        VisualLine Layout()
        {
            window.UpdateLayout();
            view.EnsureVisualLines();
            return view.GetVisualLine(1)!;
        }
    });

    [Theory]
    [InlineData("\t")]
    [InlineData("e\u0301")]
    [InlineData("\u202E")]
    public Task HighlightedLongSelectionUsesNormalColoringNearComplexText(string context) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("[\"abcde-" + context + new string('a', 5000) + "\"]", true);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#Monocraft");
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        editor.Select(6, 1);
        var allocated = TrackSelectionAllocations(view, 1);
        var window = new Window { Content = editor, Width = 870, Height = 400 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            Assert.Equal("e", editor.SelectedText);
            Assert.Contains(view.VisualLines[0].Elements, element => element.RelativeTextOffset == 6 && element.DocumentLength == 1);
            Assert.InRange(allocated(), 0, 4096);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, 1, 6, 1, "e-")]
    [InlineData(true, 2, 0, 8, "[\n\"abcde-")]
    public Task HighlightedLongSelectionKeepsWrapAndLineEndOnRebuild(bool ascii, int lineNumber, int start, int steps, string expected) => HeadlessTests.RunAsync(async profile =>
    {
        var text = ascii ? "[\n\"abcde-" + new string('a', 65536) + "\"]\n" : "[\"abcde-" + new string('a', 5000) + "Ж\"]\n";
        var path = Path.Combine(profile, "wrap.json");
        await File.WriteAllTextAsync(path, text);
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = 12 });
        var window = new MainWindow([path]) { Width = 870, Height = 690 };
        window.Show();
        window.Activate();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => e.Text == text && e.TextArea.IsLoaded));
            var editor = window.GetVisualDescendants().OfType<DocumentEditor>().Single();
            var area = editor.TextArea;
            var view = area.TextView;
            area.Focus();
            var allocated = TrackSelectionAllocations(view, lineNumber);
            var before = Breaks();
            foreach (var rebuild in new[] { "none", "redraw", "theme" })
            {
                area.ClearSelection();
                editor.CaretOffset = start;
                Breaks();
                for (var i = 0; i < steps; i++)
                {
                    EditingCommands.SelectRightByCharacter.Execute(null, area);
                    Breaks();
                }
                var previous = view.GetVisualLine(lineNumber);
                switch (rebuild)
                {
                    case "redraw": view.Redraw(); break;
                    case "theme": FocusTheme.Apply(AppTheme.Neon); break;
                }
                Assert.Equal(before, Breaks());
                if (rebuild != "none")
                {
                    Assert.NotSame(previous, view.GetVisualLine(lineNumber));
                    Assert.InRange(allocated(), 0, 4096);
                }
                EditingCommands.SelectToLineEnd.Execute(null, area);
                Assert.Equal(expected, editor.SelectedText);
            }

            int[] Breaks()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                return view.GetVisualLine(lineNumber)!.TextLines.Select(row => row.Length).ToArray();
            }
        }
        finally
        {
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FirstJetBrainsMonoSelectionReusesLongJsonLayout(bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(SampleFrameJson(), wrap);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#JetBrains Mono");
        editor.FontSize = 12;
        var area = editor.TextArea;
        var view = area.TextView;
        if (wrap)
        {
            var colorizer = new JsonColorizer();
            view.LineTransformers.Add(colorizer);
            colorizer.SetMode(view, true, false);
        }
        var window = new Window { Content = editor, Width = 722, Height = 245 };
        window.Show();
        try
        {
            editor.CaretOffset = 25;
            view.Redraw();
            window.UpdateLayout();
            view.EnsureVisualLines();
            var visual = view.GetVisualLine(1);
            for (var i = 1; i <= 2; i++)
            {
                EditingCommands.SelectRightByCharacter.Execute(null, area);
                view.EnsureVisualLines();
                Assert.Equal(editor.Text.Substring(25, i), editor.SelectedText);
                Assert.Same(visual, view.GetVisualLine(1));
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task HighlightedLongSelectionReusesGlyphProofOnlyForUnchangedRuns() => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("[\"abcde-" + new string('a', 5000) + "Ж\"]", true);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#JetBrains Mono");
        var area = editor.TextArea;
        var view = area.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        view.LineTransformers.Insert(0, new FirstCharacterFont());
        var window = new Window { Content = editor, Width = 750, Height = 400 };
        window.Show();
        try
        {
            var before = Layout();
            var breaks = before.TextLines.Select(row => row.Length).ToArray();
            editor.Select(6, 1);
            Assert.Same(before, Layout());
            view.Redraw();
            Assert.Equal(breaks, Layout().TextLines.Select(row => row.Length));

            editor.Document.Replace(6, 2, "!=");
            editor.Select(6, 1);
            var exclamation = new Typeface(editor.FontFamily).GlyphTypeface.CharacterToGlyphMap['!'];
            Assert.Equal(exclamation, Layout().TextLines[0].TextRuns.OfType<ShapedTextRun>()
                .SelectMany(run => run.ShapedBuffer).ElementAt(6).GlyphIndex);
        }
        finally { window.Close(); }
        return Task.CompletedTask;

        VisualLine Layout()
        {
            window.UpdateLayout();
            view.EnsureVisualLines();
            return view.GetVisualLine(1)!;
        }
    });

    private sealed class FirstCharacterFont : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(AvaloniaEdit.Document.DocumentLine line) =>
            ChangeLinePart(line.Offset, line.Offset + 1, element => element.TextRunProperties.SetTypeface(
                new Typeface(new FontFamily("avares://rusttext/Assets/Fonts#Monocraft"))));
    }

    [Fact]
    public Task ClearingSelectionRestoresWrapAndLineEnd() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "wrap.txt");
        var text = "abcde-" + string.Concat(Enumerable.Repeat("a1234567", 650));
        await File.WriteAllTextAsync(path, text);
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = 13 });
        var window = new MainWindow([path]) { Width = 1080, Height = 700 };
        window.Show();
        window.Activate();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == text));
            var editor = window.GetVisualDescendants().OfType<DocumentEditor>().Single();
            var area = editor.TextArea;
            var view = area.TextView;
            window.UpdateLayout();
            view.EnsureVisualLines();
            var lengths = view.VisualLines[0].TextLines.Select(row => row.Length).ToArray();
            editor.Select(4, 1);
            window.UpdateLayout();
            FocusTheme.Apply(AppTheme.Neon);
            window.UpdateLayout();
            view.EnsureVisualLines();
            area.ClearSelection();
            window.UpdateLayout();
            view.EnsureVisualLines();
            editor.CaretOffset = 1;
            EditingCommands.MoveToLineEnd.Execute(null, area);
            Assert.Equal(lengths[0], editor.CaretOffset);
            Assert.Equal(lengths, view.VisualLines[0].TextLines.Select(row => row.Length));
        }
        finally
        {
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConsoleSelectionDoesNotKeepOldTheme(bool wrap) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "console.txt");
        await File.WriteAllTextAsync(path, new string('X', 5500));
        using var console = new ConsoleTextView(path, 13, wrap);
        var window = new Window { Content = console, Width = 800, Height = 500 };
        window.Show();
        try
        {
            var editor = console.Editor;
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => editor.Document.TextLength == 5500);
            editor.Select(4, 6);
            console.SetAppearance(15, wrap, null);
            window.UpdateLayout();
            view.EnsureVisualLines();
            FocusTheme.Apply(AppTheme.Neon);
            editor.TextArea.ClearSelection();
            view.EnsureVisualLines();
            Assert.All(view.VisualLines[0].Elements, element => Assert.Equal(FocusTheme.Text.Color,
                Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color));
        }
        finally
        {
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
        }
    });

    [Theory]
    [InlineData("zoom")]
    [InlineData("theme")]
    [InlineData("wrap")]
    [InlineData("width")]
    public Task ChangedLayoutWithActiveSelectionCanBeExtended(string change) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(new string('a', 20000), true);
        var area = editor.TextArea;
        var window = new Window { Content = editor, Width = 1080, Height = 500 };
        window.Show();
        try
        {
            editor.CaretOffset = 100;
            for (var i = 0; i < 3; i++)
                EditingCommands.SelectRightByCharacter.Execute(null, area);
            window.UpdateLayout();
            var before = area.TextView.GetVisualLine(1)!;
            switch (change)
            {
                case "zoom": editor.FontSize += 1; break;
                case "theme":
                    area.SelectionForeground = Brushes.Blue;
                    editor.Foreground = Brushes.Blue;
                    break;
                case "wrap": editor.WordWrap = false; break;
                case "width": window.Width = 855; break;
            }
            window.UpdateLayout();
            area.TextView.EnsureVisualLines();
            var rebuilt = area.TextView.GetVisualLine(1)!;
            Assert.NotSame(before, rebuilt);
            for (var length = 4; length <= 8; length++)
            {
                EditingCommands.SelectRightByCharacter.Execute(null, area);
                window.UpdateLayout();
                area.TextView.EnsureVisualLines();
                Assert.Same(rebuilt, area.TextView.GetVisualLine(1));
                Assert.Equal(length, editor.SelectionLength);
                Assert.Equal(new string('a', length), editor.SelectedText);
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("Monocraft", true)]
    [InlineData("Monocraft", false)]
    [InlineData("JetBrains Mono", true)]
    [InlineData("JetBrains Mono", false)]
    public Task SelectionBeforeLayoutDoesNotHideLigatures(string font, bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("x!=y " + new string('a', 5000), wrap);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#" + font);
        editor.FontSize = 13;
        editor.Select(1, 1);
        var window = new Window { Content = editor, Width = 800, Height = 500 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            var before = view.VisualLines[0];
            var width = BackgroundGeometryBuilder.GetRectsFromVisualSegment(view, before, 1, 2).Sum(r => r.Width);
            Assert.Equal(BackgroundGeometryBuilder.GetRectsFromVisualSegment(view, before, 0, 1).Sum(r => r.Width), width, 3);
            Assert.Equal(new Typeface(editor.FontFamily).GlyphTypeface.CharacterToGlyphMap['!'],
                before.TextLines.SelectMany(r => r.TextRuns).OfType<ShapedTextRun>()
                    .SelectMany(r => r.ShapedBuffer).ElementAt(1).GlyphIndex);
            editor.Select(1, 2);
            view.EnsureVisualLines();
            Assert.NotSame(before, view.VisualLines[0]);
            Assert.Equal("!=", editor.SelectedText);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DifferentSelectionForegroundStillRecolorsFirstSelectedLayout(bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(new string('a', 20000), wrap);
        editor.TextArea.SelectionForeground = Brushes.Red;
        editor.Select(100, 3);
        var window = new Window { Content = editor, Width = 700, Height = 400 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            var before = view.VisualLines[0];
            Assert.Contains(before.Elements, e => Equals(e.TextRunProperties.ForegroundBrush, Brushes.Red));
            editor.Select(100, 4);
            view.EnsureVisualLines();
            Assert.NotSame(before, view.VisualLines[0]);
            Assert.Equal("aaaa", editor.SelectedText);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task JetBrainsMonoSelectionAcrossWrapBoundaryKeepsBothCharacters() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = Create("x!=y" + new string('a', 5000), true);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#JetBrains Mono");
        editor.FontSize = 13;
        var window = new Window { Content = editor, Width = 70, Height = 400 };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            var boundary = false;
            for (var width = 60; width <= 150; width += 2)
            {
                window.Width = width;
                window.UpdateLayout();
                view.EnsureVisualLines();
                if (view.VisualLines[0].TextLines[0].Length != 2) continue;
                boundary = true;
                break;
            }
            Assert.True(boundary, "The wrap must fall between ! and =.");
            editor.Select(1, 2);
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Equal("!=", editor.SelectedText);
            Assert.Equal(2, editor.SelectionLength);
            ApplicationCommands.Copy.Execute(null, editor.TextArea);
            Assert.Equal("!=", await window.Clipboard!.TryGetTextAsync());
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("Monocraft", true)]
    [InlineData("Monocraft", false)]
    [InlineData("JetBrains Mono", true)]
    [InlineData("JetBrains Mono", false)]
    public Task SelectionCanSplitAnAsciiLigature(string font, bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("x!=y " + new string('a', 5000), wrap);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#" + font);
        editor.FontSize = 13;
        var view = editor.TextArea.TextView;
        var window = new Window { Content = editor, Width = 800, Height = 500 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            var before = view.VisualLines[0];
            var cell = Width(0, 1);
            var face = new Typeface(editor.FontFamily).GlyphTypeface;
            Assert.Equal(font, face.FamilyName);
            editor.Select(1, 1);
            view.EnsureVisualLines();
            Assert.NotSame(before, view.VisualLines[0]);
            Assert.Equal("!", editor.SelectedText);
            Assert.Equal(cell, Width(1, 2), 3);
            Assert.Equal(face.CharacterToGlyphMap['!'], Glyph(1));
            editor.Select(1, 2);
            Assert.Equal(cell * 2, Width(1, 3), 3);
            editor.Select(2, 1);
            Assert.Equal(cell, Width(2, 3), 3);
            Assert.Equal(face.CharacterToGlyphMap['='], Glyph(2));
        }
        finally { window.Close(); }
        return Task.CompletedTask;

        ushort Glyph(int index) => view.VisualLines[0].TextLines.SelectMany(row => row.TextRuns)
            .OfType<ShapedTextRun>().SelectMany(run => run.ShapedBuffer).ElementAt(index).GlyphIndex;

        double Width(int start, int end)
        {
            view.EnsureVisualLines();
            return BackgroundGeometryBuilder.GetRectsFromVisualSegment(view, view.VisualLines[0], start, end)
                .Sum(rect => rect.Width);
        }
    });

    [Theory]
    [InlineData("Monocraft", true)]
    [InlineData("Monocraft", false)]
    [InlineData("JetBrains Mono", true)]
    [InlineData("JetBrains Mono", false)]
    public Task HighlightedSelectionCanSplitAnAsciiLigature(string font, bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("x!=y " + new string('a', 5000), wrap);
        editor.SyntaxHighlighting = ScriptHighlighting.ForExtension(".ps1");
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#" + font);
        editor.FontSize = 13;
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var window = new Window { Content = editor, Width = 800, Height = 500 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            var breaks = view.VisualLines[0].TextLines.Select(row => row.Length).ToArray();
            var face = new Typeface(editor.FontFamily).GlyphTypeface;
            var cell = Width(0, 1);
            var ligature = Glyph(1);
            if (wrap)
            {
                var before = view.VisualLines[0];
                editor.SelectAll();
                view.EnsureVisualLines();
                Assert.Same(before, view.VisualLines[0]);
                view.Redraw();
                view.EnsureVisualLines();
                Assert.Equal(ligature, Glyph(1));
                Assert.Equal(breaks, view.VisualLines[0].TextLines.Select(row => row.Length));
            }
            editor.Select(1, 1);
            view.EnsureVisualLines();
            Assert.Equal("!", editor.SelectedText);
            Assert.Equal(breaks, view.VisualLines[0].TextLines.Select(row => row.Length));
            Check(cell, face);
            view.Redraw();
            view.EnsureVisualLines();
            Assert.Equal("!", editor.SelectedText);
            Assert.Equal(breaks, view.VisualLines[0].TextLines.Select(row => row.Length));
            Check(cell, face);
            if (wrap)
            {
                window.Width = 640;
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.Equal("!", editor.SelectedText);
                Check(cell, face);
            }
            editor.TextArea.ClearSelection();
            view.EnsureVisualLines();
            Assert.Equal(ligature, Glyph(1));
        }
        finally { window.Close(); }
        return Task.CompletedTask;

        void Check(double cell, GlyphTypeface face)
        {
            Assert.Equal(cell, Width(1, 2), 3);
            Assert.Equal(face.CharacterToGlyphMap['!'], Glyph(1));
        }

        ushort Glyph(int index) => view.VisualLines[0].TextLines.SelectMany(row => row.TextRuns)
            .OfType<ShapedTextRun>().SelectMany(run => run.ShapedBuffer).ElementAt(index).GlyphIndex;

        double Width(int start, int end)
        {
            view.EnsureVisualLines();
            return BackgroundGeometryBuilder.GetRectsFromVisualSegment(view, view.VisualLines[0], start, end)
                .Sum(rect => rect.Width);
        }
    });

    [Theory]
    [InlineData("Monocraft", 4095)]
    [InlineData("Monocraft", 4096)]
    [InlineData("JetBrains Mono", 4097)]
    public Task HighlightedSelectionThroughNewlineStillSplitsLigature(string font, int length) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("!= " + new string('a', length - 3) + "\n", true);
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#" + font);
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var window = new Window { Content = editor, Width = 800, Height = 430 };
        window.Show();
        try
        {
            var face = new Typeface(editor.FontFamily).GlyphTypeface;
            editor.Select(4, 3);
            view.Redraw();
            view.EnsureVisualLines();
            Assert.NotEqual(face.CharacterToGlyphMap['!'], FirstGlyph());
            // Same length as the line, but the first character is outside the selection.
            editor.Select(1, length);
            view.EnsureVisualLines();
            Assert.Equal(face.CharacterToGlyphMap['!'], FirstGlyph());
            view.Redraw();
            view.EnsureVisualLines();
            Assert.Equal(face.CharacterToGlyphMap['!'], FirstGlyph());
            Assert.Equal(editor.Text[1..], editor.SelectedText);

            ushort FirstGlyph() => view.VisualLines[0].TextLines[0].TextRuns.OfType<ShapedTextRun>().First().ShapedBuffer[0].GlyphIndex;
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("Monocraft", true)]
    [InlineData("Monocraft", false)]
    [InlineData("JetBrains Mono", true)]
    [InlineData("JetBrains Mono", false)]
    public Task HighlightedSelectionCanSplitALigatureOffScreen(string font, bool wrap) => HeadlessTests.RunAsync(_ =>
    {
        var prefix = string.Concat(Enumerable.Repeat("ordinary filler\n", 40));
        var editor = Create(prefix + "x!=y " + new string('a', 5000), wrap);
        editor.SyntaxHighlighting = ScriptHighlighting.ForExtension(".ps1");
        editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#" + font);
        editor.FontSize = 13;
        var area = editor.TextArea;
        var view = area.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var window = new Window { Content = editor, Width = 800, Height = 430 };
        window.Show();
        try
        {
            var lineNumber = editor.Document.LineCount;
            editor.CaretOffset = prefix.Length + 1;
            editor.ScrollTo(lineNumber, 2);
            window.UpdateLayout();
            view.EnsureVisualLines();
            var original = Assert.Single(view.VisualLines, line => line.FirstDocumentLine.LineNumber == lineNumber);
            var face = new Typeface(editor.FontFamily).GlyphTypeface;
            Assert.Equal(font, face.FamilyName);
            var cell = Width(original, 0, 1);
            var exclamation = face.CharacterToGlyphMap['!'];
            Assert.NotEqual(exclamation, Glyph(original));

            editor.ScrollToHome();
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Null(view.GetVisualLine(lineNumber));
            Assert.Equal(prefix.Length + 1, editor.CaretOffset);
            EditingCommands.SelectRightByCharacter.Execute(null, area);
            Check();
            view.Redraw();
            Check();

            void Check()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                var line = Assert.Single(view.VisualLines, line => line.FirstDocumentLine.LineNumber == lineNumber);
                Assert.Equal("!", editor.SelectedText);
                Assert.Equal(cell, Width(line, 1, 2), 3);
                Assert.Equal(exclamation, Glyph(line));
            }

            double Width(VisualLine line, int start, int end) =>
                BackgroundGeometryBuilder.GetRectsFromVisualSegment(view, line, start, end).Sum(rect => rect.Width);

            static ushort Glyph(VisualLine line) => line.TextLines[0].TextRuns.OfType<ShapedTextRun>()
                .SelectMany(run => run.ShapedBuffer).ElementAt(1).GlyphIndex;
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task EditsBelowCachedLineReleaseUndoneText() => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(new string('a', 20000) + "\nrest\nlast", true);
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var window = new Window { Content = editor, Width = 700, Height = 430 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            var first = view.VisualLines[0];
            Assert.NotNull(Runs(view));
            editor.Select(1, 1);
            view.EnsureVisualLines();
            Assert.Same(first, view.VisualLines[0]);
            var text = InsertAndUndo(editor);
            view.EnsureVisualLines();
            Assert.Same(first, view.VisualLines[0]);
            GC.Collect();
            Assert.False(text.IsAlive);
        }
        finally { window.Close(); }
        return Task.CompletedTask;

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference InsertAndUndo(TextEditor editor)
        {
            var doc = editor.Document;
            var value = new string('b', 65536);
            doc.Insert(doc.TextLength, value);
            doc.UndoStack.Undo();
            doc.Insert(doc.TextLength, "z");
            doc.UndoStack.ClearAll();
            return new WeakReference(value);
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(500_000)]
    public Task WrappedJsonWithoutSelectionStartingOnLongLineDoesNotProbeGlyphs(int length) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create("[]", true);
        if (length > 1) editor.FontFamily = new FontFamily("avares://rusttext/Assets/Fonts#Monocraft");
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var allocated = TrackSelectionAllocations(view, 2);
        var window = new Window { Content = editor, Width = 700, Height = 430 };
        window.Show();
        try
        {
            editor.Document.Insert(2, "\n" + (length > 1 ? "x!=y " + new string('a', 1_048_576) : SampleFrameJson()));
            if (length > 0) editor.Select(0, length);
            view.EnsureVisualLines();
            Assert.InRange(allocated(), 0, 4096);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("", "")]
    [InlineData("", "\n")]
    [InlineData("[\n", "\n]")]
    public Task WrappedJsonWithFullSelectionDoesNotProbeGlyphs(string prefix, string suffix) => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(prefix + SampleFrameJson() + suffix, true);
        editor.FontFamily = FocusTheme.DefaultEditorFont;
        editor.FontSize = 12;
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var lineNumber = prefix.Length == 0 ? 1 : 2;
        var allocated = TrackSelectionAllocations(view, lineNumber);
        var window = new Window { Content = editor, Width = 870, Height = 430 };
        window.Show();
        try
        {
            editor.SelectAll();
            Assert.Equal(editor.Document.TextLength, editor.SelectionLength);
            view.Redraw();
            var allocations = new List<long>();
            foreach (var width in new[] { 870, 830, 870, 830 })
            {
                var previous = view.GetVisualLine(lineNumber);
                window.Width = width;
                window.UpdateLayout();
                view.EnsureVisualLines();
                var visual = view.GetVisualLine(lineNumber);
                Assert.NotNull(visual);
                Assert.NotSame(previous, visual);
                allocations.Add(allocated());
                if (width == 870)
                {
                    editor.TextArea.ClearSelection();
                    view.EnsureVisualLines();
                    Assert.Same(visual, view.GetVisualLine(lineNumber));
                    editor.SelectAll();
                    editor.Select(prefix.Length + 1, 3);
                    view.EnsureVisualLines();
                    Assert.Same(visual, view.GetVisualLine(lineNumber));
                    editor.SelectAll();
                }
            }
            _output.WriteLine($"SelectionColorizer allocations: {string.Join(", ", allocations)} bytes");
            Assert.All(allocations, bytes => Assert.InRange(bytes, 0, 4096));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task WrappedUnicodeSelectionDoesNotShapeTheWholeLineAgain() => HeadlessTests.RunAsync(_ =>
    {
        var text = SampleFrameJson().Replace("null", "\"😀\"") + "\n";
        var editor = Create(text, true);
        editor.FontFamily = FocusTheme.DefaultEditorFont;
        editor.FontSize = 12;
        var view = editor.TextArea.TextView;
        var colorizer = new JsonColorizer();
        view.LineTransformers.Add(colorizer);
        colorizer.SetMode(view, true, false);
        var allocated = TrackSelectionAllocations(view, 1);
        var window = new Window { Content = editor, Width = 870, Height = 690 };
        window.Show();
        try
        {
            editor.CaretOffset = text.IndexOf("sample frame", StringComparison.Ordinal);
            for (var i = 1; i <= 4; i++)
            {
                EditingCommands.SelectRightByCharacter.Execute(null, editor.TextArea);
                view.EnsureVisualLines();
                Assert.Equal("samp"[..i], editor.SelectedText);
                // The normal formatter can read the entire string once to check for ASCII.
                Assert.InRange(allocated(), 0, text.Length * sizeof(char) + 4096);
            }
            Assert.Equal(text, editor.Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    private static string SampleFrameJson()
    {
        const string record = """{"name":"sample frame","samples":[1,2,3]},""";
        var longLine = "{\"profiles\":[" + string.Concat(Enumerable.Repeat(record, 24966)) + "null]}";
        Assert.Equal(1048591, longLine.Length);
        return longLine;
    }

    private static Func<long> TrackSelectionAllocations(TextView view, int lineNumber)
    {
        var transformers = view.LineTransformers;
        var index = transformers.IndexOf(transformers.Single(transformer => transformer.GetType().Name == "SelectionColorizer"));
        long before = 0, allocated = -1;
        transformers.Insert(index, new OnLine(lineNumber, () => before = GC.GetAllocatedBytesForCurrentThread()));
        transformers.Insert(index + 2, new OnLine(lineNumber, () => allocated = GC.GetAllocatedBytesForCurrentThread() - before));
        return () => allocated;
    }

    private sealed class OnLine(int lineNumber, Action action) : IVisualLineTransformer
    {
        public void Transform(ITextRunConstructionContext context, IList<VisualLineElement> elements)
        {
            if (context.VisualLine.FirstDocumentLine.LineNumber == lineNumber) action();
        }
    }

    [Fact]
    public Task RewrapReusesOnlyTheUnchangedParagraphAndReleasesOnDetach() => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(string.Concat(Enumerable.Repeat("item 1234 ", 2000)), true);
        var view = editor.TextArea.TextView;
        var window = new Window { Content = editor, Width = 760, Height = 400 };
        window.Show();
        try
        {
            var initial = Layout();
            var first = Runs(view);
            Assert.NotNull(first);
            window.Width = 430;
            var wrapped = Layout();
            Assert.True(wrapped.TextLines.Count > initial.TextLines.Count);
            Assert.Same(first, Runs(view));
            var lengths = wrapped.TextLines.Select(row => row.Length).ToArray();
            view.Redraw();
            Assert.Equal(lengths, Layout().TextLines.Select(row => row.Length));
            Assert.NotSame(first, Runs(view));
            var before = Runs(view);
            editor.Document.Replace(2, 1, "X");
            Layout();
            Assert.NotSame(before, Runs(view));
            before = Runs(view);
            editor.FontSize += 2;
            Layout();
            Assert.NotSame(before, Runs(view));
            before = Runs(view);
            editor.Foreground = Brushes.Blue;
            Layout();
            Assert.NotSame(before, Runs(view));
            Assert.NotNull(Runs(view));
        }
        finally { window.Close(); }
        Assert.Null(Runs(view));
        return Task.CompletedTask;

        VisualLine Layout()
        {
            window.UpdateLayout();
            view.EnsureVisualLines();
            return view.VisualLines[0];
        }
    });

    private static object? Runs(TextView view)
    {
        var paragraph = typeof(TextView).GetField("_paragraph", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view);
        return paragraph?.GetType().GetProperty("Runs")!.GetValue(paragraph);
    }

    private static TextEditor Create(string text, bool wrap)
    {
        var editor = new TextEditor { Text = text, WordWrap = wrap, Foreground = FocusTheme.Text };
        EditorSelection.Attach(editor.TextArea);
        editor.TextArea.SelectionForeground = editor.Foreground;
        return editor;
    }
}

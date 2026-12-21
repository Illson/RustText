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
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LongLineLayoutTests
{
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
            var cell = Width(0, 1);
            var face = new Typeface(editor.FontFamily).GlyphTypeface;
            Assert.Equal(font, face.FamilyName);
            editor.Select(1, 1);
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

    [Fact]
    public Task EditsBelowCachedLineReleaseUndoneText() => HeadlessTests.RunAsync(_ =>
    {
        var editor = Create(new string('a', 20000) + "\nrest\nlast", true);
        var view = editor.TextArea.TextView;
        var window = new Window { Content = editor, Width = 700, Height = 430 };
        window.Show();
        try
        {
            view.EnsureVisualLines();
            var first = view.VisualLines[0];
            Assert.NotNull(Runs(view));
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

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using AvaloniaEdit;
using AvaloniaEdit.Folding;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class MultiCaretCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CtrlShiftRightStopsAtEachWordEnd(bool multiple) => HeadlessTests.RunAsync(_ =>
    {
        const string first = "1234\t234234";
        const string second = "слово   два";
        var editor = new TextEditor { Text = first + "  tail\n" + second };
        var area = editor.TextArea;
        using var editing = new MultiCaretEditing(area, _ => true, _ => { });
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            area.Focus();
            editor.CaretOffset = 0;
            if (multiple)
            {
                var start = editor.Document.GetLineByNumber(2).Offset;
                editing.SelectMatches([new(0, 0), new(start, start)]);
                Right(window, RawInputModifiers.Control);
                Assert.Equal(new[] { 5, start + 8 }, area.Selection.Segments.Select(s => s.StartOffset));
                editing.SelectMatches([new(0, 0), new(start, start)]);
            }
            Right(window);
            Assert.Equal(multiple ? "1234\nслово" : "1234", area.Selection.GetText());
            Right(window);
            Assert.Equal(multiple ? first + "\n" + second : first, area.Selection.GetText());
            return Task.CompletedTask;
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CtrlShiftRightKeepsFoldedJsonIntact() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = "{\"key\":[\n  1\n]}" };
        var area = editor.TextArea;
        var folding = FoldingManager.Install(area);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            area.Focus();
            var array = folding.CreateFolding(editor.Text.IndexOf('['), editor.Text.IndexOf(']') + 1);
            array.IsFolded = true;
            editor.CaretOffset = editor.Text.IndexOf(':');
            Right(window);
            Assert.Equal(":", editor.SelectedText);
            Right(window);
            Assert.Equal(":[\n  1\n]", editor.SelectedText);
            Assert.True(array.IsFolded);
            return Task.CompletedTask;
        }
        finally { window.Close(); }
    });

    private static void Right(Window window, RawInputModifiers modifiers = RawInputModifiers.Control | RawInputModifiers.Shift)
    {
        window.KeyPress(Key.Right, modifiers, PhysicalKey.ArrowRight, null);
        window.KeyRelease(Key.Right, modifiers, PhysicalKey.ArrowRight, null);
    }

    [Fact]
    public Task VisibleSelectionsIncludeRangesCrossingTheViewportEdges() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = string.Concat(Enumerable.Repeat("abc\n", 200)) };
        var area = editor.TextArea;
        var view = area.TextView;
        var window = new Window { Width = 640, Height = 400, Content = editor };
        using var editing = new MultiCaretEditing(area, _ => true, _ => { });
        window.Show();
        try
        {
            editing.SelectMatches([new(0, 1), new(10, 250), new(260, 261), new(280, 598), new(610, 611)]);
            editor.ScrollToLine(68);
            view.EnsureVisualLines();
            var visible = MultiCaretEditing.VisibleSelectionSegments(area.Selection, view)
                .Select(segment => (segment.StartOffset, segment.EndOffset));

            Assert.Equal(new[] { (10, 250), (260, 261), (280, 598) }, visible);
            Assert.Equal(5, MultiCaretEditing.Count(area));
            return Task.CompletedTask;
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task BackspaceMergesAdjacentCaretsAndUndoRestoresThePrimaryCaret() => HeadlessTests.RunAsync(_ =>
    {
        const string original = "A🙂BC--D";
        var editor = new TextEditor { Text = original };
        var area = editor.TextArea;
        using var editing = new MultiCaretEditing(area, _ => true, _ => { });
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            area.Focus();
            editor.CaretOffset = 4;
            editing.SelectMatches([new(3, 3), new(4, 4), new(8, 8)]);
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            window.KeyRelease(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Assert.Equal("AC--", editor.Text);
            Assert.Equal(new[] { 1, 4 }, Offsets());
            Assert.Equal(new CaretRange(1, 1), MultiCaretEditing.Primary(area));
            editor.Undo();
            Assert.Equal(original, editor.Text);
            Assert.Equal(new[] { 3, 4, 8 }, Offsets());
            Assert.Equal(new CaretRange(4, 4), MultiCaretEditing.Primary(area));
            editor.Redo();
            Assert.Equal("AC--", editor.Text);
            Assert.Equal(new[] { 1, 4 }, Offsets());
            Assert.Equal(new CaretRange(1, 1), MultiCaretEditing.Primary(area));
            return Task.CompletedTask;
        }
        finally { window.Close(); }

        int[] Offsets() => area.Selection.Segments.Select(segment => segment.StartOffset).ToArray();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OrderedCaretsKeepUnicodeDirectionsAndUndoAcrossWrappedLines(bool reverse) =>
        HeadlessTests.RunAsync(_ =>
        {
            var row = "a\t🙂z" + new string('x', 60) + "\n";
            var original = row + row;
            var editor = new TextEditor { Text = original, WordWrap = true };
            var window = new Window { Width = 180, Height = 400, Content = editor };
            using var editing = new MultiCaretEditing(editor.TextArea, _ => true, _ => { });
            window.Show();
            try
            {
                editor.TextArea.Focus();
                editor.TextArea.TextView.EnsureVisualLines();
                Assert.True(editor.TextArea.TextView.VisualLines[0].TextLines.Count > 1);
                CaretRange[] ranges = [new(2, 2), new(row.Length + 2, row.Length + 2), new(original.Length, original.Length)];
                if (reverse) Array.Reverse(ranges);
                editing.SelectMatches(ranges);
                var before = Segments();
                var primary = MultiCaretEditing.Primary(editor.TextArea);

                window.KeyTextInput("🚀");
                var inserted = row.Insert(2, "🚀") + row.Insert(2, "🚀") + "🚀";
                Assert.Equal(inserted, editor.Text);
                Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));
                var after = Segments();
                var afterPrimary = MultiCaretEditing.Primary(editor.TextArea);
                editor.Undo();
                Assert.Equal(original, editor.Text);
                Assert.Equal(before, Segments());
                Assert.Equal(primary, MultiCaretEditing.Primary(editor.TextArea));
                editor.Redo();
                Assert.Equal(inserted, editor.Text);
                Assert.Equal(after, Segments());
                Assert.Equal(afterPrimary, MultiCaretEditing.Primary(editor.TextArea));

                Press(Key.Left, RawInputModifiers.Shift);
                Assert.All(editor.TextArea.Selection.Segments, segment => Assert.Equal(2, segment.Length));
                var backwardsPrimary = MultiCaretEditing.Primary(editor.TextArea);
                Assert.True(backwardsPrimary.Anchor > backwardsPrimary.Caret);
                var selected = Segments();
                Press(Key.Delete);
                Assert.Equal(original, editor.Text);
                editor.Undo();
                Assert.Equal(inserted, editor.Text);
                Assert.Equal(selected, Segments());
                Assert.Equal(backwardsPrimary, MultiCaretEditing.Primary(editor.TextArea));
                editor.Redo();
                Assert.Equal(original, editor.Text);

                editing.Paste("one\ntwo\nthree");
                Assert.Equal(row.Insert(2, "one") + row.Insert(2, "two") + "three", editor.Text);
                editor.Undo();
                Assert.Equal(original, editor.Text);
                editor.IsReadOnly = true;
                window.KeyTextInput("blocked");
                Press(Key.Back);
                Press(Key.Delete);
                editing.Paste("blocked");
                Assert.Equal(original, editor.Text);
                return Task.CompletedTask;

                (int Start, int End)[] Segments() => editor.TextArea.Selection.Segments
                    .Select(segment => (segment.StartOffset, segment.EndOffset)).ToArray();
                void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
                {
                    var physical = key switch
                    {
                        Key.Left => PhysicalKey.ArrowLeft,
                        Key.Back => PhysicalKey.Backspace,
                        _ => PhysicalKey.Delete
                    };
                    window.KeyPress(key, modifiers, physical, null);
                    window.KeyRelease(key, modifiers, physical, null);
                }
            }
            finally { window.Close(); }
        });
}

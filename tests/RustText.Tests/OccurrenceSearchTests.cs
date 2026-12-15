using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class OccurrenceSearchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindsMatchesAcrossBlocksWithoutMaterializingTheDocument(bool all)
    {
        const string query = "Привет🙂";
        var first = query.Length + SearchSnapshot.BlockSize - 2;
        var text = query + new string('.', first - query.Length) + query + new string('.', 2 * 1024 * 1024) + query;
        var document = new TextDocument(text);
        var primary = new CaretRange(0, query.Length);
        MultiCaretEditing.FindOccurrences(new TextDocument(query + query), primary, [primary], all);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = MultiCaretEditing.FindOccurrences(document, primary, [primary], all);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(all ? 2 : 1, result.Count);
        Assert.Equal(new CaretRange(first, first + query.Length), result[0]);
        if (all) Assert.Equal(new CaretRange(text.Length - query.Length, text.Length), result[1]);
        Assert.True(allocated < 1024 * 1024, $"Allocated {allocated} bytes");
    }

    [Fact]
    public void FindsOverlappingCandidateAfterOccupiedRangeAndWrapsOnce()
    {
        var document = new TextDocument("aa|aa|aaaaa");
        var primary = new CaretRange(3, 5);
        var occupied = new CaretRange(6, 7);
        var next = MultiCaretEditing.FindOccurrences(document, primary, [primary, occupied], all: false);
        Assert.Equal(new CaretRange(7, 9), Assert.Single(next));

        var last = new CaretRange(9, 11);
        var wrap = MultiCaretEditing.FindOccurrences(document, last, [primary, occupied, next[0], last], all: false);
        Assert.Equal(new CaretRange(0, 2), Assert.Single(wrap));
        Assert.Empty(MultiCaretEditing.FindOccurrences(document, last, [wrap[0], primary, occupied, next[0], last], all: false));
    }

    [Fact]
    public void SelectAllStopsAtFirstExcessMatch()
    {
        var document = new TextDocument(new string('x', MultiCaretEditing.MaxCarets + 50));
        var primary = new CaretRange(0, 1);
        var others = MultiCaretEditing.FindOccurrences(document, primary, [primary], all: true);
        Assert.Equal(MultiCaretEditing.MaxCarets, others.Count);
        Assert.Equal(MultiCaretEditing.MaxCarets, others[^1].Start);
    }

    [Fact]
    public void SelectionLargerThanSearchWindowIsMatchedInBothDirections()
    {
        var query = new string('x', 2 * SearchSnapshot.BlockSize + 1) + "y";
        var length = query.Length;
        var document = new TextDocument(query + query + "." + query);
        var primary = new CaretRange(length * 2, length);
        var others = MultiCaretEditing.FindOccurrences(document, primary, [primary], all: true);
        Assert.Equal(new[] { new CaretRange(0, length), new CaretRange(length * 2 + 1, length * 3 + 1) }, others);
    }

    [Fact]
    public Task CommandsKeepTheNewPrimaryAfterWrappingAndSelectingAll() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = "ab AB ab ab" };
        var area = editor.TextArea;
        using var editing = new MultiCaretEditing(area, _ => true, _ => { });
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            area.Focus();
            editor.Select(9, 2);
            Press(Key.D, PhysicalKey.D, RawInputModifiers.Control);
            Assert.Equal(new CaretRange(0, 2), MultiCaretEditing.Primary(area));
            Press(Key.D, PhysicalKey.D, RawInputModifiers.Control);
            Assert.Equal(new CaretRange(6, 8), MultiCaretEditing.Primary(area));
            Press(Key.L, PhysicalKey.L, RawInputModifiers.Control | RawInputModifiers.Shift);
            Assert.Equal(new[] { 0, 6, 9 }, area.Selection.Segments.Select(segment => segment.StartOffset));
            Assert.Equal(new CaretRange(6, 8), MultiCaretEditing.Primary(area));
            return Task.CompletedTask;
        }
        finally { window.Close(); }

        void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers)
        {
            window.KeyPress(key, modifiers, physical, null);
            window.KeyRelease(key, modifiers, physical, null);
        }
    });
}

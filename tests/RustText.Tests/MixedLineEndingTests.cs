using System.Reflection;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;
using static RustText.Demo.LineEndingKind;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class MixedLineEndingTests
{
    [Theory]
    [InlineData(126)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    public void ReorderedCapturesPreserveBreaksAtBlockEdges(int padding)
    {
        var source = "p\n" + new string('.', padding) + "a\nb\n" + new string('\n', 250 - padding);
        var map = Enumerable.Range(0, source.Count(c => c == '\n')).Select(i => (LineEndingKind)(i % 3)).ToArray();
        var matcher = new TextMatcher(new(@"(a\n)(b\n)", true, true, false));
        var result = TextOperations.ReplaceAll(source, matcher, "$2$1", true, default, new MixedLineEndings(map));
        Assert.Equal(1, result.Count);
        (map[1], map[2]) = (map[2], map[1]);
        Assert.Equal(map, result.MixedEndings);
    }

    [Fact]
    public void LargeMapIsCompactAndReusesCapturedBytes()
    {
        var values = Enumerable.Repeat(CrLf, 327_680).ToArray();
        values[^1] = Lf;
        EditorFileFormat.From(TextEncodingKind.Utf8, Mixed, [Lf, Cr]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, Mixed, values);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 2 * 1024 * 1024, $"Allocated {allocated} bytes");

        var bytes = format.CaptureLineEndings();
        Assert.NotNull(bytes);
        Assert.Equal(values.Length, bytes.Length);
        Assert.Equal((byte)CrLf, bytes[0]);
        Assert.Equal((byte)Lf, bytes[^1]);
        Assert.Same(bytes, format.CaptureLineEndings());
        var changedEncoding = EditorFileFormat.From(TextEncodingKind.Utf8Bom, Mixed, format.MixedEndings);
        Assert.Same(bytes, changedEncoding.CaptureLineEndings());
        Assert.Null(EditorFileFormat.From(TextEncodingKind.Utf8, Lf, values).CaptureLineEndings());
    }

    [Fact]
    public void EditsKeepOldCapturesValidAcrossUndoAndRedo()
    {
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, Mixed, [CrLf, Cr, Lf]);
        var document = new TextDocument("a\nb\nc\n");
        var history = DocumentFormatHistory.For(document, format);
        var original = format.CaptureLineEndings();
        document.Insert(2, "x\n");
        var inserted = history.Current.CaptureLineEndings();
        Assert.Equal(new byte[] { (byte)CrLf, (byte)Lf, (byte)Cr, (byte)Lf }, inserted);
        document.Remove(4, 2);
        Assert.Equal(new byte[] { (byte)CrLf, (byte)Lf, (byte)Lf }, history.Current.CaptureLineEndings());
        document.UndoStack.Undo();
        Assert.Same(inserted, history.Current.CaptureLineEndings());
        document.UndoStack.Undo();
        Assert.Same(original, history.Current.CaptureLineEndings());
        Assert.Equal(new byte[] { (byte)CrLf, (byte)Cr, (byte)Lf }, original);
        document.UndoStack.Redo();
        Assert.Same(inserted, history.Current.CaptureLineEndings());
    }

    [Fact]
    public void RemovingDuplicatesInSelectionPreservesSurroundingDelimiters()
    {
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, Mixed, [Cr, Lf, Cr, CrLf, Lf]);
        var (text, endings) = TextOperations.TryRemoveDuplicateLines("a\na\nb\n", format.MixedEndings, 1, false, default);
        Assert.Equal("a\nb\n", text);
        Assert.Equal(new[] { Cr, Lf, CrLf, Lf }, endings);
        Assert.Equal(new[] { Cr, Lf, Cr, CrLf, Lf }, format.MixedEndings);
    }

    [Fact]
    public void RemovingFinalDuplicateWithoutTerminatorDropsPreviousBreak()
    {
        var format = EditorFileFormat.From(TextEncodingKind.Utf8, Mixed, [Cr, Lf, CrLf]);
        var (text, endings) = TextOperations.TryRemoveDuplicateLines("a\na", format.MixedEndings, 1, false, default);
        Assert.Equal("a", text);
        Assert.Equal(new[] { Cr, CrLf }, endings);
    }

    [Fact]
    public Task CheckpointWritesTheCurrentMapEvenWhenTheDraftIsReused() => HeadlessTests.RunAsync(async profile =>
    {
        var source = Path.Combine(profile, "mixed.txt");
        await File.WriteAllTextAsync(source, "a\r\nb\rc\nd");
        var storage = StorageService.OpenDefault();
        var window = new MainWindow([source]);
        window.Show();
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var ready = typeof(MainWindow).GetField("_restoreFinished", flags)!;
            var save = typeof(MainWindow).GetMethod("SaveSessionAsync", flags)!;
            await HeadlessTests.WaitForAsync(() => (bool)ready.GetValue(window)!);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>(), e => e.Text == "a\nb\nc\nd");
            editor.Document.Insert(2, "x\n");
            await Checkpoint();
            editor.CaretOffset = 5;
            await Checkpoint();

            async Task Checkpoint()
            {
                await (Task)save.Invoke(window, null)!;
                var tab = Assert.Single((await storage.LoadSessionAsync())!.Tabs);
                Assert.NotNull(tab.DraftRef);
                Assert.Equal(Mixed, tab.LineEnding);
                Assert.Equal(new byte[] { (byte)CrLf, (byte)Lf, (byte)Cr, (byte)Lf }, tab.LineEndingMap);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });
}

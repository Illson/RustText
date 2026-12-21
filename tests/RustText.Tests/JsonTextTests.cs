using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class JsonTextTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledReaderCannotReleaseAnotherReadersJsonBuffer(bool cancelFolding)
    {
        var json = "[\n" + new string(' ', 70000) + "42\n]";
        var text = JsonBuffer.ReadAsync(new TextDocument(json), default);
        var buffer = await text;
        var folding = new TaskCompletionSource();
        var validation = new TaskCompletionSource();
        var release = JsonBuffer.ReleaseAfterAnalysisAsync(text, folding.Task, validation.Task);
        (cancelFolding ? folding : validation).SetCanceled();
        Assert.False(release.IsCompleted);
        Assert.Equal(json, buffer.Memory.ToString());
        (cancelFolding ? validation : folding).SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release);
        Assert.True(buffer.Memory.IsEmpty);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(65531)]
    public async Task JsonMaterializationKeepsTheCapturedTextAndHonorsCancellation(int size)
    {
        var padding = new string(' ', size);
        var document = new TextDocument("{\r\n" + padding + "\"имя\": \"📦\"\r\n}");
        document.Insert(3, padding);
        var read = JsonBuffer.ReadAsync(document, CancellationToken.None);
        document.Remove(3, padding.Length);
        var canceled = JsonBuffer.ReadAsync(document, new CancellationToken(canceled: true));

        using var buffer = await read;
        var expected = "{\r\n" + padding + padding + "\"имя\": \"📦\"\r\n}";
        Assert.Equal(expected, buffer.Memory.ToString());
        Assert.Null(TextOperations.ValidateJson(buffer.Memory, "doc.json", default));
        Assert.Equal(expected.Length, Assert.Single(JsonFoldRanges.Create(buffer.Memory.Span, default)).EndOffset);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
    }

    [Fact]
    public void JsonDraftDetectionSkipsLeadingCommentsWithoutCopyingTheRemainingDocument()
    {
        var header = string.Concat(Enumerable.Repeat("/* note */\n", 1024));
        var document = new TextDocument(header + "[" + string.Concat(Enumerable.Repeat("0,\n", 43_690)) + "0]");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var applies = JsonColorizer.Applies(null, document);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(applies);
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Theory]
    [InlineData("/*/[]", 5, '/')]
    [InlineData("/***/[]", 4, '/')]
    [InlineData("/***/[]", 5, null)]
    [InlineData("/***/[]", 6, '[')]
    public void JsonCommentScanRespectsTheEndOfTheRange(string text, int end, char? expected) =>
        Assert.Equal(expected, JsonColorizer.NextNonTrivia(new TextDocument(text), 0, allowComments: true, endOffset: end));

    [Theory]
    [InlineData("\uFEFFnull\r\n[1, 2]\r\ntrue", "events.JSONL", null)]
    [InlineData("{}\n\n{}", "events.ndjson", 2)]
    [InlineData("{} {} \n{}", "events.jsonl", 1)]
    [InlineData("{\n  \"items\": []\n}\n", null, null)]
    [InlineData("{}\n{}", "document.json", 2)]
    [InlineData("/* Twitch\r\nKick\r\nYouTube\r\n */\r\n{\"TypePlatform\": 1}", "settings.json", null)]
    [InlineData("// Header\n{\"url\":\"https://example.test/a/*b*/\", \"items\": [/* none */]} // End", "settings.jsonc", null)]
    [InlineData("{\"name\" /* key */: 1}", null, null)]
    [InlineData("{}\n/* footer */", null, null)]
    [InlineData("/* header */", "settings.json", 1)]
    [InlineData("{}\n/* unfinished", "settings.json", 2)]
    [InlineData("{} // comment", "events.jsonl", 1)]
    public void ValidationRespectsRecordBoundaries(string text, string? path, int? errorLine) =>
        Assert.Equal(errorLine, TextOperations.ValidateJson(text, path)?.Line);

    [Fact]
    public void ValidationLocatesErrorsAfterUnicodeComments()
    {
        const string text = "/* Twitch\nKick\nYouTube */\n{ /* имя🚀 */ \"value\": }";
        var problem = Assert.IsType<JsonProblem>(TextOperations.ValidateJson(text, "settings.json"));
        Assert.Equal(text.IndexOf('}'), problem.Offset);
        Assert.Equal(4, problem.Line);
    }

    [Theory]
    [InlineData("[INFO] request-42 failed: { \"detail\": \"bad\" }", "demo.log", false)]
    [InlineData("[404] GET /health", "demo.log", false)]
    [InlineData("{worker} request-42 failed", "demo.log", false)]
    [InlineData("2026-11-19 12:30:00 [INFO] received {\"id\":42}", "demo.log", false)]
    [InlineData("message contains {\"detail\": \"bad\"}", null, false)]
    [InlineData("{ \"detail\": \"bad\" }", "events.log", false)]
    [InlineData("{\"detail\": \"bad\"}", null, true)]
    [InlineData("/* Twitch\nKick\nYouTube */\n// settings\n{\"TypePlatform\": 1}", null, true)]
    [InlineData("/* text { */ notes", null, false)]
    [InlineData("[{\"id\": 42}, null]", null, true)]
    [InlineData("{broken", null, true)]
    [InlineData("[1,]", null, true)]
    [InlineData("[not valid JSON]", null, true)]
    [InlineData("\uFEFF\r\n[restApi_autostart]\r\nenabled=true", "Settings.cfg", false)]
    [InlineData("[1]", "Settings.CFG", false)]
    [InlineData("[CmdletBinding()]\nparam([string]$Path)", "setup-scrobbler.PS1", false)]
    [InlineData("[section]", "settings.ini", false)]
    [InlineData("[project]", "pyproject.toml", false)]
    [InlineData("{ color: blue }", "styles.css", false)]
    [InlineData("/* note */ [1,]", "notes.txt", false)]
    [InlineData("[1, 2]", "sample.unknown", false)]
    [InlineData("{broken", "README", false)]
    [InlineData("not JSON", "events.json", true)]
    [InlineData("not JSON", "events.JSONC", true)]
    [InlineData("not JSON", "events.jsonl", true)]
    [InlineData("not JSON", "events.ndjson", true)]
    public void AutomaticValidationOnlyRecognizesJsonDocumentsAndJsonPaths(string text, string? path, bool expected) =>
        Assert.Equal(expected, TextOperations.LooksLikeJson(text, path));

    [Fact]
    public void LogJsonLinesRequireAValidFirstRecordAndAContainerStartOnTheNextLine()
    {
        const string first = "{\"kind\":\"start\"}";
        const string invalidSecond = "{\"kind\": }";

        var jsonLines = first + "\r\n" + invalidSecond;
        Assert.True(TextOperations.LooksLikeJson(jsonLines, "events.log"));
        Assert.Equal(2, TextOperations.ValidateJson(jsonLines, "events.log")?.Line);

        Assert.False(TextOperations.LooksLikeJson("{not JSON}\r\n" + invalidSecond, "events.log"));
        Assert.False(TextOperations.LooksLikeJson(first + "\r\nnull", "events.log"));
        Assert.False(TextOperations.LooksLikeJson(first + "\r\n[INFO] request-42", "events.log"));
        Assert.False(TextOperations.LooksLikeJson(first + "\r\n{worker} request-42", "events.log"));
    }

    [Theory]
    [InlineData("demo.log", "[INFO] request-42 failed: { \"detail\": \"bad\" }\r\n[404] GET /health")]
    [InlineData("Settings.cfg", "\r\n[restApi_autostart]\r\nenabled=true\r\n")]
    [InlineData("notes.txt", "/* note */\r\nordinary text")]
    [InlineData("setup-scrobbler.ps1", "[CmdletBinding()]\r\nparam([string]$Path)")]
    [InlineData("sample.unknown", "/* note */\r\n[section]")]
    public Task PlainTextFileDoesNotStartJsonValidationOrShowItsBanner(string fileName, string text) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, fileName);
        await File.WriteAllTextAsync(path, text);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished"));
            var open = typeof(MainWindow).GetMethod("OpenPathAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)open.Invoke(window, [path, false, null])!;
            var tab = ((IDictionary)Read<object>(window, "_tabs")).Values.Cast<object>().Single();
            Assert.Null(Value(tab, "JsonCancellation"));
            await Dispatcher.UIThread.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.Background);
            Assert.Null(Value(tab, "JsonCancellation"));
            Assert.Null(Value(tab, "JsonError"));
            Assert.NotNull(Read<Border>(tab, "JsonBanner"));
            Assert.False(Read<Border>(tab, "JsonBanner").IsVisible);
        }
        finally
        {
            if (window.IsVisible)
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        }
    });

    [Fact]
    public Task UnknownExtensionStaysPlainUntilValidationIsRequested() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "notes.unknown");
        await File.WriteAllTextAsync(path, "[section]");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished"));
            var tab = ((IDictionary)Read<object>(window, "_tabs")).Values.Cast<object>().Single();
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.Null(editor.SyntaxHighlighting);
            Assert.False(Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<JsonColorizer>()).Enabled);
            Assert.Null(Value(tab, "JsonCancellation"));
            typeof(MainWindow).GetMethod("EnableJson", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            await HeadlessTests.WaitForAsync(() => Read<Border>(tab, "JsonBanner").IsVisible);
            Assert.Equal(2, Read<JsonProblem>(tab, "JsonError").Column);
            Assert.Equal("[section]", editor.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("test.ps1", "Write-Host 1", 1)]
    [InlineData("test.unknown", "[section]", 2)]
    public Task OpeningRecentFileDoesNotReactivateManualJsonValidation(string fileName, string text, int column) =>
        HeadlessTests.RunAsync(async profile =>
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var path = Path.Combine(profile, fileName);
            await File.WriteAllTextAsync(path, text);
            var window = new MainWindow([path]);
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished")
                    && Read<IReadOnlyList<RecentFileEntry>>(window, "_recent").Count > 0);
                var tab = Read<object>(window, "ActiveTab");
                var recent = Assert.Single(Read<IReadOnlyList<RecentFileEntry>>(window, "_recent"), item => item.Path == path);
                Assert.False(recent.JsonValidationDisabled);
                var enable = typeof(MainWindow).GetMethod("EnableJson", flags)!;
                enable.Invoke(window, null);
                var banner = Read<Border>(tab, "JsonBanner");
                await HeadlessTests.WaitForAsync(() => banner.IsVisible);
                var disable = Assert.Single(banner.GetVisualDescendants().OfType<Button>(),
                    button => Equals(button.Content, Ui.Text("Отключить проверку")));
                disable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(banner.IsVisible);

                await (Task)typeof(MainWindow).GetMethod("OpenRecentAsync", flags)!.Invoke(window, [recent])!;
                Assert.Same(tab, Read<object>(window, "ActiveTab"));
                await HeadlessTests.WaitForAsync(() => Value(tab, "JsonCancellation") is null);
                Assert.False(Read<Border>(tab, "JsonBanner").IsVisible);
                Assert.Null(Value(tab, "JsonError"));

                enable.Invoke(window, null);
                await HeadlessTests.WaitForAsync(() => Read<Border>(tab, "JsonBanner").IsVisible);
                Assert.Equal(column, Read<JsonProblem>(tab, "JsonError").Column);
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        });

    [Fact]
    public Task ManualJsonValidationFollowsTheTabToAnotherWindow() => HeadlessTests.RunAsync(async profile =>
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var other = Path.Combine(profile, "other.txt");
        var path = Path.Combine(profile, "notes.unknown");
        await File.WriteAllTextAsync(other, "keep open");
        await File.WriteAllTextAsync(path, "[section]");
        var first = new MainWindow([other, path]);
        MainWindow? second = null;
        first.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Read<bool>(first, "_restoreFinished"));
            var tab = Read<object>(first, "ActiveTab");
            typeof(MainWindow).GetMethod("EnableJson", flags)!.Invoke(first, null);
            await HeadlessTests.WaitForAsync(() => Read<Border>(tab, "JsonBanner").IsVisible);

            typeof(MainWindow).GetMethod("OpenTabWindow", flags)!.Invoke(first, [tab, null]);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());
            var moved = Read<object>(second, "ActiveTab");
            Assert.Equal(path, Read<string>(moved, "Path"));
            var editor = Read<TextEditor>(moved, "Editor");
            var banner = Read<Border>(moved, "JsonBanner");
            await HeadlessTests.WaitForAsync(() => Value(moved, "JsonCancellation") is null);
            Assert.True(banner.IsVisible);
            Assert.Equal(2, Read<JsonProblem>(moved, "JsonError").Column);

            editor.Document.Replace(1, "section".Length, "123");
            try
            {
                await HeadlessTests.WaitForAsync(() => Value(moved, "JsonCancellation") is null);
                Assert.False(banner.IsVisible);
                Assert.Null(Value(moved, "JsonError"));
            }
            finally { editor.Undo(); }
            await HeadlessTests.WaitForAsync(() => Value(moved, "JsonCancellation") is null);
            Assert.Equal("[section]", editor.Text);
            Assert.True(banner.IsVisible);
            Assert.Equal(2, Read<JsonProblem>(moved, "JsonError").Column);
        }
        finally
        {
            if (second is not null)
            {
                second.Close();
                await HeadlessTests.WaitForAsync(() => !second.IsVisible);
            }
            first.Close();
            await HeadlessTests.WaitForAsync(() => !first.IsVisible);
        }
    });

    [Fact]
    public Task LongAndDenseJsonLinesOpenWithoutTokenColorsAndKeepCommentState() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-line.json");
        var denseValues = string.Concat(Enumerable.Repeat("1,", 300)) + "2";
        var longValue = new string('x', 8192);
        var json = "{\n  \"dense\": [" + denseValues + "],\n  \"long\": \"" + longValue
            + "\", /*\n  \"comment\": 0\n  */ \"name\": \"значение\"\n}";
        await File.WriteAllTextAsync(path, json);
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished"));
            var tab = ((IDictionary)Read<object>(window, "_tabs")).Values.Cast<object>().Single();
            var editor = Read<TextEditor>(tab, "Editor");
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.VisualLinesValid && view.VisualLines.Count > 0);

            IEnumerable<Color> ForegroundColors(int lineNumber) =>
                view.GetOrConstructVisualLine(editor.Document.GetLineByNumber(lineNumber)).Elements
                    .Select(element => Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color);

            Assert.False(editor.IsReadOnly);
            Assert.Equal(json, editor.Text);
            Assert.Equal(FocusTheme.Text.Color, Assert.Single(ForegroundColors(2).Distinct()));
            Assert.Equal(FocusTheme.Text.Color, Assert.Single(ForegroundColors(3).Distinct()));
            Assert.Contains(FocusTheme.Muted.Color, ForegroundColors(4));
            Assert.Contains(FocusTheme.JsonKey.Color, ForegroundColors(5));

            var longLine = editor.Document.GetLineByNumber(3);
            var transformers = view.LineTransformers;
            var index = transformers.IndexOf(transformers.OfType<JsonColorizer>().Single());
            long before = 0, allocated = -1;
            transformers.Insert(index, new OnLineTransform(longLine, () => before = GC.GetAllocatedBytesForCurrentThread()));
            transformers.Insert(index + 2, new OnLineTransform(longLine, () => allocated = GC.GetAllocatedBytesForCurrentThread() - before));
            editor.FontSize++;
            view.GetOrConstructVisualLine(longLine);
            Assert.InRange(allocated, 0, 4 * 1024);

            editor.Document.Remove(longLine.EndOffset - 2, 2); // Remove /* on the skipped line.
            try
            {
                view.EnsureVisualLines();
                Assert.Contains(FocusTheme.JsonKey.Color, ForegroundColors(4));
            }
            finally { editor.Undo(); }
            view.EnsureVisualLines();
            Assert.Contains(FocusTheme.Muted.Color, ForegroundColors(4));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    private sealed class OnLineTransform(DocumentLine line, Action action) : IVisualLineTransformer
    {
        public void Transform(ITextRunConstructionContext context, IList<VisualLineElement> elements)
        {
            if (context.VisualLine.FirstDocumentLine == line) action();
        }
    }

    [Fact]
    public Task JsonEditorFoldsNestedContainersWithoutChangingDocumentAndCleansUpOnClose() =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string json = "/* Twitch\nKick\nYouTube */\n{\n  // fake } ]\n  \"items\": [\n    {\n      \"name\": \"first\"\n    }\n  ]\n}\n";
            var path = Path.Combine(profile, "nested.json");
            await File.WriteAllTextAsync(path, json);
            var window = new MainWindow([]);
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished"));
                var open = typeof(MainWindow).GetMethod("OpenPathAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)open.Invoke(window, [path, false, null])!;

                var tab = ((IDictionary)Read<object>(window, "_tabs")).Values.Cast<object>().Single();
                var editor = Read<TextEditor>(tab, "Editor");
                var textView = editor.TextArea.TextView;
                FoldingManager? foldingService = null;
                await HeadlessTests.WaitForAsync(() =>
                {
                    foldingService = textView.GetService(typeof(FoldingManager)) as FoldingManager;
                    return foldingService?.AllFoldings.Count() == 3;
                });
                await HeadlessTests.WaitForAsync(() => textView.VisualLinesValid
                    && textView.VisualLines.Count > 0);

                var foldingMargin = Assert.Single(editor.TextArea.LeftMargins.OfType<FoldingMargin>());
                var foldings = foldingService!.AllFoldings.ToArray();
                Assert.All(foldings, folding => Assert.False(folding.IsFolded));
                await HeadlessTests.WaitForAsync(() => Value(tab, "JsonCancellation") is null);
                Assert.Null(Value(tab, "JsonError"));
                Assert.False(Read<Border>(tab, "JsonBanner").IsVisible);
                var originalLineCount = textView.VisualLines.Count;
                await ClickTopMarkerAsync();
                await HeadlessTests.WaitForAsync(() => textView.VisualLinesValid
                    && textView.VisualLines.Count < originalLineCount);
                Assert.Contains(foldingService.AllFoldings, folding => folding.IsFolded);
                Assert.Equal(json, editor.Text);

                await ClickTopMarkerAsync();
                await HeadlessTests.WaitForAsync(() => textView.VisualLinesValid
                    && textView.VisualLines.Count == originalLineCount);
                Assert.All(foldingService.AllFoldings, folding => Assert.False(folding.IsFolded));
                Assert.Equal(json, editor.Text);

                const string firstValue = "\"first\"";
                editor.Document.Replace(json.IndexOf(firstValue, StringComparison.Ordinal), firstValue.Length, "[\n        null\n      ]");
                try
                {
                    await HeadlessTests.WaitForAsync(() => foldingService.AllFoldings.Count() == 4);
                }
                finally
                {
                    editor.Document.UndoStack.Undo();
                }
                await HeadlessTests.WaitForAsync(() => foldingService.AllFoldings.Count() == 3);
                Assert.Equal(json, editor.Text);

                await (Task)typeof(MainWindow).GetMethod("CloseTabAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [tab])!;
                Assert.Null(textView.GetService(typeof(FoldingManager)));
                Assert.Empty(editor.TextArea.LeftMargins.OfType<FoldingMargin>());

                async Task ClickTopMarkerAsync()
                {
                    await HeadlessTests.WaitForAsync(() => FoldingMarkers(foldingMargin)
                        .Any(control => control.Bounds.Width > 0 && control.Bounds.Height > 0));
                    var marker = FoldingMarkers(foldingMargin).MinBy(control => control.Bounds.Y)!;
                    var point = marker.TranslatePoint(new Point(marker.Bounds.Width / 2, marker.Bounds.Height / 2), window);
                    Assert.NotNull(point);
                    window.MouseDown(point.Value, MouseButton.Left, RawInputModifiers.None);
                    window.MouseUp(point.Value, MouseButton.Left, RawInputModifiers.None);
                }
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                    await HeadlessTests.WaitForAsync(() => !window.IsVisible);
                }
            }
        });

    [Fact]
    public Task JsonEditorPairsTypedBracketsWithoutChangingPastedText() => HeadlessTests.RunAsync(async profile =>
    {
        const string json = "{\n  /* note\n     still a comment */\n  // line note\n  \"value\": \"two words\"\n}\n";
        var path = Path.Combine(profile, "pairs.jsonc");
        await File.WriteAllTextAsync(path, json);
        var window = new MainWindow([]);
        TextEditor? editor = null;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished"));
            var open = typeof(MainWindow).GetMethod("OpenPathAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)open.Invoke(window, [path, false, null])!;
            var tab = ((IDictionary)Read<object>(window, "_tabs")).Values.Cast<object>().Single();
            editor = Read<TextEditor>(tab, "Editor");
            editor.TextArea.Focus();

            var offset = json.IndexOf("\"two words\"", StringComparison.Ordinal);
            editor.CaretOffset = offset - 1;
            window.KeyTextInput("{");
            Assert.Equal(json.Insert(offset - 1, "{}"), editor.Text);
            Assert.Equal(offset, editor.CaretOffset);
            window.KeyTextInput("[");
            Assert.Equal(json.Insert(offset - 1, "{[]}"), editor.Text);
            window.KeyTextInput("]");
            window.KeyTextInput("}");
            Assert.Equal(json.Insert(offset - 1, "{[]}"), editor.Text);
            Assert.Equal(offset + 3, editor.CaretOffset);
            editor.Document.UndoStack.Undo();
            Assert.Equal(json.Insert(offset - 1, "{}"), editor.Text);
            editor.Document.UndoStack.Undo();
            Assert.Equal(json, editor.Text);

            editor.CaretOffset = offset - 1;
            window.KeyTextInput("[");
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Assert.Equal(json, editor.Text);

            foreach (var content in new[] { "still a comment", "line note", "two words" })
            {
                editor.CaretOffset = json.IndexOf(content, StringComparison.Ordinal) + content.IndexOf(' ');
                var inside = editor.CaretOffset;
                window.KeyTextInput("{");
                Assert.Equal(json.Insert(inside, "{"), editor.Text);
                editor.Document.UndoStack.Undo();
            }

            editor.CaretOffset = offset - 1;
            EditorClipboard.PasteText(editor, "[");
            Assert.Equal(json.Insert(offset - 1, "["), editor.Text);
            editor.Document.UndoStack.Undo();

            var existing = json.LastIndexOf('}');
            editor.CaretOffset = existing;
            window.KeyTextInput("}");
            Assert.Equal(json.Insert(existing, "}"), editor.Text);
            editor.Document.UndoStack.Undo();

            var multiCaret = Read<MultiCaretEditing>(tab, "MultiCaret");
            multiCaret.SelectMatches([new(1, 1), new(offset - 1, offset - 1)]);
            window.KeyTextInput("{");
            Assert.Equal(json.Insert(offset - 1, "{").Insert(1, "{"), editor.Text);
            Assert.Equal(2, MultiCaretEditing.Count(editor.TextArea));
            editor.Undo();
            Assert.Equal(json, editor.Text);
            Assert.Equal(new[] { 1, offset - 1 }, editor.TextArea.Selection.Segments.Select(segment => segment.StartOffset));

            const string header = "/* Twitch\nKick\nYouTube */\n";
            typeof(MainWindow).GetMethod("NewTab", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [header]);
            var draft = Read<TextEditor>(Read<object>(window, "ActiveTab"), "Editor");
            draft.TextArea.Focus();
            draft.CaretOffset = header.Length;
            window.KeyTextInput("[");
            Assert.Equal(header + "[]", draft.Text);
            Assert.Equal(header.Length + 1, draft.CaretOffset);
            draft.Document.UndoStack.Undo();
        }
        finally
        {
            if (window.IsVisible)
            {
                if (editor is not null)
                {
                    var undo = editor.Document.UndoStack;
                    while (undo.CanUndo && !undo.IsOriginalFile) undo.Undo();
                }
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        }
    });

    [Fact]
    public Task JsonDiagnosticMarkerTracksInvalidTokenAndClearsAfterCorrection() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var invalidJson = "{\n  \"имя\": [\n    1,\n" + new string(' ', 70000) + "]\n}\n";
            const string intermediateJson = "{\n  \"устаревшее\": {\n  }\n}\n";
            var invalidOffset = invalidJson.IndexOf(']');
            var path = Path.Combine(profile, "invalid.json");
            await File.WriteAllTextAsync(path, "{}\n");
            var window = new MainWindow([]);
            TextEditor? editor = null;
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => Read<bool>(window, "_restoreFinished"));
                var open = typeof(MainWindow).GetMethod("OpenPathAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)open.Invoke(window, [path, false, null])!;

                var tab = ((IDictionary)Read<object>(window, "_tabs")).Values.Cast<object>().Single();
                editor = Read<TextEditor>(tab, "Editor");
                editor.Document.Replace(0, editor.Document.TextLength, intermediateJson);
                editor.Document.Replace(0, editor.Document.TextLength, invalidJson);
                await HeadlessTests.WaitForAsync(() => Value(tab, "JsonError") is not null);

                var marker = Assert.Single(editor.TextArea.TextView.BackgroundRenderers
                    .OfType<JsonErrorMarker>());
                Assert.Equal(invalidOffset, marker.Offset);

                var view = editor.TextArea.TextView;
                await HeadlessTests.WaitForAsync(() => view.GetService(typeof(FoldingManager)) is FoldingManager manager
                    && manager.AllFoldings.Count() == 2);
                var foldings = Assert.IsAssignableFrom<FoldingManager>(view.GetService(typeof(FoldingManager)))
                    .AllFoldings.ToArray();
                var folding = Assert.Single(foldings, section => section.StartOffset == invalidJson.IndexOf('['));
                folding.IsFolded = true;
                var jump = Assert.Single(Read<Border>(tab, "JsonBanner").GetVisualDescendants().OfType<Button>(),
                    button => Equals(button.Content, "Перейти к ошибке"));
                jump.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.All(foldings, section => Assert.False(section.IsFolded));
                Assert.Equal(invalidOffset, editor.CaretOffset);

                editor.Document.Insert(invalidOffset, "null");
                await HeadlessTests.WaitForAsync(() => Value(tab, "JsonError") is null
                    && marker.Offset is null
                    && Value(tab, "JsonCancellation") is null);

            }
            finally
            {
                if (window.IsVisible)
                {
                    if (editor is not null && !editor.Document.UndoStack.IsOriginalFile)
                    {
                        editor.Document.UndoStack.Undo();
                    }

                    window.Close();
                    await HeadlessTests.WaitForAsync(() => !window.IsVisible);
                }
            }
        });

    private static T Read<T>(object target, string name)
    {
        return (T)(Value(target, name) ?? throw new MissingMemberException(target.GetType().Name, name));
    }

    private static object? Value(object target, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return target.GetType().GetField(name, flags)?.GetValue(target)
            ?? target.GetType().GetProperty(name, flags)?.GetValue(target);
    }

    private static IEnumerable<Control> FoldingMarkers(Control foldingMargin) =>
        foldingMargin.GetVisualDescendants().OfType<Control>()
            .Where(control => control.GetType().Name == "FoldingMarginMarker");

    [Fact]
    public void JsonLinesFormattingKeepsDelimitersAndFormatsASelectedRecord()
    {
        const string text = "{ \"values\": [1, 2] }\r\n  null";
        Assert.Equal("{\"values\":[1,2]}\r\nnull", TextOperations.FormatJson(text, "events.jsonl"));
        Assert.Equal("{\"values\":[1,2]}", TextOperations.FormatJson("{ \"values\": [1, 2] }", "events.log", text));
    }

    [Fact]
    public void FormattingKeepsCommentsAndStrings()
    {
        const string text = "/* Twitch\nKick\nYouTube */\n{\"url\"/* имя */:\"https://example.test/*path*/\",// values\n\"items\":[1,2]} // end";
        var formatted = TextOperations.FormatJson(text, "settings.jsonc");
        Assert.Contains("/* Twitch\nKick\nYouTube */", formatted);
        Assert.Contains("  \"url\" /* имя */: \"https://example.test/*path*/\", // values", formatted);
        Assert.Contains("  \"items\": [" + Environment.NewLine + "    1," + Environment.NewLine + "    2", formatted);
        Assert.EndsWith("} // end", formatted);
        Assert.Null(TextOperations.ValidateJson(formatted, "settings.jsonc"));
        Assert.Equal(formatted, TextOperations.FormatJson(formatted, "settings.jsonc"));
    }
}

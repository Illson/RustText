using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LogModeSwitchTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, "The connected process has exited.")]
    [InlineData(true, "Console connection failed. Could not read console output.")]
    public Task DisconnectedConsoleKeepsCurrentLanguageAcrossViewChanges(bool failed, string expected) =>
        HeadlessTests.RunAsync(async _ =>
        {
            Ui.Initialize("ru");
            using var capture = new ConsoleCapture("Synthetic console");
            await using (var writer = new FileStream(capture.Path, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete))
                await writer.WriteAsync("capture\n"u8.ToArray());
            var window = new MainWindow { Width = 900, Height = 700 };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                var tab = typeof(MainWindow).GetMethod("AddConsoleTab", Private)!.Invoke(window, [capture])!;
                var item = Assert.IsType<TabItem>(Property(tab, "Item"));
                var log = Assert.IsType<LogView>(item.Content);
                await log.InitialPageLoad;
                var error = failed ? Assert.Throws<IOException>(() =>
                    ConsoleCapture.ParseFrameCount("Не удалось прочитать вывод консоли.")) : null;
                typeof(MainWindow).GetMethod("ReportConsoleDisconnected", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, [tab, error]);
                var original = Assert.IsType<string>(Property(tab, "ConsoleDisconnectStatus"));
                void ChangeLanguage(string language) =>
                    typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, [language]);

                ChangeLanguage("en");
                await HeadlessTests.WaitForAsync(() => !log.AutoRefresh);
                Assert.Equal(expected, log.StatusText);
                await InvokeTask(window, "ToggleLogModeAsync", tab);
                var view = Assert.IsType<ConsoleTextView>(item.Content);
                var status = Assert.IsType<TextBlock>(Field(view, "_status"));
                Assert.Equal(expected, status.Text);
                ChangeLanguage("ru");
                Assert.Equal(original, status.Text);
                ChangeLanguage("en");
                await InvokeTask(window, "ToggleLogModeAsync", tab);
                log = Assert.IsType<LogView>(item.Content);
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => !log.AutoRefresh);
                Assert.Equal(expected, log.StatusText);
            }
            finally
            {
                Ui.Initialize("ru");
                await CloseMainWindowAsync(window);
            }
        });

    [Fact]
    public void ConsoleWorkerTranslatesOnlyKnownErrorHeaders()
    {
        string[] keys =
        [
            "Не удалось подключиться к консоли процесса.",
            "Не удалось настроить обработку Ctrl+C.",
            "Не удалось открыть буфер консоли.",
            "Не удалось прочитать буфер консоли.",
            "Не удалось прочитать вывод консоли."
        ];
        var english = Ui.Load("en");
        try
        {
            Ui.Initialize("en");
            Assert.Equal(42, ConsoleCapture.ParseFrameCount("42"));
            foreach (var key in keys)
            {
                var error = Assert.Throws<IOException>(() => ConsoleCapture.ParseFrameCount(key));
                Assert.Equal(english[key], error.Message);
                Assert.True(Ui.IsLabel(error.Message));
            }
            foreach (var raw in new[] { "System error 123", "Настройки…" })
            {
                var error = Assert.Throws<IOException>(() => ConsoleCapture.ParseFrameCount(raw));
                Assert.Equal(raw, error.Message);
                Assert.False(Ui.IsLabel(error.Message));
            }
        }
        finally { Ui.Initialize("ru"); }
    }

    [Fact]
    public Task ConsoleTabCanToggleLogModeFromItsMenuWithoutStoppingCapture() => HeadlessTests.RunAsync(async _ =>
    {
        using var capture = new ConsoleCapture("Synthetic console");
        await using var writer = new StreamWriter(new FileStream(capture.Path, FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteLineAsync("[INFO] first frame");
        var window = new MainWindow { Width = 900, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var tab = typeof(MainWindow).GetMethod("AddConsoleTab", Private)!.Invoke(window, [capture])!;
            var item = Assert.IsType<TabItem>(Property(tab, "Item"));
            var log = Assert.IsType<LogView>(item.Content);
            await log.InitialPageLoad;

            var menu = item.ContextMenu!;
            MenuItem ModeToggle(bool expected)
            {
                item.RaiseEvent(new ContextRequestedEventArgs());
                var toggle = Assert.Single(menu.Items.OfType<MenuItem>(), entry => Equals(entry.Header, "Режим лога")
                    || entry.Header is TextBlock { Text: "Режим лога" });
                Assert.True(toggle.IsVisible);
                Assert.True(toggle.IsEnabled);
                Assert.Equal(expected, toggle.IsChecked);
                return toggle;
            }

            ModeToggle(true).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            var plain = Assert.IsType<ConsoleTextView>(item.Content);
            Assert.True(plain.Editor.IsReadOnly);
            Assert.True((bool)Property(tab, "IsTransient")!);
            Assert.False(capture.IsDisposed);
            await HeadlessTests.WaitForAsync(() => plain.Editor.Text.Contains("first frame", StringComparison.Ordinal));
            await writer.WriteLineAsync("[WARN] новый вывод");
            await HeadlessTests.WaitForAsync(() => plain.Editor.Text.Contains("новый вывод", StringComparison.Ordinal));
            Assert.Same(plain, item.Content);
            typeof(MainWindow).GetMethod("OpenSearchPanel", Private)!.Invoke(window, [false]);
            ((TextBox)Field(window, "_searchInput")).Text = "новый вывод";
            var results = (ListBox)Field(window, "_searchResults");
            foreach (var allTabs in new[] { false, true })
            {
                ((ToggleButton)Field(window, "_allTabs")).IsChecked = allTabs;
                await InvokeTask(window, "FindAsync");
                Assert.Single(results.Items);
                results.SelectedIndex = 0;
                Assert.Equal("новый вывод", plain.Editor.SelectedText);
            }
            typeof(MainWindow).GetMethod("CloseSearchPanel", Private)!.Invoke(window, null);

            ModeToggle(false).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            var restored = Assert.IsType<LogView>(item.Content);
            Assert.NotSame(log, restored);
            await restored.InitialPageLoad;
            var text = Assert.IsType<TextBox>(Field(restored, "_logText"));
            Assert.Contains("новый вывод", text.Text);
            Assert.False(capture.IsDisposed);
            ModeToggle(true).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            plain = Assert.IsType<ConsoleTextView>(item.Content);
            await writer.WriteLineAsync(new string('x', ConsoleTextView.TextLimit) + "latest");
            await HeadlessTests.WaitForAsync(() => plain.Editor.Text.Contains("latest"));
            ((TextBox)Field(window, "_searchInput")).Text = "first frame";
            await InvokeTask(window, "FindAsync");
            Assert.Empty(results.Items);
            Assert.Contains("неполные", ((TextBlock)Field(window, "_searchStatus")).Text);
            await InvokeTask(window, "CloseTabAsync", tab);
            Assert.True(capture.IsDisposed);
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsoleAppendInvalidatesContextDependentHits(bool regex) => HeadlessTests.RunAsync(async _ =>
    {
        using var capture = new ConsoleCapture("Synthetic console");
        await using var writer = new StreamWriter(new FileStream(capture.Path, FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteAsync("first hit");
        var window = new MainWindow { Width = 900, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var tab = typeof(MainWindow).GetMethod("AddConsoleTab", Private)!.Invoke(window, [capture])!;
            await Assert.IsType<LogView>(Property(tab, "Log")).InitialPageLoad;
            await InvokeTask(window, "ToggleLogModeAsync", tab);
            var view = Assert.IsType<ConsoleTextView>(Property(tab, "ConsoleText"));
            await HeadlessTests.WaitForAsync(() => view.Editor.Text == "first hit");
            typeof(MainWindow).GetMethod("OpenSearchPanel", Private)!.Invoke(window, [false]);
            ((ToggleButton)Field(window, regex ? "_regexOption" : "_wordOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = regex ? "hit$" : "hit";
            await InvokeTask(window, "FindAsync");
            ((ListBox)Field(window, "_searchResults")).SelectedIndex = 0;
            Assert.NotNull(view.Highlights.Current);
            await writer.WriteAsync("s");
            await HeadlessTests.WaitForAsync(() => view.Editor.Text == "first hits");
            await InvokeTask(window, "NavigateSearchAsync", false);
            Assert.Null(Field(window, "_searchFocus"));
            Assert.Null(view.Highlights.Current);
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Theory]
    [InlineData(@"\Afoo", 1, 0, 3)]
    [InlineData(@"foo\nbar", 0, 4, 7)]
    public Task ConsoleAppendKeepsDocumentContextForRegexHighlights(string pattern, int initialCount, int offset, int length) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "console.log");
            await File.WriteAllTextAsync(path, "foo\nfoo\n");
            using var console = new ConsoleTextView(path, 12, false);
            var window = new Window { Content = console, Width = 600, Height = 240 };
            window.Show();
            try
            {
                var editor = console.Editor;
                await HeadlessTests.WaitForAsync(() => editor.Text == "foo\nfoo\n");
                var options = new SearchOptions(pattern, true, true, false);
                var regex = TextOperations.BuildRegex(options);
                var snapshot = new SearchSnapshot(editor.Document.CreateSnapshot());
                var result = snapshot.Find(options, regex, 100, default, 0, 0, null);
                console.Highlights.SetResults(regex, result, snapshot.Text);
                Assert.Equal(initialCount, result.Count);

                await File.AppendAllTextAsync(path, "bar\n");
                await HeadlessTests.WaitForAsync(() => editor.Text == "foo\nfoo\nbar\n");
                using var bitmap = new RenderTargetBitmap(new PixelSize(600, 240));
                await HeadlessTests.WaitForAsync(() =>
                {
                    window.UpdateLayout();
                    var view = editor.TextArea.TextView;
                    view.EnsureVisualLines();
                    using var context = bitmap.CreateDrawingContext();
                    console.Highlights.Draw(view, context);
                    return console.Highlights.Ranges.Count > 0;
                });
                Assert.Equal(new TextMatch(offset, length), Assert.Single(console.Highlights.Ranges));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConsoleOutputReleasesTheSearchSnapshotWhileThePanelStaysOpen(bool skipEarlierOutput) => HeadlessTests.RunAsync(async _ =>
    {
        using var capture = new ConsoleCapture("Synthetic console");
        await using var writer = new StreamWriter(new FileStream(capture.Path, FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteLineAsync("first hit");
        var window = new MainWindow { Width = 900, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var tab = typeof(MainWindow).GetMethod("AddConsoleTab", Private)!.Invoke(window, [capture])!;
            await Assert.IsType<LogView>(Property(tab, "Log")).InitialPageLoad;
            await InvokeTask(window, "ToggleLogModeAsync", tab);
            var view = Assert.IsType<ConsoleTextView>(Property(tab, "ConsoleText"));
            await HeadlessTests.WaitForAsync(() => view.Editor.Text.Contains("first hit"));
            typeof(MainWindow).GetMethod("OpenSearchPanel", Private)!.Invoke(window, [false]);
            ((TextBox)Field(window, "_searchInput")).Text = "hit";
            await InvokeTask(window, "FindAsync");
            ((ListBox)Field(window, "_searchResults")).SelectedIndex = 0;
            Assert.Equal("hit", view.Editor.SelectedText);
            Assert.Same(view.Editor.Document.Version, Assert.IsType<SearchSnapshot>(Field(window, "_searchSnapshot")).Version);

            await writer.WriteLineAsync("second hit");
            await HeadlessTests.WaitForAsync(() => view.Editor.Text.Contains("second hit"));
            Assert.Null(Field(window, "_searchSnapshot"));
            Assert.NotNull(view.Highlights.Current);
            await InvokeTask(window, "NavigateSearchAsync", false);
            Assert.Equal(view.Editor.Text.LastIndexOf("hit", StringComparison.Ordinal), view.Editor.SelectionStart);
            Assert.Same(view.Editor.Document.Version, Assert.IsType<SearchSnapshot>(Field(window, "_searchSnapshot")).Version);
            Assert.NotNull(view.Highlights.Current);

            var line = new string('x', 99) + "\n";
            var burst = string.Concat(Enumerable.Repeat(line, ConsoleTextView.TextLimit / line.Length));
            // A whole-window replacement and an append followed by trimming must both forget the hit.
            await writer.WriteAsync((skipEarlierOutput ? burst : burst[..^4]) + "end\n");
            await HeadlessTests.WaitForAsync(() => view.Editor.Text.EndsWith("end\n", StringComparison.Ordinal));
            Assert.True(view.HasEarlierOutput);
            Assert.DoesNotContain("hit", view.Editor.Text);
            Assert.Null(Field(window, "_searchSnapshot"));
            Assert.Null(Field(window, "_searchFocus"));
            Assert.Null(view.Highlights.Current);
            ((ToggleButton)Field(window, "_onlyCurrent")).IsChecked = true;
            Assert.Null(view.Highlights.Current);
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Fact]
    public Task LiveBurstShowsTheLatestUtf8InOneRefresh() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "burst.log");
        await File.WriteAllTextAsync(path, "old output\n");
        using var view = new ConsoleTextView(path, 12, false);
        await HeadlessTests.WaitForAsync(() => view.Editor.Text.Contains("old output"));
        ((DispatcherTimer)Field(view, "_timer")).Stop();
        var burst = new string('a', 2 * 1024 * 1024) + "Я" + new string('x', ConsoleTextView.TextLimit - 6) + "\nend\n";
        await File.AppendAllTextAsync(path, burst);
        typeof(ConsoleTextView).GetMethod("ReadOutput", Private)!.Invoke(view, [null, EventArgs.Empty]);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(view, "_reading"));
        Assert.Equal(new string('x', ConsoleTextView.TextLimit - 6) + "\nend\n", view.Editor.Text);
        Assert.Equal("old output\n" + burst, await File.ReadAllTextAsync(path));
    });

    [Fact]
    public Task CompletingAnOversizedLiveLineKeepsItsTail() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-line.log");
        var initial = "😀" + new string('x', ConsoleTextView.TextLimit - 12);
        await File.WriteAllTextAsync(path, initial);
        using var view = new ConsoleTextView(path, 12, false);
        await HeadlessTests.WaitForAsync(() => view.Editor.Document.TextLength == initial.Length);
        const string end = "xxxxxEND!\r\n";
        await File.AppendAllTextAsync(path, end);
        await HeadlessTests.WaitForAsync(() => (bool)Field(view, "_earlierOutput"));
        Assert.Equal(initial[2..] + end, view.Editor.Text);
        Assert.Equal(initial + end, await File.ReadAllTextAsync(path));
    });

    [Fact]
    public Task ConsolePlainTextKeepsRecentUtf8WithoutTruncatingTheCapture() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-console.log");
        // The initial byte window starts one byte into the first Cyrillic character.
        var original = "older output\nЯ" + new string('x', ConsoleTextView.TextLimit - 6) + "\nend\n";
        await File.WriteAllTextAsync(path, original, new UTF8Encoding(false));
        using var view = new ConsoleTextView(path, 12, wordWrap: false);
        var window = new Window { Content = view };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => view.Editor.Text.EndsWith("\nend\n", StringComparison.Ordinal));
            Assert.DoesNotContain('\uFFFD', view.Editor.Text);
            Assert.DoesNotContain("older output", view.Editor.Text);
            await File.AppendAllTextAsync(path, "after switch\n");
            view.ReportDisconnected("Источник отключён");
            await HeadlessTests.WaitForAsync(() => view.Editor.Text.EndsWith("after switch\n", StringComparison.Ordinal));
            Assert.InRange(view.Editor.Document.TextLength, 1, ConsoleTextView.TextLimit);
            Assert.Equal(original + "after switch\n", await File.ReadAllTextAsync(path));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task OpenLogLineNumberHelpFollowsLanguagePreviewAndRollback() => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "line-numbers.log");
        await File.WriteAllTextAsync(path, "first\nsecond\n");
        var (window, _, log) = await OpenLogAsync(path);
        try
        {
            var gutter = (ScrollViewer)Field(log, "_lineGutterScrollViewer");
            var apply = typeof(MainWindow).GetMethod("ApplyLanguage", Private)!;
            const string hint = "Номера с «+» — в пределах страницы";
            Assert.Equal(hint, AutomationProperties.GetHelpText(gutter));
            apply.Invoke(window, ["en"]);
            Assert.Equal("Numbers marked with + are relative to the page", AutomationProperties.GetHelpText(gutter));
            apply.Invoke(window, ["ru"]);
            Assert.Equal(hint, AutomationProperties.GetHelpText(gutter));
        }
        finally
        {
            Ui.Initialize("ru");
            await CloseMainWindowAsync(window);
        }
    });

    [Fact]
    public Task SwitchingToTheEditorDisablesPageInputDuringTheReload() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "page-edit.log");
        var original = string.Concat(Enumerable.Range(1, 20_000).Select(row => $"row-{row:D5}\n"));
        await File.WriteAllTextAsync(path, original, new UTF8Encoding(false));
        var (window, tab, log) = await OpenLogAsync(path);

        try
        {
            await InvokeTask(log, "TogglePageEditAsync");
            var pageEditor = (TextEditor)Field(log, "_pageEditor");
            Assert.True(pageEditor.IsEnabled);
            var visiblePage = pageEditor.Text;

            var switching = InvokeTask(window, "ToggleLogModeAsync", tab);

            Assert.False(pageEditor.IsEnabled);
            Assert.Equal(visiblePage, pageEditor.Text);
            await switching;

            var editor = (TextEditor)Property(tab, "Editor")!;
            Assert.StartsWith(visiblePage, editor.Text);
            Assert.False((bool)Property(tab, "Dirty")!);
        }
        finally
        {
            await CloseMainWindowAsync(window);
        }
    });

    [Fact]
    public Task SwitchingFromUtf16LogPreservesEncodingAndBomWhenSaved() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "utf16.log");
        await File.WriteAllTextAsync(path, "запись", Encoding.Unicode);
        var (window, tab, _) = await OpenLogAsync(path);

        try
        {
            Assert.Equal(TextEncodingKind.Utf16LittleEndian, Property(tab, "Encoding"));

            await InvokeTask(window, "ToggleLogModeAsync", tab);

            var editor = (TextEditor)Property(tab, "Editor")!;
            Assert.Equal("запись", editor.Text);
            editor.Document.Insert(editor.Document.TextLength, "!");
            await InvokeTask(window, "SaveAsync", false);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal([0xFF, 0xFE], bytes[..2]);
            Assert.Equal("запись!", Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
        }
        finally
        {
            await CloseMainWindowAsync(window);
        }
    });

    [Fact]
    public Task DirtyNamedUtf16EditorKeepsEncodingAcrossLogModeAndSave() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "dirty-utf16.txt");
        await File.WriteAllTextAsync(path, "исходный", Encoding.Unicode);
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));

        try
        {
            await InvokeTask(window, "OpenPathAsync", path, false, null);
            var tab = Property(window, "ActiveTab")!;
            Assert.Equal(TextEncodingKind.Utf16LittleEndian, Property(tab, "Encoding"));
            ((TextEditor)Property(tab, "Editor")!).Text = "изменённый";

            await InvokeTask(window, "ToggleLogModeAsync", tab);
            var log = (LogView)Property(tab, "Log")!;
            await log.InitialPageLoad;
            Assert.Equal(TextEncodingKind.Utf16LittleEndian, Property(tab, "Encoding"));

            await InvokeTask(window, "ToggleLogModeAsync", tab);
            Assert.Equal("изменённый", ((TextEditor)Property(tab, "Editor")!).Text);
            Assert.Equal(TextEncodingKind.Utf16LittleEndian, Property(tab, "Encoding"));
            await InvokeTask(window, "SaveAsync", false);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal([0xFF, 0xFE], bytes[..2]);
            Assert.Equal("изменённый", Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
        }
        finally
        {
            await CloseMainWindowAsync(window);
        }
    });

    private static async Task<(MainWindow Window, object Tab, LogView Log)> OpenLogAsync(string path)
    {
        var window = new MainWindow { Width = 900, Height = 700 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        await InvokeTask(window, "OpenPathAsync", path, true, null);
        var tab = Property(window, "ActiveTab")!;
        var log = (LogView)Property(tab, "Log")!;
        await log.InitialPageLoad;
        return (window, tab, log);
    }

    private static async Task CloseMainWindowAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
    }

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static object? Property(object owner, string name) =>
        owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(owner);

    private static async Task InvokeTask(object owner, string name, params object?[] arguments)
    {
        var task = (Task)(owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(owner, arguments) ?? throw new InvalidOperationException($"{name} returned null."));
        await task;
    }
}

using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class UsageStatisticsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyDirectEditorInputAndClipboardCommandsContributeToTotals(bool paged) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var path = Path.Combine(profile, "private.customer-id");
        await File.WriteAllTextAsync(path, "original");
        var window = new MainWindow(paged ? [] : [path]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            if (paged)
            {
                var open = typeof(MainWindow).GetMethod("OpenSinglePathAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)open.Invoke(window, [path, false, null, true])!;
                var log = window.GetVisualDescendants().OfType<LogView>().Single();
                await log.InitialPageLoad;
                Assert.True(log.EditsPagesByDefault);
            }
            var editor = window.GetVisualDescendants().OfType<TextEditor>().Single();
            editor.TextArea.Focus();
            editor.CaretOffset = 0;
            window.KeyTextInput("Жab");
            Assert.Equal("Жaboriginal", editor.Text);
            editor.Select(0, 2);
            editor.Copy();
            Assert.Equal("Жa", await window.Clipboard!.TryGetTextAsync());
            editor.Select(editor.Text.Length, 0);
            editor.Paste();
            await HeadlessTests.WaitForAsync(() => editor.Text == "ЖaboriginalЖa");
            editor.Undo();
            editor.Redo();
            while (editor.CanUndo) editor.Undo();
        }
        finally { await CloseAsync(window); }

        var file = Path.Combine(storage.RootDirectory, "statistics.json");
        Assert.True(File.Exists(file), "Expected local statistics after closing the editor");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        var totals = json.RootElement;
        Assert.Equal(3, totals.GetProperty("typed_characters").GetInt64());
        Assert.Equal(2, totals.GetProperty("pasted_characters").GetInt64());
        Assert.Equal(2, totals.GetProperty("copied_characters").GetInt64());
        Assert.Equal(1, totals.GetProperty("copies").GetInt64());
        Assert.All(totals.EnumerateObject(), field => Assert.Equal(JsonValueKind.Number, field.Value.ValueKind));
        Assert.DoesNotContain("customer-id", totals.GetRawText());
        Assert.Equal(1, totals.GetProperty("other_files").GetInt64());
    });

    [Fact]
    public Task NewFileTabsAndLogCopiesCountOnceAcrossRestartButDecryptedTextDoesNot() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var json = Path.Combine(profile, "private.JSONC");
        var log = Path.Combine(profile, "test.log");
        await File.WriteAllTextAsync(json, "{}");
        await File.WriteAllTextAsync(log, "[ERROR] payload");
        var window = new MainWindow([json, json, Path.Combine(profile, "missing.txt"), log]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            var view = window.GetVisualDescendants().OfType<LogView>().Single();
            await view.InitialPageLoad;
            var text = view.VisibleLogText;
            text.Focus();
            text.SelectionStart = 1;
            text.SelectionEnd = 6;
            text.Copy();
            Assert.Equal("ERROR", await window.Clipboard!.TryGetTextAsync());

            var pending = MainWindow.ShowDecryptedTextAsync(window, "private");
            var dialog = Assert.Single(window.OwnedWindows);
            var decrypted = dialog.GetVisualDescendants().OfType<TextEditor>().Single();
            decrypted.TextArea.Focus();
            decrypted.SelectAll();
            decrypted.Copy();
            Assert.Equal("private", await dialog.Clipboard!.TryGetTextAsync());
            dialog.Close();
            await pending;
        }
        finally { await CloseAsync(window); }

        var path = Path.Combine(profile, "another.txt");
        await File.WriteAllTextAsync(path, "more");
        var reopened = new MainWindow([path]);
        reopened.Show();
        try { await ReadyAsync(reopened); }
        finally { await CloseAsync(reopened); }
        using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(storage.RootDirectory, "statistics.json")));
        var totals = snapshot.RootElement;
        Assert.Equal(0, totals.GetProperty("typed_characters").GetInt64());
        Assert.Equal(5, totals.GetProperty("copied_characters").GetInt64());
        Assert.Equal(1, totals.GetProperty("copies").GetInt64());
        Assert.Equal(1, totals.GetProperty("json_files").GetInt64());
        Assert.Equal(1, totals.GetProperty("log_files").GetInt64());
        Assert.Equal(1, totals.GetProperty("text_files").GetInt64());
    });

    [Fact]
    public Task ToolsDialogOptsInDisablesAndConfirmsReset() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var file = Path.Combine(storage.RootDirectory, "statistics.json");
        var path = Path.Combine(profile, "sample.txt");
        await File.WriteAllTextAsync(path, "original");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            var editor = window.GetVisualDescendants().OfType<TextEditor>().Single();
            void TypeAndCopy()
            {
                editor.TextArea.Focus();
                window.KeyTextInput("xy");
                editor.Select(0, 1);
                editor.Copy();
            }
            TypeAndCopy();
            var dialog = await OpenStatisticsAsync(window);
            Assert.False(File.Exists(file));
            var toggle = dialog.GetVisualDescendants().OfType<CheckBox>().Single();
            Assert.False(toggle.IsChecked);
            toggle.IsChecked = true;
            await HeadlessTests.WaitForAsync(() => toggle.IsEnabled);
            Assert.True((await storage.LoadSettingsAsync()).CollectStatistics);
            dialog.Close();
            TypeAndCopy();

            dialog = await OpenStatisticsAsync(window);
            Assert.Equal("2", Value(dialog, "TypedCharacters"));
            Assert.Equal("1", Value(dialog, "CopiedCharacters"));
            Assert.Equal("0", Value(dialog, "OpenedFiles"));
            toggle = dialog.GetVisualDescendants().OfType<CheckBox>().Single();
            toggle.IsChecked = false;
            await HeadlessTests.WaitForAsync(() => toggle.IsEnabled);
            Assert.False((await storage.LoadSettingsAsync()).CollectStatistics);
            dialog.Close();
            TypeAndCopy();

            dialog = await OpenStatisticsAsync(window);
            Assert.Equal("2", Value(dialog, "TypedCharacters"));
            Assert.Equal("1", Value(dialog, "CopiedCharacters"));
            Click(dialog, "Сбросить");
            Assert.Single(dialog.OwnedWindows).Close();
            await HeadlessTests.WaitForAsync(() => dialog.IsEnabled);
            Assert.True(File.Exists(file));
            Click(dialog, "Сбросить");
            Click(Assert.Single(dialog.OwnedWindows), "Сбросить");
            await HeadlessTests.WaitForAsync(() => Value(dialog, "TypedCharacters") == "0");
            Assert.Equal("0", Value(dialog, "CopiedCharacters"));
        }
        finally { await CloseAsync(window); }
        Assert.False(File.Exists(file));

        static string? Value(Window dialog, string name) =>
            dialog.GetVisualDescendants().OfType<TextBlock>().Single(label => label.Name == name).Text;

        static void Click(Window dialog, string label) => dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, Ui.Text(label))).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    });

    private static async Task<Window> OpenStatisticsAsync(MainWindow window)
    {
        var tools = window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, Ui.Text("_Инструменты")));
        var command = Assert.Single(tools.Items.OfType<MenuItem>(), item => Equals(item.Header, Ui.Text("Статистика…")));
        command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any());
        var dialog = Assert.Single(window.OwnedWindows);
        dialog.UpdateLayout();
        return dialog;
    }

    [Fact]
    public Task WholeLineCutCountsTheClipboardLengthNotTheDeletedRange() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "sample.txt");
        await File.WriteAllTextAsync(path, "abc\nnext");
        var window = new MainWindow([path], new UserSettings { CollectStatistics = true });
        window.Show();
        try
        {
            await ReadyAsync(window);
            var editor = window.GetVisualDescendants().OfType<TextEditor>().Single();
            editor.TextArea.Focus();
            editor.CaretOffset = 1;
            await EditorClipboard.CutLineAsync(editor, () => true);
            Assert.Equal("next", editor.Text);
            Assert.Equal("abc" + Environment.NewLine, await window.Clipboard!.TryGetTextAsync());
            editor.Undo();
        }
        finally { await CloseAsync(window); }
        var file = Path.Combine(StorageService.OpenDefault().RootDirectory, "statistics.json");
        using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        Assert.Equal(1, snapshot.RootElement.GetProperty("copies").GetInt64());
        Assert.Equal(3 + Environment.NewLine.Length, snapshot.RootElement.GetProperty("copied_characters").GetInt64());
    });

    [Fact]
    public async Task BrokenCounterFileCanBeClearedWithoutOverwritingItOnSave()
    {
        using var profile = new TempDirectory();
        var file = Path.Combine(profile.Path, "statistics.json");
        await File.WriteAllTextAsync(file, "corrupt");
        var stats = new UsageStatistics(profile.Path);
        stats.Typed(2);
        Assert.False(await stats.FlushAsync());
        Assert.Equal("corrupt", await File.ReadAllTextAsync(file));
        await stats.ClearAsync();
        Assert.False(File.Exists(file));
        Assert.Equal(default, stats.Totals);
        stats.Opened(".rte");
        stats.Opened(".XML");
        stats.Opened(".mdx");
        Assert.True(await stats.FlushAsync());
        var reloaded = new UsageStatistics(profile.Path);
        Assert.True(await reloaded.FlushAsync(loadForDisplay: true));
        Assert.Equal(new UsageTotals { XmlFiles = 1, MarkdownFiles = 1 }, reloaded.Totals);
    }

    [Fact]
    public async Task OversizedStatisticsAreNotReadOrReplaced()
    {
        using var profile = new TempDirectory();
        var file = Path.Combine(profile.Path, "statistics.json");
        var oversized = "{}" + new string(' ', 65536);
        await File.WriteAllTextAsync(file, oversized);
        var stats = new UsageStatistics(profile.Path);
        stats.Typed(1);
        Assert.False(await stats.FlushAsync());
        Assert.Equal(oversized, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public Task QueuedSnapshotsDoNotLoseNewInputOrRestoreClearedValues() => HeadlessTests.RunAsync(async profile =>
    {
        var stats = new UsageStatistics(profile);
        stats.Typed(3);
        var first = stats.FlushAsync();
        stats.Typed(4);
        var second = stats.FlushAsync();
        Assert.True(await first);
        Assert.True(await second);
        var reloaded = new UsageStatistics(profile);
        Assert.True(await reloaded.FlushAsync(loadForDisplay: true));
        Assert.Equal(7, reloaded.Totals.TypedCharacters);
        stats.Typed(8);
        var pending = stats.FlushAsync();
        await stats.ClearAsync();
        Assert.True(await pending);
        Assert.True(await stats.FlushAsync());
        Assert.False(File.Exists(Path.Combine(profile, "statistics.json")));
    });

    [Theory]
    [InlineData("direct")]
    [InlineData("recent")]
    [InlineData("closed")]
    public Task ExplicitReopenCountsOnlyTheNewFileTab(string command) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var path = Path.Combine(profile, "sample.txt");
        await File.WriteAllTextAsync(path, "old");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
            await CallAsync(window, "CloseTabAsync", tab);
            await File.WriteAllTextAsync(path, "new from disk");
            switch (command)
            {
                case "direct": await CallAsync(window, "OpenPathAsync", path, false, null); break;
                case "recent": await CallAsync(window, "OpenRecentAsync", Assert.Single(await storage.GetRecentFilesAsync())); break;
                case "closed":
                    window.KeyPress(Key.T, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.T, "t");
                    await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>()
                        .Any(editor => editor.Text == "new from disk")
                        && (int)typeof(MainWindow).GetField("_closedTabRestoreOperations", Private)!.GetValue(window)! == 0);
                    break;
            }
            Assert.Equal("new from disk", Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()).Text);
        }
        finally { await CloseAsync(window); }
        var loaded = StorageService.OpenDefault().Statistics;
        Assert.True(await loaded.FlushAsync(loadForDisplay: true));
        Assert.Equal(2, loaded.Totals.TextFiles);
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task LogOpeningCountsTheFinalPageOnce(bool recent, bool busy) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            for (var i = 0; i < 3; i++)
            {
                var path = Path.Combine(profile, $"sample{i}.log");
                await File.WriteAllLinesAsync(path, Enumerable.Repeat($"[ERR] sample row {i}", 12000));
                await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8, ViewAsLog: true, LogOffset: 32));
                var entry = (await storage.GetRecentFilesAsync()).Single(e => e.Path == path);
                using var hold = busy ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                    FileMode.Open, FileAccess.Read, FileShare.None) : null;
                if (recent) await CallAsync(window, "OpenRecentAsync", entry);
                else await CallAsync(window, "OpenPathAsync", path, true, null);
                var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
                await log.InitialPageLoad;
                Assert.NotNull(log.CurrentOffset);
                Assert.Contains($"sample row {i}", log.VisibleLogText.Text);
            }
            await CallAsync(window, "SaveSessionAsync");
        }
        finally { await CloseAsync(window); }
        var loaded = StorageService.OpenDefault().Statistics;
        Assert.True(await loaded.FlushAsync(loadForDisplay: true));
        Assert.Equal(3, loaded.Totals.LogFiles);
    });

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static Task CallAsync(MainWindow window, string name, params object?[] args) =>
        (Task)typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args)!;

    private static Task ReadyAsync(MainWindow window) => HeadlessTests.WaitForAsync(() =>
        (bool)typeof(MainWindow).GetField("_restoreFinished", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);

    private static async Task CloseAsync(MainWindow window)
    {
        foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }
}
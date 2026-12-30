using System.Reflection;
using System.Text.Json;
using Avalonia.Automation;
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
                // The page can finish before the editor joins the window's visual tree.
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>().Any());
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task KeyboardNavigationToAnotherGroupTracksItsSelectionAndInput(bool filteredLog) => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        string[] errors = ["[ERR] one\t1", "[ERR] two\t2", "[ERR] end\t3"];
        if (filteredLog) await File.WriteAllLinesAsync(file, ["[INF] skip", .. errors]);
        var window = new MainWindow(filteredLog ? [path, file] : [path], new UserSettings { CollectStatistics = true });
        window.Show();
        try
        {
            await ReadyAsync(window);
            var log = window.GetVisualDescendants().OfType<LogView>().SingleOrDefault();
            if (log is not null) await log.InitialPageLoad;
            var split = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), "Разделить слева и справа"));
            split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            var expected = filteredLog ? string.Join(Environment.NewLine, errors) : "m n";
            if (log is not null)
            {
                log.OpenInlineLevelFilter();
                log.GetVisualDescendants().OfType<LogLevelFilterPanel>().Single().SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text == expected);
            }
            var left = window.GetVisualDescendants().OfType<DocumentEditor>().Single(e => e.Text == "left");
            var header = window.GetVisualDescendants().OfType<TabItem>().Single(t => AutomationProperties.GetName(t) == "left.txt");
            var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, header);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => left.TextArea.IsKeyboardFocusWithin);
            window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            window.UpdateLayout();
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            var editor = window.GetVisualDescendants().OfType<DocumentEditor>().SingleOrDefault(e => e != left);
            Control target = log is null ? editor!.TextArea : log.VisibleLogText;
            for (var i = 0; i < 50 && !target.IsKeyboardFocusWithin; i++)
                window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            Assert.True(target.IsKeyboardFocusWithin);
            Assert.True(search.IsEffectivelyVisible);
            if (editor is not null)
            {
                window.KeyTextInput(expected);
                editor.SelectAll();
                editor.Copy();
            }
            else
            {
                log!.VisibleLogText.SelectAll();
                log.VisibleLogText.Copy();
            }
            Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());
            Assert.Equal("left", left.Text);
            var totals = WindowStorage(window).Statistics.Totals;
            Assert.Equal((filteredLog ? 0L : 3L, (long)expected.Length, 1L), (totals.TypedCharacters, totals.CopiedCharacters, totals.Copies));
            Assert.Contains($"Выделено {expected.Length} симв., строк: {(filteredLog ? 3 : 1)}", window.FindControl<TextBlock>("FormatText")!.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MultiCaretPasteCountsOnlyAcceptedClipboardTextOnce(bool shortcut) => HeadlessTests.RunAsync(async profile =>
    {
        const int carets = 129;
        var original = string.Concat(Enumerable.Repeat("a\n", carets));
        var path = Path.Combine(profile, "many.txt");
        await File.WriteAllTextAsync(path, original);
        var window = new MainWindow([path], new UserSettings { CollectStatistics = true });
        window.Show();
        try
        {
            await ReadyAsync(window);
            var storage = WindowStorage(window);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            var pasted = 0;
            editor.TextArea.TextPasted += (_, _) => pasted++;
            editor.TextArea.Focus();
            window.KeyPress(Key.L, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.L, "L");
            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            Assert.Equal(carets, MultiCaretEditing.Count(editor.TextArea));

            void Paste()
            {
                if (shortcut) window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                else editor.Paste();
            }

            var status = window.FindControl<TextBlock>("StatusText")!;
            await window.Clipboard!.SetTextAsync(new string('x', 65_536));
            Paste();
            await HeadlessTests.WaitForAsync(() => status.Text == Ui.Text("Операция с несколькими курсорами превышает лимит редактора."));
            Assert.Equal(original, editor.Text);
            Assert.False(editor.CanUndo);
            Assert.Equal(0, storage.Statistics.Totals.PastedCharacters);
            Assert.Equal(0, pasted);

            const string text = "Ж🚀";
            await window.Clipboard!.SetTextAsync(text);
            Paste();
            await HeadlessTests.WaitForAsync(() => editor.CanUndo);
            Assert.Equal(string.Concat(Enumerable.Repeat(text + "a\n", carets)), editor.Text);
            Assert.Equal(1, pasted);
            editor.Undo();
            Assert.Equal(original, editor.Text);
            await CallAsync(window, "SaveSessionAsync");
            var cold = new UsageStatistics(storage.RootDirectory);
            Assert.True(await cold.FlushAsync(loadForDisplay: true));
            Assert.Equal(storage.Statistics.Totals, cold.Totals);
            Assert.Equal(0, cold.Totals.TypedCharacters);
            Assert.Equal(text.Length, cold.Totals.PastedCharacters);
        }
        finally { await CloseAsync(window); }
    });

    internal sealed class PendingClipboardText : IAsyncDataTransfer, IAsyncDataTransferItem
    {
        public TaskCompletionSource<object?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Requested { get; private set; }
        public IReadOnlyList<DataFormat> Formats => [DataFormat.Text];
        public IReadOnlyList<IAsyncDataTransferItem> Items => [this];
        public Task<object?> TryGetRawAsync(DataFormat format)
        {
            if (format != DataFormat.Text) return Task.FromResult<object?>(null);
            Requested = true;
            return Result.Task;
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    public Task AcceptedPagePasteUsesOriginalOwnerAfterSwitchingTabs(
        bool shortcut, bool hideWorkspace, bool keepCollecting) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "page.txt");
        var other = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(path, "start");
        await File.WriteAllTextAsync(other, "untouched");
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var next = hideWorkspace ? await new WorkspaceCatalogStore(profile).CreateAsync("Other") : null;
        var window = new MainWindow([other]);
        var transfer = new PendingClipboardText();
        TextEditor? editor = null;
        window.Show();
        try
        {
            await ReadyAsync(window);
            var storage = WindowStorage(window);
            var neighbor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            await HeadlessTests.WaitForAsync(() => log.VisiblePageEditor is { } page && TopLevel.GetTopLevel(page) == window);
            editor = log.VisiblePageEditor!;
            editor.TextArea.Focus();
            editor.Select(0, 0);
            var pasted = 0;
            editor.TextArea.TextPasted += (_, _) => pasted++;
            await window.Clipboard!.SetDataAsync(transfer);
            Assert.False(transfer.Requested);
            if (shortcut) window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            else editor.Paste();
            await HeadlessTests.WaitForAsync(() => transfer.Requested);

            await CallAsync(window, "OpenPathAsync", other, false, null);
            Assert.Same(neighbor, Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()));
            if (next is not null)
            {
                await CallAsync(window, "SwitchWorkspaceAsync", next.Id);
                Assert.Equal(next.Id, typeof(MainWindow).GetField("_workspaceId", Private)!.GetValue(window));
            }
            if (!keepCollecting)
                await CallAsync(window, "SaveWorkspaceSettingsAsync",
                    (Func<UserSettings, UserSettings>)(settings => settings with { CollectStatistics = false }));
            Assert.Equal(keepCollecting, (await storage.LoadSettingsAsync()).CollectStatistics);
            Assert.Equal("start", editor.Text);
            Assert.Equal(0, pasted);
            transfer.Result.SetResult("Ж🚀");
            await HeadlessTests.WaitForAsync(() => pasted > 0);
            Assert.Equal("Ж🚀start", editor.Text);
            Assert.True(editor.CanUndo);
            Assert.Equal("untouched", neighbor.Text);
            if (next is not null) await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.Same(neighbor, Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()));
            await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            Assert.Same(editor, Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()));
            editor.Undo();
            Assert.Equal("start", editor.Text);
            Assert.Equal(1, pasted);
            await CallAsync(window, "SaveSessionAsync");
            var cold = new UsageStatistics(storage.RootDirectory);
            Assert.True(await cold.FlushAsync(loadForDisplay: true));
            Assert.Equal(storage.Statistics.Totals, cold.Totals);
            Assert.Equal(0, cold.Totals.TypedCharacters);
            Assert.Equal(keepCollecting ? 3 : 0, cold.Totals.PastedCharacters);
        }
        finally
        {
            transfer.Result.TrySetResult(null);
            if (editor?.CanUndo == true) editor.Undo();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public Task PasteRequiresCollectionAtBothCommandAndCompletion(bool before, bool after) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "pending.txt");
        await File.WriteAllTextAsync(path, "a");
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { CollectStatistics = before });
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            var storage = WindowStorage(window);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            var pasted = 0;
            editor.TextArea.TextPasted += (_, _) => pasted++;
            editor.TextArea.Focus();
            var transfer = new PendingClipboardText();
            await window.Clipboard!.SetDataAsync(transfer);
            Assert.False(transfer.Requested);
            editor.Paste();
            await HeadlessTests.WaitForAsync(() => transfer.Requested);
            var dialog = await OpenStatisticsAsync(window);
            var toggle = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
            Assert.Equal(before, toggle.IsChecked);
            toggle.IsChecked = after;
            await HeadlessTests.WaitForAsync(() => toggle.IsEnabled);
            dialog.Close();
            Assert.Equal(after, (await storage.LoadSettingsAsync()).CollectStatistics);
            Assert.Equal("a", editor.Text);
            transfer.Result.SetResult("Ж🚀");
            await HeadlessTests.WaitForAsync(() => editor.Text == "Ж🚀a");
            Assert.Equal(1, pasted);
            editor.Undo();
            await CallAsync(window, "SaveSessionAsync");
            var cold = new UsageStatistics(storage.RootDirectory);
            Assert.True(await cold.FlushAsync(loadForDisplay: true));
            Assert.Equal(storage.Statistics.Totals, cold.Totals);
            Assert.Equal(before && after ? 3 : 0, cold.Totals.PastedCharacters);
        }
        finally { await CloseAsync(window); }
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
    [InlineData("direct", false, true)]
    [InlineData("recent", false, true)]
    [InlineData("closed", false, true)]
    [InlineData("direct", true, false)]
    [InlineData("closed", true, false)]
    [InlineData("direct", true, true)]
    public Task EditorRequiresCollectionAtBothOpenAndCompletion(string command, bool before, bool after) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var storage = StorageService.OpenDefault();
            await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = before });
            var keep = Path.Combine(profile, "keep.txt");
            var other = Path.Combine(profile, "peer.txt");
            var path = Path.Combine(profile, "pending.xml");
            await File.WriteAllTextAsync(keep, "keep");
            await File.WriteAllTextAsync(other, "peer");
            var content = string.Concat(Enumerable.Repeat(new string('x', 127) + "\n", 8192));
            await File.WriteAllTextAsync(path, content);
            var entry = new RecentFileEntry(path, null);
            if (command == "recent") await storage.AddRecentAsync(entry);
            if (command == "closed")
                await storage.SaveSessionAsync(new SessionState([], [new SessionTab(123, path, TextEncodingKind.Utf8)]));
            var window = new MainWindow([keep, other]);
            MainWindow? peer = null;
            window.Show();
            try
            {
                await ReadyAsync(window);
                var active = typeof(MainWindow).GetProperty("ActiveTab", Private)!;
                await CallAsync(window, "OpenTabWindow", active.GetValue(window), null);
                peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
                await ReadyAsync(peer);
                var dialog = await OpenStatisticsAsync(peer);
                var toggle = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
                Assert.Equal(before, toggle.IsChecked);
                var gate = (SemaphoreSlim)typeof(OpenedFileText).GetField("LargeDocumentGate",
                    BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                Task opening;
                await gate.WaitAsync();
                try
                {
                    opening = command switch
                    {
                        "closed" => CallAsync(window, "RestoreLastClosedAsync"),
                        "recent" => CallAsync(window, "OpenRecentAsync", entry),
                        _ => CallAsync(window, "OpenPathAsync", path, false, null)
                    };
                    var tab = active.GetValue(window)!;
                    Assert.Equal(path, tab.GetType().GetProperty("Path")!.GetValue(tab));
                    toggle.IsChecked = after;
                    await HeadlessTests.WaitForAsync(() => toggle.IsEnabled);
                    Assert.Equal(after, (await storage.LoadSettingsAsync()).CollectStatistics);
                    dialog.Close();
                    Assert.False(opening.IsCompleted);
                    Assert.Equal(0, WindowStorage(window).Statistics.Totals.XmlFiles);
                }
                finally { gate.Release(); }
                await opening;
                Assert.Equal(content, Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()).Text);
                await CallAsync(window, "SaveSessionAsync");
                var cold = new UsageStatistics(storage.RootDirectory);
                Assert.True(await cold.FlushAsync(loadForDisplay: true));
                var expected = before && after ? 1L : 0L;
                Assert.Equal((expected, expected), (WindowStorage(window).Statistics.Totals.XmlFiles, cold.Totals.XmlFiles));
            }
            finally
            {
                if (peer is not null) await CloseAsync(peer);
                await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public Task EnablingCollectionDuringModeChoiceDoesNotCountTheOpenCommand(bool asLog, bool batch) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "large.txt");
            using (var file = File.Create(path)) file.SetLength(100L * 1024 * 1024 + 1);
            var other = Path.Combine(profile, "other.xml");
            await File.WriteAllTextAsync(other, "<other/>");
            var window = new MainWindow([]);
            window.Show();
            try
            {
                await ReadyAsync(window);
                var opening = batch ? CallAsync(window, "OpenPathsAsync", new[] { path, other }, false, null)
                    : CallAsync(window, "OpenPathAsync", path, false, null);
                var choice = Assert.Single(window.OwnedWindows);
                // Only the prompt needs a large file. Keep the actual page and index tiny.
                await File.WriteAllTextAsync(path, "sample");
                await CallAsync(window, "SaveWorkspaceSettingsAsync",
                    (Func<UserSettings, UserSettings>)(settings => settings with { CollectStatistics = true }));
                Assert.False(opening.IsCompleted);
                choice.Close(asLog);
                await opening;
                if (batch)
                {
                    Assert.Equal("<other/>", Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()).Text);
                    await CallAsync(window, "OpenPathAsync", path, asLog, null);
                }
                var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
                Assert.Equal(!asLog, log.EditsPagesByDefault);
                await log.InitialPageLoad;
                Assert.Equal(0, log.CurrentOffset);
                var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
                await HeadlessTests.WaitForAsync(() => !(bool)tab.GetType().GetProperty("PendingLogOpenCount")!.GetValue(tab)!);
                var totals = WindowStorage(window).Statistics.Totals;
                Assert.Equal((0L, 0L), (totals.TextFiles, totals.XmlFiles));
            }
            finally { await CloseAsync(window); }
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

    private const long BookmarkOffset = 160_000;

    // A cached page can finish before LoadPageAsync reaches await, bypassing DelayedContext.Post.
    // Gate only workers spawned by this command until its synchronous part has returned to the UI.
    private static readonly AsyncLocal<Lock?> OpeningGate = new(change =>
    {
        if (change.ThreadContextChanged && change.CurrentValue is { } gate && gate.TryEnter(TimeSpan.FromSeconds(8)))
            gate.Exit();
    });

    private static Task StartWithPendingPage(Func<Task> start)
    {
        var gate = new Lock();
        lock (gate)
        {
            OpeningGate.Value = gate;
            try { return start(); }
            finally { OpeningGate.Value = null; }
        }
    }

    private static async Task<RecentFileEntry> SeedBookmarkedLogAsync(StorageService storage, string profile)
    {
        var path = Path.Combine(profile, "bookmarked.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("before\r\n", 20_000))
            + string.Concat(Enumerable.Repeat("[ERR] token\r\n", 30_000)));
        using var seed = new LogView(path);
        await seed.InitialPageLoad;
        var bookmark = seed.CaptureState() with { Offset = BookmarkOffset };
        Assert.NotNull(bookmark.Identity);
        Assert.NotNull(bookmark.Fingerprint);
        var entry = new RecentFileEntry(path, bookmark.Encoding, ViewAsLog: true, LogOffset: BookmarkOffset, Log: bookmark);
        await storage.AddRecentAsync(entry);
        return entry;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task BookmarkedLogCountsOnceAcrossRecentAndWindowTransfer(bool transfer, bool waitForPage) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var storage = StorageService.OpenDefault();
            await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
            var other = Path.Combine(profile, "other.txt");
            await File.WriteAllTextAsync(other, "keep source window open");
            var path = (await SeedBookmarkedLogAsync(storage, profile)).Path;

            var window = new MainWindow([other]);
            MainWindow? detached = null;
            window.Show();
            try
            {
                await ReadyAsync(window);
                var recent = (MenuItem)typeof(MainWindow).GetField("_recentMenu", Private)!.GetValue(window)!;
                MenuItem Entry() => Assert.Single(recent.Items.OfType<MenuItem>(), item =>
                    item.Header is string title && title.StartsWith(Path.GetFileName(path), StringComparison.Ordinal));
                var command = Entry();
                void Click() => command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (waitForPage) Click();
                else await StartWithPendingPage(() => { Click(); return Task.CompletedTask; });
                var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
                var initial = Assert.IsType<LogView>(tab.GetType().GetProperty("Log")!.GetValue(tab));
                if (waitForPage)
                {
                    await initial.InitialPageLoad;
                    Assert.Equal(BookmarkOffset, initial.CurrentOffset);
                    await HeadlessTests.WaitForAsync(() => !ReferenceEquals(command, Entry()));
                }
                else
                {
                    Assert.False(initial.InitialPageLoad.IsCompleted);
                    Assert.Null(initial.CurrentOffset);
                    // Snapshots may precede the page, but must not reset a verified bookmark.
                    Assert.Equal(BookmarkOffset, initial.CaptureState().Offset);
                    Assert.Equal(0, WindowStorage(window).Statistics.Totals.LogFiles);
                }

                if (transfer)
                {
                    await CallAsync(window, "OpenTabWindow", tab, null);
                    detached = Assert.IsType<MainWindow>(window.FindOtherWindow());
                    await ReadyAsync(detached);
                }
                else
                {
                    Entry().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Same(tab, typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window));
                }
                var owner = detached ?? window;
                var log = Assert.Single(owner.GetVisualDescendants().OfType<LogView>());
                Assert.NotSame(initial, log);
                await log.InitialPageLoad;
                await initial.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => !ReferenceEquals(command, Entry()));
                Assert.Equal(transfer ? 1 : 2, TabCount(window));
                if (detached is not null) Assert.Equal(1, TabCount(detached));
                await CallAsync(owner, "SaveSessionAsync");
                var stats = new UsageStatistics(storage.RootDirectory);
                Assert.True(await stats.FlushAsync(loadForDisplay: true));
                Assert.Equal(1, stats.Totals.LogFiles);
                Assert.Equal(1, stats.Totals.TextFiles);
                Assert.Equal(BookmarkOffset, log.CurrentOffset);
                Assert.False(log.EditsPagesByDefault);
                Assert.StartsWith("[ERR] token", log.VisibleLogText.Text);
                var saved = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
                Assert.Equal(BookmarkOffset, saved.LogOffset);
                Assert.Equal(BookmarkOffset, saved.Log?.Offset);
            }
            finally
            {
                if (detached is not null) await CloseAsync(detached);
                await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData("switch-before")]
    [InlineData("switch-after")]
    [InlineData("close-before")]
    public Task BookmarkedLogCountsHiddenButNotClosedTabs(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var next = await new WorkspaceCatalogStore(profile).CreateAsync("Other");
        var entry = await SeedBookmarkedLogAsync(storage, profile);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            var stats = WindowStorage(window).Statistics;
            Task Open() => CallAsync(window, "OpenRecentAsync", entry);
            var opening = StartWithPendingPage(Open);
            var active = typeof(MainWindow).GetProperty("ActiveTab", Private)!;
            var tab = active.GetValue(window)!;
            var original = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            Assert.False(original.InitialPageLoad.IsCompleted);

            // Hold only the repeated Recent command's continuations; the workspace switch still runs on the UI thread.
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task repeat;
            LogView log;
            try
            {
                var ui = SynchronizationContext.Current!;
                SynchronizationContext.SetSynchronizationContext(new DelayedContext(ui, release.Task));
                try { repeat = StartWithPendingPage(Open); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                Assert.Same(tab, active.GetValue(window));
                log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
                Assert.NotSame(original, log);
                Assert.Null(log.CurrentOffset);
                Assert.Equal(BookmarkOffset, log.CaptureState().Offset);
                Assert.Equal(0, stats.Totals.LogFiles);
                if (action == "switch-before") await SwitchAsync(next.Id);
                if (action == "close-before") await CallAsync(window, "CloseTabAsync", tab);
                Assert.False(log.InitialPageLoad.IsCompleted);
            }
            finally { release.SetResult(); }

            await Task.WhenAll(opening, repeat, original.InitialPageLoad, log.InitialPageLoad);
            if (action == "close-before")
                Assert.Equal(0, TabCount(window));
            else
            {
                await HeadlessTests.WaitForAsync(() => !(bool)tab.GetType().GetProperty("PendingLogOpenCount")!.GetValue(tab)!);
                if (action == "switch-after") await SwitchAsync(next.Id);
                await SwitchAsync(WorkspaceCatalogStore.DefaultWorkspaceId);
                Assert.Same(log, Assert.Single(window.GetVisualDescendants().OfType<LogView>()));
                Assert.Equal(BookmarkOffset, log.CurrentOffset);
                Assert.StartsWith("[ERR] token", log.VisibleLogText.Text);
            }
            await CallAsync(window, "SaveSessionAsync");
            var cold = new UsageStatistics(storage.RootDirectory);
            Assert.True(await cold.FlushAsync(loadForDisplay: true));
            var expected = action == "close-before" ? 0L : 1L;
            Assert.Equal((expected, expected), (stats.Totals.LogFiles, cold.Totals.LogFiles));

            async Task SwitchAsync(string id)
            {
                await CallAsync(window, "SwitchWorkspaceAsync", id);
                Assert.Equal(id, typeof(MainWindow).GetField("_workspaceId", Private)!.GetValue(window));
            }
        }
        finally { await CloseAsync(window); }
    });

    private sealed class DelayedContext(SynchronizationContext ui, Task release) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) =>
            ui.Post(async _ => { await release; callback(state); }, null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReplacingPendingLogRequiresCollectionAtBothOpenAndCompletion(bool initiallyEnabled) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "toggle.log");
            await File.WriteAllTextAsync(path, "[ERR] toggle");
            var settings = new UserSettings { CollectStatistics = initiallyEnabled };
            var window = new MainWindow([], settings);
            window.Show();
            try
            {
                await ReadyAsync(window);
                var entry = new RecentFileEntry(path, null, ViewAsLog: true, Log: new LogTabState());
                Task Open() => CallAsync(window, "OpenRecentAsync", entry);
                var opening = StartWithPendingPage(Open);
                await StartWithPendingPage(Open);
                var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
                Assert.False(log.InitialPageLoad.IsCompleted);
                var workspace = typeof(MainWindow).GetField("_workspace", Private)!.GetValue(window)!;
                workspace.GetType().GetProperty("Settings")!.SetValue(workspace,
                    settings with { CollectStatistics = !initiallyEnabled });
                await log.InitialPageLoad;
                await opening;
                Assert.Equal(0, log.CurrentOffset);
                Assert.Equal(0, WindowStorage(window).Statistics.Totals.LogFiles);
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task FailedFirstPageDoesNotCountOrLeaveAPendingOpen() => HeadlessTests.RunAsync(async profile =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(profile, "locked.log");
        await File.WriteAllTextAsync(path, new string('x', 32_768));
        var window = new MainWindow([], new UserSettings { CollectStatistics = true });
        window.Show();
        try
        {
            await ReadyAsync(window);
            var entry = new RecentFileEntry(path, null, ViewAsLog: true,
                Log: new LogTabState(AutoRefresh: false, IndexPaused: true));
            using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                // Leave encoding detection and the two bookmark samples readable, but not the page.
                file.Lock(4096, 1);
                await CallAsync(window, "OpenRecentAsync", entry);
                var failed = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
                await failed.InitialPageLoad;
                Assert.Null(failed.CurrentOffset);
                Assert.StartsWith(Ui.Text("Не удалось загрузить страницу."), failed.StatusText);
                Assert.Equal(0, WindowStorage(window).Statistics.Totals.LogFiles);
            }
            await CallAsync(window, "OpenRecentAsync", entry);
            var replacement = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await replacement.InitialPageLoad;
            Assert.Equal(0, replacement.CurrentOffset);
            Assert.Equal(0, WindowStorage(window).Statistics.Totals.LogFiles);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AutomaticallyRestoredLogAndRecentReactivationDoNotCount() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { CollectStatistics = true });
        var path = Path.Combine(profile, "restored.log");
        await File.WriteAllTextAsync(path, "[ERR] restored");
        var state = new LogTabState();
        await storage.SaveSessionAsync(new SessionState([new SessionTab(1, path, TextEncodingKind.Utf8, Log: state)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await ReadyAsync(window);
            var restored = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await restored.InitialPageLoad;
            Assert.Equal("[ERR] restored", restored.VisibleLogText.Text);
            await CallAsync(window, "OpenRecentAsync", new RecentFileEntry(path, null, ViewAsLog: true, Log: state));
            var active = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await active.InitialPageLoad;
            Assert.NotSame(restored, active);
            Assert.Equal(1, TabCount(window));
            Assert.Equal(0, WindowStorage(window).Statistics.Totals.LogFiles);
        }
        finally { await CloseAsync(window); }
    });

    private static StorageService WindowStorage(MainWindow window) =>
        (StorageService)typeof(MainWindow).GetField("_storage", Private)!.GetValue(window)!;

    private static int TabCount(MainWindow window) =>
        ((System.Collections.IDictionary)typeof(MainWindow).GetField("_tabs", Private)!.GetValue(window)!).Count;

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
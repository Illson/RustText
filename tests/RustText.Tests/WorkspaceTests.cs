using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Editing;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WorkspaceTests
{
    [Theory]
    [InlineData(1, 700, 1)]
    [InlineData(20, 700, 20)]
    [InlineData(71, 700, 71)]
    [InlineData(300, 700, 300)]
    [InlineData(300, 1800, 300)]
    [InlineData(10_000_000, 1800, 512)]
    [InlineData(0, 700, 0)]
    [InlineData(4000, 120, 57)]
    [InlineData(20, 1, 0)]
    public void TextMinimapUsesAtMostOneSamplePerDocumentLine(int lineCount, double height, int expected) =>
        Assert.Equal(expected, DocumentMinimap.GetRowCount(lineCount, height));

    [Fact]
    public Task TypingInLargeDocumentUpdatesWatermarkWithoutCopyingTheText() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "");
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.Watermark = "Введите текст";
            await HeadlessTests.WaitForAsync(() => editor.GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Name == "PART_Watermark"));
            var watermark = editor.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Name == "PART_Watermark");
            Assert.True(watermark.IsVisible);
            Assert.Equal(editor.Watermark, watermark.Text);

            editor.Text = string.Concat(Enumerable.Repeat(new string('я', 80) + "\n", 12_000));
            editor.CaretOffset = editor.Document.TextLength;
            editor.TextArea.PerformTextInput("ж");
            Assert.False(watermark.IsVisible);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 4; i++) editor.TextArea.PerformTextInput("ж");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < editor.Document.TextLength * sizeof(char), $"Allocated {allocated} bytes for four edits.");
            Assert.Equal("жжжжж", editor.Document.GetText(editor.CaretOffset - 5, 5));

            editor.Clear();
            Assert.True(watermark.IsVisible);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClosingDetachedWindowRestoresInputInRemainingWindow() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "remaining.txt");
        await File.WriteAllTextAsync(path, "original");
        var primary = await OpenWorkspaceAsync(path);
        MainWindow? detached = null;
        try
        {
            var remainingEditor = Read<TextEditor>(ActiveTab(primary), "Editor");
            Invoke(primary, "NewTab", "detached tab");
            Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
            detached = Assert.IsType<MainWindow>(primary.FindOtherWindow());

            await CloseAsync(detached);

            Assert.True(primary.IsVisible);
            Assert.True(remainingEditor.IsEnabled);
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Fact]
    public Task ClosingWindowReleasesCachedEditorsAndLogPages() => HeadlessTests.RunAsync(async profile =>
    {
        var textPath = Path.Combine(profile, "cached.txt");
        var logPath = Path.Combine(profile, "cached.log");
        await File.WriteAllTextAsync(textPath, "editor to release");
        await File.WriteAllTextAsync(logPath, "[INFO] cached log");
        var catalog = new WorkspaceCatalogStore(profile);
        var target = await catalog.CreateAsync("Other workspace");
        var window = await OpenWorkspaceAsync(textPath);
        try
        {
            var editorTab = ActiveTab(window);
            Assert.NotNull(Property(editorTab, "FileWatch"));
            await CallAsync(window, "OpenSinglePathAsync", logPath, true, null, false);
            var logTab = ActiveTab(window);
            var log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Assert.Empty(Tabs(window));
            Assert.NotNull(Property(editorTab, "Editor"));

            await CloseAsync(window);

            Assert.Null(Property(editorTab, "Editor"));
            Assert.Null(Property(editorTab, "FileWatch"));
            Assert.Empty((IEnumerable<Action>)Property(editorTab, "EditorSubscriptions")!);
            Assert.Null(Property(logTab, "Log"));
            Assert.Empty(LogText(log).Text!);
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Fact]
    public Task ExternalReloadKeepsRecoveryDraftInTheCachedWorkspace() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "external.txt");
        await File.WriteAllTextAsync(path, "original");
        var catalog = new WorkspaceCatalogStore(profile);
        var target = await catalog.CreateAsync("Independent workspace");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var source = ActiveTab(window);
            Read<TextEditor>(source, "Editor").Document.Insert(0, "local ");
            await SwitchKeepingDraftsAsync(window, target.Id);
            await File.WriteAllTextAsync(path, "external");
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(source, "Editor").Text == "external");

            Assert.Empty(Tabs(window));
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var recovery = Assert.Single(Tabs(window), tab => Property(tab, "Path") is null);
            Assert.Equal("local original", Read<TextEditor>(recovery, "Editor").Text);
            Assert.Equal("external", Read<TextEditor>(source, "Editor").Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task OversizedPageRecoveryUsesItsCachedWorkspaceStorage() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "external.log");
        await File.WriteAllTextAsync(path, "original page");
        var catalog = new WorkspaceCatalogStore(profile);
        var target = await catalog.CreateAsync("Independent workspace");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", path, true, null, false);
            var source = ActiveTab(window);
            await Read<LogView>(source, "Log").InitialPageLoad;
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            var recoveredText = new string('x', 64 * 1024 + 1);
            Invoke(window, "PreservePageDraft", source, recoveredText);

            Assert.Empty(Tabs(window));
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var recovery = Assert.Single(Tabs(window), tab => Property(tab, "Path") is null);
            await HeadlessTests.WaitForAsync(() => Property(recovery, "Recovery") is SessionTab);
            var saved = Read<SessionTab>(recovery, "Recovery");
            Assert.Equal(recoveredText, await StorageService.OpenForTesting(profile).LoadDraftAsync(saved));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, 21d, false, 21d)]
    [InlineData(null, null, true, 15d)]
    public Task WorkspaceRestoreUsesAppTextSettingsOrMigratesTheOldSession(
        bool? wordWrap, double? fontSize, bool expectedWrap, double expectedSize) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { WordWrap = wordWrap, FontSize = fontSize, Theme = "neon" });
        await storage.SaveSessionAsync(new SessionState([], Wrap: true, FontSize: 15));
        var path = Path.Combine(profile, "appearance.txt");
        await File.WriteAllTextAsync(path, "workspace text");

        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(Assert.Single(Tabs(window)), "Editor");
            Assert.Equal(expectedWrap, editor.WordWrap);
            Assert.Equal(expectedSize, editor.FontSize);
            var saved = await storage.LoadSettingsAsync();
            Assert.Equal(expectedWrap, saved.WordWrap);
            Assert.Equal(expectedSize, saved.FontSize);
            Assert.Equal("neon", saved.Theme);

            var tools = window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "_Инструменты"));
            var wrap = tools.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Редактор и просмотр"))
                .Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Перенос строк"));
            Assert.Equal(MenuItemToggleType.CheckBox, wrap.ToggleType);
            Assert.Equal(expectedWrap, wrap.IsChecked);
            wrap.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(!expectedWrap, wrap.IsChecked);
            Assert.Equal(!expectedWrap, editor.WordWrap);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("Генератор строк…", "Генератор строк")]
    [InlineData("Сравнить списки…", "Сравнение списков")]
    public Task DataToolKeepsTheEditorUsableAndReopensWithItsInput(string command, string title) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            var item = FormattingCommand(window, command);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var tool = Assert.Single(window.OwnedWindows);
            Assert.Equal(title, tool.Title);
            Assert.False(tool.IsDialog);
            tool.UpdateLayout();
            var input = tool.GetVisualDescendants().OfType<TextBox>().First(box => box.AcceptsReturn && !box.IsReadOnly);
            input.Text = "введено в инструмент";

            window.Activate();
            Press(window, Key.N, RawInputModifiers.Control, PhysicalKey.N);
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            await HeadlessTests.WaitForAsync(() => editor.TextArea.Focus());
            window.KeyTextInput("правка в редакторе");
            Assert.Equal("правка в редакторе", editor.Text);
            editor.SelectAll();
            ApplicationCommands.Copy.Execute(null, editor.TextArea);
            Assert.Equal(editor.Text, await window.Clipboard!.TryGetTextAsync());

            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(tool, Assert.Single(window.OwnedWindows));
            Assert.Equal("введено в инструмент", input.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ComparingListsBlocksCompetingRunsAndResultActions() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            FormattingCommand(window, "Сравнить списки…").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var tool = Assert.Single(window.OwnedWindows);
            tool.UpdateLayout();
            var controls = tool.GetVisualDescendants().ToArray();
            var fields = controls.OfType<TextBox>().Where(box => box.AcceptsReturn && !box.IsReadOnly).ToArray();
            var results = controls.OfType<TabControl>().Single();
            var common = Assert.IsType<TextBox>(Assert.IsType<TabItem>(results.Items[0]).Content);
            var compare = ToolButton("Сравнить");
            var copy = ToolButton("Скопировать результат");
            var open = ToolButton("Открыть во вкладке");
            var actionsBlocked = false;
            compare.PropertyChanged += (_, change) =>
            {
                if (change.Property == InputElement.IsEnabledProperty && !compare.IsEnabled)
                    actionsBlocked = !copy.IsEnabled && !open.IsEnabled;
            };

            fields[0].Text = "shared\nshared\nleft";
            fields[1].Text = "right\nshared";
            Click(compare);
            await HeadlessTests.WaitForAsync(() => common.Text == "shared" && compare.IsEnabled);

            Assert.True(actionsBlocked);
            Assert.True(copy.IsEnabled && open.IsEnabled);
            Click(open);
            Assert.Equal("shared", Read<TextEditor>(ActiveTab(window), "Editor").Text);

            Button ToolButton(string label) => controls.OfType<Button>().Single(button => Equals(button.Content, label));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ShuffleLinesMenuPreservesTheLineScopeAndFileEndings(bool useSelection) => HeadlessTests.RunAsync(async profile =>
    {
        string[] lines = ["prefix", "  строка 🙂", "повтор", "", "\tстрока", "повтор", "suffix"];
        string[] endings = ["\r\n", "\r", "\n", "\r\n", "\r", "\n", useSelection ? "" : "\r\n"];
        var path = Path.Combine(profile, "shuffle.txt");
        var original = WithEndings(lines);
        await File.WriteAllTextAsync(path, original);

        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var normalized = editor.Text;
            var start = editor.Document.GetLineByNumber(2).Offset;
            var end = editor.Document.GetLineByNumber(lines.Length).Offset;
            if (useSelection) editor.Select(start + 1, end - start - 1);
            else editor.CaretOffset = 2;

            var shuffle = FormattingCommand(window, "Перемешать строки");
            editor.IsReadOnly = true;
            shuffle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("Перемешивание строк доступно в обычном редакторе.", window.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Equal(normalized, editor.Text);
            editor.IsReadOnly = false;

            shuffle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => editor.Text != normalized);
            var shuffled = editor.Text;
            var resultLines = shuffled.Split('\n');
            Assert.Equal(lines.Length + (useSelection ? 0 : 1), resultLines.Length);
            Assert.Equal("", resultLines[3]);
            if (useSelection)
            {
                Assert.Equal(lines[0], resultLines[0]);
                Assert.Equal(lines[^1], resultLines[^1]);
                Assert.Equal(start, editor.SelectionStart);
                Assert.Equal(end - start, editor.SelectionLength);
            }
            else
            {
                Assert.Equal("", resultLines[^1]);
                Assert.Equal(0, editor.SelectionLength);
                Assert.Equal(2, editor.CaretOffset);
            }

            Assert.Equal(lines.Order(StringComparer.Ordinal), resultLines.Take(lines.Length).Order(StringComparer.Ordinal));
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            Press(window, Key.Z, RawInputModifiers.Control, PhysicalKey.Z);
            Assert.Equal(normalized, editor.Text);
            editor.Redo();
            Assert.Equal(shuffled, editor.Text);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(WithEndings(resultLines.Take(lines.Length)), await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }

        string WithEndings(IEnumerable<string> rows) =>
            string.Concat(rows.Select((line, index) => line + endings[index]));
    });

    [Theory]
    [InlineData(false, "alpha\r\nALPHA\ralpha\n\nalpha\r\n\n alpha \nalpha", "alpha\r\nALPHA\r\r\n alpha ")]
    [InlineData(true, "same\r\nfirst\r\nsame\rfirst\nSAME\r\nsame\nfirst", "same\r\nfirst\r\nsame\rSAME\r\nfirst")]
    public Task RemoveDuplicatesMenuKeepsTheFirstOccurrenceAndCanBeUndone(bool useSelection, string original, string expected) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "duplicates.txt");
            await File.WriteAllTextAsync(path, original);
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                var normalized = editor.Text;
                var start = editor.Document.GetLineByNumber(2).Offset;
                if (useSelection)
                    editor.Select(start + 1, editor.Document.GetLineByNumber(editor.Document.LineCount).Offset - start - 1);

                var remove = FormattingCommand(window, "Удалить дубликаты");
                remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await HeadlessTests.WaitForAsync(() => editor.Text != normalized);
                Assert.Equal(expected.ReplaceLineEndings("\n"), editor.Text);
                if (useSelection)
                {
                    Assert.Equal(start, editor.SelectionStart);
                    Assert.Equal("first\nsame\nSAME\n", editor.SelectedText);
                }

                remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var status = window.FindControl<TextBlock>("StatusText")!;
                await HeadlessTests.WaitForAsync(() => status.Text == "Дубликаты строк не найдены.");
                Assert.Equal(original, await File.ReadAllTextAsync(path));
                await CallAsync(window, "SaveAsync", false);
                Assert.Equal(expected, await File.ReadAllTextAsync(path));

                Press(window, Key.Z, RawInputModifiers.Control, PhysicalKey.Z);
                Assert.Equal(normalized, editor.Text);
                await CallAsync(window, "SaveAsync", false);
                Assert.Equal(original, await File.ReadAllTextAsync(path));
            }
            finally { await CloseAsync(window); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RemoveDuplicatesRoutesFirstUndoWithOrWithoutInitialFocus(bool focused) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "undo.txt");
            const string original = "a\nb\nb\nc";
            await File.WriteAllTextAsync(path, original);
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                await HeadlessTests.WaitForAsync(() => window.IsActive && editor.TextArea.IsFocused);
                if (!focused)
                {
                    editor.IsEnabled = false;
                    editor.IsEnabled = true;
                    Assert.Null(window.FocusManager!.GetFocusedElement());
                }
                Assert.Equal(focused, editor.TextArea.IsFocused);
                editor.Select(2, 4);
                FormattingCommand(window, "Удалить дубликаты").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await HeadlessTests.WaitForAsync(() => editor.Text == "a\nb\nc");
                await CallAsync(window, "SaveAsync", false);
                Assert.Equal("a\nb\nc", await File.ReadAllTextAsync(path));
                Assert.True(editor.Document.UndoStack.CanUndo);
                Press(window, Key.Z, RawInputModifiers.Control, PhysicalKey.Z);
                Assert.Equal(original, editor.Text);
                Assert.True(editor.TextArea.IsFocused);
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task SavedWorkspaceCopiesTabsAndLayoutAndReusesTheLiveViewAfterSwitching() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "workspace-file.txt");
        await File.WriteAllTextAsync(path, "before");
        var window = await OpenWorkspaceAsync(path);
        MainWindow? reopened = null;
        try
        {
            var fileTab = Assert.Single(Tabs(window));
            var originalEditor = Read<TextEditor>(fileTab, "Editor");
            originalEditor.Document.Insert(originalEditor.Document.TextLength, " + edited");
            Assert.True(Read<bool>(fileTab, "Dirty"));
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            Invoke(window, "NewTab", "editable scratch text");
            var originalDocument = originalEditor.Document;
            var originalGroupCount = Groups(window).Length;

            var create = CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Project copy");
            await KeepDraftsDialogAsync(window);
            await create;
            var createdId = (string)Field(window, "_workspaceId");
            Assert.NotEqual(WorkspaceCatalogStore.DefaultWorkspaceId, createdId);
            Assert.Equal(originalGroupCount, Groups(window).Length);
            Assert.Equal(3, Tabs(window).Count());
            foreach (var tab in Tabs(window).Where(tab => Property(tab, "Deferred") is not null).ToArray())
                await CallAsync(window, "ActivateDeferredAsync", tab);
            Assert.Contains(Tabs(window), tab => Property(tab, "Path")?.Equals(path) == true
                && Read<TextEditor>(tab, "Editor").Text == "before + edited");
            Assert.Contains(Tabs(window), tab => Property(tab, "Path") is null
                && Read<TextEditor>(tab, "Editor").Text == "editable scratch text");

            await SwitchKeepingDraftsAsync(window, WorkspaceCatalogStore.DefaultWorkspaceId);
            var restoredOldFile = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
            Assert.Same(originalDocument, Read<TextEditor>(restoredOldFile, "Editor").Document);
            Assert.Equal(originalGroupCount, Groups(window).Length);
            await SwitchKeepingDraftsAsync(window, createdId);
            Assert.Equal(originalGroupCount, Groups(window).Length);

            await CloseAsync(window);
            reopened = await OpenWorkspaceAsync();
            Assert.Equal(createdId, Field(reopened, "_workspaceId"));
            Assert.Equal(3, Tabs(reopened).Count());
            foreach (var tab in Tabs(reopened).Where(tab => Property(tab, "Deferred") is not null).ToArray())
                await CallAsync(reopened, "ActivateDeferredAsync", tab);
            Assert.Contains(Tabs(reopened), tab => Property(tab, "Path")?.Equals(path) == true
                && Read<TextEditor>(tab, "Editor").Text == "before + edited");
            Assert.Contains(Tabs(reopened), tab => Property(tab, "Path") is null
                && Read<TextEditor>(tab, "Editor").Text == "editable scratch text");
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
            if (reopened is { IsVisible: true }) await CloseAsync(reopened);
        }
    });

    [Fact]
    public Task ClosingThirdWorkspaceCheckpointsLatestSharedDocumentToHiddenWorkspaces() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "shared-hidden.txt");
            await File.WriteAllTextAsync(path, "original");
            var window = await OpenWorkspaceAsync(path);
            try
            {
                await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Workspace A");
                var firstWorkspace = (string)Field(window, "_workspaceId");
                await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Workspace B");
                var activeWorkspace = (string)Field(window, "_workspaceId");

                var allTabs = ((System.Collections.IEnumerable)Invoke(window, "LoadedWorkspaceTabs")!).Cast<object>()
                    .Where(tab => Equals(Property(tab, "Path"), path)).ToArray();
                Assert.Equal(3, allTabs.Length);
                var activeTab = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
                var document = Read<TextEditor>(activeTab, "Editor").Document;
                Assert.All(allTabs, tab => Assert.Same(document, Read<TextEditor>(tab, "Editor").Document));
                foreach (var tab in allTabs) Invoke(window, "SetTabAutoRefresh", tab, false);

                document.Insert(document.TextLength, " + saved");
                await CallAsync(window, "SaveEditorAsync", activeTab, Read<TextEditor>(activeTab, "Editor"), false);
                var savedStamp = Property(activeTab, "Stamp");
                document.Insert(document.TextLength, " + dirty");
                Assert.All(allTabs, tab => Assert.True(Read<bool>(tab, "Dirty")));

                await CloseAsync(window);

                foreach (var workspaceId in new[] { WorkspaceCatalogStore.DefaultWorkspaceId, firstWorkspace, activeWorkspace })
                {
                    var storage = workspaceId == WorkspaceCatalogStore.DefaultWorkspaceId
                        ? StorageService.OpenForTesting(profile)
                        : StorageService.OpenWorkspace(profile, workspaceId, WorkspaceCatalogStore.PrimaryWindowId);
                    var session = await storage.LoadSessionAsync();
                    var savedTab = Assert.Single(session!.Tabs, tab => tab.Path == path);
                    Assert.Equal(savedStamp, savedTab.Stamp);
                    Assert.NotNull(savedTab.DraftRef);
                    var draftPath = storage.GetDraftPath(savedTab);
                    Assert.NotNull(draftPath);
                    Assert.Equal("original + saved + dirty", await File.ReadAllTextAsync(draftPath!));
                }
            }
            finally
            {
                if (window.IsVisible) await CloseAsync(window);
            }
        });

    [Fact]
    public Task DeletingAWorkspaceEvictsCachedEditorsAndUnsubscribesTheirViews() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "deleted-cache.txt");
            await File.WriteAllTextAsync(path, "shared");
            var window = await OpenWorkspaceAsync(path);
            try
            {
                await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Workspace to delete");
                var deletedWorkspace = (string)Field(window, "_workspaceId");
                await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Active workspace");
                var views = (System.Collections.IDictionary)Field(window, "_workspaceViews");
                var deletedView = views[deletedWorkspace]!;
                var deletedTab = ((System.Collections.IDictionary)Property(deletedView, "Tabs")!).Values.Cast<object>()
                    .Single(tab => Equals(Property(tab, "Path"), path));
                var revision = Read<long>(deletedTab, "Revision");

                Invoke(window, "ForgetCachedWorkspaceViews", deletedWorkspace);
                Assert.False(views.Contains(deletedWorkspace));
                Assert.Null(Property(deletedTab, "Editor"));
                var activeTab = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
                Read<TextEditor>(activeTab, "Editor").Document.Insert(0, "changed ");
                Assert.Equal(revision, Read<long>(deletedTab, "Revision"));
            }
            finally
            {
                if (window.IsVisible) await CloseAsync(window);
            }
        });

    [Fact]
    public Task ClosingTabCannotRemoveSameIdFromWorkspaceSwitchedDuringClose() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            const string text = "same id draft";
            Invoke(window, "NewTab", text);
            var original = ActiveTab(window);
            var tabId = Property(original, "Id");
            var create = CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Collision copy");
            await create;
            var copiedWorkspaceId = (string)Field(window, "_workspaceId");
            Assert.NotEqual(WorkspaceCatalogStore.DefaultWorkspaceId, copiedWorkspaceId);

            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var current = Tabs(window).Single(tab => Equals(Property(tab, "Id"), tabId));
            var workspace = Field(window, "_workspace");
            var saveGate = (SemaphoreSlim)Property(workspace, "SaveGate",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            await saveGate.WaitAsync();
            var closing = CallAsync(window, "CloseTabAsync", current);
            try
            {
                await HeadlessTests.WaitForAsync(() => Read<bool>(current, "Closing"));
                await CallAsync(window, "SwitchWorkspaceAsync", copiedWorkspaceId);
                Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, Field(window, "_workspaceId"));
            }
            finally
            {
                saveGate.Release();
            }

            await closing;
            Assert.DoesNotContain(Tabs(window), tab => Equals(Property(tab, "Id"), tabId));

            await CallAsync(window, "SwitchWorkspaceAsync", copiedWorkspaceId);
            var copied = Assert.Single(Tabs(window), tab => Equals(Property(tab, "Id"), tabId));
            if (Property(copied, "Deferred") is not null)
                await CallAsync(window, "ActivateDeferredAsync", copied);
            Assert.Equal(text, Read<TextEditor>(copied, "Editor").Text);
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Fact]
    public Task WorkspaceSwitchBlocksNewCloseAndActivatesItsSelectedDeferredTab() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "switch-pending.txt");
        await File.WriteAllTextAsync(path, "original");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var sourceTab = ActiveTab(window);
            Read<TextEditor>(sourceTab, "Editor").Document.Insert(0, "edited ");
            var create = CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Pending copy");
            await KeepDraftsDialogAsync(window);
            await create;
            var copiedWorkspaceId = (string)Field(window, "_workspaceId");

            await SwitchKeepingDraftsAsync(window, WorkspaceCatalogStore.DefaultWorkspaceId);
            sourceTab = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
            var switching = CallAsync(window, "SwitchWorkspaceAsync", copiedWorkspaceId);
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => dialog.Title == "Переключить рабочее пространство?"));

            await CallAsync(window, "CloseTabAsync", sourceTab);
            Assert.False(Read<bool>(sourceTab, "Closing"));
            Assert.Contains(Tabs(window), tab => ReferenceEquals(tab, sourceTab));
            var dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => item.Title == "Переключить рабочее пространство?");
            Click(dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Оставить черновики")));
            await switching;

            Assert.Equal(copiedWorkspaceId, Field(window, "_workspaceId"));
            var selected = ActiveTab(window);
            Assert.Equal("edited original", Read<TextEditor>(selected, "Editor").Text);
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Fact]
    public Task SavingFromNamedWorkspaceKeepsSharedDefaultWindowsAndCachedViewsInOneCheckpoint() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "shared-default.txt");
            await File.WriteAllTextAsync(path, "shared base");
            var primary = await OpenWorkspaceAsync(path);
            MainWindow? detached = null;
            try
            {
                Invoke(primary, "NewTab", "detached scratch");
                Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
                detached = Read<List<MainWindow>>(Field(primary, "_workspace"), "Windows").Single(window => window != primary);
                var windowId = (string)Field(detached, "_windowId");
                await CallAsync(detached, "OpenPathsAsync", new[] { path }, false, null);
                var primaryTab = Tabs(primary).Single(tab => Equals(Property(tab, "Path"), path));
                var detachedTab = Tabs(detached).Single(tab => Equals(Property(tab, "Path"), path));
                var document = Read<TextEditor>(primaryTab, "Editor").Document;
                Assert.Same(document, Read<TextEditor>(detachedTab, "Editor").Document);
                Invoke(primary, "SetTabAutoRefresh", primaryTab, false);
                Invoke(detached, "SetTabAutoRefresh", detachedTab, false);

                await CallAsync(detached, "CreateWorkspaceFromCurrentAsync", "Named workspace");
                var namedWorkspace = (string)Field(detached, "_workspaceId");
                foreach (var tab in Tabs(detached).Where(tab => Property(tab, "Deferred") is not null).ToArray())
                    await CallAsync(detached, "ActivateDeferredAsync", tab);
                Assert.All(Tabs(detached).Where(tab => Equals(Property(tab, "Path"), path)),
                    tab => Assert.Same(document, Read<TextEditor>(tab, "Editor").Document));
                document.Insert(document.TextLength, " + latest");
                Assert.Contains(Tabs(detached), tab => Equals(Property(tab, "Path"), path) && Read<bool>(tab, "Dirty"));
                await CallAsync(detached, "SaveSessionAsync");

                var defaultStorage = StorageService.OpenForTesting(profile);
                await CallAsync(primary, "SaveSessionAsync");
                var pointer = Path.Combine(defaultStorage.RootDirectory, "session", "latest.json");
                var unchanged = await File.ReadAllTextAsync(pointer);
                await CallAsync(primary, "SaveSessionAsync");
                await CallAsync(detached, "SaveSessionAsync");
                Assert.Equal(unchanged, await File.ReadAllTextAsync(pointer));
                var sharedDefault = await defaultStorage.LoadSessionAsync();
                Assert.Equal(2, sharedDefault!.Tabs.Count(tab => tab.Path == path));
                foreach (var saved in sharedDefault.Tabs.Where(tab => tab.Path == path))
                {
                    Assert.NotNull(saved.DraftRef);
                    Assert.Equal("shared base + latest", await File.ReadAllTextAsync(defaultStorage.GetDraftPath(saved)!));
                }

                var namedStorage = StorageService.OpenWorkspace(profile, namedWorkspace, windowId);
                var namedSession = await namedStorage.LoadSessionAsync();
                Assert.Equal(2, namedSession!.Tabs.Count(tab => tab.Path == path));
                var namedDrafts = namedSession.Tabs.Where(tab => tab.Path == path && tab.DraftRef is not null).ToArray();
                Assert.NotEmpty(namedDrafts);
                foreach (var saved in namedDrafts)
                {
                    Assert.Equal("shared base + latest", await File.ReadAllTextAsync(namedStorage.GetDraftPath(saved)!));
                }
            }
            finally
            {
                if (detached is { IsVisible: true }) await CloseAsync(detached);
                if (primary.IsVisible) await CloseAsync(primary);
            }
        });

    [Fact]
    public Task EmptyStartupLeavesTheLastSavedWorkspaceAvailable() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "kept-session.txt");
        await File.WriteAllTextAsync(path, "saved document");
        var window = await OpenWorkspaceAsync(path);
        MainWindow? empty = null;
        try
        {
            await CallAsync(window, "SaveSessionAsync");
            var storage = StorageService.OpenForTesting(profile);
            await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
            await CloseAsync(window);

            empty = await OpenWorkspaceAsync();
            Assert.Empty(Tabs(empty));
            Assert.True((bool)Field(empty, "_startEmpty"));
            Assert.Null(Field(empty, "_workspaceLoadWarning"));
            var scratch = Assert.IsType<StorageService>(Property(empty, "SessionStorage", Private));
            Assert.NotSame(storage, scratch);
            Assert.False(scratch.HasSessionCheckpoint);
            await CloseAsync(empty);

            var session = await storage.LoadSessionAsync();
            Assert.Equal(path, Assert.Single(session!.Tabs).Path);
            Assert.False(scratch.HasSessionCheckpoint);
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
            if (empty is { IsVisible: true }) await CloseAsync(empty);
        }
    });

    [Fact]
    public Task EmptyStartupHomeSwitchKeepsBothEditorsAndTheirSavedDrafts() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "named draft");
            var named = Read<TextEditor>(ActiveTab(window), "Editor").Document;
            var namedStorage = Assert.IsType<StorageService>(Property(window, "SessionStorage", Private));
            await CallAsync(window, "EnterEmptyStartupAsync");
            Assert.Empty(Tabs(window));
            Invoke(window, "NewTab", "scratch draft");
            var scratch = Read<TextEditor>(ActiveTab(window), "Editor").Document;
            var scratchStorage = Assert.IsType<StorageService>(Property(window, "SessionStorage", Private));

            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.Same(named, Read<TextEditor>(ActiveTab(window), "Editor").Document);
            await CallAsync(window, "EnterEmptyStartupAsync");
            Assert.Same(scratch, Read<TextEditor>(ActiveTab(window), "Editor").Document);

            await CallAsync(window, "SaveSessionAsync");
            var namedTab = Assert.Single((await namedStorage.LoadSessionAsync())!.Tabs);
            var scratchTab = Assert.Single((await scratchStorage.LoadSessionAsync())!.Tabs);
            Assert.Equal("named draft", await namedStorage.LoadDraftAsync(namedTab));
            Assert.Equal("scratch draft", await scratchStorage.LoadDraftAsync(scratchTab));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task EmptyStartupKeepsNewDraftsSeparateAndSameWorkspaceSelectionRestoresSavedSession() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "previous-workspace.txt");
        await File.WriteAllTextAsync(path, "previous workspace content");
        var previous = await OpenWorkspaceAsync(path);
        MainWindow? empty = null;
        MainWindow? restartedEmpty = null;
        try
        {
            await CallAsync(previous, "SaveSessionAsync");
            var primaryStorage = StorageService.OpenForTesting(profile);
            Assert.Equal(path, Assert.Single((await primaryStorage.LoadSessionAsync())!.Tabs).Path);
            await primaryStorage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
            await CloseAsync(previous);

            empty = await OpenWorkspaceAsync();
            Assert.Empty(Tabs(empty));
            Assert.Null(Field(empty, "_workspaceLoadWarning"));
            var scratchStorage = Assert.IsType<StorageService>(Property(empty, "SessionStorage", Private));
            Assert.NotSame(primaryStorage, scratchStorage);

            const string newDraftText = "new draft in the empty window";
            Invoke(empty, "NewTab", newDraftText);
            await CallAsync(empty, "SaveSessionAsync");
            var scratchState = Assert.IsType<SessionState>(await scratchStorage.LoadSessionAsync());
            var savedScratchTab = Assert.Single(scratchState.Tabs);
            Assert.Equal(newDraftText, await scratchStorage.LoadDraftAsync(savedScratchTab));
            Assert.Equal(path, Assert.Single((await primaryStorage.LoadSessionAsync())!.Tabs).Path);

            await CallAsync(empty, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.False((bool)Field(empty, "_startEmpty"));
            Assert.Single(Tabs(empty));
            Assert.Equal(path, Property(ActiveTab(empty), "Path"));
            Assert.Equal("previous workspace content", Read<TextEditor>(ActiveTab(empty), "Editor").Text);
            Assert.Equal(path, Assert.Single((await primaryStorage.LoadSessionAsync())!.Tabs).Path);
            await CloseAsync(empty);

            restartedEmpty = await OpenWorkspaceAsync();
            Assert.Empty(Tabs(restartedEmpty));
            Assert.Null(Field(restartedEmpty, "_workspaceLoadWarning"));
            var closedDraft = Assert.Single(((System.Collections.IEnumerable)Field(restartedEmpty, "_closedTabs")).Cast<SessionTab>(), tab => tab.DraftRef is not null && tab.Path is null);
            Assert.Equal(newDraftText, await ((StorageService)Property(restartedEmpty, "SessionStorage", Private)!).LoadDraftAsync(closedDraft));

            var scratchPointer = Path.Combine(scratchStorage.RootDirectory, "session", "latest.json");
            var pointerBeforeNoOpClose = await File.ReadAllTextAsync(scratchPointer);
            await CloseAsync(restartedEmpty);
            restartedEmpty = await OpenWorkspaceAsync();
            Assert.Equal(pointerBeforeNoOpClose, await File.ReadAllTextAsync(scratchPointer));
            var afterNoOpRestart = Assert.Single(((System.Collections.IEnumerable)Field(restartedEmpty, "_closedTabs")).Cast<SessionTab>(), tab => tab.DraftRef is not null && tab.Path is null);
            await CallAsync(restartedEmpty, "RestoreClosedAsync", afterNoOpRestart);
            Assert.Equal(newDraftText, Read<TextEditor>(ActiveTab(restartedEmpty), "Editor").Text);
            Assert.Equal(path, Assert.Single((await primaryStorage.LoadSessionAsync())!.Tabs).Path);
        }
        finally
        {
            if (previous.IsVisible) await CloseAsync(previous);
            if (empty is { IsVisible: true }) await CloseAsync(empty);
            if (restartedEmpty is { IsVisible: true }) await CloseAsync(restartedEmpty);
        }
    });

    [Fact]
    public Task EmptyStartupPreservesMoreThanOneHundredOpenDraftsAcrossCheckpoints() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var seedWindow = await OpenWorkspaceAsync();
        StorageService scratchStorage;
        try
        {
            scratchStorage = Assert.IsType<StorageService>(Property(seedWindow, "SessionStorage", Private));
            await CloseAsync(seedWindow);
        }
        finally
        {
            if (seedWindow.IsVisible) await CloseAsync(seedWindow);
        }

        const int count = 105;
        var draftText = Enumerable.Range(1, count).ToDictionary(id => (long)id, id => $"draft {id}");
        var tabs = draftText.Keys.Select(id => new SessionTab(id, null, TextEncodingKind.Utf8)).ToList();
        await scratchStorage.SaveSessionAsync(new SessionState(tabs), draftText);

        var empty = await OpenWorkspaceAsync();
        MainWindow? restarted = null;
        try
        {
            Assert.Empty(Tabs(empty));
            Assert.Equal(count, ((System.Collections.IEnumerable)Field(empty, "_closedTabs")).Cast<SessionTab>().Count());
            Invoke(empty, "NewTab", "new scratch draft");
            await CallAsync(empty, "SaveSessionAsync");
            var checkpoint = Assert.IsType<SessionState>(await scratchStorage.LoadSessionAsync());
            Assert.Equal("new scratch draft", await scratchStorage.LoadDraftAsync(checkpoint.Tabs.Single()));
            Assert.Equal(count, checkpoint.ClosedTabs!.Count);
            Assert.Equal("draft 1", await scratchStorage.LoadDraftAsync(checkpoint.ClosedTabs.Single(tab => tab.Id == 1)));
            await CloseAsync(empty);

            restarted = await OpenWorkspaceAsync();
            Assert.Empty(Tabs(restarted));
            Assert.Equal(count + 1, ((System.Collections.IEnumerable)Field(restarted, "_closedTabs")).Cast<SessionTab>().Count());
            var lastRetainedDraft = ((System.Collections.IEnumerable)Field(restarted, "_closedTabs")).Cast<SessionTab>().Single(tab => tab.Id == 105);
            Assert.Equal("draft 105", await scratchStorage.LoadDraftAsync(lastRetainedDraft));
        }
        finally
        {
            if (empty.IsVisible) await CloseAsync(empty);
            if (restarted is { IsVisible: true }) await CloseAsync(restarted);
        }
    });
    [Fact]
    public Task CorruptNamedWorkspaceIsReportedAndItsFilesAreNotOverwritten() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "default-session.txt");
        await File.WriteAllTextAsync(path, "default remains");
        var window = await OpenWorkspaceAsync(path);
        MainWindow? reopened = null;
        try
        {
            await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Project");
            var workspaceId = (string)Field(window, "_workspaceId");
            await CloseAsync(window);

            var workspaceStorage = StorageService.OpenWorkspace(profile, workspaceId, WorkspaceCatalogStore.PrimaryWindowId);
            var pointer = Path.Combine(workspaceStorage.RootDirectory, "session", "latest.json");
            var backupPointer = Path.Combine(workspaceStorage.RootDirectory, "session", "previous.json");
            await File.WriteAllTextAsync(pointer, "missing-checkpoint");
            await File.WriteAllTextAsync(backupPointer, "missing-backup");

            reopened = await OpenWorkspaceAsync();
            Assert.Empty(Tabs(reopened));
            Assert.Contains("не удалось прочитать", reopened.FindControl<TextBlock>("StatusText")!.Text,
                StringComparison.OrdinalIgnoreCase);
            await CloseAsync(reopened);

            Assert.Equal("missing-checkpoint", await File.ReadAllTextAsync(pointer));
            Assert.Equal("missing-backup", await File.ReadAllTextAsync(backupPointer));
            var defaultState = await StorageService.OpenForTesting(profile).LoadSessionAsync();
            Assert.Equal(path, Assert.Single(defaultState!.Tabs).Path);
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
            if (reopened is { IsVisible: true }) await CloseAsync(reopened);
        }
    });

    [Fact]
    public Task ReloadingAnInitiallyUnreadableWorkspaceAllowsAutosaveAndClose() => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Retry workspace");
        var storage = StorageService.OpenWorkspace(profile, workspace.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var snapshot = await storage.SaveSessionAsync(new([new(10, null, TextEncodingKind.Utf8)]),
            new Dictionary<long, string> { [10] = "old note" });
        var window = await OpenWorkspaceAsync();
        MainWindow? reopened = null;
        try
        {
            using (new FileStream(storage.GetDraftPath(snapshot.Tabs[0])!, FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAsync<InvalidDataException>(() => CallAsync(window, "SwitchWorkspaceAsync", workspace.Id));
            Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, Field(window, "_workspaceId"));

            await CallAsync(window, "SwitchWorkspaceAsync", workspace.Id);
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Assert.Equal("old note", editor.Text);
            editor.Text = "autosaved note";
            await CallAsync(window, "SaveSessionAsync");
            var saved = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            Assert.Equal("autosaved note", await storage.LoadDraftAsync(Assert.Single(saved.Tabs)));

            editor.Text = "note saved on close";
            await CloseAsync(window);
            reopened = await OpenWorkspaceAsync();
            Assert.Equal("note saved on close", Read<TextEditor>(ActiveTab(reopened), "Editor").Text);
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
            if (reopened is { IsVisible: true }) await CloseAsync(reopened);
        }
    });

    [Fact]
    public Task UpdateNoticeKeepsEditorActiveAndOpensReleaseNotesOnDemand() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "editor.txt");
        await File.WriteAllTextAsync(path, "text");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.CaretOffset = editor.Text.Length;
            var banner = window.FindControl<Border>("UpdateNotice")!;
            var titleBar = window.FindControl<Border>("TitleBar")!;
            var workspace = window.FindControl<ContentControl>("WorkspaceHost")!;
            window.UpdateLayout();
            var workspaceTop = workspace.Bounds.Y;
            Assert.False(banner.IsVisible);
            var release = new UpdateRelease("2.1.0", "v2.1.0",
                new Uri("https://github.com/Illson/RustText/releases/tag/v2.1.0"),
                new Uri("https://github.com/Illson/RustText/releases/download/v2.1.0/RustText.NET-win-x64.zip"),
                new Uri("https://github.com/Illson/RustText/releases/download/v2.1.0/RustText.NET-win-x64.zip.sha256"),
                123, null, "## Исправлено\n\n- Текст из GitHub.");
            Invoke(window, "PresentUpdate", release);
            window.UpdateLayout();
            Assert.True(banner.IsVisible);
            Assert.Contains(banner, titleBar.GetVisualDescendants());
            Assert.Equal(workspaceTop, workspace.Bounds.Y);
            var caption = window.FindControl<Button>("CaptionMinimize")!;
            var noticeLeft = banner.TranslatePoint(default, titleBar)!.Value.X;
            Assert.True(noticeLeft + banner.Bounds.Width <= caption.TranslatePoint(default, titleBar)!.Value.X);
            Assert.Equal("Обновление 2.1.0", window.FindControl<TextBlock>("UpdateNoticeText")!.Text);
            Assert.Empty(window.OwnedWindows);
            window.KeyTextInput("!");
            Assert.Equal("text!", editor.Text);

            window.FindControl<Button>("UpdateNoticeDismiss")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(banner.IsVisible);
            Invoke(window, "PresentUpdate", release);
            window.FindControl<Button>("UpdateNoticeDetails")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
            await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Text?.Contains("Текст из GitHub.", StringComparison.Ordinal) == true ||
                    block.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run =>
                        run.Text?.Contains("Текст из GitHub.", StringComparison.Ordinal) == true) == true));
            dialog.Width = dialog.MinWidth;
            await HeadlessTests.WaitForAsync(() => dialog.Bounds.Width == dialog.MinWidth);
            dialog.UpdateLayout();
            var hint = dialog.GetVisualDescendants().OfType<TextBlock>()
                .Single(block => block.Text == "Сессия открытых окон сохранится перед перезапуском.");
            var later = DialogButton(dialog, "Позже");
            var restart = DialogButton(dialog, "Скачать и перезапустить");
            Assert.Single(hint.TextLayout.TextLines);
            Assert.True(hint.TranslatePoint(new Point(0, hint.Bounds.Height), later)!.Value.Y <= 0);
            var middle = later.TranslatePoint(new Point(0, later.Bounds.Height / 2), restart)!.Value;
            Assert.InRange(middle.Y, 0, restart.Bounds.Height);
            later.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => !banner.IsVisible);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task UpdateHistoryShowsLateTimeoutInCurrentLanguage() => HeadlessTests.RunAsync(async _ =>
    {
        var originalLanguage = Ui.Language;
        var window = await OpenWorkspaceAsync();
        try
        {
            var history = new TaskCompletionSource<IReadOnlyList<ReleaseNotes>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<CancellationToken, Task<IReadOnlyList<ReleaseNotes>>> fetch = _ => history.Task;
            var pending = (Task<bool>)Invoke(window, "ShowUpdateDialogAsync", window, null, fetch)!;
            var dialog = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
            try
            {
                var error = new TimeoutException(Ui.Text("Истекло время ожидания ответа сервера обновлений."));
                Invoke(window, "ApplyLanguage", "en");
                history.SetException(error);
                await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<Button>()
                    .Any(button => Equals(button.Content, "Retry")));
                var message = dialog.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Text?.StartsWith("Could not load release history.") == true);
                Assert.Equal("Could not load release history. Update server response timed out.", message.Text);
                var manual = dialog.GetVisualDescendants().OfType<Button>()
                    .Single(button => Equals(button.Content, "Download manually from GitHub"));
                Invoke(window, "ApplyLanguage", "ru");
                Assert.Equal("Скачать вручную с GitHub", manual.Content);
                Assert.Equal("Не удалось загрузить историю выпусков. " + error.Message, message.Text);
            }
            finally { dialog.Close(false); }
            Assert.False(await pending);
        }
        finally
        {
            Ui.Initialize(originalLanguage);
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task UpdateHistoryOpensWithoutAvailableUpdateAndRetriesGitHubFailure() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            var requests = 0;
            Func<CancellationToken, Task<IReadOnlyList<ReleaseNotes>>> fetch = _ =>
            {
                if (++requests == 1)
                    throw new HttpRequestException("GitHub недоступен");
                return Task.FromResult<IReadOnlyList<ReleaseNotes>>([
                    new("2.8.13", new Uri("https://github.com/Illson/RustText/releases/tag/v2.8.13"),
                        "## Цветные и закреплённые вкладки\n\n[Скачать ZIP](https://example.com/download)"),
                    new("2.8.12", new Uri("https://github.com/Illson/RustText/releases/tag/v2.8.12"),
                        "**[Скачать RustText для Windows x64](https://example.com/download)**\r\n\r\nРаспакуйте ZIP и запустите `rusttext.exe`.\r\n\r\n### Что нового\r\n\r\n- Вкладки переносятся на следующий ряд. По умолчанию виден один ряд."),
                    new("2.8.6", new Uri("https://github.com/Illson/RustText/releases/tag/v2.8.6"),
                        "## Что нового\n\n- **Списки команд в CMD и PowerShell.** Вставьте команды по одной на строку."),
                    new("2.7.0", new Uri("https://github.com/Illson/RustText/releases/tag/v2.7.0"),
                        "## Что нового\n\nПри наборе курсор плавно мигает в паузах."),
                    new("0.2.1", new Uri("https://github.com/Illson/RustText/releases/tag/v0.2.1"), null)
                ]);
            };
            var pending = (Task<bool>)Invoke(window, "ShowUpdateDialogAsync", window, null, fetch)!;
            var dialog = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
            await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<Button>()
                .Any(button => Equals(button.Content, "Повторить")));
            var retry = dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Повторить"));
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<Expander>().Count() == 5);
            var versions = dialog.GetVisualDescendants().OfType<Expander>().ToArray();
            Assert.Equal(new[]
            {
                "2.8.13    Цветные и закреплённые вкладки",
                "2.8.12    Вкладки переносятся на следующий ряд",
                "2.8.6    Списки команд в CMD и PowerShell",
                "2.7.0    При наборе курсор плавно мигает в паузах",
                "0.2.1"
            }, versions.Select(item => Assert.IsType<TextBlock>(item.Header).Text));
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Скачать и перезапустить"));
            versions[^1].IsExpanded = true;
            await HeadlessTests.WaitForAsync(() => versions[^1].GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text == "Описание изменений пока не опубликовано."));
            dialog.Close(false);
            Assert.False(await pending);
            Assert.Equal(2, requests);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RecentLogKeepsItsTargetWhenSelectionChanges() => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first.log");
        var second = Path.Combine(profile, "second.log");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", second, true, null);
            var selected = ActiveTab(window);
            var storage = Field(window, "_storage");
            var gate = (SemaphoreSlim)typeof(StorageService).GetField("_recentGate", Private)!.GetValue(storage)!;
            await gate.WaitAsync();
            Task opening;
            try
            {
                opening = CallAsync(window, "OpenRecentAsync", new RecentFileEntry(first, TextEncodingKind.Utf8, true));
                Invoke(window, "Select", selected);
            }
            finally { gate.Release(); }
            await opening;

            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            await EditLogPageAsync(log, "edited second");
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("first", await File.ReadAllTextAsync(first));
            Assert.Equal("edited second", await File.ReadAllTextAsync(second));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AutoDetectedLogEncodingSurvivesHistoryAndRestart() => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "Первая строка";
        var path = Path.Combine(profile, "utf16.log");
        await File.WriteAllTextAsync(path, text, System.Text.Encoding.Unicode);
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            var recent = Assert.Single(await StorageService.OpenForTesting(profile).GetRecentFilesAsync());
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "RestoreLastClosedAsync");
            await AssertPageTextAsync();
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "OpenRecentAsync", recent);
            await AssertPageTextAsync();
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            await AssertPageTextAsync();
        }
        finally { if (window.IsVisible) await CloseAsync(window); }

        async Task AssertPageTextAsync()
        {
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal(text, LogText(log).Text);
        }
    });

    [Fact]
    public Task RestoredFileAboveEditorLimitStaysEditableByPage() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "growing.txt");
        await File.WriteAllTextAsync(path, "first row\n");
        var window = await OpenWorkspaceAsync(path);
        await CloseAsync(window);
        using (var file = File.OpenWrite(path)) file.SetLength(DocumentFiles.MaximumDocumentBytes + 1);
        window = await OpenWorkspaceAsync();
        try
        {
            var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            await log.InitialPageLoad;
            Assert.StartsWith("first row", PageEditor(log).Text);
            Assert.False(log.IsReadOnly);
        }
        finally { await CloseAsync(window); }
    });


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ShellSearchNavigatesOutputAndPreservesTheCommandDraft(bool powerShell) => HeadlessTests.RunAsync(async _ =>
    {
        const string server = "host-27.example.test";
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenShellAsync", powerShell ? ShellKind.PowerShell : ShellKind.Cmd);
            var shell = Read<ShellTab>(ActiveTab(window), "Shell");
            var output = shell.Output;
            await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
            var command = Assert.Single(shell.GetVisualDescendants().OfType<TextBox>());
            shell.FocusInput();
            // Ctrl+Enter keeps the command itself out of the transcript.
            command.Text = powerShell
                ? $"Write-Output 'Target: TERMSRV/{server}', 'Backup: {server}'"
                : $"echo Target: TERMSRV/{server}&echo Backup: {server}";
            Press(window, Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter);
            await HeadlessTests.WaitForAsync(() => output.Text.Contains($"Backup: {server}"));
            command.Text = $"ping {server}";

            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput(server);
            var status = (TextBlock)Field(window, "_searchStatus");
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 2" && output.SelectedText == server);
            Assert.True(((TextBox)Field(window, "_searchInput")).IsFocused);
            Assert.Equal(output.Text.IndexOf(server, StringComparison.Ordinal), output.SelectionStart);
            Assert.Equal(2, shell.Highlights.Ranges.Count);
            Assert.Equal((output.SelectionStart, server.Length), shell.Highlights.Current);
            Assert.True(output.IsReadOnly);
            Assert.False(((Button)Field(window, "_findAll")).IsEnabled);

            Press(window, Key.F3, RawInputModifiers.None, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => output.SelectionStart == output.Text.LastIndexOf(server, StringComparison.Ordinal));
            Press(window, Key.F3, RawInputModifiers.Shift, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => output.SelectionStart == output.Text.IndexOf(server, StringComparison.Ordinal));
            ((TextBox)Field(window, "_replacement")).Text = "changed";
            await CallAsync(window, "ReplaceAsync", true);
            Assert.Equal(server, output.SelectedText);
            Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.Null(shell.Highlights.Pattern);
            Assert.True(command.IsFocused);
            Assert.Equal($"ping {server}", command.Text);

            Press(window, Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
            Assert.Equal(command.Text, command.SelectedText);
            Press(window, Key.F3, RawInputModifiers.None, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => output.SelectionStart == output.Text.LastIndexOf(server, StringComparison.Ordinal));
            Assert.Same(output.TextArea, window.FocusManager?.GetFocusedElement());
            // AvaloniaEdit shares key bindings across headless dispatchers. Route Copy to the focused area.
            ApplicationCommands.Copy.Execute(null, output.TextArea);
            Assert.Equal(server, await window.Clipboard!.TryGetTextAsync());
            Assert.Equal($"ping {server}", command.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ShellSearchRevealsOffscreenMatchesInBothDirections(bool fromList) => HeadlessTests.RunAsync(async _ =>
    {
        const string marker = "probehost";
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenShellAsync", ShellKind.Cmd);
            var shell = Read<ShellTab>(ActiveTab(window), "Shell");
            var output = shell.Output;
            await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
            shell.SetAppearance(14, false, null);
            shell.FocusInput();
            var command = Assert.Single(shell.GetVisualDescendants().OfType<TextBox>());
            command.Text = $"echo {marker} one&echo {new string('x', 500)}{marker} two";
            Press(window, Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter);
            await HeadlessTests.WaitForAsync(() => output.Text.Contains($"{marker} two") && output.Text.TrimEnd().EndsWith('>'));

            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput(marker);
            var results = (ListBox)Field(window, "_searchResults");
            var first = output.Text.IndexOf(marker, StringComparison.Ordinal);
            var second = output.Text.LastIndexOf(marker, StringComparison.Ordinal);
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 2 && output.SelectionStart == first);
            if (fromList) ClickSecondResult();
            else Press(window, Key.F3, RawInputModifiers.None, PhysicalKey.F3);
            await AssertVisibleAsync(second);
            Press(window, Key.F3, RawInputModifiers.Shift, PhysicalKey.F3);
            await AssertVisibleAsync(first);
            if (fromList)
            {
                ClickSecondResult();
                Assert.Equal(second, output.SelectionStart);
                await AssertVisibleAsync(second);
                Click(shell.GetVisualDescendants().OfType<Button>().Single(button =>
                    button.Content is string title && title.EndsWith("Конец", StringComparison.Ordinal)));
                Assert.Equal(0, output.SelectionLength);
                ClickSecondResult();
                Assert.Equal(marker, output.SelectedText);
                await AssertVisibleAsync(second);
            }

            void ClickSecondResult()
            {
                window.UpdateLayout();
                var item = (ListBoxItem)results.Items[1]!;
                var point = item.TranslatePoint(new Point(34, item.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }

            async Task AssertVisibleAsync(int offset)
            {
                await HeadlessTests.WaitForAsync(() => output.SelectionStart == offset);
                window.UpdateLayout();
                Assert.Equal(marker, output.SelectedText);
                Assert.True(output.TextArea.IsFocused);
                var view = output.TextArea.TextView;
                var start = new TextViewPosition(output.Document.GetLocation(offset));
                var end = new TextViewPosition(output.Document.GetLocation(offset + marker.Length));
                Assert.InRange(view.GetVisualPosition(start, VisualYPosition.LineMiddle).X - view.ScrollOffset.X, 0, view.Bounds.Width);
                Assert.InRange(view.GetVisualPosition(end, VisualYPosition.LineMiddle).X - view.ScrollOffset.X, 0, view.Bounds.Width);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(1, false, "automatic")]
    [InlineData(4, false, "automatic")]
    [InlineData(4, true, "automatic")]
    [InlineData(4, false, "otherTab")]
    [InlineData(4, false, "expand")]
    [InlineData(4, false, "scrollAway")]
    public Task ShellSearchKeepsFirstMatchVisibleWhenResultsResizeOutput(int hits, bool compact, string action) => HeadlessTests.RunAsync(async profile =>
    {
        const string marker = "probehost";
        if (compact) await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
        var window = await OpenWorkspaceAsync();
        try
        {
            if (compact)
            {
                window.Width = 760;
                window.Height = 360;
            }
            await CallAsync(window, "OpenShellAsync", ShellKind.Cmd);
            var shell = Read<ShellTab>(ActiveTab(window), "Shell");
            var output = shell.Output;
            await HeadlessTests.WaitForAsync(() => output.Text.TrimEnd().EndsWith('>'));
            shell.SetAppearance(14, false, null);
            shell.FocusInput();
            var input = Assert.Single(shell.GetVisualDescendants().OfType<TextBox>());
            input.Text = "for /L %i in (1,1,120) do @echo Line%i";
            Press(window, Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter);
            await HeadlessTests.WaitForAsync(() => output.Text.Contains("Line120") && output.Text.TrimEnd().EndsWith('>'));
            // A prompt on the next line leaves even a single hit under the expanding results list.
            input.Text = $"echo {new string('x', 500)}{string.Join(" ", Enumerable.Repeat(marker, hits))}"
                + (hits == 1 ? "&set /p answer=Continue?" : "");
            Press(window, Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter);
            await HeadlessTests.WaitForAsync(() => output.Text.Contains(marker)
                && output.Text.TrimEnd().EndsWith(hits == 1 ? "Continue?" : ">", StringComparison.Ordinal));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

            if (action == "otherTab")
            {
                Invoke(window, "NewTab", "other");
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var results = (ListBox)Field(window, "_searchResults");
            var toggle = window.FindControl<Border>("PanelHost")!.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Content is string label && label.StartsWith("Список", StringComparison.Ordinal));
            if (action is "expand" or "scrollAway") Click(toggle);
            if (action == "otherTab") ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            window.KeyTextInput(marker);
            await HeadlessTests.WaitForAsync(() => results.ItemCount == hits);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (action == "otherTab")
            {
                ClickAtCenter(window, Assert.IsType<ListBoxItem>(results.ContainerFromIndex(0)));
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(output.TextArea.IsFocused);
            }
            else Assert.True(((TextBox)Field(window, "_searchInput")).IsFocused);
            if (action is "expand" or "scrollAway")
            {
                Assert.False(results.IsVisible);
                Assert.Equal(marker, output.SelectedText);
                if (action == "scrollAway")
                {
                    window.MouseWheel(output.TranslatePoint(new Point(120, 100), window)!.Value, new Vector(0, 100));
                    window.UpdateLayout();
                    Assert.InRange(output.VerticalOffset, 0, 1);
                }
                ClickAtCenter(window, toggle);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(results.IsVisible);
                Assert.True(toggle.IsFocused);
                if (action == "scrollAway")
                {
                    Assert.InRange(output.VerticalOffset, 0, 1);
                    return;
                }
            }
            Assert.Equal(marker, output.SelectedText);
            Assert.Equal(output.Text.IndexOf(marker, StringComparison.Ordinal), output.SelectionStart);
            var view = output.TextArea.TextView;
            var start = new TextViewPosition(output.Document.GetLocation(output.SelectionStart));
            var end = new TextViewPosition(output.Document.GetLocation(output.SelectionStart + marker.Length));
            var topLeft = view.GetVisualPosition(start, VisualYPosition.LineTop) - view.ScrollOffset;
            var bottomRight = view.GetVisualPosition(end, VisualYPosition.LineBottom) - view.ScrollOffset;
            Assert.InRange(topLeft.X, 0, view.Bounds.Width);
            Assert.InRange(topLeft.Y, 0, view.Bounds.Height);
            Assert.InRange(bottomRight.X, 0, view.Bounds.Width);
            Assert.InRange(bottomRight.Y, 0, view.Bounds.Height);
            Assert.True(view.TranslatePoint(bottomRight, window)!.Value.Y <= window.FindControl<Border>("PanelHost")!.Bounds.Top);

            if (compact)
            {
                Assert.True(window.FindControl<Border>("ToolbarHost")!.IsVisible);
                var compactHeight = results.Bounds.Height;
                Assert.InRange(compactHeight, 32, 48);
                window.Height = 700;
                await HeadlessTests.WaitForAsync(() => results.Bounds.Height > compactHeight);
                window.Height = 360;
                await HeadlessTests.WaitForAsync(() => results.Bounds.Height == compactHeight);
                Invoke(window, "NewTab", "other");
                Assert.Equal(112, results.MaxHeight);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ShellSearchClosingDuringEnterPreservesDraft(bool mouse, bool releaseFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenShellAsync", ShellKind.Cmd);
            var shell = Read<ShellTab>(ActiveTab(window), "Shell");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.TrimEnd().EndsWith('>'));
            var input = Assert.Single(shell.GetVisualDescendants().OfType<TextBox>());
            shell.FocusInput();
            input.Text = "echo draft";
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("not-present");
            Assert.True(((TextBox)Field(window, "_searchInput")).IsFocused);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            if (releaseFirst) window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            if (mouse)
                ClickAtCenter(window, window.FindControl<Border>("PanelHost")!.GetVisualDescendants()
                    .OfType<Button>().Single(button => Equals(button.Content, "×")));
            else Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.True(input.IsFocused);
            if (!releaseFirst) Press(window, Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
            Assert.Equal("echo draft", input.Text);
            Assert.DoesNotContain("echo draft", shell.Output.Text);
            Assert.Empty(await StorageService.OpenForTesting(profile).LoadShellHistoryAsync(ShellKind.Cmd, CancellationToken.None));

            Press(window, Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("echo draft"));
        }
        finally { await CloseAsync(window); }
    });

    private static void ClickAtCenter(Window window, Control control)
    {
        window.UpdateLayout();
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    [Fact]
    public Task ShellSearchRestoresOutputFocusAfterExit() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenShellAsync", ShellKind.Cmd);
            var shell = Read<ShellTab>(ActiveTab(window), "Shell");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains('>'));
            var command = Assert.Single(shell.GetVisualDescendants().OfType<TextBox>());
            shell.FocusInput();
            command.Text = "exit 0";
            Press(window, Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
            await HeadlessTests.WaitForAsync(() => !command.IsEnabled);

            shell.Output.TextArea.Focus();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("exit");
            await HeadlessTests.WaitForAsync(() => shell.Output.SelectedText == "exit");
            Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.Same(shell.Output.TextArea, window.FocusManager?.GetFocusedElement());
            Assert.Equal("exit", shell.Output.SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ShellSearchAcrossTabsRejectsStaleOutputOffsets() => HeadlessTests.RunAsync(async _ =>
    {
        const string server = "host-27.example.test";
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenShellAsync", ShellKind.Cmd);
            var tab = ActiveTab(window);
            var shell = Read<ShellTab>(tab, "Shell");
            var output = shell.Output;
            await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
            output.Document.Insert(output.Document.TextLength, $"Target: TERMSRV/{server}\n");
            Invoke(window, "NewTab", "other");
            var other = ActiveTab(window);
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = server;
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            Assert.Single(results.Items);

            var burst = string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", 250));
            typeof(ShellTab).GetMethod("Append", Private)!.Invoke(shell, [burst + $"Latest: {server}\n"]);
            Assert.DoesNotContain("TERMSRV/", output.Text);
            results.SelectedIndex = 0;
            var status = (TextBlock)Field(window, "_searchStatus");
            Assert.Equal("Текст изменился. Повторите поиск.", status.Text);
            Assert.Same(other, ActiveTab(window));
            await CallAsync(window, "FindAsync");
            Assert.Contains("неполные", status.Text);
            results.SelectedIndex = 0;
            Assert.Same(tab, ActiveTab(window));
            Assert.Equal(server, output.SelectedText);
            Assert.True(output.TextArea.IsFocused);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SearchAllTabsIncludesAndOpensMatchingLogRows() => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "messages.log");
        var textPath = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(logPath, "unrelated\nlog marker\n");
        await File.WriteAllTextAsync(textPath, "text marker");
        var window = await OpenWorkspaceAsync(logPath, textPath);
        try
        {
            var logTab = Tabs(window).Single(tab => Read<string>(tab, "Path") == logPath);
            var log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "marker";
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            Assert.Equal("Найдено 2", ((TextBlock)Field(window, "_searchStatus")).Text);
            results.SelectedItem = Assert.Single(results.Items.OfType<ListBoxItem>(), item =>
                item.Content!.ToString()!.Contains("log marker", StringComparison.Ordinal));
            await HeadlessTests.WaitForAsync(() => ReferenceEquals(ActiveTab(window), logTab)
                && LogText(log).SelectedText == "marker");
            var minimap = Assert.Single(log.GetVisualDescendants().OfType<LogView.LogMinimap>());
            Assert.NotEmpty(HeadlessTests.FindColorRows(minimap, 6, FocusTheme.CurrentMatchMarker.Color));
            Invoke(window, "CloseSearchPanel");
            window.UpdateLayout();
            Assert.Empty(HeadlessTests.FindColorRows(minimap, 6, FocusTheme.CurrentMatchMarker.Color));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AllTabsSearchRecountsAfterInactiveEditorRefresh() => HeadlessTests.RunAsync(async profile =>
    {
        var otherPath = Path.Combine(profile, "other.txt");
        var sourcePath = Path.Combine(profile, "source.txt");
        await File.WriteAllTextAsync(otherPath, "other needle");
        await File.WriteAllTextAsync(sourcePath, "source needle");
        var window = await OpenWorkspaceAsync(otherPath, sourcePath);
        try
        {
            var source = ActiveTab(window);
            var other = Tabs(window).Single(tab => Read<string>(tab, "Path") == otherPath);
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            var status = (TextBlock)Field(window, "_searchStatus");
            Assert.Equal(2, results.ItemCount);
            Invoke(window, "Select", other);

            File.WriteAllText(sourcePath, "changed");
            await CallAsync(window, "RefreshEditorFileAsync", source, Property(source, "FileWatch"), 0);
            Assert.Equal("changed", Read<TextEditor>(source, "Editor").Text);
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 1");
            var item = Assert.Single(results.Items.OfType<ListBoxItem>());
            Assert.Contains("other needle", item.Content!.ToString());
            Assert.Same(other, ActiveTab(window));
            Invoke(window, "Select", source);
            var highlights = Read<SearchHighlights>(source, "Highlights");
            Assert.Empty(highlights.Ranges);
            Assert.Null(highlights.Current);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AllTabsSearchRecountsAfterUndoableInactiveEditorRefresh() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var sourcePath = Path.Combine(profile, "undo-source.txt");
        var otherPath = Path.Combine(profile, "undo-other.txt");
        await File.WriteAllTextAsync(sourcePath, "source needle");
        await File.WriteAllTextAsync(otherPath, "other needle");
        var window = await OpenWorkspaceAsync(sourcePath, otherPath);
        try
        {
            var source = Tabs(window).Single(tab => Read<string>(tab, "Path") == sourcePath);
            var other = Tabs(window).Single(tab => Read<string>(tab, "Path") == otherPath);
            Invoke(window, "Select", source);
            var editor = Read<TextEditor>(source, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");
            Invoke(window, "Select", other);
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            var status = (TextBlock)Field(window, "_searchStatus");
            Assert.Equal(2, results.ItemCount);

            await File.WriteAllTextAsync(sourcePath, "changed");
            await CallAsync(window, "RefreshEditorFileAsync", source, Property(source, "FileWatch"), 0);
            Assert.Equal("changed", Read<TextEditor>(source, "Editor").Text);
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 1");
            var item = Assert.Single(results.Items.OfType<ListBoxItem>());
            Assert.Contains("other needle", item.Content!.ToString());
            Assert.Same(other, ActiveTab(window));
            Invoke(window, "Select", source);
            Assert.Empty(Read<SearchHighlights>(source, "Highlights").Ranges);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AllTabsSearchFollowsAnInactiveLogBackToTheEditor(bool holdCheckpoint) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "messages.log");
        var other = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(path, "unrelated\nlog marker\n");
        await File.WriteAllTextAsync(other, "text marker");
        var window = await OpenWorkspaceAsync(path, other);
        try
        {
            var tab = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            await Read<LogView>(tab, "Log").InitialPageLoad;
            var active = ActiveTab(window);
            Assert.NotSame(tab, active);
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "marker";
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            Assert.Equal(2, results.ItemCount);
            var previous = LogMatch();

            var gate = (SemaphoreSlim)Property(Field(window, "_workspace"), "SaveGate",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            if (holdCheckpoint) await gate.WaitAsync();
            var switching = CallAsync(window, "ToggleLogModeAsync", tab);
            try
            {
                if (!holdCheckpoint) await switching;
                // The editor is already attached while the session checkpoint is still pending.
                await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor && results.ItemCount > 0);
                Assert.Equal(2, results.ItemCount);
            }
            finally
            {
                if (holdCheckpoint) gate.Release();
                await switching;
            }
            Assert.Same(active, ActiveTab(window));
            var current = LogMatch();
            Assert.NotSame(previous, current);
            results.SelectedItem = current;
            Assert.Same(tab, ActiveTab(window));
            Assert.Equal("marker", Read<TextEditor>(tab, "Editor").SelectedText);

            ListBoxItem LogMatch() => Assert.Single(results.Items.OfType<ListBoxItem>(),
                item => item.Content!.ToString()!.Contains("log marker", StringComparison.Ordinal));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AllTabsSearchReleasesTheEditorSnapshotWhenRefreshSwitchesToPages() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var otherPath = Path.Combine(profile, "other.txt");
            var sourcePath = Path.Combine(profile, "source.txt");
            await File.WriteAllTextAsync(otherPath, "other needle");
            await File.WriteAllTextAsync(sourcePath, "source needle");
            var window = await OpenWorkspaceAsync(otherPath, sourcePath);
            try
            {
                var source = ActiveTab(window);
                Invoke(window, "OpenSearchPanel", false);
                ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
                ((TextBox)Field(window, "_searchInput")).Text = "needle";
                await CallAsync(window, "FindAsync");
                await CallAsync(window, "NavigateSearchAsync", false);
                var results = (ListBox)Field(window, "_searchResults");
                Assert.Equal(2, results.ItemCount);
                Assert.Same(Read<TextEditor>(source, "Editor").Document.Version,
                    ((SearchSnapshot)Field(window, "_searchSnapshot")).Version);

                File.WriteAllText(sourcePath, new string('x', OpenedFileText.MaxEditorLineLength + 1));
                await CallAsync(window, "RefreshEditorFileAsync", source, Property(source, "FileWatch"), 0);

                Assert.True(Read<LogView>(source, "Log").EditsPagesByDefault);
                Assert.Null(Field(window, "_searchSnapshot"));
                var status = (TextBlock)Field(window, "_searchStatus");
                await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 1");
                var item = Assert.Single(results.Items.OfType<ListBoxItem>());
                Assert.Contains("other needle", item.Content!.ToString());
                Assert.Same(source, ActiveTab(window));
                Assert.Null(Field(window, "_searchSnapshot"));
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task PendingSearchRestartsWhenTheActiveEditorIsReplaced() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-refresh.txt");
        await File.WriteAllTextAsync(path, "old needle");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            Invoke(window, "SetTabAutoRefresh", tab, false);
            await File.WriteAllTextAsync(path, "new needle needle");
            var loaded = await OpenedFileText.ReadRefreshAsync(path, null, Read<FileStamp>(tab, "Stamp"),
                true, Thread.CurrentThread, default);
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            var pending = CallAsync(window, "FindAsync");
            Assert.False(pending.IsCompleted);
            // Apply the watcher result in this dispatcher turn, before the old scan can publish.
            Invoke(window, "ReplaceDiskView", tab, loaded.Document, loaded.Stamp, loaded.Format, null, null);
            await pending;

            var status = (TextBlock)Field(window, "_searchStatus");
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 2");
            var items = ((ListBox)Field(window, "_searchResults")).Items.OfType<ListBoxItem>().ToArray();
            Assert.Equal(2, items.Length);
            Assert.All(items, item => Assert.Contains("new needle", item.Content!.ToString()));
            Assert.Same(loaded.Document!.Version, ((SearchSnapshot)Field(window, "_searchSnapshot")).Version);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingAllTabsSearchResultReleasesItsNavigationSnapshot(bool unloadFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var resultPath = Path.Combine(profile, "result.txt");
        var sourcePath = Path.Combine(profile, "source.txt");
        await File.WriteAllTextAsync(resultPath, "other needle\n");
        await File.WriteAllTextAsync(sourcePath, "source needle\n");
        var window = await OpenWorkspaceAsync(resultPath, sourcePath);
        try
        {
            var source = ActiveTab(window);
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            results.SelectedItem = Assert.Single(results.Items.OfType<ListBoxItem>(), item =>
                item.Content!.ToString()!.Contains("other needle", StringComparison.Ordinal));
            var result = ActiveTab(window);
            Assert.Equal(resultPath, Read<string>(result, "Path"));
            await CallAsync(window, "NavigateSearchAsync", false);
            Assert.Same(source, Field(window, "_searchTab"));
            var snapshot = (SearchSnapshot)Field(window, "_searchSnapshot");
            Assert.Same(Read<TextEditor>(result, "Editor").Document.Version, snapshot.Version);
            Assert.True(snapshot.Text.IsValueCreated);

            if (unloadFirst)
            {
                Invoke(window, "Select", source);
                result.GetType().GetProperty("LastWorked")!.SetValue(result, DateTimeOffset.Now.AddMinutes(-10));
                await CallAsync(window, "UnloadIdleEditorsAsync");
                Assert.Null(Property(result, "Editor"));
                Assert.IsType<SessionTab>(Property(result, "Deferred"));
                Assert.Null(Field(window, "_searchSnapshot"));
                Assert.Null(Field(window, "_searchFocus"));
                Assert.Contains("source needle", Assert.Single(results.Items.OfType<ListBoxItem>()).Content!.ToString());
            }

            await CallAsync(window, "CloseTabAsync", result);
            Assert.Same(source, Assert.Single(Tabs(window)));
            Assert.Null(Field(window, "_searchSnapshot"));
            var editor = Read<TextEditor>(source, "Editor");
            editor.Select(0, 0);
            await CallAsync(window, "NavigateSearchAsync", false);
            Assert.Equal("needle", editor.SelectedText);
            Assert.Same(editor.Document.Version, ((SearchSnapshot)Field(window, "_searchSnapshot")).Version);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task UnloadingAllTabsSearchSourcePreservesPendingBackwardNavigationInResultTab() => HeadlessTests.RunAsync(async profile =>
    {
        var resultPath = Path.Combine(profile, "result.txt");
        var sourcePath = Path.Combine(profile, "source.txt");
        const string row = "hit here\n";
        const int rows = 20_000;
        await File.WriteAllTextAsync(resultPath, string.Concat(Enumerable.Repeat(row, rows)));
        await File.WriteAllTextAsync(sourcePath, "source\n");
        var window = await OpenWorkspaceAsync(resultPath, sourcePath);
        try
        {
            var source = ActiveTab(window);
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "h.t";
            await CallAsync(window, "FindAsync");
            ((ListBox)Field(window, "_searchResults")).SelectedIndex = 0;
            var result = ActiveTab(window);
            var editor = Read<TextEditor>(result, "Editor");
            Assert.Equal(resultPath, Read<string>(result, "Path"));
            Assert.Equal("hit", editor.SelectedText);
            Assert.Same(source, Field(window, "_searchTab"));
            source.GetType().GetProperty("LastWorked")!.SetValue(source, DateTimeOffset.Now.AddMinutes(-10));

            var pending = CallAsync(window, "NavigateSearchAsync", true);
            Assert.False(pending.IsCompleted);
            await CallAsync(window, "UnloadIdleEditorsAsync");
            await pending;

            Assert.IsType<SessionTab>(Property(source, "Deferred"));
            Assert.Equal((rows - 1) * row.Length, editor.SelectionStart);
            Assert.Equal("hit", editor.SelectedText);
            Assert.Same(editor.Document.Version, ((SearchSnapshot)Field(window, "_searchSnapshot")).Version);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ClosingATabBeyondTheSearchPreviewClearsTheTotalOnlyForHits(bool hasHit) => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = Path.Combine(profile, "first.txt");
        var lastPath = Path.Combine(profile, "last.txt");
        await File.WriteAllTextAsync(firstPath, string.Concat(Enumerable.Repeat("first needle\n", hasHit ? 100 : 101)));
        await File.WriteAllTextAsync(lastPath, hasHit ? "last needle\n" : "no match\n");
        var window = await OpenWorkspaceAsync(firstPath, lastPath);
        try
        {
            var last = ActiveTab(window);
            Assert.Equal(lastPath, Read<string>(last, "Path"));
            Invoke(window, "Select", Tabs(window).Single(tab => Equals(Property(tab, "Path"), firstPath)));
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            var status = (TextBlock)Field(window, "_searchStatus");
            var results = (ListBox)Field(window, "_searchResults");
            Assert.Equal("Найдено 101", status.Text);
            Assert.NotNull(ToolTip.GetTip(status));
            Assert.Equal(100, results.Items.Count);
            Assert.All(results.Items.OfType<ListBoxItem>(), item => Assert.Contains("first needle", item.Content!.ToString()));

            await CallAsync(window, "CloseTabAsync", last);

            Assert.Equal(hasHit ? "" : "Найдено 101", status.Text);
            Assert.Equal(!hasHit, ToolTip.GetTip(status) is not null);
            Assert.Equal(100, results.Items.Count);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task LogMinimapShowsLocalSearchHitAfterAnAllTabHit() => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "search-handoff.log");
        var textPath = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(logPath, "firstmatch\n" + string.Concat(Enumerable.Repeat("other row\n", 250)) + "lastmatch\n");
        await File.WriteAllTextAsync(textPath, "notes");
        var window = await OpenWorkspaceAsync(logPath, textPath);
        try
        {
            var logTab = Tabs(window).Single(tab => Read<string>(tab, "Path") == logPath);
            var log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "firstmatch";
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            results.SelectedItem = Assert.Single(results.Items.OfType<ListBoxItem>());
            await HeadlessTests.WaitForAsync(() => ReferenceEquals(ActiveTab(window), logTab)
                && LogText(log).SelectedText == "firstmatch");
            window.UpdateLayout();
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<LogView.LogMinimap>());
            Assert.Contains(HeadlessTests.FindColorRows(minimap, 6, FocusTheme.CurrentMatchMarker.Color),
                y => y < minimap.Bounds.Height * 0.1);

            log.FocusSearch();
            window.KeyTextInput("lastmatch");
            await HeadlessTests.WaitForAsync(() => LogText(log).SelectedText == "lastmatch");
            Assert.NotNull(results.SelectedItem);
            window.UpdateLayout();
            var localRows = HeadlessTests.FindColorRows(minimap, 6, FocusTheme.CurrentMatchMarker.Color);
            Assert.NotEmpty(localRows);
            Assert.All(localRows, y => Assert.True(y > minimap.Bounds.Height * 0.9));
            Assert.True(log.CloseSearch());
            window.UpdateLayout();
            Assert.Empty(HeadlessTests.FindColorRows(minimap, 6, FocusTheme.CurrentMatchMarker.Color));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SearchAllTabsUsesTheLogLevelFilterAndRefreshesWhenLevelsChange() => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "filtered-search.log");
        var notesPath = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(logPath, "Info marker\nError marker\n");
        await File.WriteAllTextAsync(notesPath, "search from this tab");
        var window = await OpenWorkspaceAsync(logPath, notesPath);
        try
        {
            var logTab = Tabs(window).Single(tab => Read<string>(tab, "Path") == logPath);
            var log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            await log.ShowLevelFilterAsync();
            var logType = typeof(LogView);
            var panel = (LogLevelFilterPanel)logType.GetField("_levelFilter", Private)!.GetValue(log)!;
            panel.SetLevels(LogLevel.Error);
            var filtered = (TextBox)logType.GetField("_filteredLogText", Private)!.GetValue(log)!;
            await HeadlessTests.WaitForAsync(() => filtered.Text == "Error marker");
            Assert.Equal(notesPath, Read<string>(ActiveTab(window), "Path"));

            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "marker";
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            var error = Assert.Single(results.Items.OfType<ListBoxItem>());
            Assert.Contains("2: Error marker", error.Content!.ToString());
            results.SelectedItem = error;

            await HeadlessTests.WaitForAsync(() => ReferenceEquals(ActiveTab(window), logTab)
                && filtered.SelectedText == "marker");
            Assert.Equal(LogLevel.Error, panel.SelectedLevels);
            Assert.True(filtered.IsEffectivelyVisible);

            panel.SetLevels(LogLevel.Info);
            await HeadlessTests.WaitForAsync(() => results.Items.OfType<ListBoxItem>().SingleOrDefault()?.Content?.ToString()
                ?.Contains("1: Info marker", StringComparison.Ordinal) == true);
            results.SelectedItem = results.Items[0];
            await HeadlessTests.WaitForAsync(() => filtered.Text == "Info marker" && filtered.SelectedText == "marker");
            Assert.Equal(LogLevel.Info, panel.SelectedLevels);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AbandonedWorkspaceHitKeepsTheCurrentFilteredPage(bool closePanel) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "jump.log");
        var notes = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("Error first page\n", 160)) + "Error needle\n");
        await File.WriteAllTextAsync(notes, "notes");
        var window = await OpenWorkspaceAsync(path, notes);
        try
        {
            var log = Read<LogView>(Tabs(window).Single(t => Read<string>(t, "Path") == path), "Log");
            await log.InitialPageLoad;
            await log.ShowLevelFilterAsync();
            var levels = (LogLevelFilterPanel)typeof(LogView).GetField("_levelFilter", Private)!.GetValue(log)!;
            levels.SetLevels(LogLevel.Error);
            var filtered = (TextBox)typeof(LogView).GetField("_filteredLogText", Private)!.GetValue(log)!;
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Error first page") == true);
            var initial = filtered.Text;
            Assert.DoesNotContain("needle", initial);
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "needle";
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            results.SelectedItem = Assert.Single(results.Items.OfType<ListBoxItem>());
            var reading = typeof(LogView).GetField("_filterReading", Private)!;
            Assert.NotNull(reading.GetValue(log));
            if (closePanel) Invoke(window, "CloseSearchPanel");
            else input.Text = "new query";
            await HeadlessTests.WaitForAsync(() => reading.GetValue(log) is null);
            Assert.Equal(initial, filtered.Text);
            Assert.Empty(filtered.SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task LatestWorkspaceHitWinsWhileThePreviousLogPageIsLoading() => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "rapid-jumps.log");
        var notes = Path.Combine(profile, "notes.txt");
        var padding = string.Concat(Enumerable.Repeat("other row\n", 200));
        await File.WriteAllTextAsync(logPath, padding + "needle first\n" + padding + "needle last\n");
        await File.WriteAllTextAsync(notes, "");
        var window = await OpenWorkspaceAsync(logPath, notes);
        try
        {
            var log = Read<LogView>(Tabs(window).Single(t => Read<string>(t, "Path") == logPath), "Log");
            await log.InitialPageLoad;
            log.SetAutoRefresh(false);
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            Assert.Equal(2, results.Items.Count);
            results.SelectedItem = results.Items[0];
            results.SelectedItem = results.Items[1];
            var text = LogText(log);
            await HeadlessTests.WaitForAsync(() => text.Text?.StartsWith("needle last") == true && text.SelectedText == "needle");
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AllTabsAutoSearchSkipsLargeActiveEditorAndStillSearchesFilteredLog() => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "filtered-search.log");
        var notesPath = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(logPath, "Info marker\nError marker\n");
        await File.WriteAllTextAsync(notesPath, "notes");
        var window = await OpenWorkspaceAsync(logPath, notesPath);
        try
        {
            var log = Read<LogView>(Tabs(window).Single(t => Read<string>(t, "Path") == logPath), "Log");
            await log.InitialPageLoad;
            await log.ShowLevelFilterAsync();
            var levels = (LogLevelFilterPanel)typeof(LogView).GetField("_levelFilter", Private)!.GetValue(log)!;
            levels.SetLevels(LogLevel.Error);
            Invoke(window, "NewTab", "marker");
            var active = ActiveTab(window);
            // Use a tab without a file watcher so the synthetic size survives the search debounce.
            var stamp = Read<FileStamp>(Tabs(window).Single(t => Read<string?>(t, "Path") == notesPath), "Stamp");
            active.GetType().GetProperty("Stamp")!.SetValue(active, stamp with { Length = TextOperations.AutomaticSearchMaxBytes });
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "marker";
            var status = (TextBlock)Field(window, "_searchStatus");
            Assert.True(((Avalonia.Threading.DispatcherTimer)Field(window, "_searchDebounce")).IsEnabled);
            await HeadlessTests.WaitForAsync(() => status.Text?.StartsWith("Найдено") == true);
            Assert.Contains("неполные", status.Text);
            var result = Assert.Single(((ListBox)Field(window, "_searchResults")).Items.OfType<ListBoxItem>());
            Assert.Contains("2: Error marker", result.Content!.ToString());
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SearchAllTabsReloadsChangedLogPageAtSameOffsetBeforeHighlightingHit() => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "same-offset.log");
        var notesPath = Path.Combine(profile, "notes.txt");
        await File.WriteAllTextAsync(logPath, "before\n");
        await File.WriteAllTextAsync(notesPath, "notes without a match");
        var window = await OpenWorkspaceAsync(logPath, notesPath);
        try
        {
            var logTab = Tabs(window).Single(tab => Read<string>(tab, "Path") == logPath);
            var log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            Assert.Equal("before", LogText(log).Text);
            log.SetAutoRefresh(false);
            Assert.Equal(notesPath, Read<string>(ActiveTab(window), "Path"));

            var timestamp = File.GetLastWriteTimeUtc(logPath);
            await File.WriteAllTextAsync(logPath, "marker\n");
            File.SetLastWriteTimeUtc(logPath, timestamp);

            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "marker";
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            results.SelectedItem = Assert.Single(results.Items.OfType<ListBoxItem>(), item =>
                item.Content!.ToString()!.Contains("marker", StringComparison.Ordinal));

            await HeadlessTests.WaitForAsync(() => ReferenceEquals(ActiveTab(window), logTab)
                && LogText(log).SelectionEnd > LogText(log).SelectionStart);
            Assert.Equal("marker", LogText(log).SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("1234 56", @"\d+", "$&$&", "12341234 56", 9, "56")]
    [InlineData("12 34", @"(\d)\d", "$1", "1 34", 2, "34")]
    [InlineData("abc", @"\w", "", "bc", 0, "b")]
    [InlineData("abc abc", "(?=a)", ">", ">abc abc", 5, "")]
    [InlineData("aa", "(?=a)", "", "aa", 1, "")]
    public Task SingleRegexReplaceAdvancesPastExpandedReplacement(string text, string pattern,
        string replacement, string expected, int nextOffset, string nextMatch) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "replace.txt");
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = pattern;
            ((TextBox)Field(window, "_replacement")).Text = replacement;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            await CallAsync(window, "ReplaceAsync", false);
            Assert.Equal(expected, editor.Text);
            Assert.Equal(nextMatch, editor.SelectedText);
            Assert.Equal(nextOffset, editor.SelectionStart);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PendingReplacementCannotModifyATabLockedForEncryption(bool all) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "replace-locked.txt");
        var text = new string('a', 40_000);
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = @"\Ga";
            ((TextBox)Field(window, "_replacement")).Text = "b";
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            editor.Select(text.Length - 1, 1);
            var replacing = CallAsync(window, "ReplaceAsync", all);
            await window.EncryptActiveTabAsync(async () =>
            {
                Assert.False(editor.IsEnabled);
                await replacing;
                return null;
            });
            Assert.Equal(text, editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SingleLiteralReplaceUsesSelectionAndFindsNextOnNewSnapshot() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "replace-large.txt");
        var middle = string.Concat(Enumerable.Repeat("padding\n", 4096));
        await File.WriteAllTextAsync(path, "K" + middle + "k");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = "K";
            ((TextBox)Field(window, "_replacement")).Text = "$&";
            editor.Select(0, 1);
            await CallAsync(window, "ReplaceAsync", false);
            Assert.Equal("$&", editor.Document.GetText(0, 2));
            Assert.Equal("k", editor.SelectedText);
            Assert.Equal(middle.Length + 2, editor.SelectionStart);
            Assert.False(((SearchSnapshot)Field(window, "_searchSnapshot")).Text.IsValueCreated);
            editor.Undo();
            Assert.Equal("K" + middle + "k", editor.Text);
            await CallAsync(window, "FindAsync");
            Assert.Equal(2, ((ListBox)Field(window, "_searchResults")).ItemCount);
            editor.Select(0, 0);
            await CallAsync(window, "NavigateSearchAsync", true);
            Assert.Equal(middle.Length + 1, editor.SelectionStart);
            Assert.False(((SearchSnapshot)Field(window, "_searchSnapshot")).Text.IsValueCreated);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SingleWholeWordReplaceChecksBothNeighboursAndFindsNext() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "replace-word.txt");
        const string prefix = "xK K_ ЖK K\u0301 K ";
        var text = prefix + string.Concat(Enumerable.Repeat("padding\n", 4096)) + "k";
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = "k";
            ((TextBox)Field(window, "_replacement")).Text = "$&";
            ((ToggleButton)Field(window, "_wordOption")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            Assert.Equal(2, ((ListBox)Field(window, "_searchResults")).ItemCount);
            foreach (var index in Enumerable.Range(0, prefix.Length).Where(i => prefix[i] == 'K'))
            {
                editor.Select(index, 1);
                await CallAsync(window, "ReplaceAsync", false);
                Assert.Equal(text.Length, editor.Document.TextLength);
                Assert.Equal("K", editor.SelectedText);
            }
            await CallAsync(window, "ReplaceAsync", false);
            Assert.Equal("$&", editor.Document.GetText(prefix.IndexOf('K'), 2));
            Assert.Equal("k", editor.SelectedText);
            Assert.Equal(text.Length, editor.SelectionStart);
            Assert.False(((SearchSnapshot)Field(window, "_searchSnapshot")).Text.IsValueCreated);
            editor.Undo();
            Assert.Equal(text, editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ZeroLengthReplaceAtEndWrapsToFirstOccurrence() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "anchors.txt");
        await File.WriteAllTextAsync(path, "a\nb");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = "$";
            ((TextBox)Field(window, "_replacement")).Text = "!";
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            editor.CaretOffset = editor.Document.TextLength;
            await CallAsync(window, "NavigateSearchAsync", false);
            await CallAsync(window, "ReplaceAsync", false);
            Assert.Equal("a\nb!", editor.Text);
            Assert.Equal(1, editor.CaretOffset);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(@"\Afoo", true, 0, 3)]
    [InlineData(@"(?<=foo\n)foo", true, 4, 3)]
    [InlineData("foo\nfoo", false, 0, 7)]
    public Task SelectAllBeforeWorkspaceScanKeepsDocumentContextInOtherTabs(string pattern, bool regex, int offset, int length) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var otherPath = Path.Combine(profile, "other.txt");
            var sourcePath = Path.Combine(profile, "source.txt");
            const string text = "foo\nfoo\n";
            await File.WriteAllTextAsync(otherPath, text);
            await File.WriteAllTextAsync(sourcePath, text);
            var window = await OpenWorkspaceAsync(otherPath, sourcePath);
            try
            {
                var source = ActiveTab(window);
                var other = Tabs(window).Single(tab => Read<string>(tab, "Path") == otherPath);
                var highlights = Read<SearchHighlights>(other, "Highlights");
                Invoke(window, "OpenSearchPanel", false);
                ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
                ((ToggleButton)Field(window, "_regexOption")).IsChecked = regex;
                ((TextBox)Field(window, "_searchInput")).Text = pattern;
                // Cancel the debounce in this dispatcher turn, before the other tab has an index.
                await CallAsync(window, "FindMatchesAsync", true, false);
                Assert.Equal(text.Substring(offset, length), Read<TextEditor>(source, "Editor").SelectedText);
                Assert.Empty(highlights.Ranges);

                Invoke(window, "Select", other);
                var expected = new TextMatch(offset, length);
                await WaitForHighlightAsync(window, other, expected);
                Assert.Equal(expected, Assert.Single(highlights.Ranges));
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task SelectAllPreservesMultilineHighlightsInOtherTabsAfterScrolling() => HeadlessTests.RunAsync(async profile =>
    {
        var otherPath = Path.Combine(profile, "other.txt");
        var sourcePath = Path.Combine(profile, "source.txt");
        const string pair = "term\nterm\n";
        await File.WriteAllTextAsync(otherPath, string.Concat(Enumerable.Repeat(pair, TextOperations.MaximumHighlights + 1)));
        await File.WriteAllTextAsync(sourcePath, pair);
        var window = await OpenWorkspaceAsync(otherPath, sourcePath);
        try
        {
            var source = ActiveTab(window);
            var other = Tabs(window).Single(tab => Read<string>(tab, "Path") == otherPath);
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_allTabs")).IsChecked = true;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = @"term\nterm";
            await CallAsync(window, "FindAsync");
            Invoke(window, "Select", other);
            await WaitForHighlightAsync(window, other, new(0, 9));

            Invoke(window, "Select", source);
            await CallAsync(window, "FindMatchesAsync", true, false);
            Assert.Equal("term\nterm", Read<TextEditor>(source, "Editor").SelectedText);
            Invoke(window, "Select", other);
            await WaitForHighlightAsync(window, other, new(0, 9));
            var editor = Read<TextEditor>(other, "Editor");
            editor.ScrollToEnd();
            await WaitForHighlightAsync(window, other, new(editor.Document.TextLength - pair.Length, 9));
        }
        finally { await CloseAsync(window); }
    });

    private static async Task WaitForHighlightAsync(MainWindow window, object tab, TextMatch match)
    {
        var view = Read<TextEditor>(tab, "Editor").TextArea.TextView;
        var highlights = Read<SearchHighlights>(tab, "Highlights");
        using var bitmap = new RenderTargetBitmap(new PixelSize(800, 600));
        await HeadlessTests.WaitForAsync(() =>
        {
            window.UpdateLayout();
            view.EnsureVisualLines();
            using var context = bitmap.CreateDrawingContext();
            highlights.Draw(view, context);
            return highlights.Ranges.Contains(match);
        });
    }

    [Fact]
    public Task HighlightRangesFollowScrollRevisionAndMultilineQuery() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "matches.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("term\n", 1200)) + "last\nterm");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var highlights = Read<SearchHighlights>(tab, "Highlights");
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "term";
            await CallAsync(window, "FindAsync");
            await WaitForHighlightAsync(window, tab, new(0, 4));
            editor.ScrollToEnd();
            await WaitForHighlightAsync(window, tab, new(editor.Document.TextLength - 4, 4));

            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            input.Text = @"term\nterm";
            await CallAsync(window, "FindAsync");
            Assert.Equal(600, highlights.Ranges.Count);
            Assert.Equal(new TextMatch(5990, 9), highlights.Ranges[^1]);
            input.Text = @"last\nterm";
            await CallAsync(window, "FindAsync");
            Assert.Equal(new TextMatch(6000, 9), Assert.Single(highlights.Ranges));
            editor.Document.Insert(0, "!");
            Assert.Empty(highlights.Ranges);
            await CallAsync(window, "FindAsync");
            Assert.Equal(new TextMatch(6001, 9), Assert.Single(highlights.Ranges));
            Invoke(window, "CloseSearchPanel");
            Assert.Empty(highlights.Ranges);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TimedOutExpressionIsNotRetriedOnPaint() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "timeouts.txt");
        await File.WriteAllTextAsync(path, new string('a', 64) + "!");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "^(a+)+$";
            await CallAsync(window, "FindAsync");
            Assert.Contains("неполные", ((TextBlock)Field(window, "_searchStatus")).Text);
            var highlights = Read<SearchHighlights>(tab, "Highlights");
            window.UpdateLayout();
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            Assert.NotEmpty(view.VisualLines);
            using var bitmap = new RenderTargetBitmap(new PixelSize(800, 600));
            using var context = bitmap.CreateDrawingContext();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 3; i++) highlights.Draw(view, context);
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(400));
            Assert.Empty(highlights.Ranges);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task FirstHitPrecedesTheResultsListAndDoesNotStealFocus() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "first-hit.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("a needle here\n", 4096)));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            var results = (ListBox)Field(window, "_searchResults");
            var status = (TextBlock)Field(window, "_searchStatus");
            input.Text = "needle";
            var selections = 0;
            editor.TextArea.SelectionChanged += OnSelection;
            await CallAsync(window, "FindAsync");
            editor.TextArea.SelectionChanged -= OnSelection;
            Assert.Equal(1, selections);
            Assert.True(input.IsFocused);
            Assert.Equal(100, results.ItemCount);
            Assert.Equal($"Найдено {4096:N0}", status.Text);
            Assert.False(((SearchSnapshot)Field(window, "_searchSnapshot")).Text.IsValueCreated);

            void OnSelection(object? sender, EventArgs args)
            {
                if (editor.SelectedText != "needle") return;
                selections++;
                Assert.Equal(2, editor.SelectionStart);
                Assert.Equal(0, results.ItemCount);
                Assert.Equal("Поиск…", status.Text);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task StoppingRepeatedSearchKeepsFirstHitHighlightAndMinimapMarkerAligned() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "repeated.txt");
        await File.WriteAllTextAsync(path, "a hit\nb hit\n");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var highlights = Read<SearchHighlights>(tab, "Highlights");
            var minimap = Read<DocumentMinimap>(tab, "Minimap");
            var marker = typeof(DocumentMinimap).GetField("_currentMatchOffset", Private)!;
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_onlyCurrent")).IsChecked = true;
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "hit";
            await CallAsync(window, "FindAsync");
            await CallAsync(window, "NavigateSearchAsync", false);
            Assert.Equal(8, editor.SelectionStart);
            Assert.Equal(8, marker.GetValue(minimap));

            Assert.True(input.Focus());
            editor.TextArea.SelectionChanged += StopOnFirstHit;
            await CallAsync(window, "FindAsync");
            editor.TextArea.SelectionChanged -= StopOnFirstHit;

            Assert.Equal("Поиск остановлен", ((TextBlock)Field(window, "_searchStatus")).Text);
            Assert.Equal(2, editor.SelectionStart);
            Assert.Equal((2, 3), highlights.Current);
            Assert.Equal(2, marker.GetValue(minimap));

            void StopOnFirstHit(object? sender, EventArgs args)
            {
                if (editor.SelectionStart == 2 && editor.SelectedText == "hit")
                    Click((Button)Field(window, "_cancelSearch"));
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("selection")]
    [InlineData("query")]
    [InlineData("revision")]
    [InlineData("focus")]
    [InlineData("escape")]
    public Task FirstHitDropsStaleJumps(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "stale-hit.txt");
        await File.WriteAllTextAsync(path, "old marker\nnew marker");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "marker";
            var pending = CallAsync(window, "FindAsync");
            switch (action)
            {
                case "selection": editor.Select(0, 3); break;
                case "query": input.Text = "new"; break;
                case "revision": editor.Document.Insert(0, "!"); break;
                case "focus":
                    Assert.True(editor.TextArea.Focus());
                    Assert.False(input.IsFocused);
                    Assert.True(input.Focus());
                    break;
                case "escape": Invoke(window, "CloseSearchPanel"); break;
            }
            await pending;
            Assert.Equal(action == "selection" ? "old" : "", editor.SelectedText);
            if (action is "query" or "revision" or "escape")
                Assert.Empty(((ListBox)Field(window, "_searchResults")).Items);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("Следующее совпадение   F3", 8)]
    [InlineData("Предыдущее совпадение   Shift+F3", 0)]
    public Task EnterOnFocusedSearchMenuItemNavigatesAfterPopupCloses(string command, int expectedOffset) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "menu-search.txt");
            await File.WriteAllTextAsync(path, "foo bar foo");
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                Invoke(window, "OpenSearchPanel", false);
                ((TextBox)Field(window, "_searchInput")).Text = "foo";
                await CallAsync(window, "FindAsync");
                editor.Select(4, 3);
                Assert.True(editor.TextArea.Focus());

                var menu = window.FindControl<Menu>("TopMenu")!;
                var search = menu.Items.OfType<MenuItem>().Single(group => Equals(group.Header, "_Поиск"));
                var item = search.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, command));
                search.IsSubMenuOpen = true;
                await HeadlessTests.WaitForAsync(() => TopLevel.GetTopLevel(item) is not null);
                var popup = TopLevel.GetTopLevel(item)!;
                Assert.True(item.Focus());
                Assert.True(item.IsFocused);
                popup.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");

                await HeadlessTests.WaitForAsync(() => !search.IsSubMenuOpen && editor.SelectionStart == expectedOffset);
                Assert.Equal("foo", editor.SelectedText);
                Assert.True(editor.IsKeyboardFocusWithin);
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task PendingBackwardSearchPreservesReplacementFocus() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "late-focus.txt");
        var original = string.Concat(Enumerable.Repeat("hit here\n", 20000));
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "h.t";
            var replacement = (TextBox)Field(window, "_replacement");
            var pending = CallAsync(window, "NavigateSearchAsync", true);
            Assert.False(pending.IsCompleted);
            Assert.True(replacement.Focus());
            await pending;

            Assert.True(replacement.IsFocused);
            Assert.Equal(0, editor.SelectionLength);
            window.KeyTextInput("Q");
            Assert.Equal("Q", replacement.Text);
            Assert.Equal(original, editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task PendingBackwardSearchPreservesAdditionalCarets() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "late-carets.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("hit here\n", 20000)));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "h.t";
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            var primary = MultiCaretEditing.Primary(editor.TextArea);
            var pending = CallAsync(window, "NavigateSearchAsync", true);
            Assert.False(pending.IsCompleted);
            Read<MultiCaretEditing>(tab, "MultiCaret").SelectMatches([primary, new(4, 4)], focusEditor: false);
            Assert.Equal(primary, MultiCaretEditing.Primary(editor.TextArea));
            await pending;

            Assert.Equal(2, MultiCaretEditing.Count(editor.TextArea));
            Assert.Equal(primary, MultiCaretEditing.Primary(editor.TextArea));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task PendingBackwardSearchDoesNotOverrideManualSelection() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "late-result.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("hit here\n", 20000)));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = "h.t";
            var pending = CallAsync(window, "NavigateSearchAsync", true);
            editor.Select(4, 4);
            await pending;
            Assert.Equal("here", editor.SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BackwardSearchDropsIndexOnEditAndQueryChange(bool closePanel) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "anchors.txt");
        await File.WriteAllTextAsync(path, "old " + string.Concat(Enumerable.Repeat("abaBA ", 800)));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "aba";
            await CallAsync(window, "FindAsync");
            if (closePanel)
            {
                var results = (ListBox)Field(window, "_searchResults");
                Assert.NotEmpty(results.Items);
                results.SelectedIndex = 0;
                Invoke(window, "CloseSearchPanel");
                Assert.Empty(results.Items);
                Assert.Null(results.SelectedItem);
            }
            editor.Select(0, 0);
            await CallAsync(window, "NavigateSearchAsync", true);
            Assert.Equal(4 + 799 * 6, editor.SelectionStart);
            await CallAsync(window, "NavigateSearchAsync", true);
            Assert.Equal(4 + 798 * 6, editor.SelectionStart);
            await CallAsync(window, "NavigateSearchAsync", false);
            Assert.Equal(4 + 799 * 6, editor.SelectionStart);
            editor.Document.Insert(0, "ab");
            editor.Select(0, 0);
            await CallAsync(window, "NavigateSearchAsync", true);
            Assert.Equal(6 + 799 * 6, editor.SelectionStart);
            input.Text = "old";
            await CallAsync(window, "NavigateSearchAsync", true);
            Assert.Equal("old", editor.SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ForwardSearchWrapsAfterZeroLengthMatchAtEndOfFile() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "anchors.txt");
        await File.WriteAllTextAsync(path, "a\nb");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "$";
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            Assert.Equal(1, editor.CaretOffset);
            foreach (var offset in new[] { 3, 1, 3, 1 })
            {
                await CallAsync(window, "NavigateSearchAsync", false);
                Assert.Equal(offset, editor.CaretOffset);
                Assert.Equal(0, editor.SelectionLength);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task EditorSearchSeedsLiteralSelectionAndRefreshesAsTheQueryChanges() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search.txt");
        await File.WriteAllTextAsync(path, "a+b one\nother\nA+B two\nA+Bthree");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var input = (TextBox)Field(window, "_searchInput");
            var regex = (ToggleButton)Field(window, "_regexOption");
            var results = (ListBox)Field(window, "_searchResults");
            regex.IsChecked = true;
            editor.TextArea.Focus();
            editor.Select(0, 4);
            editor.CaretOffset = 4;
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");

            Assert.Equal("a+b ", input.Text);
            Assert.False(regex.IsChecked);
            await HeadlessTests.WaitForAsync(() => results.Items.Count == 2);
            Assert.Equal(4, editor.SelectionLength);

            ((ToggleButton)Field(window, "_caseOption")).IsChecked = true;
            await HeadlessTests.WaitForAsync(() => results.Items.Count == 1);
            Assert.Contains("a+b one", ((ListBoxItem)results.Items[0]!).Content!.ToString());
            input.Text = "other";
            input.Text = "A+Bthree";
            await HeadlessTests.WaitForAsync(() => results.Items.Count == 1
                && ((ListBoxItem)results.Items[0]!).Content!.ToString()!.Contains("A+Bthree", StringComparison.Ordinal));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(Key.H)]
    [InlineData(Key.W)]
    [InlineData(Key.None)]
    [InlineData(Key.None, true)]
    [InlineData(Key.W, true)]
    public Task ExplicitSelectionAfterLogSearchOwnsTheNextInput(Key command, bool tabBack = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "token");
        var window = await OpenWorkspaceAsync(path, file);
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            var right = ActiveTab(window);
            var log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("token");
            await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "token");
            Assert.True(query.IsFocused);

            var left = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            if (tabBack)
            {
                ClickAtCenter(window, Read<TextEditor>(left, "Editor").TextArea.TextView);
                Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
                for (var i = 0; i < 60 && !query.IsFocused; i++)
                    Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
                Assert.True(query.IsFocused);
                Assert.Same(left, ActiveTab(window));
            }
            var editor = Read<TextEditor>(left, "Editor");
            editor.Select(2, 0);
            Assert.Equal(2, editor.CaretOffset);
            Invoke(window, "Select", left);
            Assert.Same(left, ActiveTab(window));
            if (command == Key.W)
            {
                Press(window, Key.W, RawInputModifiers.Control, PhysicalKey.W);
                await HeadlessTests.WaitForAsync(() => Tabs(window).Count() == 1);
                Assert.Same(right, Assert.Single(Tabs(window)));
                return;
            }
            if (command == Key.H) Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(left, ActiveTab(window));
            var global = (TextBox)Field(window, "_searchInput");
            Assert.True(command == Key.H ? global.IsFocused : editor.TextArea.IsFocused);
            window.KeyTextInput("!");
            Assert.Equal("token", query.Text);
            Assert.Equal(command == Key.H ? "left" : "le!ft", editor.Text);
            if (command == Key.H) Assert.Equal("!", global.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ExecutingNeighborLogCommandActivatesItsGroupButTabbingDoesNot() => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "one\ntwo");
        var window = await OpenWorkspaceAsync(path, file);
        try
        {
            var right = ActiveTab(window);
            var log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            var left = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            ClickAtCenter(window, Read<TextEditor>(left, "Editor").TextArea.TextView);
            var open = log.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Поиск в логе"));
            Assert.True(open.Focus(NavigationMethod.Tab));
            Assert.Same(left, ActiveTab(window));
            Press(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space);
            Assert.True(log.IsVisualAncestorOf(Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement())));
            Assert.Same(right, ActiveTab(window));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(Key.Enter, PhysicalKey.Enter, false)]
    [InlineData(Key.Space, PhysicalKey.Space, false)]
    [InlineData(Key.Enter, PhysicalKey.Enter, true)]
    [InlineData(Key.Space, PhysicalKey.Space, true)]
    public Task NeighborCommandChoosesSaveTarget(Key key, PhysicalKey physicalKey, bool traverse) =>
        HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "left.xml");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "one\ntwo");
        var window = await OpenWorkspaceAsync(path, file);
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            var right = ActiveTab(window);
            var log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            var left = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            var editor = Read<TextEditor>(left, "Editor");
            ClickAtCenter(window, editor.TextArea.TextView);
            editor.Select(0, 0);
            window.KeyTextInput("L");
            Assert.Equal("Lleft", editor.Text);
            Assert.True(Read<bool>(left, "Dirty"));
            var open = log.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Поиск в логе"));
            if (traverse)
            {
                Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
                for (var i = 0; i < 60 && !open.IsFocused; i++)
                    Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
            }
            else Assert.True(open.Focus(NavigationMethod.Tab));
            Assert.True(open.IsFocused);
            Assert.Same(left, ActiveTab(window));

            // Enter runs the command during KeyDown; Space runs it on KeyUp.
            Press(window, key, RawInputModifiers.None, physicalKey);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(log.IsVisualAncestorOf(query));
            var selected = ActiveTab(window);
            Press(window, Key.S, RawInputModifiers.Control, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving"));
            Assert.Equal("left"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Equal("one\ntwo"u8.ToArray(), await File.ReadAllBytesAsync(file));
            Assert.True(Read<bool>(left, "Dirty"));
            Assert.Equal("Lleft", editor.Text);
            Assert.Same(right, selected);
            Assert.Same(right, ActiveTab(window));
            Assert.True(query.IsFocused);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, true, Key.F3)]
    [InlineData(true, true, Key.F3, "left")]
    [InlineData(true, true, Key.W)]
    public Task LocalLogSearchInAnotherGroupOwnsSelectionAndClose(bool keyboard, bool existingQuery,
        Key command = Key.Enter, string? globalQuery = null) => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "[ERR] token\r\n[INF] token");
        var window = await OpenWorkspaceAsync(path, file);
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            var right = ActiveTab(window);
            var log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(log.IsVisualAncestorOf(query));
            if (existingQuery)
            {
                window.KeyTextInput("token");
                await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "token");
                Assert.StartsWith("[ERR]", log.VisibleLogText.Text);
            }
            var left = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            ClickAtCenter(window, Read<TextEditor>(left, "Editor").TextArea.TextView);
            Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
            Assert.Same(left, ActiveTab(window));
            if (globalQuery is not null)
            {
                window.KeyTextInput(globalQuery);
                await HeadlessTests.WaitForAsync(() => ((ListBox)Field(window, "_searchResults")).ItemCount == 1);
            }
            if (keyboard)
            {
                for (var i = 0; i < 60 && !query.IsFocused; i++)
                    Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
                Assert.Same(left, ActiveTab(window));
            }
            else ClickAtCenter(window, query);
            Assert.True(query.IsFocused);
            if (!existingQuery)
            {
                window.KeyTextInput("token");
                Assert.Same(right, ActiveTab(window));
            }
            if (command != Key.W)
            {
                Press(window, command, RawInputModifiers.None, command == Key.F3 ? PhysicalKey.F3 : PhysicalKey.Enter);
                Assert.True(query.IsFocused);
                Assert.Same(right, ActiveTab(window));
                await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "token"
                    && (command != Key.F3 || log.VisibleLogText.Text!.StartsWith("[INF]", StringComparison.Ordinal)));
                Assert.Contains("Выделено 5 симв., строк: 1", window.FindControl<TextBlock>("FormatText")!.Text);
            }
            Press(window, Key.W, RawInputModifiers.Control, PhysicalKey.W);
            await HeadlessTests.WaitForAsync(() => Tabs(window).Count() == 1);
            Assert.Same(left, Assert.Single(Tabs(window)));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RestoringMovedDraftFromLogSearchLeavesInputInTheRestoredGroup() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "disk");
        await File.WriteAllTextAsync(file, "log");
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Invoke(window, "NewTab", "stay");
            var left = ActiveTab(window);
            await CallAsync(window, "OpenPathAsync", file, true, TextEncodingKind.Utf8);
            var right = ActiveTab(window);
            var log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            Invoke(window, "Select", left);
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.Document.Text = "draft";
            editor.Select(5, 0);
            await CallAsync(window, "MoveTabToWorkspaceAsync", ActiveTab(window), target.Id);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            var moved = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
            Assert.NotNull(Read<SessionTab>(moved, "Deferred").DraftRef);
            Assert.NotSame(Property(right, "Group"), Property(moved, "Group"));
            Invoke(window, "Select", right);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(log.IsVisualAncestorOf(query));

            Press(window, Key.T, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.T);
            await HeadlessTests.WaitForAsync(() => Property(moved, "Deferred") is null
                && (int)Field(window, "_closedTabRestoreOperations") == 0);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Empty((List<SessionTab>)Field(window, "_closedTabs"));
            Assert.Same(moved, ActiveTab(window));
            window.KeyTextInput("!");
            Assert.Equal("draft!", Read<TextEditor>(moved, "Editor").Text);
            Assert.True(string.IsNullOrEmpty(query.Text));
            Assert.Equal("disk", await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingSearchByKeyboardInNeighborLogTargetsThatDocumentForCtrlW(bool paged) => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "one\ntwo");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var left = ActiveTab(window);
            await CallAsync(window, "OpenSinglePathAsync", file, !paged, null, paged);
            var right = ActiveTab(window);
            var log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var close = log.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), "Закрыть поиск (Esc)"));
            Assert.True(close.IsEffectivelyVisible);

            ClickAtCenter(window, Read<TextEditor>(left, "Editor").TextArea.TextView);
            Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
            var search = (TextBox)Field(window, "_searchInput");
            Assert.True(search.IsFocused);
            for (var i = 0; i < 50 && !close.IsFocused; i++)
            {
                Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
                Assert.Same(left, ActiveTab(window));
            }
            Assert.True(close.IsFocused);
            Press(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space);
            Assert.False(close.IsEffectivelyVisible);
            Assert.True(search.IsEffectivelyVisible);
            Assert.True(paged ? log.VisiblePageEditor!.TextArea.IsKeyboardFocusWithin : log.VisibleLogText.IsFocused);
            Assert.Same(right, ActiveTab(window));
            Press(window, Key.W, RawInputModifiers.Control, PhysicalKey.W);
            await HeadlessTests.WaitForAsync(() => Tabs(window).Count() == 1);
            Assert.Same(left, Assert.Single(Tabs(window)));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(Key.Enter, PhysicalKey.Enter, false, false)]
    [InlineData(Key.Space, PhysicalKey.Space, false, false)]
    [InlineData(Key.Enter, PhysicalKey.Enter, true, false)]
    [InlineData(Key.Space, PhysicalKey.Space, true, false)]
    [InlineData(Key.Enter, PhysicalKey.Enter, false, true)]
    [InlineData(Key.Space, PhysicalKey.Space, false, true)]
    public Task EditingNeighborLogChoosesSaveTarget(Key key, PhysicalKey physicalKey, bool traverse, bool returnToSearch)
        => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, "left.xml");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "right");
        var window = await OpenWorkspaceAsync(path, file);
        LogView? log = null;
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            var right = ActiveTab(window);
            log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            var left = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            var editor = Read<TextEditor>(left, "Editor");
            ClickAtCenter(window, editor.TextArea.TextView);
            editor.Select(0, 0);
            window.KeyTextInput("L");
            Assert.Equal("Lleft", editor.Text);
            Assert.True(Read<bool>(left, "Dirty"));
            Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
            var search = (TextBox)Field(window, "_searchInput");
            Assert.True(search.IsFocused);
            var edit = log.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), "Открыть текущую страницу для правок"));
            if (traverse)
            {
                for (var i = 0; i < 60 && !edit.IsFocused; i++)
                    Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
            }
            else Assert.True(edit.Focus(NavigationMethod.Tab));
            Assert.True(edit.IsFocused);
            // Shift+Tab passes through the right viewer before reaching its first toolbar button.
            Assert.Same(traverse ? right : left, ActiveTab(window));
            if (returnToSearch) edit.Click += (_, _) => Assert.True(search.Focus());

            Press(window, key, RawInputModifiers.None, physicalKey);
            await HeadlessTests.WaitForAsync(() => edit.IsEnabled && log.VisiblePageEditor is not null);
            var page = log.VisiblePageEditor!;
            var offset = page.CaretOffset;
            var selected = ActiveTab(window);
            var focused = returnToSearch ? search.IsFocused : page.TextArea.IsKeyboardFocusWithin;
            window.KeyTextInput("Z");
            Press(window, Key.S, RawInputModifiers.Control, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !log.IsWritingPage);
            Assert.Equal(returnToSearch ? "Lleft"u8.ToArray() : "left"u8.ToArray(), await File.ReadAllBytesAsync(path));
            var expected = returnToSearch ? "right" : "right".Insert(offset, "Z");
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(file));
            Assert.Equal(!returnToSearch, Read<bool>(left, "Dirty"));
            Assert.Same(returnToSearch ? left : right, selected);
            Assert.Same(selected, ActiveTab(window));
            Assert.True(focused);
            if (returnToSearch) Assert.Equal("Z", search.Text);
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public Task EditingNeighborLogPageRespectsFocusMovedWhileLoading(bool returnToSearch, bool reselectPeer = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var path = Path.Combine(profile, reselectPeer ? "left.xml" : "left.txt");
        var file = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(path, "left");
        await File.WriteAllTextAsync(file, "one\ntwo");
        var window = await OpenWorkspaceAsync(path, file);
        LogView? log = null;
        try
        {
            var right = ActiveTab(window);
            log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            var left = Tabs(window).Single(tab => Read<string>(tab, "Path") == path);
            ClickAtCenter(window, Read<TextEditor>(left, "Editor").TextArea.TextView);
            Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
            var search = (TextBox)Field(window, "_searchInput");
            Assert.True(search.IsFocused);
            var edit = log.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), "Открыть текущую страницу для правок"));
            Assert.True(edit.Focus(NavigationMethod.Tab));
            Assert.Same(left, ActiveTab(window));
            // Run after the command has started, before its queued focus request.
            if (returnToSearch) edit.Click += (_, _) => Assert.True(search.Focus());
            Task? opening = null;
            void SelectBeforeLoaded()
            {
                if (log.VisiblePageEditor is null) return;
                log.TextPositionChanged -= SelectBeforeLoaded;
                Dispatcher.UIThread.Post(() => opening = window.ReceivePathsAsync([path], activate: true), DispatcherPriority.Normal);
            }
            if (reselectPeer) log.TextPositionChanged += SelectBeforeLoaded;
            Press(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space);
            await HeadlessTests.WaitForAsync(() => edit.IsEnabled && log.VisiblePageEditor is not null);
            if (reselectPeer)
            {
                Assert.NotNull(opening);
                await opening;
                var editor = Read<TextEditor>(left, "Editor");
                var offset = editor.CaretOffset;
                window.KeyTextInput("Z");
                Assert.Equal("left".Insert(offset, "Z"), editor.Text);
                Assert.Same(left, ActiveTab(window));
                Assert.False(log.HasPendingEdit);
                return;
            }
            Assert.True(returnToSearch ? search.IsFocused : log.VisiblePageEditor!.TextArea.IsKeyboardFocusWithin);
            Assert.Same(returnToSearch ? left : right, ActiveTab(window));
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, true, true)]
    public Task SavingPageRespectsInputTargetChosenWhileHistoryIsBusy(bool startInSearch, bool typeInSearch, bool erase = false)
        => CheckInputDuringSaveAsync(startInSearch, typeInSearch, erase, Key.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PageSaveKeepsAutomaticSearchWhenDebounceExpiresDuringHistoryWrite(bool pressEnter)
        => CheckSearchDuringSaveAsync(beforeReset: false, pressEnter, existingQuery: false);

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public Task PageSaveKeepsAutomaticSearchBeforeAndAfterReaderChange(bool beforeReset, bool pressEnter, bool existingQuery)
        => CheckSearchDuringSaveAsync(beforeReset, pressEnter, existingQuery);

    private sealed class DelayedSaveContext(SynchronizationContext ui, Task release) : SynchronizationContext
    {
        public bool Queued { get; private set; }

        public override void Post(SendOrPostCallback callback, object? state) =>
            ui.Post(async _ => { Queued = true; await release; callback(state); }, null);
    }

    private enum ReloadTarget { Page, PeerSearch, PeerEditor }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task SelectingPeerDuringSavedPageReloadRoutesInputAndSaveToPeer(bool fromSearch, bool escape)
        => CheckSavedPageReloadAsync(true, ReloadTarget.PeerEditor, fromSearch, escape);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ClosingSearchDuringSavedPageReloadRespectsLastInputTarget(bool split, bool searchInPeer)
        => CheckSavedPageReloadAsync(split, searchInPeer ? ReloadTarget.PeerSearch : ReloadTarget.Page);

    private static Task CheckSavedPageReloadAsync(bool split, ReloadTarget target, bool fromSearch = true, bool escape = true)
        => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var file = Path.Combine(profile, "page.log");
        var text = string.Concat(Enumerable.Repeat(" sample text\r\n", 8192));
        await File.WriteAllTextAsync(file, text);
        // Unlike .txt, .xml is selected synchronously without log detection.
        var peer = Path.Combine(profile, target == ReloadTarget.PeerEditor ? "peer.xml" : "peer.txt");
        await File.WriteAllTextAsync(peer, "left");
        var window = await OpenWorkspaceAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogView? log = null;
        try
        {
            var left = ActiveTab(window);
            await CallAsync(window, "OpenSinglePathAsync", file, false, null, true);
            var right = ActiveTab(window);
            log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            if (split) Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = log.VisiblePageEditor!;
            TextBox? query = null;
            if (fromSearch)
            {
                Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
                query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
                Assert.True(log.IsVisualAncestorOf(query));
            }
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            var edited = editor.Text;
            Assert.StartsWith("Ж", edited);
            if (query is not null) Assert.True(query.Focus());

            // Hold the read continuation, not the dispatcher: KeyPress itself can drain UI jobs.
            DelayedSaveContext? held = null;
            void HoldReload(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != Visual.IsVisibleProperty || editor.IsVisible) return;
                editor.PropertyChanged -= HoldReload;
                var ui = SynchronizationContext.Current!;
                held = new DelayedSaveContext(ui, release.Task);
                SynchronizationContext.SetSynchronizationContext(held);
                Dispatcher.UIThread.Post(() => SynchronizationContext.SetSynchronizationContext(ui), DispatcherPriority.Send);
            }
            editor.PropertyChanged += HoldReload;
            Press(window, Key.S, RawInputModifiers.Control, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => held?.Queued == true && !editor.IsVisible && log.VisibleLogText.IsEffectivelyVisible);
            var read = Assert.IsType<TaskCompletionSource>(typeof(LogView).GetField("_pageLoadFinished", Private)!.GetValue(log));
            Assert.False(read.Task.IsCompleted);
            if (query is not null) Assert.True(query.IsFocused);
            if (target != ReloadTarget.PeerEditor) window.KeyTextInput("missing");
            if (escape)
            {
                Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
                Assert.False(query!.IsEffectivelyVisible);
                Assert.True(log.VisibleLogText.IsFocused);
            }
            var peerEditor = Read<TextEditor>(left, "Editor");
            Task? opening = null;
            bool? reloadedAtFirstFocus = null;
            var search = (TextBox)Field(window, "_searchInput");
            if (target == ReloadTarget.PeerEditor)
            {
                // Select has changed the owner, but Loaded has not yet moved focus.
                peerEditor.TextArea.GotFocus += (_, _) => reloadedAtFirstFocus ??= read.Task.IsCompleted;
                opening = window.ReceivePathsAsync([peer], activate: true);
                Assert.Same(left, ActiveTab(window));
                Assert.False(peerEditor.TextArea.IsFocused);
                Assert.Equal(escape, log.VisibleLogText.IsFocused);
                Assert.Equal(fromSearch, log.IsKeyboardFocusWithin);
            }
            else if (target == ReloadTarget.PeerSearch)
            {
                Invoke(window, "Select", left);
                Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
                Assert.True(search.IsFocused);
            }
            Assert.False(read.Task.IsCompleted);
            release.SetResult();
            if (opening is not null) await opening;
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(editor, log.VisiblePageEditor);
            Assert.False(log.HasPendingEdit);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Assert.Equal(target == ReloadTarget.Page ? edited.Insert(1, "Z") : edited, editor.Text);
            Assert.Same(target == ReloadTarget.Page ? right : left, ActiveTab(window));
            Assert.Equal(target == ReloadTarget.Page, log.HasPendingEdit);
            if (target == ReloadTarget.PeerEditor)
            {
                Assert.Equal("Zleft", peerEditor.Text);
                Assert.True(reloadedAtFirstFocus);
                Assert.Same(peerEditor.TextArea, focused);
                Assert.True(peerEditor.TextArea.IsFocused);
                Assert.True(Read<bool>(left, "Dirty"));
                Press(window, Key.S, RawInputModifiers.Control, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Dirty") && !Read<bool>(left, "Saving"));
                Assert.Equal("Zleft"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            }
            else
            {
                Assert.Same(target == ReloadTarget.PeerSearch ? (Control)search : editor.TextArea, focused);
                Assert.Equal("missing", query!.Text);
                if (target == ReloadTarget.PeerSearch) Assert.Equal("Z", search.Text);
                Assert.Equal("left", Read<TextEditor>(left, "Editor").Text);
            }
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes("Ж" + text), await File.ReadAllBytesAsync(file));
        }
        finally
        {
            release.TrySetResult();
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    private static Task CheckSearchDuringSaveAsync(bool beforeReset, bool pressEnter, bool existingQuery)
        => HeadlessTests.RunAsync(async profile =>
    {
        var file = Path.Combine(profile, "page.log");
        await File.WriteAllTextAsync(file, "one\r\ntwo");
        var window = await OpenWorkspaceAsync();
        LogView? log = null;
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", file, false, null, true);
            log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(log.IsVisualAncestorOf(query));
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            var gate = (SemaphoreSlim)typeof(StorageService).GetField("_recentGate", Private)!.GetValue(Field(window, "_storage"))!;
            var pending = Read<System.Collections.IDictionary>(Field(window, "_workspace"), "PendingSaves");
            var timer = (DispatcherTimer)typeof(LogView).GetField("_searchDebounce", Private)!.GetValue(log)!;
            var results = (StackPanel)typeof(LogView).GetField("_searchResultButtons", Private)!.GetValue(log)!;
            var ticked = false;
            timer.Tick += (_, _) => ticked = true;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? save = null;
            if (existingQuery)
            {
                Assert.True(query.Focus());
                window.KeyTextInput("Жone");
                await HeadlessTests.WaitForAsync(() => ticked && !timer.IsEnabled);
            }
            await gate.WaitAsync();
            try
            {
                if (beforeReset)
                {
                    // Delay only the save continuation, not the query's input or timer.
                    Assert.True(query.Focus());
                    var ui = SynchronizationContext.Current!;
                    SynchronizationContext.SetSynchronizationContext(new DelayedSaveContext(ui, release.Task));
                    try { save = CallAsync(window, "SaveAsync", false); }
                    finally { SynchronizationContext.SetSynchronizationContext(ui); }
                }
                else
                {
                    Press(window, Key.S, RawInputModifiers.Control, PhysicalKey.S);
                    await HeadlessTests.WaitForAsync(() => pending.Contains(file));
                    Assert.True(query.Focus());
                }
                if (!existingQuery)
                {
                    window.KeyTextInput("Жone");
                    await HeadlessTests.WaitForAsync(() => ticked);
                }
                if (pressEnter) Press(window, Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
                Assert.True(log.IsWritingPage);
                Assert.Equal(!beforeReset, pending.Contains(file));
                Assert.Empty(results.Children);
            }
            finally
            {
                release.SetResult();
                gate.Release();
                if (save is not null) await save;
            }

            await HeadlessTests.WaitForAsync(() => !log.HasPendingEdit && editor.IsEffectivelyVisible && !timer.IsEnabled
                && typeof(LogView).GetField("_searchCancellation", Private)!.GetValue(log) is null);
            Assert.True(Assert.Single(results.Children).IsEffectivelyVisible);
            Assert.Equal("Жone", editor.SelectedText);
            Assert.True(query.IsFocused);
            Assert.Equal("Жone", query.Text);
            Assert.Equal("Жone\r\ntwo"u8.ToArray(), await File.ReadAllBytesAsync(file));
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(Key.A)]
    [InlineData(Key.Left)]
    [InlineData(Key.Right)]
    public Task KeyboardSelectionDuringPageSaveKeepsQueryFocus(Key navigation)
        => CheckInputDuringSaveAsync(true, false, false, navigation);

    [Theory]
    [InlineData(Key.CapsLock, PhysicalKey.CapsLock)]
    [InlineData(Key.F12, PhysicalKey.F12)]
    [InlineData(Key.LeftShift, PhysicalKey.ShiftLeft)]
    public Task UnboundKeyDuringPageSaveDoesNotClaimQuery(Key key, PhysicalKey physical)
        => CheckInputDuringSaveAsync(true, false, false, Key.None, (key, physical));

    private static Task CheckInputDuringSaveAsync(bool startInSearch, bool typeInSearch, bool erase, Key navigation,
        (Key Key, PhysicalKey Physical)? unbound = null)
        => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        var file = Path.Combine(profile, "page.log");
        await File.WriteAllTextAsync(file, "one");
        var window = await OpenWorkspaceAsync();
        LogView? log = null;
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", file, false, null, true);
            log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(log.IsVisualAncestorOf(query));
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            Assert.Equal("Жone", editor.Text);
            if (startInSearch) Assert.True(query.Focus());
            if (navigation != Key.None) window.KeyTextInput("abc");
            var gate = (SemaphoreSlim)typeof(StorageService).GetField("_recentGate", Private)!.GetValue(Field(window, "_storage"))!;
            var pending = Read<System.Collections.IDictionary>(Field(window, "_workspace"), "PendingSaves");
            await gate.WaitAsync();
            try
            {
                Press(window, Key.S, RawInputModifiers.Control, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => pending.Contains(file));
                Assert.True(log.IsWritingPage);
                Assert.Equal("Жone", await File.ReadAllTextAsync(file));
                if (unbound is { } input)
                {
                    Assert.True(query.IsFocused);
                    Press(window, input.Key, RawInputModifiers.None, input.Physical);
                    Assert.True(query.IsFocused);
                }
                if (navigation == Key.A)
                {
                    Press(window, Key.A, RawInputModifiers.Control, PhysicalKey.A);
                    Assert.Equal("abc", query.SelectedText);
                }
                else if (navigation == Key.Left)
                {
                    Press(window, Key.Left, RawInputModifiers.Shift, PhysicalKey.ArrowLeft);
                    Assert.Equal("c", query.SelectedText);
                }
                else if (navigation == Key.Right)
                {
                    Press(window, Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft);
                    Assert.Equal(2, query.CaretIndex);
                    Press(window, Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight);
                    Assert.Equal(3, query.CaretIndex);
                }
                if (typeInSearch)
                {
                    Assert.True(query.Focus());
                    window.KeyTextInput("a");
                    Assert.Equal("a", query.Text);
                    if (erase)
                    {
                        Press(window, Key.Back, RawInputModifiers.None, PhysicalKey.Backspace);
                        Assert.Equal("", query.Text);
                    }
                }
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var keepQuery = typeInSearch || navigation != Key.None;
            Assert.True(keepQuery ? query.IsFocused : editor.TextArea.IsKeyboardFocusWithin,
                $"Focus after save: {window.FocusManager.GetFocusedElement()}");
            window.KeyTextInput("b");
            Assert.Equal(keepQuery, query.IsFocused);
            Assert.Equal(navigation switch
            {
                Key.A => "b", Key.Left => "abb", Key.Right => "abcb",
                _ => erase ? "b" : typeInSearch ? "ab" : ""
            }, query.Text ?? "");
            Assert.Equal(keepQuery ? "Жone" : "Жbone", log.VisiblePageEditor!.Text);
            Assert.Equal(!keepQuery, log.HasPendingEdit);
            Assert.Equal("Жone", await File.ReadAllTextAsync(file));
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EditingLogPageKeepsInputInLocalSearchIfRefocusedWhileLoading(bool returnToSearch) => HeadlessTests.RunAsync(async profile =>
    {
        Ui.Initialize("ru");
        const string text = "one\r\ntwo";
        var file = Path.Combine(profile, "local.log");
        await File.WriteAllTextAsync(file, text);
        var window = await OpenWorkspaceAsync(file);
        var log = Read<LogView>(ActiveTab(window), "Log");
        try
        {
            await log.InitialPageLoad;
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(log.IsVisualAncestorOf(query));
            window.KeyTextInput("abc");
            var edit = log.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), "Открыть текущую страницу для правок"));
            Assert.True(edit.Focus(NavigationMethod.Tab));
            edit.Click += (_, _) =>
            {
                Assert.False(edit.IsEnabled);
                Assert.Null(log.VisiblePageEditor);
                if (!returnToSearch) return;
                Assert.True(query.Focus());
                query.CaretIndex = query.SelectionStart = query.SelectionEnd = 3;
            };
            Press(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space);
            await HeadlessTests.WaitForAsync(() => edit.IsEnabled && log.VisiblePageEditor is not null);
            window.KeyTextInput("Ж");
            Assert.Equal(returnToSearch ? text : "Ж" + text, log.VisiblePageEditor!.Text);
            Assert.Equal(returnToSearch, query.IsFocused);
            Assert.Equal(returnToSearch ? "abcЖ" : "abc", query.Text);
            Assert.Equal(!returnToSearch, log.HasPendingEdit);
            Assert.Equal(text, await File.ReadAllTextAsync(file));
        }
        finally
        {
            log.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task TypingInSearchScrollsToTheFirstEditorMatchAndKeepsFocus() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-scroll.txt");
        var padding = string.Concat(Enumerable.Repeat("other row\n", 200));
        var first = padding + new string('x', 300);
        var second = first + "needle-one\n" + padding;
        var contents = second + "needle-two\n";
        await File.WriteAllTextAsync(path, contents);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var input = (TextBox)Field(window, "_searchInput");
            editor.WordWrap = false;
            editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            editor.TextArea.Focus();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            Assert.True(input.IsFocused);

            window.KeyTextInput("needle");
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => editor.SelectionStart == first.Length
                && editor.SelectedText == "needle");
            Assert.True(view.ScrollOffset.X > 0);
            Assert.True(view.ScrollOffset.Y > 0);
            Assert.True(input.IsFocused);

            window.KeyTextInput("-two");
            await HeadlessTests.WaitForAsync(() => editor.SelectionStart == second.Length
                && editor.SelectedText == "needle-two");
            Assert.True(input.IsFocused);
            Assert.Equal(contents, editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task DetachedTabRetainsWhitespaceModeAndTracksItsOwnSelection() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings
        {
            ShowWhitespace = true, WhitespaceOnlyInSelection = true
        });
        var primary = await OpenWorkspaceAsync();
        MainWindow? detached = null;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "one two\nthree");
            Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
            detached = Assert.IsType<MainWindow>(primary.FindOtherWindow());
            var editor = Read<TextEditor>(ActiveTab(detached), "Editor");
            Assert.Equal(WhitespaceMode.Selection, primary.GetValue(WhitespaceMarkers.ModeProperty));
            Assert.Equal(WhitespaceMode.Selection, detached.GetValue(WhitespaceMarkers.ModeProperty));
            detached.UpdateLayout();
            Assert.Equal(WhitespaceMode.Selection, editor.TextArea.GetValue(WhitespaceMarkers.ModeProperty));
            editor.SelectAll();
            Assert.Contains(", строк: 2", detached.FindControl<TextBlock>("FormatText")!.Text);
            Assert.DoesNotContain(", строк:", primary.FindControl<TextBlock>("FormatText")!.Text);
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Fact]
    public Task StatusBarCountsDistinctSelectedLinesIncludingDelimitersButNotTheNextLine() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "");
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var status = window.FindControl<TextBlock>("FormatText")!;
            editor.Text = "abc\r\n\r\ndef\r\nghi";
            editor.Select(3, 2);
            Assert.Contains("Выделено 2 симв., строк: 1", status.Text);
            editor.Select(1, 6);
            Assert.Contains("Выделено 6 симв., строк: 2", status.Text);
            editor.Select(1, 7);
            Assert.Contains("Выделено 7 симв., строк: 3", status.Text);
            var multi = Read<MultiCaretEditing>(tab, "MultiCaret");
            multi.SelectMatches([new(1, 0), new(2, 3), new(10, 7), new(13, 13)]);
            Assert.Contains("Выделено 5 симв., строк: 2", status.Text);
            editor.TextArea.ClearSelection();
            Assert.DoesNotContain(", строк:", status.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task StatusBarShowsTheCaretLineAndSelectionLengthWithoutMovingTheCaret() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "position.txt");
        const int line = 12_345;
        const int selected = 1_234;
        await File.WriteAllTextAsync(path, new string('\n', line - 1) + new string('я', selected));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var status = window.FindControl<TextBlock>("FormatText")!;
            editor.CaretOffset = editor.Document.TextLength;
            Assert.StartsWith("Строка 12.345 · Выделено 0 симв.", status.Text);
            editor.Select(editor.CaretOffset - selected, selected);
            Assert.StartsWith("Строка 12.345 · Выделено 1.234 симв.", status.Text);
            editor.TextArea.ClearSelection();
            Assert.StartsWith("Строка 12.345 · Выделено 0 симв.", status.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StatusBarTracksTheCurrentFileLineInPagedTabs(bool editable) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paged-position.log");
        const string row = "row with text\r\n";
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(row, 170)));
        var window = await OpenWorkspaceAsync();
        TextEditor? pageEditor = null;
        string? original = null;
        try
        {
            if (editable) await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            else await CallAsync(window, "OpenPathAsync", path, true, null);
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            await (Task)typeof(LogView).GetMethod("NavigateAsync", Private)!.Invoke(log, [80L * row.Length, true])!;
            var pageText = LogText(log);
            var status = window.FindControl<TextBlock>("FormatText")!;
            if (editable)
            {
                const string previousLines = "первая\rвторая\nтретья\r\n";
                pageEditor = PageEditor(log);
                original = pageEditor.Text;
                pageEditor.Text = previousLines + "четвёртая";
                pageEditor.CaretOffset = previousLines.Length + 4;
                pageEditor.Select(previousLines.Length, 4);
                Assert.StartsWith("Строка 84 · Выделено 4 симв., строк: 1", status.Text);
                pageEditor.Select(0, previousLines.Length);
                Assert.Contains(", строк: 3", status.Text);
            }
            else
            {
                pageText.CaretIndex = row.Length + 3;
                pageText.SelectionStart = row.Length;
                pageText.SelectionEnd = row.Length + 3;
                Assert.StartsWith("Строка 82 · Выделено 3 симв., строк: 1", status.Text);
                pageText.SelectionStart = 2 * row.Length;
                pageText.SelectionEnd = 1;
                Assert.Contains(", строк: 2", status.Text);
            }

            if (editable) pageEditor!.TextArea.ClearSelection();
            else pageText.SelectionStart = pageText.SelectionEnd;
            Assert.Contains("Выделено 0 симв.", status.Text);
            Assert.DoesNotContain(", строк:", status.Text);
        }
        finally
        {
            if (pageEditor is not null) pageEditor.Text = original;
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task DraggingSearchBorderResizesResultsAndKeepsBothEditorsVisible() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "resize.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 80).Select(i => $"hit {i}"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("hit");
            var results = (ListBox)Field(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80 && results.Bounds.Height > 0);
            window.UpdateLayout();
            var initial = results.Bounds.Height;
            var handle = SearchHandle(window);
            Assert.Contains("Двойной щелчок", Assert.IsType<string>(ToolTip.GetTip(handle)));
            DragSearchHandle(window, handle, -120);
            Assert.Equal(initial + 120, results.Bounds.Height);
            Assert.True(((TextBox)Field(window, "_searchInput")).IsFocused);
            var toggle = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => AutomationProperties.GetName(b) == "Скрыть список результатов");
            ClickAtCenter(window, toggle);
            window.UpdateLayout();
            Assert.False(handle.IsEffectivelyVisible);
            ClickAtCenter(window, toggle);
            window.UpdateLayout();
            Assert.Equal(initial + 120, results.Bounds.Height);

            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Vertical);
            var second = Read<TextEditor>(ActiveTab(window), "Editor");
            second.Text = editor.Text;
            Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80);
            window.Width = 650;
            window.Height = 360;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 360);
            DragSearchHandle(window, handle, -500);
            Assert.True(editor.Bounds.Height >= 24 && second.Bounds.Height >= 24,
                $"Editor heights: {editor.Bounds.Height}, {second.Bounds.Height}");
            Assert.InRange(results.Bounds.Height, 32, initial);
            Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            window.UpdateLayout();
            Assert.False(handle.IsEffectivelyVisible);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(1080, 700)]
    [InlineData(650, 360)]
    public Task MaximizedGlobalSearchKeepsSplitProxyInputAndResultVisible(int width, int height) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "proxy-search.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 80).Select(i => $"hit {i}"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            window.Width = width;
            window.Height = height;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Size == new Size(width, height));
            var tab = ActiveTab(window);
            Invoke(window, "ShowProxyChecker");
            var checker = Read<ProxyCheckerView>(ActiveTab(window), "ProxyChecker");
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Vertical);
            window.UpdateLayout();
            var input = Assert.Single(checker.GetVisualDescendants().OfType<TextEditor>());
            var list = Assert.Single(checker.GetVisualDescendants().OfType<ListBox>());
            input.Text = new string('x', 80); // Long enough for the horizontal scrollbar, no valid address.
            Click(Assert.Single(checker.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Проверить")));
            await HeadlessTests.WaitForAsync(() => list.ContainerFromIndex(0) is ListBoxItem { Bounds.Height: > 0 });
            var rowHeight = list.ContainerFromIndex(0)!.Bounds.Height;
            Invoke(window, "Select", tab);
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("hit");
            var results = (ListBox)Field(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80 && results.Bounds.Height > 0);
            var initial = results.Bounds.Height;
            DragSearchHandle(window, SearchHandle(window.FindControl<Border>("PanelHost")!), -800);
            var text = input.TextArea.TextView;
            var scroll = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
            var scrollbar = Assert.IsType<double>(window.FindResource("ScrollBarSize"));
            Assert.True(text.Bounds.Height >= text.DefaultLineHeight + scrollbar && scroll.Viewport.Height >= rowHeight,
                $"Checker: {checker.Bounds}, input: {text.Bounds}, list: {scroll.Viewport}, search: {results.Bounds}");
            Assert.True(results.Bounds.Height >= 32);
            if (height == 700) Assert.True(results.Bounds.Height > initial);
            ClickAtCenter(window, Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0)));
            Assert.Equal(0, list.SelectedIndex);
        }
        finally { await CloseAsync(window); }
    });

    private static Control SearchHandle(Control scope) => Assert.Single(scope.GetVisualDescendants().OfType<Control>(),
        c => AutomationProperties.GetAutomationId(c) == "SearchResultsResize");

    private static void DragSearchHandle(Window window, Control handle, double delta)
    {
        window.UpdateLayout();
        var start = handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!.Value;
        var end = start + new Vector(0, delta);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left);
        window.UpdateLayout();
    }

    [Theory]
    [InlineData(Orientation.Horizontal)]
    [InlineData(Orientation.Vertical)]
    public Task DraggingLogSearchUsesTheLocalPaneAndResetsOnDoubleClick(Orientation split) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "resize.log");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 80).Select(i => $"hit {i}"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("hit");
            var buttons = (StackPanel)typeof(LogView).GetField("_searchResultButtons", Private)!.GetValue(log)!;
            await HeadlessTests.WaitForAsync(() => buttons.Children.Count >= 5);
            window.UpdateLayout();
            var results = Assert.Single(log.GetVisualDescendants().OfType<ScrollViewer>(), v => v.Content == buttons);
            var initial = results.Bounds.Height;
            var handle = SearchHandle(log);
            DragSearchHandle(window, handle, -160);
            Assert.Equal(initial + 160, results.Bounds.Height);
            ClickAtCenter(window, buttons.Children[4]);
            await HeadlessTests.WaitForAsync(() => LogText(log).SelectionStart == LogText(log).Text!.IndexOf("hit 5", StringComparison.Ordinal));

            window.Width = 760;
            window.Height = 360;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 360);
            window.UpdateLayout();
            Assert.True(LogText(log).Bounds.Height >= 58, $"Log: {log.Bounds}, text: {LogText(log).Bounds}");
            Assert.InRange(results.Bounds.Height, 28, 100);
            window.Height = 700;
            await HeadlessTests.WaitForAsync(() => results.Bounds.Height == initial + 160);
            ClickAtCenter(window, handle);
            ClickAtCenter(window, handle);
            window.UpdateLayout();
            Assert.Equal(initial, results.Bounds.Height);

            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), split);
            window.UpdateLayout();
            DragSearchHandle(window, handle, -500);
            Assert.True(LogText(log).Bounds.Height >= 58, $"Log height: {LogText(log).Bounds.Height}");
            Assert.True(results.Bounds.Height >= 28);
            Assert.True(results.TranslatePoint(new Point(0, results.Bounds.Height), log)!.Value.Y <= log.Bounds.Height);
            DragSearchHandle(window, handle, 500);
            Assert.InRange(results.Bounds.Height, 28, 40);

            window.Width = 650;
            window.Height = 360;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 360);
            window.UpdateLayout();
            var bottom = results.TranslatePoint(new Point(0, results.Bounds.Height), log)!.Value.Y;
            var text = LogText(log);
            Assert.True(text.TranslatePoint(default, log)!.Value.Y >= 0 && text.Bounds.Height >= 22 && bottom <= log.Bounds.Height,
                $"Pane: {log.Bounds}, text: {text.Bounds}, list bottom: {bottom}");
            ClickAtCenter(window, buttons.Children[0]);
            await HeadlessTests.WaitForAsync(() => text.SelectionStart == 0);
            Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            window.UpdateLayout();
            Assert.False(handle.IsEffectivelyVisible);
            Assert.Contains(log.GetVisualDescendants().OfType<Button>(),
                b => Equals(b.Content, "Поиск в логе") && b.IsEffectivelyVisible);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ShortSplitLogKeepsTextHitsAndLevelActionsReachable() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "levels-search.log");
        await File.WriteAllLinesAsync(path, ["Info hit 1", "Error hit 2", "Error hit 3"]);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Vertical);
            Invoke(window, "Select", tab);
            window.Width = 650;
            window.Height = 360;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Size == new Size(650, 360));
            await log.ShowLevelFilterAsync();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("hit");
            var buttons = (StackPanel)typeof(LogView).GetField("_searchResultButtons", Private)!.GetValue(log)!;
            await HeadlessTests.WaitForAsync(() => buttons.Children.Count == 3);
            DragSearchHandle(window, SearchHandle(log), -500);
            CheckViewport();

            var levels = Assert.Single(log.GetVisualDescendants().OfType<LogLevelFilterPanel>());
            var info = Assert.Single(levels.GetVisualDescendants().OfType<ToggleButton>(), b => Equals(b.Content, "Info"));
            info.BringIntoView();
            ClickAtCenter(window, info);
            await HeadlessTests.WaitForAsync(() => buttons.Children.Count == 2
                && log.VisibleLogText.Text?.StartsWith("Error hit 2", StringComparison.Ordinal) == true);
            window.UpdateLayout();
            CheckViewport();
            log.VisibleLogText.ClearSelection();
            ClickAtCenter(window, buttons.Children[0]);
            await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "hit");

            window.Height = 800;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 800);
            window.UpdateLayout();
            Assert.True(levels.TranslatePoint(new Point(0, levels.Bounds.Height), log)!.Value.Y
                <= log.VisibleLogText.TranslatePoint(default, log)!.Value.Y);
            window.Height = 360;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 360);
            window.UpdateLayout();
            CheckViewport();
            var close = Assert.Single(log.GetVisualDescendants().OfType<Button>(),
                b => AutomationProperties.GetName(b) == "Закрыть поиск (Esc)");
            close.BringIntoView();
            ClickAtCenter(window, close);
            window.UpdateLayout();
            Assert.False(SearchHandle(log).IsEffectivelyVisible);
            Assert.True(levels.IsEffectivelyVisible);

            void CheckViewport()
            {
                var text = log.VisibleLogText;
                var viewer = Assert.Single(text.GetVisualDescendants().OfType<ScrollViewer>());
                var presenter = Assert.Single(text.GetVisualDescendants().OfType<TextPresenter>());
                var lineHeight = presenter.TextLayout.TextLines[0].Height;
                var hit = buttons.Children[0];
                var top = text.TranslatePoint(default, log)!.Value.Y;
                var hitTop = hit.TranslatePoint(default, log)!.Value.Y;
                Assert.True(top >= 0 && text.Bounds.Y >= 0 && viewer.Viewport.Height >= lineHeight && top + text.Bounds.Height <= hitTop
                    && hit.Bounds.Height > 0 && hitTop + hit.Bounds.Height <= log.Bounds.Height,
                    $"Log: {log.Bounds}, text: {text.Bounds} at {top}, viewport: {viewer.Viewport}, line: {lineHeight}, hit: {hit.Bounds} at {hitTop}");
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SwitchingBetweenGlobalAndLogSearchKeepsIndependentSizes() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "local.log");
        var notes = Path.Combine(profile, "notes.txt");
        var lines = Enumerable.Range(1, 30).Select(i => $"hit {i}");
        await File.WriteAllLinesAsync(path, lines);
        await File.WriteAllLinesAsync(notes, lines);
        var window = await OpenWorkspaceAsync(path, notes);
        try
        {
            var logTab = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
            var log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("hit");
            var results = (ListBox)Field(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 30);
            DragSearchHandle(window, SearchHandle(window.FindControl<Border>("PanelHost")!), -800);
            var expanded = results.Bounds.Height;
            Invoke(window, "Select", logTab);
            window.UpdateLayout();
            Assert.True(results.Bounds.Height < expanded);
            Assert.True(LogText(log).Bounds.Height >= 58);
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.UpdateLayout();
            Assert.False(results.IsEffectivelyVisible);
            Assert.True(SearchHandle(log).IsEffectivelyVisible);
            Assert.True(LogText(log).Bounds.Height > 150);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task FindAllSelectsBeyondThePreviewListAndTheListCanBeCollapsed() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "find-all.txt");
        await File.WriteAllTextAsync(path, string.Join('\n', Enumerable.Range(1, 140).Select(i => $"v{i:D3} keep")));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            window.Width = 650;
            window.Height = 360;
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            var input = (TextBox)Field(window, "_searchInput");
            var replacement = (TextBox)Field(window, "_replacement");
            var results = (ListBox)Field(window, "_searchResults");
            var findAll = (Button)Field(window, "_findAll");
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            input.Text = @"v\d+";
            await HeadlessTests.WaitForAsync(() => results.Items.Count == 100
                && input.Bounds.Width > 100 && replacement.IsVisible && replacement.Bounds.Width > 100);
            Assert.Equal(input.Bounds.Width, replacement.Bounds.Width);
            var toggle = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == "Скрыть список результатов");
            Click(toggle);
            Assert.False(results.IsVisible);
            Assert.Equal(100, results.Items.Count);
            Click(toggle);
            Assert.True(results.IsVisible);

            Click(findAll);
            await HeadlessTests.WaitForAsync(() => MultiCaretEditing.Count(editor.TextArea) == 140);
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);
            var status = window.FindControl<TextBlock>("FormatText")!;
            Assert.Contains("Выделено 560 симв., строк: 140", status.Text);
            window.KeyTextInput("X");
            Assert.Equal(string.Join('\n', Enumerable.Repeat("X keep", 140)), editor.Text);
            Assert.Contains("Выделено 0 симв.", status.Text);
            Assert.DoesNotContain(", строк:", status.Text);
            editor.Undo();
            Assert.StartsWith("v001 keep", editor.Text);
            Assert.EndsWith("v140 keep", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(4, 0, false)]
    [InlineData(4, 3, true)]
    public Task PendingFindAllPreservesManualCaretAndSelection(int start, int length, bool returnToPanel) =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string original = "hit old hit";
            var path = Path.Combine(profile, "late-find-all.txt");
            await File.WriteAllTextAsync(path, original);
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                editor.Select(0, 0);
                Invoke(window, "OpenSearchPanel", true);
                ((TextBox)Field(window, "_searchInput")).Text = "hit";
                Assert.True(((Button)Field(window, "_findAll")).Focus());

                var pending = CallAsync(window, "FindMatchesAsync", true, false);
                Assert.False(pending.IsCompleted);
                Assert.True(editor.TextArea.Focus());
                editor.Select(start, length);
                if (returnToPanel) Assert.True(((TextBox)Field(window, "_replacement")).Focus());
                await pending;

                Assert.Equal(2, ((ListBox)Field(window, "_searchResults")).ItemCount);
                Assert.Equal(1, MultiCaretEditing.Count(editor.TextArea));
                Assert.Equal(start, editor.SelectionStart);
                Assert.Equal(length, editor.SelectionLength);
                if (returnToPanel) Assert.True(editor.TextArea.Focus());
                window.KeyTextInput("X");
                Assert.Equal(original.Remove(start, length).Insert(start, "X"), editor.Text);
                editor.Undo();
            }
            finally { await CloseAsync(window); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FindAllPreservesFocusChangesWhileSearchingLargeJsonLines(bool moveFocus) => HeadlessTests.RunAsync(async profile =>
    {
        const int lines = 31_328;
        const string value = "abcdefghijklmnopqrstuvwxyz0123";
        var line = $$"""{"message":"{{new string('x', 330)}}","oauth":"{{value}}","id":123}""" + "\n";
        var original = string.Concat(Enumerable.Repeat(line, lines));
        var path = Path.Combine(profile, "find-all.jsonl");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            ((TextBox)Field(window, "_searchInput")).Text = """(?<=oauth":")[^"]{30}""";
            var replacement = (TextBox)Field(window, "_replacement");
            var button = (Button)Field(window, "_findAll");
            Assert.True(button.Focus());

            // Stay in this dispatcher turn until Q is entered, ahead of the search continuation.
            var search = CallAsync(window, "FindMatchesAsync", true, false);
            Assert.False(search.IsCompleted);
            if (moveFocus)
            {
                Assert.True(replacement.Focus());
                window.KeyTextInput("Q");
                Assert.Equal("Q", replacement.Text);
            }
            await search;

            Assert.Equal(lines, MultiCaretEditing.Count(editor.TextArea));
            if (moveFocus)
            {
                Assert.True(replacement.IsKeyboardFocusWithin);
                window.KeyTextInput("!");
                Assert.Equal("Q!", replacement.Text);
                Assert.Equal(original, editor.Text);
                return;
            }
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);
            window.KeyTextInput("!");
            Assert.Equal(original.Replace(value, "!", StringComparison.Ordinal), editor.Text);
            Press(window, Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "Z");
            Assert.Equal(original, editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(100_000)]
    [InlineData(100_001)]
    public Task FindAllCaretLimitAppliesToTheWholeDocument(int matches) => HeadlessTests.RunAsync(async profile =>
    {
        var original = string.Concat(Enumerable.Repeat("needle keep\n", matches));
        var path = Path.Combine(profile, "matches.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "needle";
            editor.Select(7, 4);

            await CallAsync(window, "FindMatchesAsync", true, false);

            if (matches > MultiCaretEditing.MaxCarets)
            {
                Assert.True(input.IsKeyboardFocusWithin);
                Assert.Equal(1, MultiCaretEditing.Count(editor.TextArea));
                Assert.Equal("keep", editor.SelectedText);
                Assert.Contains("максимум", ((TextBlock)Field(window, "_searchStatus")).Text);
                Assert.Equal(original, editor.Text);
                return;
            }

            Assert.Equal(matches, MultiCaretEditing.Count(editor.TextArea));
            editor.TextArea.TextView.EnsureVisualLines();
            Assert.True(editor.TextArea.TextView.VisualLines.Count < matches);
            window.KeyTextInput("!");
            Assert.Equal(original.Replace("needle", "!", StringComparison.Ordinal), editor.Text);
            Press(window, Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "Z");
            Assert.Equal(original, editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LargeFileChoiceIsAppliedAndRememberedAcrossRestart(bool openAsLog) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first-large.txt");
        var second = Path.Combine(profile, "second-large.txt");
        await CreateFileWithLengthAsync(first, 128L * 1024 * 1024);
        await CreateFileWithLengthAsync(second, 128L * 1024 * 1024);
        var window = await OpenWorkspaceAsync();
        try
        {
            var open = CallAsync(window, "OpenPathAsync", first, false, null);
            var dialog = await WaitForLargeFileDialogAsync(window);
            Assert.Empty(Tabs(window));
            dialog.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
            Click(DialogButton(dialog, openAsLog ? "Открыть как лог" : "Открыть в редакторе"));
            await open;
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal(openAsLog, log.IsReadOnly);
            Assert.Equal(openAsLog, (await StorageService.OpenForTesting(profile).LoadSettingsAsync()).OpenLargeFilesAsLog);
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync();
        try
        {
            var restored = Read<LogView>(ActiveTab(window), "Log");
            await restored.InitialPageLoad;
            Assert.Equal(openAsLog, restored.IsReadOnly);
            await CallAsync(window, "OpenPathAsync", second, false, null).WaitAsync(TimeSpan.FromSeconds(5));
            var remembered = Read<LogView>(ActiveTab(window), "Log");
            await remembered.InitialPageLoad;
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(second, remembered.Path);
            Assert.Equal(openAsLog, remembered.IsReadOnly);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task LargeFilePromptIsStrictlyAboveThresholdAndCancelDoesNotRemember() => HeadlessTests.RunAsync(async profile =>
    {
        const long threshold = 100L * 1024 * 1024;
        var exact = Path.Combine(profile, "exact.txt");
        var above = Path.Combine(profile, "above.txt");
        await CreateFileWithLengthAsync(exact, threshold);
        await CreateFileWithLengthAsync(above, threshold + 1);

        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", exact, false, null).WaitAsync(TimeSpan.FromSeconds(5));
            var editor = Read<LogView>(ActiveTab(window), "Log");
            await editor.InitialPageLoad;
            Assert.False(editor.IsReadOnly);
            Assert.Empty(window.OwnedWindows);

            var open = CallAsync(window, "OpenPathAsync", above, false, null);
            var dialog = await WaitForLargeFileDialogAsync(window);
            dialog.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
            Click(DialogButton(dialog, "Отмена"));
            await open;
            Assert.Single(Tabs(window));
            Assert.Null((await StorageService.OpenForTesting(profile).LoadSettingsAsync()).OpenLargeFilesAsLog);

            await CallAsync(window, "OpenPathAsync", above, true, null).WaitAsync(TimeSpan.FromSeconds(5));
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            Assert.True(log.IsReadOnly);
            Assert.Empty(window.OwnedWindows);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task SavingNamedPagedEditorKeepsItEditableAndPreservesTheRestOfTheFile() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paged-editor.txt");
        var original = string.Concat(Enumerable.Repeat("строка\r\n", 200));
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            var tab = ActiveTab(window);
            var editor = Read<LogView>(tab, "Log");
            await editor.InitialPageLoad;
            var page = PageEditor(editor);
            Assert.False(page.IsReadOnly);
            await CallAsync(window, "RememberClosedAsync", tab, false, false);
            var closed = Assert.Single((List<SessionTab>)Field(window, "_closedTabs"));
            page.Text = "правка\r\n" + page.Text!["строка\r\n".Length..];
            await CallAsync(window, "RestoreClosedAsync", closed);
            Assert.Same(editor, Read<LogView>(ActiveTab(window), "Log"));
            Assert.True(editor.HasPendingEdit);
            await editor.SavePageEditAsync();
            Assert.False(page.IsReadOnly);
            Assert.False(editor.HasPendingEdit);
            Assert.StartsWith("правка\r\n", page.Text);
            Assert.Equal("правка\r\n" + original["строка\r\n".Length..], await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    private static async Task CreateFileWithLengthAsync(string path, long length)
    {
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("test row\n", 200)));
        using var file = File.OpenWrite(path);
        file.SetLength(length);
    }

    private static async Task<Window> WaitForLargeFileDialogAsync(MainWindow window)
    {
        await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(dialog =>
            dialog.GetVisualDescendants().OfType<CheckBox>().Any(box => Equals(box.Content, "Запомнить выбор"))));
        return Assert.Single(window.OwnedWindows);
    }

    private static Button DialogButton(Window dialog, string caption) =>
        Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, caption));

    [Theory]
    [InlineData("Сохранить")]
    [InlineData("Без сохранения")]
    [InlineData("Отмена")]
    public Task ClosingEditedLogPageRespectsChoice(string choice) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "closing.log");
        await File.WriteAllTextAsync(path, "first row");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", Private)!.Invoke(log, null)!;
            var page = PageEditor(log);
            page.Text = "";
            await HeadlessTests.WaitForAsync(() => log.DisplayLineCount == 0);
            page.TextArea.PerformTextInput("replacement");
            Assert.Equal(1L, log.DisplayLineCount);
            var closing = CallAsync(window, "CloseTabAsync", tab);
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.Title == "Изменения страницы"));
            Click(DialogButton(Assert.Single(window.OwnedWindows), choice));
            await closing;
            Assert.Equal(choice == "Сохранить" ? "replacement" : "first row", await File.ReadAllTextAsync(path));
            if (choice == "Отмена")
            {
                Assert.Contains(tab, Tabs(window));
                Assert.True(log.HasPendingEdit);
                Assert.Equal("replacement", page.Text);
                log.DiscardPageEdits();
            }
            else Assert.DoesNotContain(tab, Tabs(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SwitchingDirtyNamedEditorPreservesTheBufferAndSource() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "unchanged.txt");
        await File.WriteAllTextAsync(path, "on disk");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            Read<TextEditor>(tab, "Editor").Text = "local changes";
            await CallAsync(window, "ToggleLogModeAsync", tab);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Assert.True(log.IsReadOnly);
            Assert.Equal("on disk", await File.ReadAllTextAsync(path));
            await CallAsync(window, "ToggleLogModeAsync", tab);
            Assert.Equal("local changes", Read<TextEditor>(tab, "Editor").Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            Assert.Equal(path, Property(tab, "Path"));
            Assert.Equal("on disk", await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task IdleLogReusesCheckpointUntilBookmarkChanges() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "stationary.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("line\n", 200)));
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            var pointer = Path.Combine(profile, "dotnet-demo", "session", "latest.json");
            await CallAsync(window, "SaveSessionAsync");
            var first = await File.ReadAllTextAsync(pointer);
            await CallAsync(window, "SaveSessionAsync");
            Assert.Equal(first, await File.ReadAllTextAsync(pointer));

            await (Task)typeof(LogView).GetMethod("NavigateAsync", Private)!.Invoke(log, [100L, true])!;
            await CallAsync(window, "SaveSessionAsync");
            Assert.NotEqual(first, await File.ReadAllTextAsync(pointer));
            var saved = await StorageService.OpenForTesting(profile).LoadSessionAsync();
            Assert.Equal(100L, Assert.Single(saved!.Tabs).Log!.Offset);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UpdateChecksAllWindowsAndSavesTheirTabsBeforeStartingHelper(bool automatic) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "page.log");
        await File.WriteAllTextAsync(path, "original");
        var window = await OpenWorkspaceAsync();
        MainWindow? detached = null;
        try
        {
            Invoke(window, "NewTab", "unsaved draft");
            await CallAsync(window, "OpenPathAsync", path, true, null);
            Invoke(window, "OpenTabWindow", ActiveTab(window), null);
            detached = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(detached), "Log") is LogView);
            var log = Read<LogView>(ActiveTab(detached), "Log");
            await log.InitialPageLoad;
            await EditLogPageAsync(log, "pending edit");
            var starts = 0;
            Func<Task> start = () => { starts++; return Task.CompletedTask; };
            await Assert.ThrowsAsync<IOException>(() => window.RestartForUpdateAsync(start, automatic));
            Assert.Equal(0, starts);
            Assert.Equal("pending edit", PageEditor(log).Text);
            Assert.True(window.IsVisible && detached.IsVisible);

            await log.SavePageEditAsync();
            var closedTabRestoreOperations = typeof(MainWindow).GetField("_closedTabRestoreOperations", Private)!;
            closedTabRestoreOperations.SetValue(detached, 1);
            try
            {
                await Assert.ThrowsAsync<IOException>(() => window.RestartForUpdateAsync(start, automatic));
                Assert.Equal(0, starts);
                Assert.True(window.IsVisible && detached.IsVisible);
            }
            finally { closedTabRestoreOperations.SetValue(detached, 0); }

            if (automatic)
            {
                Invoke(detached, "ShowProcessFinder");
                var transient = ActiveTab(detached);
                Assert.True(Read<bool>(transient, "IsTransient"));
                await Assert.ThrowsAsync<IOException>(() => window.RestartForUpdateAsync(start, automatic));
                Assert.Equal(0, starts);
                Assert.True(window.IsVisible && detached.IsVisible);
                await CallAsync(detached, "CloseTabAsync", transient);
            }

            Func<Task> failed = () => Task.FromException(new IOException("helper unavailable"));
            await Assert.ThrowsAsync<IOException>(() => window.RestartForUpdateAsync(failed, automatic));
            Assert.True(window.IsEnabled && detached.IsEnabled);
            var storage = StorageService.OpenForTesting(profile);
            await window.RestartForUpdateAsync(async () =>
            {
                starts++;
                var saved = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
                Assert.Equal(2, saved.Tabs.Count);
                Assert.Equal("unsaved draft", await storage.LoadDraftAsync(saved.Tabs.Single(tab => tab.Path is null)));
                Assert.Contains(saved.Tabs, tab => tab.Path == path);
            }, automatic);
            Assert.Equal(1, starts);
            Assert.False(window.IsVisible);
            Assert.False(detached.IsVisible);
            Assert.Equal("pending edit", await File.ReadAllTextAsync(path));
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    private static TextEditor PageEditor(LogView log) => (TextEditor)typeof(LogView).GetField("_pageEditor", Private)!.GetValue(log)!;

    private static TextBox LogText(LogView log) => (TextBox)typeof(LogView).GetField("_logText", Private)!.GetValue(log)!;

    private static async Task EditLogPageAsync(LogView log, string content)
    {
        await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", Private)!.Invoke(log, null)!;
        Assert.False(log.IsReadOnly);
        PageEditor(log).Text = content;
    }

    [Fact]
    public Task ExternalChangesReloadAnInactiveFileAndKeepTheView() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "watched.txt");
        var other = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(path, "before: retained selection");
        await File.WriteAllTextAsync(other, "active document");
        var window = await OpenWorkspaceAsync(path, other);
        try
        {
            var watched = Tabs(window).Single(tab => Equals(Property(tab, "Path"), path));
            var original = Read<TextEditor>(watched, "Editor");
            var stamp = Read<FileStamp>(watched, "Stamp");
            original.Select(8, 8);
            var temporary = Path.Combine(profile, "replacement.tmp");
            await File.WriteAllTextAsync(temporary, "after:  retained selection");
            File.SetLastWriteTimeUtc(temporary, stamp.LastWriteUtc);
            File.Move(temporary, path, overwrite: true);
            Assert.Equal(stamp.Length, new FileInfo(path).Length);
            Assert.Equal(stamp.LastWriteUtc, File.GetLastWriteTimeUtc(path));
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(watched, "Editor").Text == "after:  retained selection");
            Assert.Equal(other, Property(ActiveTab(window), "Path"));
            Assert.Equal(8, Read<TextEditor>(watched, "Editor").SelectionStart);
            Assert.Equal(8, Read<TextEditor>(watched, "Editor").SelectionLength);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AutoRefreshMenuPersistsTheFlagAndMovesUnsavedChangesToDraft() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "toggle.txt");
        await File.WriteAllTextAsync(path, "before");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var context = HeadlessTests.TabCommands(Read<TabItem>(tab, "Item"));
            var refresh = Assert.IsType<ToggleButton>(TabMenuAction(context, "Автообновление с диска"));
            Assert.True(refresh.IsChecked);
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(Read<bool>(tab, "AutoRefresh"));
            Assert.False(refresh.IsChecked);
            Assert.Null(Property(tab, "FileWatch"));
            await File.WriteAllTextAsync(path, "changed while paused");
            Assert.Equal("before", Read<TextEditor>(tab, "Editor").Text);
            await CallAsync(window, "SaveSessionAsync");
            var saved = await StorageService.OpenForTesting(profile).LoadSessionAsync();
            Assert.False(Assert.Single(saved!.Tabs).AutoRefresh);

            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(refresh.IsChecked);
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(tab, "Editor").Text == "changed while paused");
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");
            await File.WriteAllTextAsync(path, "another external value");
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(tab, "Editor").Text == "another external value");
            var draft = Assert.Single(Tabs(window), candidate => Property(candidate, "Path") is null);
            Assert.Equal("changed while paused + local", Read<TextEditor>(draft, "Editor").Text);
            Assert.True(Read<bool>(draft, "Dirty"));
            Assert.Same(tab, ActiveTab(window));
            Assert.Equal(MainWindow.ExternalDraftStatus, Property(tab, "DiskStatus"));
            Assert.True(Read<bool>(tab, "AutoRefresh"));

            await File.AppendAllTextAsync(path, "\nnext external line");
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(tab, "Editor").Text.EndsWith("next external line"));
            Assert.Single(Tabs(window), candidate => Property(candidate, "Path") is null);
            await CallAsync(window, "SaveSessionAsync");
            var storage = StorageService.OpenForTesting(profile);
            var session = await storage.LoadSessionAsync();
            var savedDraft = Assert.Single(session!.Tabs, candidate => candidate.Path is null);
            Assert.Equal("changed while paused + local", await File.ReadAllTextAsync(storage.GetDraftPath(savedDraft)!));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ExternalRefreshLinksAdjacentDraftAndOpensItFromNotice() => HeadlessTests.RunAsync(async profile =>
    {
        var sourcePath = Path.Combine(profile, "source.txt");
        var otherPath = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(sourcePath, "disk");
        await File.WriteAllTextAsync(otherPath, "other");
        var window = await OpenWorkspaceAsync(sourcePath, otherPath);
        try
        {
            var source = Tabs(window).Single(tab => Equals(Property(tab, "Path"), sourcePath));
            var other = Tabs(window).Single(tab => Equals(Property(tab, "Path"), otherPath));
            Invoke(window, "Select", source);
            var editor = Read<TextEditor>(source, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");
            var group = Assert.Single(Groups(window));
            var tabs = Read<WorkspaceTabs>(group, "Tabs");
            var sourceItem = Read<TabItem>(source, "Item");
            var otherItem = Read<TabItem>(other, "Item");
            Assert.Equal([sourceItem, otherItem], tabs.Items.OfType<TabItem>().ToArray());

            await File.WriteAllTextAsync(sourcePath, "external");
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(source, "Editor").Text == "external");
            window.UpdateLayout();

            var draft = Assert.Single(Tabs(window), tab => Property(tab, "Path") is null);
            var draftItem = Read<TabItem>(draft, "Item");
            Assert.Equal([sourceItem, draftItem, otherItem], tabs.Items.OfType<TabItem>().ToArray());
            Assert.Contains("draft-tab", draftItem.Classes);
            Assert.True(Read<Control>(draft, "DraftMark").IsVisible);
            Assert.Equal("source.txt", Property(draft, "DraftOriginName"));
            Assert.Equal("disk + local", Read<TextEditor>(draft, "Editor").Text);
            Assert.Same(source, ActiveTab(window));
            Assert.Single(tabs.GetVisualDescendants().OfType<DraftTransferVisual>());

            var groupView = Read<Grid>(group, "View");
            var notice = Assert.Single(groupView.Children.OfType<DraftTransferNotice>());
            Assert.Equal(MainWindow.ExternalDraftStatus, AutomationProperties.GetName(notice));
            var open = Assert.Single(Assert.IsType<Grid>(notice.Child).Children.OfType<Button>(),
                button => Equals(button.Content, "Открыть в редакторе"));
            Click(open);

            Assert.Same(draft, ActiveTab(window));
            Assert.DoesNotContain(notice, groupView.Children);
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(draft, "Editor").TextArea.IsFocused);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ExternalRefreshWithoutDraftTabReplacesTextUndoablyInSameTab() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "undoable.txt");
        await File.WriteAllTextAsync(path, "disk\r\nline");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");
            var group = Assert.Single(Groups(window));
            var tabs = Read<WorkspaceTabs>(group, "Tabs");
            Assert.Single(tabs.Items.OfType<TabItem>());

            await File.WriteAllTextAsync(path, "external\nfile");
            await HeadlessTests.WaitForAsync(() => editor.Text == "external\nfile");
            window.UpdateLayout();

            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.Same(tab, ActiveTab(window));
            Assert.Same(editor, Read<TextEditor>(tab, "Editor"));
            Assert.False(Read<bool>(tab, "Dirty"));
            Assert.Equal(LineEndingKind.Lf, Read<EditorFileFormat>(tab, "Format").Ending);
            Assert.Equal(MainWindow.ExternalUndoStatus, Property(tab, "DiskStatus"));
            Assert.Single(tabs.Items.OfType<TabItem>());
            Assert.Empty(tabs.GetVisualDescendants().OfType<DraftTransferVisual>());
            var notice = Assert.Single(Read<Grid>(group, "View").Children.OfType<DraftTransferNotice>());
            Assert.Equal(MainWindow.ExternalUndoStatus, AutomationProperties.GetName(notice));
            Assert.Single(Assert.IsType<Grid>(notice.Child).Children.OfType<Button>());

            editor.Undo();
            Assert.Equal("disk\nline + local", editor.Text);
            Assert.Equal(LineEndingKind.CrLf, Read<EditorFileFormat>(tab, "Format").Ending);
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.Redo();
            Assert.Equal("external\nfile", editor.Text);
            Assert.Equal(LineEndingKind.Lf, Read<EditorFileFormat>(tab, "Format").Ending);
            Assert.False(Read<bool>(tab, "Dirty"));
            Assert.Equal("external\nfile", await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningTextTabsFocusesOnlyTheSelectedEditor(bool startup) => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first.txt");
        var last = Path.Combine(profile, "last.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(last, "last");
        var window = await OpenWorkspaceAsync(startup ? [first, last] : []);
        try
        {
            if (!startup) await window.ReceivePathsAsync([first, last], activate: false);

            var selected = ActiveTab(window);
            Assert.Equal(last, Property(selected, "Path"));
            var editor = Read<TextEditor>(selected, "Editor");
            var other = Read<TextEditor>(Tabs(window).Single(tab => Equals(Property(tab, "Path"), first)), "Editor");
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            Assert.True(editor.TextArea.IsFocused);
            Assert.Equal(0, editor.CaretOffset);
            window.KeyTextInput("!");
            Assert.Equal("!last", editor.Text);
            Assert.Equal("first", other.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task EditsDuringStreamingSaveStayDirtyAndExternalReplacementIsStillDetected() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "editing.txt");
        var content = string.Concat(Enumerable.Repeat("data\r\n", 20000));
        await File.WriteAllTextAsync(path, content);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Invoke(window, "SetTabAutoRefresh", tab, false);
            editor.Document.Insert(0, "A");
            var saving = CallAsync(window, "SaveAsync", false);
            editor.Document.Insert(0, "B");
            await saving;
            Assert.Equal("A" + content, await File.ReadAllTextAsync(path));
            Assert.True(Read<bool>(tab, "Dirty"));
            Assert.StartsWith("BA", editor.Text);
            editor.Undo();
            Assert.False(Read<bool>(tab, "Dirty"));
            var stamp = Read<FileStamp>(tab, "Stamp");
            Assert.Equal((stamp, (TextEncodingKind?)null), Property(tab, "DecodedSnapshot"));

            await File.WriteAllTextAsync(path, "X" + content);
            File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
            Invoke(window, "SetTabAutoRefresh", tab, true);
            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor refreshed
                && refreshed.Document.GetCharAt(0) == 'X');
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplicitStartupPathDefersOnlyTheCoveredFileAndRestoresSelection(bool viaRecent) => HeadlessTests.RunAsync(async profile =>
    {
        var old = Path.Combine(profile, "previous.txt");
        var path = Path.Combine(profile, "requested.txt");
        await File.WriteAllTextAsync(old, "left right");
        await File.WriteAllTextAsync(path, "new");
        var window = await OpenWorkspaceAsync(old);
        var editor = Read<TextEditor>(ActiveTab(window), "Editor");
        editor.Select(5, 5);
        editor.CaretOffset = 5;
        await CloseAsync(window);
        window = await OpenWorkspaceAsync(path);
        try
        {
            Assert.Equal("new", Read<TextEditor>(ActiveTab(window), "Editor").Text);
            var covered = Tabs(window).Single(tab => Equals(Property(tab, "Path"), old));
            Assert.Null(Property(covered, "Editor"));
            Assert.NotNull(Property(covered, "Deferred"));
            if (viaRecent)
            {
                await CallAsync(window, "CloseTabAsync", covered);
                var recent = ((IEnumerable<RecentFileEntry>)Field(window, "_recent")).Single(item => item.Path == old);
                Assert.True(recent.Reversed);
                Assert.Equal(1, recent.LineCount);
                await CallAsync(window, "OpenRecentAsync", recent);
            }
            else
            {
                Invoke(window, "Select", covered);
                await HeadlessTests.WaitForAsync(() => Property(covered, "Deferred") is null);
            }
            Assert.Equal(old, Property(ActiveTab(window), "Path"));
            var restored = Read<TextEditor>(ActiveTab(window), "Editor");
            Assert.Equal("right", restored.SelectedText);
            Assert.Equal(5, restored.CaretOffset);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("previous.txt")]
    [InlineData("empty-missing.txt")]
    [InlineData("invalid.txt")]
    public Task FailedOrDuplicateStartupPathLeavesThePreviousTabUsable(string requested) => HeadlessTests.RunAsync(async profile =>
    {
        var old = Path.Combine(profile, "previous.txt");
        await File.WriteAllTextAsync(old, "previous");
        await File.WriteAllTextAsync(Path.Combine(profile, "invalid.txt"), "invalid\0data");
        await CloseAsync(await OpenWorkspaceAsync(old));
        var window = await OpenWorkspaceAsync(Path.Combine(profile, requested));
        try
        {
            var tab = Assert.Single(Tabs(window));
            Assert.Same(tab, ActiveTab(window));
            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is not null);
            Assert.Equal("previous", Read<TextEditor>(tab, "Editor").Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ExplicitStartupFileDoesNotDisplaceUnsavedDraft() => HeadlessTests.RunAsync(async profile =>
    {
        var old = Path.Combine(profile, "previous.txt");
        var requested = Path.Combine(profile, "requested.txt");
        await File.WriteAllTextAsync(old, "disk");
        await File.WriteAllTextAsync(requested, "other");
        var window = await OpenWorkspaceAsync(old);
        Read<TextEditor>(ActiveTab(window), "Editor").Text = "draft";
        await CloseAsync(window);
        window = await OpenWorkspaceAsync(requested);
        try
        {
            Assert.Equal("other", Read<TextEditor>(ActiveTab(window), "Editor").Text);
            var draft = Tabs(window).Single(tab => Equals(Property(tab, "Path"), old));
            Assert.True(Read<bool>(draft, "Dirty"));
            Assert.Equal("draft", Read<TextEditor>(draft, "Editor").Text);
            Assert.Equal("disk", await File.ReadAllTextAsync(old));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public async Task StartupSkipsRecognizedLogsAndHonorsCancellation()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "events.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("INFO: " + new string('x', 121) + "\n", 32768)));
        using var log = StartupDocument.Start([path])!;
        Assert.Null(await log.TakeAsync(path, default));
        using var canceled = StartupDocument.Start([path])!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.TakeAsync(path, new CancellationToken(true)));
        Assert.Null(await canceled.TakeAsync(path, default));
    }

    private static Task StartupPreparation(StartupDocument startup) =>
        (Task)typeof(StartupDocument).GetField("_pending", Private)!.GetValue(startup)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RestoredStartupTabFinishesAfterWindowOpensUnlessCanceled(bool cancel) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "inactive.txt");
        var active = Path.Combine(profile, "active.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(new string('x', 127) + "\n", 32768)));
        await File.WriteAllTextAsync(active, "previous selection");
        await CloseAsync(await OpenWorkspaceAsync(path, active));

        var gate = (SemaphoreSlim)typeof(OpenedFileText).GetField("LargeDocumentGate",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        MainWindow? window = null;
        try
        {
            object tab;
            await gate.WaitAsync();
            try
            {
                window = new MainWindow([path]) { Startup = StartupDocument.Start([path]) };
                window.Show();
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                tab = ActiveTab(window);
                Assert.Equal(path, Property(tab, "Path"));
                Assert.True(Read<bool>(tab, "Loading"));
                if (cancel) Read<CancellationTokenSource>(tab, "LoadCancellation").Cancel();
            }
            finally { gate.Release(); }

            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Loading"));
            if (cancel)
            {
                Assert.Null(Property(tab, "Editor"));
                Assert.NotNull(Property(tab, "Deferred"));
                await CallAsync(window, "OpenDeferredTabAsync", tab);
            }
            Assert.Null(Property(tab, "Deferred"));
            Assert.Equal(32769, Read<TextEditor>(tab, "Editor").Document.LineCount);
        }
        finally { if (window is { IsVisible: true }) await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartupSkipsEditorModelForExplicitTextLog(bool historyOnly) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "plain.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(new string('x', 127) + "\n", 32768)));
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            await Read<LogView>(ActiveTab(window), "Log").InitialPageLoad;
            if (historyOnly) await CallAsync(window, "CloseTabAsync", ActiveTab(window));
        }
        finally { await CloseAsync(window); }

        using var startup = StartupDocument.Start([path])!;
        var preparation = StartupPreparation(startup);
        await preparation;
        // Even when decoding wins the race with session restoration, no TextDocument is built.
        Assert.IsType<OpenedFileText>(Property(preparation, "Result"));
        window = new MainWindow([path]) { Startup = startup };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var tab = Assert.Single(Tabs(window));
            Assert.Equal(path, Property(tab, "Path"));
            Assert.Null(Property(tab, "Editor"));
            Assert.IsType<LogView>(Property(tab, "Log"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task StartupRejectsReplacedFileEvenWithSameMetadata() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "replaced.txt");
        Assert.Null(StartupDocument.Start([path, path]));
        Assert.Null(StartupDocument.Start([Path.ChangeExtension(path, "log")]));
        var text = string.Concat(Enumerable.Repeat(new string('a', 127) + "\n", 32768));
        await File.WriteAllTextAsync(path, text);
        var modified = File.GetLastWriteTimeUtc(path);
        using var startup = StartupDocument.Start([path])!;
        var preparation = StartupPreparation(startup);
        await preparation;
        Assert.NotNull(Property(preparation, "Result"));
        await File.WriteAllTextAsync(path, "!" + text[1..]);
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Null(await startup.TakeAsync(path, default));
    });

    [Fact]
    public Task LargeStartupTextCanBeEditedAndRestored() => HeadlessTests.RunAsync(async profile =>
    {
        const int lines = 32769;
        var line = new string('x', 127);
        var path = Path.Combine(profile, "large.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(line + "\n", lines)));

        var window = new MainWindow([path]) { Startup = StartupDocument.Start([path]) };
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.Equal(lines + 1, editor.Document.LineCount);
            Assert.Equal((Read<FileStamp>(tab, "Stamp"), (TextEncodingKind?)null), Property(tab, "DecodedSnapshot"));
            editor.Document.Replace(0, 1, "!");
            await CallAsync(window, "SaveAsync", false);
            Assert.StartsWith("!", await File.ReadAllTextAsync(path));
            Assert.Equal((await DocumentFiles.GetStampAsync(path), (TextEncodingKind?)null), Property(tab, "DecodedSnapshot"));
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync();
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.Equal(lines + 1, editor.Document.LineCount);
            Assert.Equal('!', editor.Document.GetCharAt(0));
            Assert.Equal((Read<FileStamp>(tab, "Stamp"), (TextEncodingKind?)null), Property(tab, "DecodedSnapshot"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClickingOpenTabReturnsKeyboardFocusToItsSavedCaret() => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first.txt");
        var second = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(first, "left right");
        await File.WriteAllTextAsync(second, "other");
        var window = await OpenWorkspaceAsync(first, second);
        try
        {
            var tab = Tabs(window).Single(tab => Equals(Property(tab, "Path"), first));
            var editor = Read<TextEditor>(tab, "Editor");
            editor.CaretOffset = 5;
            var header = TabSurface(Read<TabItem>(tab, "Item"));
            var point = header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);

            Assert.Same(tab, ActiveTab(window));
            Assert.True(editor.TextArea.IsFocused);
            Assert.Equal(5, editor.CaretOffset);
            window.KeyTextInput("middle ");
            Assert.Equal("left middle right", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CreatingNewTabLetsYouTypeWithoutClickingTheEditor(bool fromHome) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "before-new-tab.txt");
        await File.WriteAllTextAsync(path, "previous tab");
        var window = await OpenWorkspaceAsync(fromHome ? [] : [path]);
        try
        {
            var previous = fromHome ? null : Read<TextEditor>(ActiveTab(window), "Editor");
            previous?.TextArea.Focus();
            Press(window, Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");

            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Assert.NotSame(previous, editor);
            Assert.True(editor.TextArea.IsFocused);
            window.KeyTextInput("new text");
            Assert.Equal("new text", editor.Text);
            if (previous is not null) Assert.Equal("previous tab", previous.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RestoringTextTabFocusesAtTheSavedCaret() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "restore-position.txt");
        await File.WriteAllTextAsync(path, "start end");
        var window = await OpenWorkspaceAsync(path);
        try { Read<TextEditor>(ActiveTab(window), "Editor").CaretOffset = 6; }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync();
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            Assert.True(editor.TextArea.IsFocused);
            Assert.Equal(6, editor.CaretOffset);
            window.KeyTextInput("middle ");
            Assert.Equal("start middle end", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task OpeningTextTabDoesNotStealFocusFromSearchOpenedDuringLoading() => HeadlessTests.RunAsync(async profile =>
    {
        var previousPath = Path.Combine(profile, "previous.txt");
        var path = Path.Combine(profile, "pending.txt");
        await File.WriteAllTextAsync(previousPath, "previous");
        await File.WriteAllTextAsync(path, "file");
        var window = await OpenWorkspaceAsync(previousPath);
        try
        {
            Assert.True(Read<TextEditor>(ActiveTab(window), "Editor").TextArea.Focus());

            var opening = CallAsync(window, "OpenPathsAsync", new[] { path }, false, null);
            Assert.True(Read<bool>(ActiveTab(window), "Loading"));
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            Assert.True(input.IsFocused);

            await opening;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            Assert.True(input.IsFocused);
            window.KeyTextInput("search");
            Assert.Equal("search", input.Text);
            Assert.Equal("file", Read<TextEditor>(ActiveTab(window), "Editor").Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("\n", "\n")]
    [InlineData("\r\n", "\r\n")]
    [InlineData("\r\n", "\r")]
    public Task CopyingAndPastingWholeFileKeepsTabClean(string firstEnding, string lastEnding) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var firstLine = "Начало\t" + new string('x', 8192);
            var path = Path.Combine(profile, "round-trip.txt");
            await File.WriteAllTextAsync(path, $"{firstLine}{firstEnding}конец{lastEnding}");
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var tab = ActiveTab(window);
                var editor = Read<TextEditor>(tab, "Editor");
                var version = editor.Document.Version;
                editor.TextArea.Focus();
                editor.SelectAll();
                Assert.Equal(editor.Document.TextLength, editor.SelectionLength);
                ApplicationCommands.Copy.Execute(null, editor.TextArea);
                Assert.Equal($"{firstLine}{Environment.NewLine}конец{Environment.NewLine}", await window.Clipboard!.TryGetTextAsync());

                Press(window, Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                await HeadlessTests.WaitForAsync(() => editor.SelectionLength == 0);

                Assert.Equal($"{firstLine}\nконец\n", editor.Text);
                Assert.False(Read<bool>(tab, "Dirty"));
                Assert.False(editor.Document.UndoStack.CanUndo);
                Assert.Same(version, editor.Document.Version);
                Assert.Equal(editor.Document.TextLength, editor.CaretOffset);
                Assert.True(editor.TextArea.IsKeyboardFocusWithin);
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task IdenticalPasteDoesNotCopyTheSelectionOrInvalidateUndo() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new DocumentEditor();
        foreach (var length in new[] { 12, 255, 256, 257, 1023, 1024, 1025, 1024 * 1024 })
        {
            var text = length < 1024 * 1024 ? new string('я', length)
                : string.Concat(Enumerable.Repeat("\n" + new string('я', 127), length / 128));
            editor.Text = "[" + text + "]";
            editor.Select(1, length);
            var version = editor.Document.Version;
            var before = GC.GetAllocatedBytesForCurrentThread();
            EditorClipboard.PasteText(editor, text);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Same(version, editor.Document.Version);
            Assert.Equal(0, editor.SelectionLength);
            Assert.Equal(length + 1, editor.CaretOffset);
            if (length > 1025) Assert.True(allocated < length * sizeof(char), $"Paste allocated {allocated} bytes.");
            editor.Select(1, length);
            EditorClipboard.PasteText(editor, text[..^1] + "!");
            Assert.Equal('!', editor.Document.GetCharAt(length));
            editor.Undo();
            Assert.Equal("[" + text + "]", editor.Text);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ZoomThemeWrapAndTabSwitchKeepUndoAndRestoreTheEditedSession() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "wrapped.txt");
        var original = new string('w', 1024) + "\nконец";
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        var expected = original.Insert(256, "😀");
        double font;
        bool wrap;
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var minimap = Read<DocumentMinimap>(tab, "Minimap");
            font = editor.FontSize + 2;
            wrap = !editor.WordWrap;
            editor.Document.Insert(256, "😀");
            Invoke(window, "ResizeText", 2d);
            Invoke(window, "ToggleWrap");
            Invoke(window, "NewTab", "second");
            await CallAsync(window, "SelectThemeAsync", "saturn");
            Invoke(window, "Select", tab);
            window.UpdateLayout();
            Assert.Same(editor, Read<TextEditor>(tab, "Editor"));
            Assert.True(minimap.IsAttachedToVisualTree());
            Assert.Equal(font, editor.FontSize);
            Assert.Equal(wrap, editor.WordWrap);
            editor.Undo();
            Assert.Equal(original, editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));
            editor.Redo();
            Assert.Equal(expected, editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync();
        try
        {
            Assert.Equal(2, Tabs(window).Count());
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.Equal(path, Property(tab, "Path"));
            Assert.Equal(expected, editor.Text);
            Assert.Equal(font, editor.FontSize);
            Assert.Equal(wrap, editor.WordWrap);
            Assert.Equal(AppTheme.Saturn, FocusTheme.Current);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            await CallAsync(window, "SaveAsync", false);
            Assert.False(Read<bool>(tab, "Dirty"));
            Assert.Equal(expected, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task IdenticalPastePreservesEarlierChangesAndTheirUndoEntry() => HeadlessTests.RunAsync(async profile =>
    {
        var prefix = new string('x', 8192);
        var path = Path.Combine(profile, "replace.txt");
        await File.WriteAllTextAsync(path, prefix + "a");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.TextArea.Focus();
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync(prefix + "b");
            editor.SelectAll();
            Press(window, Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => editor.Text == prefix + "b");
            Assert.True(Read<bool>(tab, "Dirty"));

            await clipboard.SetTextAsync("b");
            editor.Select(prefix.Length, 1);
            editor.CaretOffset = prefix.Length;
            Press(window, Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => editor.SelectionLength == 0);
            Assert.Equal(prefix + "b", editor.Text);
            Assert.Equal(editor.Document.TextLength, editor.CaretOffset);
            Assert.True(Read<bool>(tab, "Dirty"));

            editor.Undo();
            Assert.Equal(prefix + "a", editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RetypingDeletedCharacterRestoresCleanTabAndPreservesUndo() => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "до Ж после";
        const int offset = 3;
        var path = Path.Combine(profile, "retype.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.TextArea.Focus();
            editor.Document.Remove(offset, 1);
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.CaretOffset = offset;
            window.KeyTextInput("Ж");
            Assert.Equal(original, editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));

            editor.Undo();
            Assert.Equal("до  после", editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.Undo();
            Assert.Equal(original, editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));
            editor.Redo();
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.Redo();
            Assert.False(Read<bool>(tab, "Dirty"));

            await CallAsync(window, "CloseTabAsync", tab);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(Tabs(window));
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RetypingUsesTheMostRecentlySavedText() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "saved-retype.txt");
        await File.WriteAllTextAsync(path, "old");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Replace(0, 3, "new");
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("new", await File.ReadAllTextAsync(path));
            Assert.False(Read<bool>(tab, "Dirty"));

            editor.Document.Replace(0, 3, "old");
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.Document.Replace(0, 3, "new");
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RepeatedClipboardPasteKeepsFocusAndAdvancesTheCaret() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paste.txt");
        await File.WriteAllTextAsync(path, "αoldω");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.Select(1, 3);
            editor.CaretOffset = 4;
            await window.Clipboard!.SetTextAsync("Ж");

            // Hold Control and repeat the same key-down event before releasing V.
            for (var index = 0; index < 4; index++)
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");

            await HeadlessTests.WaitForAsync(() => editor.Text == "αЖЖЖЖω");
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);
            Assert.Equal(5, editor.CaretOffset);
            Assert.Equal(0, editor.SelectionLength);
            window.KeyTextInput("!");
            Assert.Equal("αЖЖЖЖ!ω", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public Task MultiCaretPasteKeepsJsonStringsValidWithoutInsertingLineBreaks(string separator) =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string original = """
                [
                  { "name": "old1", "type": "A" },
                  { "name": "old2", "type": "B" },
                  { "name": "old3", "type": "C" }
                ]
                """;
            var path = Path.Combine(profile, "multiple.json");
            await File.WriteAllTextAsync(path, original);
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                editor.TextArea.Focus();
                var before = editor.Text;
                editor.CaretOffset = before.IndexOf("old1", StringComparison.Ordinal);
                for (var index = 0; index < 2; index++)
                    Press(window, Key.Down, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.ArrowDown);
                for (var index = 0; index < 4; index++)
                    Press(window, Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight);
                Assert.Equal(new[] { 4, 4, 4 }, editor.TextArea.Selection.Segments.Select(segment => segment.Length));
                await window.Clipboard!.SetTextAsync(string.Join(separator, ["new1", "new2", "new3"]));
                Press(window, Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                var expected = before.Replace("old", "new", StringComparison.Ordinal);
                await HeadlessTests.WaitForAsync(() => editor.Text == expected);
                using var parsed = JsonDocument.Parse(editor.Text);
                Assert.Equal(new[] { "new1", "new2", "new3" },
                    parsed.RootElement.EnumerateArray().Select(item => item.GetProperty("name").GetString()));
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task VerticalCaretsEditUnicodeAndUndoAsOneOperation() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "columns.txt");
        await File.WriteAllTextAsync(path, "abc\nx\nabc");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.CaretOffset = 2;
            const RawInputModifiers controlAlt = RawInputModifiers.Control | RawInputModifiers.Alt;
            Press(window, Key.Down, controlAlt, PhysicalKey.ArrowDown);
            Press(window, Key.Down, controlAlt, PhysicalKey.ArrowDown);
            Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));
            Assert.Equal(8, editor.CaretOffset);

            window.KeyTextInput("🙂");
            Assert.Equal("ab🙂c\nx🙂\nab🙂c", editor.Text);
            Press(window, Key.Back, RawInputModifiers.None, PhysicalKey.Backspace);
            Assert.Equal("abc\nx\nabc", editor.Text);

            editor.Undo();
            Assert.Equal("ab🙂c\nx🙂\nab🙂c", editor.Text);
            Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));
            editor.Undo();
            Assert.Equal("abc\nx\nabc", editor.Text);
            editor.Redo();
            Assert.Equal("ab🙂c\nx🙂\nab🙂c", editor.Text);
            Assert.Equal(14, editor.CaretOffset);

            Press(window, Key.Left, RawInputModifiers.Shift, PhysicalKey.ArrowLeft);
            Assert.Equal(new[] { 2, 2, 2 }, editor.TextArea.Selection.Segments.Select(segment => segment.Length));
            Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.Equal(1, MultiCaretEditing.Count(editor.TextArea));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task OccurrenceSelectionsCopyCutAndPasteByDocumentOrder() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "occurrences.txt");
        await File.WriteAllTextAsync(path, "foo\nfoo and foo");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.CaretOffset = 5;
            Press(window, Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
            Assert.Equal("foo", editor.SelectedText);
            Press(window, Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
            Assert.Equal(2, MultiCaretEditing.Count(editor.TextArea));
            Press(window, Key.L, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.L, "L");
            Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));

            ApplicationCommands.Copy.Execute(null, editor.TextArea);
            var copied = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(copied);
            Assert.Equal(string.Join(Environment.NewLine, new[] { "foo", "foo", "foo" }), await copied.TryGetTextAsync());

            ApplicationCommands.Cut.Execute(null, editor.TextArea);
            Assert.Equal("\n and ", editor.Text);
            Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));
            await window.Clipboard.SetTextAsync("1\r\n2\r\n3");
            Press(window, Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => editor.Text == "1\n2 and 3");
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);

            await window.Clipboard.SetTextAsync("!");
            Press(window, Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => editor.Text == "1!\n2! and 3!");
            Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task CtrlXWithoutSelectionCutsTheCurrentLineAndUndoRestoresIt()
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "cut-line.txt");
        await File.WriteAllTextAsync(path, "alpha\nbeta\nlast");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.CaretOffset = 7;
            Press(window, Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            await HeadlessTests.WaitForAsync(() => editor.Text == "alpha\nlast");

            var clipboard = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(clipboard);
            Assert.Equal("beta" + Environment.NewLine, await clipboard.TryGetTextAsync());
            editor.Undo();
            Assert.Equal("alpha\nbeta\nlast", editor.Text);

            editor.CaretOffset = editor.Text.Length;
            Press(window, Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            await HeadlessTests.WaitForAsync(() => editor.Text == "alpha\nbeta");
            clipboard = await window.Clipboard.TryGetDataAsync();
            Assert.NotNull(clipboard);
            Assert.Equal("last", await clipboard.TryGetTextAsync());
            editor.Undo();
            Assert.Equal("alpha\nbeta\nlast", editor.Text);

            editor.Text = "alpha\nbeta\n";
            editor.CaretOffset = editor.Text.Length;
            Press(window, Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            Assert.Equal("alpha\nbeta\n", editor.Text);
            clipboard = await window.Clipboard.TryGetDataAsync();
            Assert.NotNull(clipboard);
            Assert.Equal("last", await clipboard.TryGetTextAsync());
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task CtrlXWithMultipleEmptyCaretsDoesNotCutOnlyThePrimaryLine()
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "multi-caret-cut.txt");
        await File.WriteAllTextAsync(path, "first\nsecond\nthird");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.CaretOffset = 1;
            Press(window, Key.Down, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.ArrowDown);
            Assert.Equal(2, MultiCaretEditing.Count(editor.TextArea));
            Press(window, Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            Assert.Equal("first\nsecond\nthird", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task CtrlWheelChangesTextSizeWithoutScrollingTheEditorOrLog()
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "zoom.txt");
        await File.WriteAllTextAsync(path, string.Join('\n', Enumerable.Range(1, 200).Select(index => $"line {index}")));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            var view = editor.TextArea.TextView;
            var original = editor.FontSize;
            var lineNumbers = Assert.Single(editor.TextArea.LeftMargins.OfType<GroupedLineNumberMargin>());
            var originalLineNumberWidth = lineNumbers.Bounds.Width;
            var point = editor.TranslatePoint(new Point(12, 12), window)!.Value;

            window.MouseWheel(point, new Vector(0, -1));
            Assert.True(scroll.Offset.Y > 0);
            Assert.Equal(original, editor.FontSize);

            scroll.Offset = new Vector(0, view.GetVisualTopByDocumentLine(100) + 2);
            window.UpdateLayout();
            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.Control);
            window.UpdateLayout();
            Assert.Equal(original + 1, editor.FontSize);
            Assert.Equal(editor.FontSize, lineNumbers.GetValue(TextBlock.FontSizeProperty));
            Assert.True(lineNumbers.Bounds.Width > originalLineNumberWidth,
                $"Line number width stayed at {lineNumbers.Bounds.Width} DIP after zooming from {originalLineNumberWidth} DIP.");
            Assert.Equal(100, view.VisualLines[0].FirstDocumentLine.LineNumber);

            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var mapPoint = minimap.TranslatePoint(new Point(12, 12), window)!.Value;
            window.MouseWheel(mapPoint, new Vector(0, -1), RawInputModifiers.Control);
            window.UpdateLayout();
            Assert.Equal(original, editor.FontSize);
            Assert.Equal(original, lineNumbers.GetValue(TextBlock.FontSizeProperty));
            Assert.Equal(originalLineNumberWidth, lineNumbers.Bounds.Width);
            Assert.Equal(100, view.VisualLines[0].FirstDocumentLine.LineNumber);

            var openLog = (Task?)Invoke(window, "OpenPathAsync", path, true, null);
            Assert.NotNull(openLog);
            await openLog;
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(window), "Log") is LogView);
            var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            await log.InitialPageLoad;
            log.WordWrap = false;
            var logText = Assert.Single(log.GetVisualDescendants().OfType<TextBox>(), textBox => textBox.IsReadOnly);
            var logScroll = Assert.Single(logText.GetVisualDescendants().OfType<ScrollViewer>());
            var logPoint = logText.TranslatePoint(new Point(12, 12), window)!.Value;
            var logOriginal = logText.FontSize;
            var page = log.CurrentOffset;
            await HeadlessTests.WaitForAsync(() => logScroll.ScrollBarMaximum.Y > 200);
            window.MouseWheel(logPoint, new Vector(0, -4));
            window.UpdateLayout();
            var first = FirstLogTextIndex();
            Assert.True(first > 0);
            Assert.Equal(logOriginal, logText.FontSize);
            window.MouseWheel(logPoint, new Vector(0, 1), RawInputModifiers.Control);
            window.UpdateLayout();
            Assert.Equal(logOriginal + 1, logText.FontSize);
            Assert.Equal(first, FirstLogTextIndex());
            Assert.Equal(page, log.CurrentOffset);
            Assert.False(log.WordWrap);

            Invoke(window, "ResizeText", 48d);
            window.MouseWheel(logPoint, new Vector(0, 1), RawInputModifiers.Control);
            Assert.Equal(48d, logText.FontSize);
            Invoke(window, "ResizeText", -48d);
            window.MouseWheel(logPoint, new Vector(0, -1), RawInputModifiers.Control);
            Assert.Equal(8d, logText.FontSize);

            int FirstLogTextIndex()
            {
                var presenter = Assert.Single(logText.GetVisualDescendants().OfType<TextPresenter>());
                var origin = presenter.TranslatePoint(default, logScroll.Presenter!)!.Value;
                return presenter.TextLayout.HitTestPoint(new Point(0, -origin.Y + 1)).TextPosition;
            }
        }
        finally
        {
            // Zoom updates the view immediately and queues a settings write for each change.
            var settingsGate = Read<SemaphoreSlim>(Field(window, "_workspace"), "SettingsGate");
            await settingsGate.WaitAsync();
            settingsGate.Release();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task CtrlWheelKeepsTheVisibleLogColumn() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { FontSize = 20, WordWrap = false });
        var path = Path.Combine(profile, "wide.log");
        await File.WriteAllLinesAsync(path, Enumerable.Repeat(new string('x', 1600), 100));
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            var text = LogText(log);
            var scroll = Assert.Single(text.GetVisualDescendants().OfType<ScrollViewer>());
            var presenter = Assert.Single(text.GetVisualDescendants().OfType<TextPresenter>());
            await HeadlessTests.WaitForAsync(() => scroll.ScrollBarMaximum.X > 8000);
            scroll.Offset = new Vector(8000, 0);
            window.UpdateLayout();
            int Column()
            {
                var origin = presenter.TranslatePoint(default, scroll.Presenter!)!.Value;
                return presenter.TextLayout.HitTestPoint(new Point(-origin.X, 1)).TextPosition;
            }
            var column = Column();
            Assert.InRange(column, 250, 1400);
            window.MouseWheel(text.TranslatePoint(new Point(12, 12), window)!.Value, new Vector(0, 1), RawInputModifiers.Control);
            window.UpdateLayout();
            Assert.Equal(21, text.FontSize);
            Assert.InRange(Column(), column - 1, column + 1);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public Task CtrlWheelKeepsTheColumnAndBothVisiblePanes(int row) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { FontSize = 20, WordWrap = false });
        var a = Path.Combine(profile, "left.txt");
        var b = Path.Combine(profile, "right.txt");
        await File.WriteAllLinesAsync(a, Enumerable.Range(1, 900).Select(i => i == row ? new string('x', 1600) : $"left {i}"));
        await File.WriteAllLinesAsync(b, Enumerable.Range(1, 900).Select(i => $"right {i}"));
        var window = await OpenWorkspaceAsync(a, b);
        try
        {
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            var left = Read<TextEditor>(Tabs(window).Single(t => Equals(Property(t, "Path"), a)), "Editor");
            var right = Read<TextEditor>(Tabs(window).Single(t => Equals(Property(t, "Path"), b)), "Editor");
            var view = left.TextArea.TextView;
            var scroll = Assert.Single(left.GetVisualDescendants().OfType<ScrollViewer>());
            var other = Assert.Single(right.GetVisualDescendants().OfType<ScrollViewer>());
            scroll.Offset = new Vector(0, view.GetVisualTopByDocumentLine(row));
            other.Offset = new Vector(0, right.TextArea.TextView.GetVisualTopByDocumentLine(600) + 2);
            window.UpdateLayout();
            scroll.Offset = scroll.Offset.WithX(800 * view.WideSpaceWidth + .25);
            window.UpdateLayout();
            int Column() => view.GetPositionFloor(new Point(scroll.Offset.X, scroll.Offset.Y + 1))!.Value.Column;
            var column = Column();
            Assert.InRange(column, 800, 802);
            Assert.Equal(600, right.TextArea.TextView.VisualLines[0].FirstDocumentLine.LineNumber);

            window.MouseWheel(left.TranslatePoint(new Point(12, 12), window)!.Value, new Vector(0, 1), RawInputModifiers.Control);
            window.UpdateLayout();
            Assert.Equal(21, left.FontSize);
            Assert.Equal(21, right.FontSize);
            Assert.Equal(row, view.VisualLines[0].FirstDocumentLine.LineNumber);
            Assert.Equal(600, right.TextArea.TextView.VisualLines[0].FirstDocumentLine.LineNumber);
            Assert.InRange(Column(), column - 1, column + 1);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task FirstPointerDragSelectsText()
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "pointer-selection.txt");
        await File.WriteAllTextAsync(path, "first selection\nsecond line");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            var start = view.TranslatePoint(
                view.GetVisualPosition(new TextViewPosition(1, 1), VisualYPosition.LineMiddle) - view.ScrollOffset,
                window)!.Value;
            var end = view.TranslatePoint(
                view.GetVisualPosition(new TextViewPosition(1, 6), VisualYPosition.LineMiddle) - view.ScrollOffset,
                window)!.Value;

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);

            Assert.Equal("first", editor.SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task StationaryPointerKeepsSelectingAtEditorEdge(bool upward) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "selection-scroll.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 400).Select(n => $"row-{n:D4} text"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            var scroll = view.FindAncestorOfType<ScrollViewer>()!;
            scroll.Offset = new Vector(0, 1000);
            window.UpdateLayout();
            Point At(double y) => view.TranslatePoint(new Point(35, y), window)!.Value;
            var inside = At(view.Bounds.Height / 2);
            var outside = At(upward ? -8 : view.Bounds.Height + 8);
            window.MouseDown(inside, MouseButton.Left);
            try
            {
                var anchor = editor.CaretOffset;
                window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                window.UpdateLayout();
                var offset = scroll.Offset.Y;
                var length = editor.SelectionLength;
                await HeadlessTests.WaitForAsync(() => (upward ? offset - scroll.Offset.Y : scroll.Offset.Y - offset) > 64
                    && editor.SelectionLength > length + 40);
                var segment = editor.TextArea.Selection.SurroundingSegment;
                Assert.Equal(anchor, upward ? segment.EndOffset : segment.Offset);

                window.MouseMove(inside, RawInputModifiers.LeftMouseButton);
                await AssertStopped();
                window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            }
            finally { window.MouseUp(outside, MouseButton.Left); }
            await AssertStopped();

            async Task AssertStopped()
            {
                window.UpdateLayout();
                var offset = scroll.Offset.Y;
                var length = editor.SelectionLength;
                await Task.Delay(200);
                Assert.Equal(offset, scroll.Offset.Y);
                Assert.Equal(length, editor.SelectionLength);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task CtrlClickTogglesCaretsAndTypingEditsThemInOneUndoStep() => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "aaa\nbbb\nccc";
        var path = Path.Combine(profile, "ctrl-click.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();

            Click(1, 2, RawInputModifiers.None);
            Click(2, 2, RawInputModifiers.Control);
            Click(3, 3, RawInputModifiers.Control);
            Assert.Equal(new[] { 1, 5, 10 }, editor.TextArea.Selection.Segments.Select(segment => segment.StartOffset));
            Click(2, 2, RawInputModifiers.Control);
            Assert.Equal(new[] { 1, 10 }, editor.TextArea.Selection.Segments.Select(segment => segment.StartOffset));

            window.KeyTextInput("!");
            Assert.Equal("a!aa\nbbb\ncc!c", editor.Text);
            editor.Undo();
            Assert.Equal(original, editor.Text);
            editor.Redo();
            Assert.Equal("a!aa\nbbb\ncc!c", editor.Text);

            Click(2, 3, RawInputModifiers.None);
            Assert.Equal(1, MultiCaretEditing.Count(editor.TextArea));

            void Click(int line, int column, RawInputModifiers modifiers)
            {
                var location = new TextViewPosition(line, column);
                var point = view.TranslatePoint(view.GetVisualPosition(location, VisualYPosition.LineMiddle) - view.ScrollOffset,
                    window)!.Value;
                window.MouseDown(point, MouseButton.Left, modifiers);
                window.MouseUp(point, MouseButton.Left, modifiers);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CtrlDoubleClickAddsWordsWithoutLosingSelections(bool existingSelection) => HeadlessTests.RunAsync(async profile =>
    {
        var between = string.Concat(Enumerable.Repeat("middle row\n", 149));
        var original = $"keep alpha\n{between}у бета_2\nother";
        var path = Path.Combine(profile, "ctrl-double-click.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var area = editor.TextArea;
            var view = area.TextView;
            view.EnsureVisualLines();
            area.Focus();
            editor.CaretOffset = original.Length;
            if (existingSelection) editor.Select(0, 4);

            await DoubleClick(1, 8, RawInputModifiers.Control);
            Assert.Equal(existingSelection ? ["keep", "alpha"] : new[] { "alpha" }, SelectedWords());

            await DoubleClick(151, 5, RawInputModifiers.Control);
            var expectedWords = existingSelection ? ["keep", "alpha", "бета_2"] : new[] { "alpha", "бета_2" };
            Assert.Equal(expectedWords, SelectedWords());

            await DoubleClick(1, 8, RawInputModifiers.Control);
            Assert.Equal(expectedWords, SelectedWords());

            window.KeyTextInput("!");
            Assert.Equal((existingSelection ? "! !" : "keep !") + $"\n{between}у !\nother", editor.Text);
            editor.Undo();
            Assert.Equal(original, editor.Text);

            await DoubleClick(152, 3, RawInputModifiers.None);
            Assert.Equal("other", Assert.Single(SelectedWords()));

            IEnumerable<string> SelectedWords() => area.Selection.Segments
                .Select(segment => editor.Document.GetText(segment.StartOffset, segment.Length));

            async Task DoubleClick(int line, int column, RawInputModifiers modifiers)
            {
                editor.ScrollToLine(line);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                view.EnsureVisualLines();
                var point = view.TranslatePoint(view.GetVisualPosition(new TextViewPosition(line, column),
                    VisualYPosition.LineMiddle) - view.ScrollOffset, window)!.Value;
                for (var click = 0; click < 2; click++)
                {
                    window.MouseDown(point, MouseButton.Left, modifiers);
                    window.MouseUp(point, MouseButton.Left, modifiers);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                }
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CtrlDoubleClickPreservesColumnRowsWhenAddingAWord(bool reverse) => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "abXcd\nefYgh\nijZkl\npick";
        var path = Path.Combine(profile, "column.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            editor.TextArea.Focus();
            view.EnsureVisualLines();
            Point At(int line, int column) => view.TranslatePoint(view.GetVisualPosition(new TextViewPosition(line, column),
                VisualYPosition.LineMiddle) - view.ScrollOffset, window)!.Value;
            var (start, end) = reverse ? (At(3, 4), At(1, 3)) : (At(1, 3), At(3, 4));
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseMove(end, RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left, RawInputModifiers.Alt);
            Assert.Equal(3, Assert.IsType<RectangleSelection>(editor.TextArea.Selection).Segments.Count());
            var word = At(4, 2);
            for (var i = 0; i < 2; i++)
            {
                window.MouseDown(word, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(word, MouseButton.Left, RawInputModifiers.Control);
            }
            window.KeyTextInput("!");
            Assert.Equal("ab!cd\nef!gh\nij!kl\n!", editor.Text);
            editor.Undo();
            Assert.Equal(original, editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CtrlClicksSelectInsideALinkAndCtrlShiftClickRequestsNavigation(bool doubleClick) => HeadlessTests.RunAsync(async profile =>
    {
        const string link = "https://example.com/";
        var path = Path.Combine(profile, "ctrl-click-link.txt");
        await File.WriteAllTextAsync(path, "first");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var area = editor.TextArea;
            var view = area.TextView;
            // Underline rendering shares Avalonia decorations across headless dispatchers.
            view.LinkTextUnderline = false;
            editor.Text = $"first\n{link}";
            view.EnsureVisualLines();
            area.Focus();
            editor.CaretOffset = 1;
            var point = view.TranslatePoint(view.GetVisualPosition(new TextViewPosition(2, 10),
                VisualYPosition.LineMiddle) - view.ScrollOffset, window)!.Value;
            Uri? opened = null;
            area.AddHandler(VisualLineLinkText.OpenUriEvent, (_, e) =>
            {
                opened = e.Uri;
                e.Handled = true;
            });

            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
            if (doubleClick)
            {
                window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
                Assert.Equal("example", editor.SelectedText);
                Assert.Equal(1, MultiCaretEditing.Count(area));
            }
            else
            {
                Assert.Equal(new[] { 1, 15 }, area.Selection.Segments.Select(segment => segment.StartOffset));
            }
            Assert.Null(opened);

            const RawInputModifiers controlShift = RawInputModifiers.Control | RawInputModifiers.Shift;
            window.MouseDown(point, MouseButton.Left, controlShift);
            window.MouseUp(point, MouseButton.Left, controlShift);
            Assert.Equal(new Uri(link), opened);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 10_000)]
    [InlineData(true, 10_001)]
    public Task CtrlClicksAboveCaretLimitKeepExistingSelections(bool doubleClick, int columnRows) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "ctrl-click-limit.txt");
        var column = columnRows != 0;
        var rows = column ? columnRows : MultiCaretEditing.MaxCarets;
        await File.WriteAllTextAsync(path, "a b\n" + string.Join('\n', Enumerable.Repeat("a", rows - 1)));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var area = editor.TextArea;
            var view = area.TextView;
            view.EnsureVisualLines();
            area.Focus();
            area.Caret.Offset = 0;
            if (column) area.Selection = CreateColumnSelection(area, rows);
            else Press(window, Key.L, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.L, "L");

            var originalRanges = area.Selection.Segments
                .Select(segment => (segment.StartOffset, segment.EndOffset)).ToArray();
            Assert.Equal(rows, originalRanges.Length);
            var originalPrimary = MultiCaretEditing.Primary(area);
            var point = view.TranslatePoint(view.GetVisualPosition(new TextViewPosition(1, 3),
                VisualYPosition.LineMiddle) - view.ScrollOffset, window)!.Value;

            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
            if (doubleClick)
            {
                window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
            }

            if (column) Assert.IsType<RectangleSelection>(area.Selection);
            Assert.Equal(originalRanges, area.Selection.Segments
                .Select(segment => (segment.StartOffset, segment.EndOffset)));
            Assert.Equal(originalPrimary, MultiCaretEditing.Primary(area));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AltClickTogglesCaretsAndUpAddsOneOnThePreviousLine() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "mouse.txt");
        await File.WriteAllTextAsync(path, "aaa\nbbb\nccc");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.TextArea.Focus();
            editor.CaretOffset = 9;
            Press(window, Key.Up, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.ArrowUp);
            Assert.Equal(2, MultiCaretEditing.Count(editor.TextArea));
            var view = editor.TextArea.TextView;
            view.EnsureVisualLines();
            var location = new TextViewPosition(1, 3);
            var point = view.TranslatePoint(view.GetVisualPosition(location, VisualYPosition.LineMiddle) - view.ScrollOffset, window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Alt);
            Assert.Equal(3, MultiCaretEditing.Count(editor.TextArea));
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Alt);
            Assert.Equal(2, MultiCaretEditing.Count(editor.TextArea));
            window.KeyTextInput("!");
            Assert.Equal("aaa\nb!bb\nc!cc", editor.Text);
            var dragStart = AtTextPosition(1, 1);
            var dragEnd = AtTextPosition(3, 2);
            window.MouseDown(dragStart, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseMove(dragEnd, RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
            window.MouseUp(dragEnd, MouseButton.Left, RawInputModifiers.Alt);
            var rectangle = Assert.IsType<RectangleSelection>(editor.TextArea.Selection);
            Assert.Equal(3, rectangle.Segments.Count());
            Assert.All(rectangle.Segments, segment => Assert.Equal(1, segment.Length));

            Point AtTextPosition(int line, int column) =>
                view.TranslatePoint(view.GetVisualPosition(new TextViewPosition(line, column),
                    VisualYPosition.LineMiddle) - view.ScrollOffset, window)!.Value;
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ExternalLogAppendKeepsRefreshingAfterPageTyping() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "live.log");
        await File.WriteAllTextAsync(path, "initial\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            await EditLogPageAsync(log, "unedited on disk, edited here");
            Assert.True(log.HasPendingEdit);
            await File.AppendAllTextAsync(path, "appended\n");

            await HeadlessTests.WaitForAsync(() => log.IsReadOnly && LogText(log).Text!.Contains("appended"));
            Assert.True(log.AutoRefresh);
            var draft = Assert.Single(Tabs(window), candidate => Property(candidate, "Path") is null);
            Assert.Equal("unedited on disk, edited here", Read<TextEditor>(draft, "Editor").Text);
            Assert.Same(tab, ActiveTab(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task LogPageEditStaysInPlaceWithoutDraftTabWhenAutomaticDraftIsDisabled() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "paused-page.log");
        await File.WriteAllTextAsync(path, "initial\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, null);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            await EditLogPageAsync(log, "edited page");
            await File.AppendAllTextAsync(path, "appended\n");

            var tick = typeof(LogView).GetMethod("OnRefreshTimerTick", Private)!;
            tick.Invoke(log, [log, EventArgs.Empty]);

            Assert.Same(tab, ActiveTab(window));
            Assert.False(log.IsReadOnly);
            Assert.True(log.HasPendingEdit);
            Assert.Equal("edited page", PageEditor(log).Text);
            Assert.Single(Tabs(window));
            typeof(LogView).GetMethod("ClearPageEdit", Private)!.Invoke(log, null);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LogPageWithoutChangesStillRefreshesWithoutDraftTab(bool paged) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, paged ? "unmodified-paged.txt" : "unmodified-edit.log");
        await File.WriteAllTextAsync(path, "initial\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            if (paged) await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            else await CallAsync(window, "OpenPathAsync", path, true, null);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            if (paged) Assert.True(log.EditsPagesByDefault);
            else
            {
                await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", Private)!.Invoke(log, null)!;
                Assert.False(log.IsReadOnly);
            }
            Assert.False(log.HasPendingEdit);
            await File.AppendAllTextAsync(path, "appended\n");

            var tick = typeof(LogView).GetMethod("OnRefreshTimerTick", Private)!;
            tick.Invoke(log, [log, EventArgs.Empty]);

            await HeadlessTests.WaitForAsync(() => log.FileLength == "initial\nappended\n".Length);
            Assert.Equal("initial\nappended\n".Length, log.FileLength);
            Assert.Single(Tabs(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ExternalRefreshKeepsADirtyDraftWhenTheFileSwitchesToLogView() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "growing.txt");
        await File.WriteAllTextAsync(path, "short");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(5, " + local");
            await File.WriteAllTextAsync(path, new string('x', 65_537));

            await HeadlessTests.WaitForAsync(() => Property(tab, "Log") is LogView);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Assert.False(Read<bool>(tab, "Dirty"));
            Assert.True(log.AutoRefresh);
            Assert.StartsWith("xxx", PageEditor(log).Text);
            var draft = Assert.Single(Tabs(window), candidate => Property(candidate, "Path") is null);
            Assert.Equal("short + local", Read<TextEditor>(draft, "Editor").Text);
            Assert.Same(tab, ActiveTab(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ReloadKeepsNewTypingAndUndo() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "reload.txt");
        await File.WriteAllTextAsync(path, "исходный файл");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var loaded = await OpenedFileText.ReadAsync(path, null, default);
            var pending = new TaskCompletionSource<OpenedFileText>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = CallAsync(window, "ApplyEditorReloadAsync", tab, editor, pending.Task, true);

            editor.TextArea.Focus();
            editor.CaretOffset = editor.Document.TextLength;
            window.KeyTextInput(" + правка");
            Assert.EndsWith(" + правка", editor.Text);
            pending.SetResult(loaded);
            await reload;

            Assert.Same(editor, Read<TextEditor>(ActiveTab(window), "Editor"));
            Assert.Equal("исходный файл + правка", editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.Equal("исходный файл", editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task InactiveTabHoverChangesOnlyHoveredSurface() => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = Path.Combine(profile, "first.txt");
        var secondPath = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(firstPath, "first document");
        await File.WriteAllTextAsync(secondPath, "second document");
        var window = await OpenWorkspaceAsync(firstPath, secondPath);
        try
        {
            var group = Read<object>(ActiveTab(window), "Group");
            var tabs = Read<TabControl>(group, "Tabs");
            var items = tabs.Items.OfType<TabItem>().ToArray();
            Assert.Equal(2, items.Length);
            var selected = items[0];
            var inactive = items[1];
            tabs.SelectedItem = selected;
            window.MouseMove(new Point(-10, -10));
            await Task.Delay(30);

            var selectedSurface = TabSurface(selected);
            var inactiveSurface = TabSurface(inactive);
            var titleBar = window.FindControl<Border>("TitleBar")!;
            var selectedBackground = SolidColor(selectedSurface.Background);
            var inactiveBackground = SolidColor(inactiveSurface.Background);
            Assert.Equal(default(Thickness), titleBar.BorderThickness);
            Assert.Equal(default(Thickness), selectedSurface.BorderThickness);
            var titleBarBottom = titleBar.TranslatePoint(new Point(0, titleBar.Bounds.Height), window)!.Value.Y;
            var tabTop = selectedSurface.TranslatePoint(default, window)!.Value.Y;
            Assert.Equal(2, tabTop - titleBarBottom);
            Assert.NotEqual(selectedBackground, inactiveBackground);
            var hoverPoint = inactiveSurface.TranslatePoint(
                new Point(inactiveSurface.Bounds.Width / 2, inactiveSurface.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("Inactive tab surface is not attached.");

            window.MouseMove(hoverPoint);
            await Task.Delay(30);

            Assert.NotEqual(inactiveBackground, SolidColor(inactiveSurface.Background));
            Assert.Equal(selectedBackground, SolidColor(selectedSurface.Background));
            Assert.Same(selected, tabs.SelectedItem);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task TabMenuOpensLevelsInTheTargetTab(bool logMode, bool unloaded) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "levels.log");
        await File.WriteAllTextAsync(path, "[INFO] start\n[ERROR] failed\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, logMode, null);
            var tab = ActiveTab(window);
            if (logMode) await Read<LogView>(tab, "Log").InitialPageLoad;
            Invoke(window, "NewTab", "");
            var other = ActiveTab(window);
            if (unloaded)
            {
                tab.GetType().GetProperty("LastWorked")!.SetValue(tab, DateTimeOffset.Now.AddMinutes(-10));
                await CallAsync(window, "UnloadIdleEditorsAsync");
                Assert.IsType<SessionTab>(Property(tab, "Deferred"));
            }

            var item = Read<TabItem>(tab, "Item");
            var menu = item.ContextMenu!;
            OpenLevels();
            if (unloaded) await HeadlessTests.WaitForAsync(() => Property(tab, "Deferred") is null);
            Assert.Same(tab, ActiveTab(window));
            window.UpdateLayout();
            var panel = Assert.Single(window.GetVisualDescendants().OfType<LogLevelFilterPanel>(),
                candidate => candidate.IsEffectivelyVisible);

            panel.SetLevels(LogLevel.Error);
            Invoke(window, "Select", other);
            OpenLevels();
            window.UpdateLayout();
            Assert.Same(tab, ActiveTab(window));
            Assert.True(panel.IsEffectivelyVisible);
            Assert.Equal(LogLevel.Error, panel.SelectedLevels);

            void OpenLevels()
            {
                window.UpdateLayout();
                var surface = TabSurface(item);
                var point = surface.TranslatePoint(
                    new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                Assert.True(menu.IsOpen);
                Assert.Same(other, ActiveTab(window));
                var command = Assert.Single(menu.Items.OfType<MenuItem>(), entry => Equals(entry.Header, "Фильтр по уровню…"));
                Assert.True(command.IsVisible);
                Assert.True(command.IsEnabled);
                command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelectingAnotherGroupMovesDocumentFocusUnlessSearchTakesIt(bool search) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            // On a cold start restoration can finish before the window receives activation.
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            Invoke(window, "NewTab", "left");
            var left = ActiveTab(window);
            var editor = Read<TextEditor>(left, "Editor");
            Invoke(window, "NewTab", "right");
            var other = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "SplitGroup", Assert.Single(Groups(window)), Orientation.Horizontal);
            window.UpdateLayout();
            Assert.True(other.TextArea.Focus());

            Invoke(window, "Select", left);
            if (search) Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var input = (TextBox)Field(window, "_searchInput");
            Assert.Same(left, ActiveTab(window));
            Assert.Equal(search, input.IsFocused);
            Assert.Equal(!search, editor.TextArea.IsFocused);
            window.KeyTextInput("!");
            Assert.Equal("right", other.Text);
            Assert.Equal(search ? "left" : "!left", editor.Text);
            if (search) Assert.Equal("!", input.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TabContextMenuAppliesAndClearsColorOnTheRightClickedTab(bool split) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "first tab");
            var tab = ActiveTab(window);
            var item = Read<TabItem>(tab, "Item");
            Invoke(window, "NewTab", "second tab");
            var other = ActiveTab(window);
            var otherItem = Read<TabItem>(other, "Item");
            var group = Read<object>(tab, "Group");
            if (split)
            {
                Invoke(window, "NewTab", "right tab");
                Invoke(window, "SplitGroup", group, Orientation.Horizontal);
                Read<TabControl>(group, "Tabs").SelectedItem = otherItem;
            }
            var active = ActiveTab(window);
            Assert.Equal(split, !ReferenceEquals(group, Read<object>(active, "Group")));
            window.UpdateLayout();

            var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
            var tint = TabBorder(item, "TabTint");
            var otherTint = TabBorder(otherItem, "TabTint");
            Assert.Null(tint.Background);
            Assert.Null(otherTint.Background);

            await ChooseColorAsync("Красный");
            var brush = Assert.IsAssignableFrom<ISolidColorBrush>(tint.Background);
            Assert.Equal(Color.Parse("#F18A83"), brush.Color);
            Assert.True(brush.Opacity > 0);
            Assert.True(tint.IsEffectivelyVisible);
            Assert.True(tint.Bounds.Width > 0);
            Assert.Null(otherTint.Background);
            Assert.Same(active, ActiveTab(window));
            Assert.False(TabBorder(item, "SelectedUnderline").IsVisible);
            Assert.True(TabBorder(otherItem, "SelectedUnderline").IsVisible);

            Invoke(window, "Select", tab);
            window.UpdateLayout();
            Assert.True(TabBorder(item, "SelectedUnderline").IsVisible);
            Assert.Equal(Color.Parse("#F18A83"), Assert.IsAssignableFrom<ISolidColorBrush>(tint.Background).Color);

            await ChooseColorAsync("Сбросить цвет");
            Assert.Null(tint.Background);
            Assert.Null(otherTint.Background);
            Assert.Same(tab, ActiveTab(window));

            async Task ChooseColorAsync(string label)
            {
                var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, item);
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                Assert.True(menu.IsOpen);
                var colorButton = Assert.IsType<Button>(TabMenuAction(menu, "Применить цвет к вкладке"));
                Assert.True(colorButton.IsEnabled);
                var menuTop = TopLevel.GetTopLevel(colorButton)!;
                var buttonPoint = colorButton.TranslatePoint(
                    new Point(colorButton.Bounds.Width / 2, colorButton.Bounds.Height / 2), menuTop)!.Value;
                menuTop.MouseDown(buttonPoint, MouseButton.Left);
                menuTop.MouseUp(buttonPoint, MouseButton.Left);
                Assert.True(menu.IsOpen);
                var flyout = Assert.IsType<Flyout>(colorButton.Flyout);
                Assert.True(flyout.IsOpen);
                var presenter = Assert.Single(
                    TopLevel.GetTopLevel(colorButton)!.GetVisualDescendants().OfType<FlyoutPresenter>());
                Assert.Same(FocusTheme.Panel, presenter.Background);
                Assert.Same(FocusTheme.Border, presenter.BorderBrush);
                var content = Assert.IsType<StackPanel>(flyout.Content);
                var palette = Assert.IsType<WrapPanel>(Assert.Single(content.Children.OfType<WrapPanel>()));
                if (label == "Сбросить цвет")
                {
                    var reset = Assert.Single(content.Children.OfType<Button>(), entry => Equals(entry.Content, label));
                    Assert.True(reset.IsEnabled);
                    reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else
                {
                    var choice = Assert.Single(palette.Children.OfType<ToggleButton>(),
                        entry => AutomationProperties.GetName(entry) == label);
                    Assert.True(choice.IsEnabled);
                    choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                menu.Close();
                window.UpdateLayout();
            }
        }
        finally { await CloseAsync(window); }

        static Border TabBorder(TabItem tab, string name) =>
            Assert.Single(tab.GetVisualDescendants().OfType<Border>(), border => border.Name == name);
    });

    [Fact]
    public Task TabColorPersistsAcrossSessionsAndCanBeResetBeforeLoadingTheFile() => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = Path.Combine(profile, "color-one.txt");
        var secondPath = Path.Combine(profile, "color-two.txt");
        await File.WriteAllTextAsync(firstPath, "first document");
        await File.WriteAllTextAsync(secondPath, "second document");
        var color = Color.Parse("#75A9FF");
        var window = await OpenWorkspaceAsync(firstPath, secondPath);
        try
        {
            await CallAsync(window, "ChangeTabColorAsync", FindTab(window, firstPath), color);
            Assert.Equal(secondPath, Read<string>(ActiveTab(window), "Path"));
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync();
        try
        {
            var tab = FindTab(window, firstPath);
            Assert.NotNull(Property(tab, "Deferred"));
            Assert.Equal(color, WorkspaceTabs.GetTabTint(Read<TabItem>(tab, "Item"))?.Color);
            await CallAsync(window, "ChangeTabColorAsync", tab, null);
            Assert.NotNull(Property(tab, "Deferred"));
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync();
        try
        {
            Assert.Null(WorkspaceTabs.GetTabTint(Read<TabItem>(FindTab(window, firstPath), "Item")));
        }
        finally { await CloseAsync(window); }

        static object FindTab(MainWindow window, string path) =>
            Tabs(window).Single(tab => Read<string?>(tab, "Path") == path);
    });

    [Fact]
    public Task UnsavedTabShowsGreenMarkAlignedWithHeaderAndCloseIcon() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "");
            var tab = ActiveTab(window);
            var label = Read<TextBlock>(tab, "Label");
            var count = Read<TextBlock>(tab, "LineCountLabel");
            var mark = Read<Avalonia.Controls.Shapes.Ellipse>(tab, "DirtyMark");
            var item = Read<TabItem>(tab, "Item");

            Assert.Equal(0, mark.Opacity);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(0, "first line\nsecond line");
            window.UpdateLayout();

            var close = Assert.Single(item.GetVisualDescendants().OfType<Button>());
            var icon = Assert.IsType<Avalonia.Controls.Shapes.Path>(close.Content);
            Assert.True(count.IsVisible);
            Assert.Equal("2 стр.", count.Text);
            Assert.Equal(1, mark.Opacity);
            var green = SolidColor(mark.Fill);
            Assert.True(green.G > green.R && green.G > green.B);
            Assert.True(icon.Bounds.Height > 0);
            var iconCenter = CenterY(icon);
            Assert.All(new Control[] { label, count, mark }, control =>
                Assert.InRange(Math.Abs(CenterY(control) - iconCenter), 0, 1));

            editor.Document.UndoStack.Undo();
            Assert.Equal(0, mark.Opacity);

            double CenterY(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height / 2), window)!.Value.Y;
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ReloadCompletionDoesNotReopenClosedTab() => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "active.txt");
        var second = Path.Combine(profile, "closing.txt");
        await File.WriteAllTextAsync(first, "остаётся в окне");
        await File.WriteAllTextAsync(second, "закрывается при чтении");
        var window = await OpenWorkspaceAsync(first, second);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var loaded = await OpenedFileText.ReadAsync(second, null, default);
            var pending = new TaskCompletionSource<OpenedFileText>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = CallAsync(window, "ApplyEditorReloadAsync", tab, editor, pending.Task, true);
            await CallAsync(window, "CloseTabAsync", tab);
            pending.SetResult(loaded);
            await reload;

            Assert.Single(Tabs(window));
            Assert.Equal("остаётся в окне", Read<TextEditor>(ActiveTab(window), "Editor").Text);
            Assert.Null(Property(tab, "Editor"));
            Assert.Equal(0, editor.Document.TextLength);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ClosingDetachedWindowKeepsDirtyTabsInHistoryInsteadOfTransferringThem() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "move.txt");
            await File.WriteAllTextAsync(path, "исходный документ");
            var original = await OpenWorkspaceAsync(path);
            MainWindow? detached = null;
            try
            {
                var tab = Tabs(original).Single(candidate => Equals(Property(candidate, "Path"), path));
                var editor = Read<TextEditor>(tab, "Editor");
                var document = editor.Document;
                document.Insert(document.TextLength, " + правка");
                Assert.True(document.UndoStack.CanUndo);
                Invoke(original, "NewTab", "сохранённая вкладка исходного окна");
                Invoke(original, "Select", tab);

                var item = Read<TabItem>(tab, "Item");
                var move = HeadlessTests.TabCommands(item).Items.OfType<MenuItem>()
                    .Single(menu => Equals(menu.Header, "Переместить в новое окно"));
                move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                detached = Assert.IsType<MainWindow>(original.FindOtherWindow());
                Assert.Single(Tabs(original));
                var movedTab = ActiveTab(detached);
                Assert.Same(document, Read<TextEditor>(movedTab, "Editor").Document);
                Assert.Equal("исходный документ + правка", document.Text);
                Assert.True(Read<bool>(movedTab, "Dirty"));
                Invoke(detached, "NewTab", "несохранённый черновик отдельного окна");

                detached.Close();
                await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_closed"));
                Assert.False(detached.IsVisible);
                Assert.True(original.IsVisible);
                Assert.Single(Tabs(original));
                Assert.Equal("сохранённая вкладка исходного окна", Read<TextEditor>(ActiveTab(original), "Editor").Text);

                var closed = ((System.Collections.IEnumerable)Field(original, "_closedTabs")).Cast<object>().ToArray();
                var closedFile = Assert.Single(closed, saved => Equals(Property(saved, "Path"), path));
                Assert.NotNull(Property(closedFile, "DraftRef"));
                var closedUntitled = Assert.Single(closed, saved =>
                    Property(saved, "UntitledName") is string name && name.StartsWith("несохранён", StringComparison.Ordinal));
                Assert.NotNull(Property(closedUntitled, "DraftRef"));

                await CallAsync(original, "SaveSessionAsync");
                await CloseAsync(original);
                original = await OpenWorkspaceAsync();

                closed = ((System.Collections.IEnumerable)Field(original, "_closedTabs")).Cast<object>().ToArray();
                closedFile = Assert.Single(closed, saved => Equals(Property(saved, "Path"), path));
                closedUntitled = Assert.Single(closed, saved =>
                    Property(saved, "UntitledName") is string name && name.StartsWith("несохранён", StringComparison.Ordinal));
                await CallAsync(original, "RestoreClosedAsync", closedFile);
                await HeadlessTests.WaitForAsync(() => Tabs(original).Any(candidate =>
                    Equals(Property(candidate, "Path"), path)
                    && Property(candidate, "Editor") is TextEditor restored && restored.Text == "исходный документ + правка"));
                var restoredFile = Tabs(original).Single(candidate => Equals(Property(candidate, "Path"), path));
                Assert.True(Read<bool>(restoredFile, "Dirty"));

                await CallAsync(original, "RestoreClosedAsync", closedUntitled);
                await HeadlessTests.WaitForAsync(() => Tabs(original).Any(candidate =>
                    Property(candidate, "Editor") is TextEditor restored && restored.Text == "несохранённый черновик отдельного окна"));
            }
            finally
            {
                if (detached is { IsVisible: true }) await CloseAsync(detached);
                if (original.IsVisible) await CloseAsync(original);
            }
        });

    [Fact]
    public Task MovingFinalTabToNewWindowClosesEmptySourceAndLastCloseRestoresSession() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "last-tab.txt");
            await File.WriteAllTextAsync(path, "финальный документ");
            var original = await OpenWorkspaceAsync(path);
            MainWindow? detached = null;
            MainWindow? reopened = null;
            try
            {
                var tab = ActiveTab(original);
                var move = HeadlessTests.TabCommands(Read<TabItem>(tab, "Item")).Items.OfType<MenuItem>()
                    .Single(menu => Equals(menu.Header, "Переместить в новое окно"));
                move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

                detached = Assert.IsType<MainWindow>(original.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(original, "_closed"));
                Assert.False(original.IsVisible);
                Assert.Single(Tabs(detached));
                Assert.Equal("финальный документ", Read<TextEditor>(ActiveTab(detached), "Editor").Text);

                await CloseAsync(detached);
                reopened = await OpenWorkspaceAsync();
                await HeadlessTests.WaitForAsync(() => Tabs(reopened).Any(candidate =>
                    Equals(Property(candidate, "Path"), path)
                    && Property(candidate, "Editor") is TextEditor editor && editor.Text == "финальный документ"));
            }
            finally
            {
                if (detached is { IsVisible: true }) await CloseAsync(detached);
                if (reopened is { IsVisible: true }) await CloseAsync(reopened);
                if (original.IsVisible) await CloseAsync(original);
            }
        });

    [Fact]
    public Task SplitButtonsAndClosingNestedGroupsPreserveDraftOrderAndActiveTabAfterRestart() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "original.txt");
            await File.WriteAllTextAsync(path, "оригинал");
            var window = await OpenWorkspaceAsync(path);
            var left = Field(window, "_active");
            Invoke(window, "NewTab", "первый черновик");
            var across = GroupButton(left, "│");
            Assert.Equal("Разделить слева и справа", ToolTip.GetTip(across));
            Click(across);
            Assert.Equal<Orientation?>(Orientation.Horizontal, Read<Orientation?>(Field(window, "_root"), "Axis"));
            var right = Field(window, "_active");
            Invoke(window, "NewTab", "второй черновик");
            Invoke(window, "NewTab", "третий черновик");
            var moved = ActiveTab(window);

            var below = GroupButton(right, "─");
            Assert.Equal("Разделить сверху и снизу", ToolTip.GetTip(below));
            Click(below);
            Assert.Equal<Orientation?>(Orientation.Vertical,
                Read<Orientation?>(Read<object>(Field(window, "_root"), "Second"), "Axis"));
            var bottom = Field(window, "_active");
            Assert.Same(moved, ActiveTab(window));
            Invoke(window, "MoveTab", moved, right, null);
            Assert.Empty(Read<TabControl>(bottom, "Tabs").Items);
            Click(GroupButton(bottom, "Закрыть группу"));
            Assert.Equal(2, Groups(window).Length);
            Click(GroupButton(right, "Закрыть группу"));
            Assert.Single(Groups(window));
            Assert.Same(moved, ActiveTab(window));
            Assert.False(GroupButton(left, "Закрыть группу").IsEnabled);
            Assert.Equal(["оригинал", "первый черновик", "второй черновик", "третий черновик"], TabTexts(window, left));
            await CloseAsync(window);

            var reopened = await OpenWorkspaceAsync();
            try
            {
                var group = Assert.Single(Groups(reopened));
                await HeadlessTests.WaitForAsync(() => Property(ActiveTab(reopened), "Editor") is TextEditor);
                Assert.Equal("третий черновик", Read<TextEditor>(ActiveTab(reopened), "Editor").Text);
                foreach (var item in Read<TabControl>(group, "Tabs").Items.OfType<TabItem>())
                {
                    var tab = Tabs(reopened).Single(tab => ReferenceEquals(Read<TabItem>(tab, "Item"), item));
                    await CallAsync(reopened, "ActivateDeferredAsync", tab);
                }
                Assert.Equal(["оригинал", "первый черновик", "второй черновик", "третий черновик"], TabTexts(reopened, group));
            }
            finally
            {
                await CloseAsync(reopened);
            }
        });

    [Fact]
    public Task ClosingLeftGroupKeepsTabsInVisualOrder() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "left.txt");
        await File.WriteAllTextAsync(path, "первый");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var left = Field(window, "_active");
            Invoke(window, "NewTab", "второй");
            Click(GroupButton(left, "│"));
            var right = Field(window, "_active");
            var activeDraft = ActiveTab(window);
            Invoke(window, "NewTab", "третий");
            var lastDraft = ActiveTab(window);

            Click(GroupButton(left, "Закрыть группу"));
            Assert.Same(right, Assert.Single(Groups(window)));
            Assert.Same(lastDraft, ActiveTab(window));
            Assert.True(Read<bool>(activeDraft, "Dirty"));
            Assert.Equal(["первый", "второй", "третий"], TabTexts(window, right));
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(0, 1)]
    public Task CtrlWClosesActiveTabAndSelectsNeighbor(int closedIndex, int nextIndex) =>
        HeadlessTests.RunAsync(async _ =>
        {
            var window = await OpenWorkspaceAsync();
            try
            {
                for (var index = 0; index < 4; index++)
                    Invoke(window, "NewTab", "");

                var tabs = Read<WorkspaceTabs>(Field(window, "_active"), "Tabs");
                var original = tabs.Items.OfType<TabItem>().ToArray();
                var closed = original[closedIndex];
                tabs.SelectedItem = closed;
                Read<TextEditor>(ActiveTab(window), "Editor").TextArea.Focus();

                Press(window, Key.W, RawInputModifiers.Control, PhysicalKey.W, "w");

                await HeadlessTests.WaitForAsync(() => !tabs.Items.Contains(closed));
                Assert.Equal(3, tabs.Items.Count);
                Assert.Same(original[nextIndex], tabs.SelectedItem);
            }
            finally
            {
                await CloseAsync(window);
            }
        });

    [Fact]
    public Task ClosedHistoryAndDeferredDraftSurviveFourChangedSessions() => HeadlessTests.RunAsync(async _ =>
    {
        var earlierText = "ранний\n" + string.Join('\n', Enumerable.Range(1, 220).Select(index => $"строка {index}"));
        const string recentText = "последний\nпоследний закрытый черновик";
        const string backgroundText = "отложенный\nтекст фоновой вкладки";
        var initial = await OpenWorkspaceAsync();
        Invoke(initial, "ShowGroups");
        Invoke(initial, "NewTab", earlierText);
        var earlier = Read<TextEditor>(ActiveTab(initial), "Editor");
        await HeadlessTests.WaitForAsync(() => earlier.GetVisualDescendants().OfType<ScrollViewer>()
            .Any(view => view.Extent.Height > view.Viewport.Height));
        var scroll = earlier.GetVisualDescendants().OfType<ScrollViewer>().First();
        earlier.Select(42, 9);
        earlier.CaretOffset = 42;
        scroll.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(0, 320));
        await CallAsync(initial, "CloseTabAsync", ActiveTab(initial));

        Invoke(initial, "ShowGroups");
        Invoke(initial, "NewTab", recentText);
        await CallAsync(initial, "CloseTabAsync", ActiveTab(initial));
        Invoke(initial, "ShowGroups");
        Invoke(initial, "NewTab", backgroundText);
        Invoke(initial, "NewTab", "активный");
        await CloseAsync(initial);

        var working = await OpenWorkspaceAsync();
        await HeadlessTests.WaitForAsync(() => Property(ActiveTab(working), "Editor") is TextEditor);
        var deferred = Tabs(working).Single(tab => Property(tab, "Deferred") is SessionTab);
        var active = Read<TextEditor>(ActiveTab(working), "Editor");
        for (var generation = 1; generation <= 4; generation++)
        {
            active.Document.Insert(active.Document.TextLength, $" · {generation}");
            await CallAsync(working, "SaveSessionAsync");
            Assert.Null(Property(deferred, "Editor"));
        }
        await CloseAsync(working);

        var final = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(final), "Editor") is TextEditor);
            var background = Tabs(final).Single(tab => Property(tab, "Deferred") is SessionTab);
            await CallAsync(final, "ActivateDeferredAsync", background);
            Assert.Equal(backgroundText, Read<TextEditor>(background, "Editor").Text);

            const RawInputModifiers shortcut = RawInputModifiers.Control | RawInputModifiers.Shift;
            final.KeyPress(Key.T, shortcut, PhysicalKey.T, "t");
            final.KeyRelease(Key.T, shortcut, PhysicalKey.T, "t");
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(final), "Editor") is TextEditor editor && editor.Text == recentText);

            var closedMenu = (MenuItem)Field(final, "_closedDraftsMenu");
            closedMenu.IsSubMenuOpen = true;
            var older = Assert.Single(closedMenu.Items.OfType<MenuItem>(), item =>
                item.Header is string title && title.StartsWith("ранний", StringComparison.Ordinal));
            older.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(final), "Editor") is TextEditor editor && editor.Text == earlierText);
            earlier = Read<TextEditor>(ActiveTab(final), "Editor");
            await HeadlessTests.WaitForAsync(() => Math.Abs(earlier.VerticalOffset - 320) < 1);
            Assert.Equal(42, earlier.SelectionStart);
            Assert.Equal(9, earlier.SelectionLength);
            Assert.Equal(42, earlier.CaretOffset);
        }
        finally
        {
            await CloseAsync(final);
        }
    });

    [Fact]
    public Task ClosingLargeUntitledTabReleasesEditorMemoryAndKeepsItsSavedDraftRecoverable() => HeadlessTests.RunAsync(async _ =>
    {
        var text = "закрытый черновик 💡\n" + string.Concat(Enumerable.Repeat("строка со значимым содержимым\n", 20_000));
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", text);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.Equal(text, editor.Text);

            await CallAsync(window, "CloseTabAsync", tab);

            Assert.Null(Property(tab, "Editor"));
            Assert.Equal(0, editor.Document.TextLength);
            var closed = Assert.Single(((System.Collections.IEnumerable)Field(window, "_closedTabs")).Cast<SessionTab>());
            Assert.NotNull(closed.DraftRef);
            Assert.Equal(text, await ((StorageService)Field(window, "_storage")!).LoadDraftAsync(closed));

            await CallAsync(window, "RestoreClosedAsync", closed);
            Assert.Equal(text, Read<TextEditor>(ActiveTab(window), "Editor").Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClosedDraftDocumentAndUndoBufferCanBeGarbageCollected() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "keep this one open");
            var (tab, document) = CreateCollectibleDraft(window);
            await CallAsync(window, "CloseTabAsync", tab);
            Assert.Single((List<SessionTab>)Field(window, "_closedTabs"));
            await HeadlessTests.WaitForAsync(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return !document.IsAlive;
            });
        }
        finally { await CloseAsync(window); }
    });

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (object Tab, WeakReference Document) CreateCollectibleDraft(MainWindow window)
    {
        Invoke(window, "NewTab", string.Concat(Enumerable.Repeat("a bounded log message\n", 6000)));
        var tab = ActiveTab(window);
        var document = Read<TextEditor>(tab, "Editor").Document;
        document.Insert(5, string.Concat(Enumerable.Repeat("more text\n", 5000)));
        return (tab, new WeakReference(document));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(30, false)]
    public Task IdlePruningWaitsForStoredRetentionAfterLockedStartup(int days, bool keep) => HeadlessTests.RunAsync(async _ =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { ArchivedDraftRetentionDays = days });
        var draft = await storage.SaveClosedDraftAsync(new(42, null, TextEncodingKind.Utf8), "old draft");
        var entry = await storage.DraftArchive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
        var root = Path.Combine(storage.RootDirectory, "drafts-archive");
        var zip = Path.Combine(root, entry.Id + ".zip");
        var old = entry with { ArchivedAtMs = DateTimeOffset.UtcNow.AddDays(-45).ToUnixTimeMilliseconds() };
        await File.WriteAllTextAsync(Path.Combine(root, "index.json"), System.Text.Json.JsonSerializer.Serialize(
            new DraftArchiveIndex([old]), new System.Text.Json.JsonSerializerOptions
            { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower }));
        using var guard = File.Open(Path.Combine(storage.RootDirectory, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "HandleIdleUnloadTimerTickAsync");
            Assert.True(File.Exists(zip));
            guard.Dispose();
            await CallAsync(window, "HandleIdleUnloadTimerTickAsync");
            Assert.Equal(keep, File.Exists(zip));
            Assert.Equal(keep, (await storage.DraftArchive.GetEntriesAsync()).Any(item => item.Id == entry.Id));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClosedDraftsPastTheConfiguredAgeArchiveWhileOpenDraftsStayLive() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "closed text to archive");
            var closedTab = ActiveTab(window);
            await CallAsync(window, "CloseTabAsync", closedTab);
            var closed = Assert.Single(((System.Collections.IEnumerable)Field(window, "_closedTabs")).Cast<SessionTab>());
            var old = closed with { ClosedAtMs = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds() };
            ((List<SessionTab>)Field(window, "_closedTabs")!)[0] = old;

            Invoke(window, "NewTab", "leave this tab open");
            Func<UserSettings, UserSettings> update = settings => settings with
            {
                ArchiveClosedDraftAfterMinutes = 1,
                ArchivedDraftRetentionDays = 0
            };
            await CallAsync(window, "SaveWorkspaceSettingsAsync", update);
            await CallAsync(window, "HandleIdleUnloadTimerTickAsync");

            Assert.Empty((List<SessionTab>)Field(window, "_closedTabs")!);
            Assert.Equal("leave this tab open", Read<TextEditor>(ActiveTab(window), "Editor").Text);
            var archive = new DraftArchiveService(((StorageService)Field(window, "_storage")!).RootDirectory);
            Assert.Equal(old.Id, Assert.Single(await archive.GetEntriesAsync()).Tab.Id);
            Assert.False(File.Exists(((StorageService)Field(window, "_storage")!).GetDraftPath(old)));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task MissingFileInNamedWorkspaceCanBeRetriedWithoutDisturbingOtherTabs() => HeadlessTests.RunAsync(async profile =>
    {
        var missing = Path.Combine(profile, "missing.txt");
        var intact = Path.Combine(profile, "intact.txt");
        await File.WriteAllTextAsync(intact, "unchanged");
        await File.WriteAllTextAsync(missing, "original");
        var window = await OpenWorkspaceAsync(intact, missing);
        try
        {
            Invoke(window, "Select", Tabs(window).Single(tab => Equals(Property(tab, "Path"), missing)));
            await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Investigation");
            var id = (string)Field(window, "_workspaceId");
            await CloseAsync(window);
            File.Delete(missing);
            window = await OpenWorkspaceAsync();
            Assert.Equal(id, Field(window, "_workspaceId"));
            var pending = Tabs(window).Single(tab => Equals(Property(tab, "Path"), missing));
            Assert.Contains(missing, Read<string>(pending, "DiskStatus"));
            var placeholder = Assert.IsType<StackPanel>(Read<TabItem>(pending, "Item").Content);
            Assert.Contains(missing, placeholder.Children.OfType<TextBlock>().Single().Text);
            var valid = Tabs(window).Single(tab => Equals(Property(tab, "Path"), intact));
            await CallAsync(window, "ActivateDeferredAsync", valid);
            Assert.Equal("unchanged", Read<TextEditor>(valid, "Editor").Text);
            await File.WriteAllTextAsync(missing, "restored file");
            Click(placeholder.Children.OfType<Button>().Single());
            await HeadlessTests.WaitForAsync(() => Property(pending, "Editor") is TextEditor editor && editor.Text == "restored file");
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task DeleteConfirmationRechecksWhetherAnotherWindowOpenedTheWorkspace() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        MainWindow? second = null;
        try
        {
            Invoke(window, "NewTab", "keep this workspace");
            await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Shared");
            var catalog = new WorkspaceCatalogStore(profile);
            var entry = (await catalog.LoadAsync()).Workspaces.Single(item => item.Name == "Shared");
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var deleting = CallAsync(window, "DeleteWorkspaceAsync", entry, window);
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any());
            var confirmation = Assert.Single(window.OwnedWindows);
            await CallAsync(window, "OpenWorkspaceWindowAsync", entry.Id);
            second = Read<List<MainWindow>>(Field(window, "_workspace"), "Windows").Single(other => other != window);
            await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished"));
            Click(confirmation.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Удалить")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => deleting);

            Assert.Contains((await catalog.LoadAsync()).Workspaces, item => item.Id == entry.Id);
            Assert.Equal("keep this workspace", Read<TextEditor>(ActiveTab(second), "Editor").Text);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (second is { IsVisible: true }) await CloseAsync(second);
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task DeletingWithZeroRetentionWarnsBeforeClearingPreviousCopies() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceHistoryLimit = -1 });
        var catalog = new WorkspaceCatalogStore(profile);
        var first = await catalog.CreateAsync("First");
        var second = await catalog.CreateAsync("Second");
        foreach (var entry in new[] { first, second })
        {
            var directory = Directory.CreateDirectory(catalog.GetWorkspaceDirectory(entry.Id));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "draft.txt"), entry.Name);
        }
        var archived = Assert.Single((await catalog.DeleteAsync(first.Id, retentionLimit: -1)).DeletedWorkspaces!);
        var history = Path.Combine(catalog.DirectoryPath, "deleted");
        var archivedDraft = Path.Combine(history, archived.DirectoryName, "draft.txt");
        var window = await OpenWorkspaceAsync();
        try
        {
            var showSettings = CallAsync(window, "ShowSettingsAsync");
            var settings = await FindDialogAsync("Настройки");
            await SelectSettingsSectionAsync(settings, "SettingsSectionWorkspaces");
            DialogControl<CheckBox>(settings, "SettingsUnlimitedWorkspaceHistory").IsChecked = false;
            DialogControl<TextBox>(settings, "SettingsWorkspaceHistoryLimit").Text = "0";
            Click(DialogControl<Button>(settings, "SettingsSave"));
            await showSettings;

            var managing = CallAsync(window, "ShowWorkspacesAsync");
            var manager = await FindDialogAsync("Рабочие пространства");
            Click(ButtonNamed(manager, "Удалить"));
            var confirm = await FindDialogAsync("Удалить рабочее пространство?");
            Assert.Contains(confirm.GetVisualDescendants().OfType<TextBlock>(), label =>
                label.Text?.Contains("Все прежние копии удалённых пространств тоже будут удалены") == true);
            Click(ButtonNamed(confirm, "Отмена"));
            Assert.Equal(archived, Assert.Single((await catalog.LoadAsync()).DeletedWorkspaces!));
            Assert.Equal("First", await File.ReadAllTextAsync(archivedDraft));
            Assert.True(Directory.Exists(catalog.GetWorkspaceDirectory(second.Id)));

            Click(ButtonNamed(manager, "Удалить"));
            confirm = await FindDialogAsync("Удалить рабочее пространство?");
            Click(ButtonNamed(confirm, "Удалить"));
            await managing;
            var refreshed = await FindDialogAsync("Рабочие пространства");
            Assert.Empty((await catalog.LoadAsync()).DeletedWorkspaces!);
            Assert.Empty(Directory.GetFileSystemEntries(history));
            Assert.False(Directory.Exists(catalog.GetWorkspaceDirectory(second.Id)));
            refreshed.Close();
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }

        async Task<Window> FindDialogAsync(string title)
        {
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.Title == title));
            return window.OwnedWindows.Single(dialog => dialog.Title == title);
        }

        static Button ButtonNamed(Window dialog, string name) =>
            dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, name));
    });

    [Fact]
    public Task SettingsOpensTheSelectedNamedWorkspaceOnRestart() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "project notes");
            await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Logs");
            var expected = (string)Field(window, "_workspaceId");
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any());
            var dialog = Assert.Single(window.OwnedWindows);
            await SelectSettingsSectionAsync(dialog, "SettingsSectionWorkspaces");
            var mode = DialogControl<ComboBox>(dialog, "SettingsWorkspaceStartupMode");
            mode.SelectedIndex = 1;
            var spaces = DialogControl<ComboBox>(dialog, "SettingsStartupWorkspace");
            Assert.True(spaces.IsEnabled);
            spaces.SelectedItem = spaces.Items.OfType<WorkspaceEntry>().Single(entry => entry.Name == "Logs");
            await HeadlessTests.WaitForAsync(() => spaces.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Logs"));
            Click(DialogControl<Button>(dialog, "SettingsSave"));
            await show;
            var persisted = await StorageService.OpenForTesting(profile).LoadSettingsAsync();
            Assert.Equal(WorkspaceStartupMode.Specific, persisted.WorkspaceStartupMode);
            Assert.Equal(expected, persisted.StartupWorkspaceId);
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            Assert.Equal(expected, Field(window, "_workspaceId"));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosedDraftArchiveFollowsItsWorkspaceAcrossSwitchAndRestore(bool preventCheckpoint) => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "a live draft");
            Invoke(window, "NewTab", "copy of a closed draft");
            var tab = ActiveTab(window);
            Read<TextEditor>(tab, "Editor").Select(2, 4);
            await CallAsync(window, "CloseTabAsync", tab);
            var closed = (List<SessionTab>)Field(window, "_closedTabs");
            closed[0] = Assert.Single(closed) with
            {
                ClosedAtMs = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds(),
                CustomTitle = "Review notes"
            };
            await CallAsync(window, "CreateWorkspaceFromCurrentAsync", "Project");
            var defaultStore = StorageService.OpenForTesting(profile);
            var namedStore = StorageService.OpenWorkspace(profile, (string)Field(window, "_workspaceId"), WorkspaceCatalogStore.PrimaryWindowId);
            Func<UserSettings, UserSettings> update = settings => settings with { ArchiveClosedDraftAfterMinutes = 1 };
            await CallAsync(window, "SaveWorkspaceSettingsAsync", update);
            await CallAsync(window, "HandleIdleUnloadTimerTickAsync");

            Assert.Single(await defaultStore.DraftArchive.GetEntriesAsync());
            Assert.Single(await namedStore.DraftArchive.GetEntriesAsync());
            Assert.Empty((await defaultStore.LoadSessionAsync())!.ClosedTabs!);
            Assert.Empty((await namedStore.LoadSessionAsync())!.ClosedTabs!);
            var show = CallAsync(window, "ShowDraftArchiveAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == "Review notes"));
            var unavailable = Read<HashSet<string>>(Field(window, "_workspace"), "UnavailableSessions");
            var key = (string)Property(window, "WorkspaceCacheKey", Private)!;
            if (preventCheckpoint) unavailable.Add(key);
            Click(dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Восстановить")));
            await HeadlessTests.WaitForAsync(() => preventCheckpoint
                ? window.FindControl<TextBlock>("StatusText")?.Text?.Contains("Архивная копия сохранена") == true
                : dialog.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == "Архив пуст."));
            unavailable.Remove(key);
            dialog.Close();
            await show;

            var restored = Read<TextEditor>(ActiveTab(window), "Editor");
            Assert.Equal("copy of a closed draft", restored.Text);
            Assert.Equal(2, restored.SelectionStart);
            Assert.Equal(4, restored.SelectionLength);
            Assert.Equal(preventCheckpoint ? 1 : 0, (await namedStore.DraftArchive.GetEntriesAsync()).Count);
            Assert.Single(await defaultStore.DraftArchive.GetEntriesAsync());
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ClosingLogReleasesItsPageAndSearchReferencesAndCanRestoreIt() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "close-log.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("log row with payload\n", 300)));
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", path, true, null, false);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Assert.Contains("log row", LogText(log).Text);
            typeof(MainWindow).GetField("_searchTab", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, tab);

            await CallAsync(window, "CloseTabAsync", tab);

            Assert.Null(Property(tab, "Log"));
            Assert.Null(Property(Property(tab, "Item")!, "Content"));
            Assert.Null(typeof(LogView).GetField("_page", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(log));
            Assert.Equal(string.Empty, LogText(log).Text);
            Assert.Null(Field(window, "_searchTab"));
            var closed = Assert.Single(((System.Collections.IEnumerable)Field(window, "_closedTabs")).Cast<SessionTab>());

            await CallAsync(window, "RestoreClosedAsync", closed);
            var restored = Read<LogView>(ActiveTab(window), "Log");
            await restored.InitialPageLoad;
            Assert.Contains("log row", LogText(restored).Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClosingEditorRemovesItsSearchResultsAndSourceReferences() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-close.txt");
        await File.WriteAllTextAsync(path, "needle in the document");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            Assert.Single(results.Items);
            var tab = ActiveTab(window);

            await CallAsync(window, "CloseTabAsync", tab);

            Assert.Empty(results.Items);
            Assert.Null(Field(window, "_searchTab"));
            Assert.Null(Field(window, "_searchFocus"));
            Assert.Null(Property(Property(tab, "Item")!, "Content"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task NulInTextStartupDoesNotPreventOpeningAnotherFile() => HeadlessTests.RunAsync(async profile =>
    {
        var bad = Path.Combine(profile, "nul.txt");
        var good = Path.Combine(profile, "following.txt");
        await File.WriteAllBytesAsync(bad, [0x61, 0, 0x62]);
        await File.WriteAllTextAsync(good, "окно работает");
        var window = await OpenWorkspaceAsync(bad, good);
        try
        {
            Assert.Single(Tabs(window));
            Assert.Equal("окно работает", Read<TextEditor>(ActiveTab(window), "Editor").Text);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(65536, 1.25)]
    [InlineData(65536, 1.5)]
    [InlineData(1_048_591, 1, true)]
    public Task LongFirstLineUsesFinalWidthAndScrollbarReturnsToAuto(int length, double scale = 1, bool json = false) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, json ? "single.json" : "first.txt");
        const string frame = """{"name":"sample frame","samples":[1,2,3]},""";
        var text = json
            ? "{\"profiles\":[" + string.Concat(Enumerable.Repeat(frame, 24_966)) + "null]}"
            : new string('a', length);
        await File.WriteAllTextAsync(path, text);
        var layouts = new HashSet<VisualLine>();
        using var watch = TextView.DocumentProperty.Changed.AddClassHandler<TextView>((view, _) =>
        {
            if (view.Document?.TextLength != length) return;
            view.VisualLinesChanged += (_, _) =>
            {
                if (view.VisualLinesValid && view.VisualLines.Count > 0) layouts.Add(view.VisualLines[0]);
            };
        });
        var window = new MainWindow([path]);
        window.SetRenderScaling(scale);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"),
                waitTimeout: json ? TimeSpan.FromSeconds(24) : null);
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var bar = Assert.Single(window.GetVisualDescendants().OfType<ViewportScrollBar>());
            await HeadlessTests.WaitForAsync(() => bar.IsLoaded && bar.IsVisible && bar.Maximum > 0);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.NotEmpty(layouts);
            if (length >= 65536) Assert.Single(layouts);
            Assert.Equal(ScrollBarVisibility.Auto, bar.Visibility);
            if (json) return;
            Invoke(window, "ToggleWrap");
            await HeadlessTests.WaitForAsync(() => !bar.IsVisible);
            Invoke(window, "ToggleWrap");
            await HeadlessTests.WaitForAsync(() => bar.IsVisible);
            editor.Document.Remove(1, length - 1);
            await HeadlessTests.WaitForAsync(() => !bar.IsVisible);
            editor.Undo();
            await HeadlessTests.WaitForAsync(() => bar.IsVisible);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(3806, 1880, 8, 65536, false)]
    [InlineData(3840, 2160, 8, 76320, false)]
    [InlineData(1100, 690, 12, 2380, true)]
    public Task LongFirstLineWrapIsStableAfterResize(int width, int height, int fontSize, int length, bool spaces) =>
        HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = fontSize });
        var path = Path.Combine(profile, "wrap.txt");
        await File.WriteAllTextAsync(path, (spaces ? "A" + new string(' ', 65536) : "") + new string('x', length));
        var window = new MainWindow([path]) { Width = width, Height = height };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var bar = Assert.Single(window.GetVisualDescendants().OfType<ViewportScrollBar>());
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => bar.IsLoaded && view.VisualLinesValid && view.VisualLines.Count > 0);
            var initial = Layout();
            Assert.True(initial.Selection > 0);
            Assert.False(initial.Visible);
            await Resize(width + 100);
            await Resize(width);
            Assert.Equal(Layout(), initial);

            (int Selection, double Width, int Rows, bool Visible) Layout()
            {
                EditingCommands.SelectToLineEnd.Execute(null, editor.TextArea);
                view.EnsureVisualLines();
                var result = (editor.SelectionLength, view.Bounds.Width, view.VisualLines[0].TextLines.Count, bar.IsVisible);
                editor.Select(0, 0);
                return result;
            }

            async Task Resize(int target)
            {
                window.Width = target;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Width == target);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task EditorWrapKeepsLongRowsInTheViewportBesideMinimap() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-line.txt");
        var line = new string('x', 512) + "-end";
        await File.WriteAllTextAsync(path, line);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var viewport = editor.GetVisualParent()!;
            var minimap = Assert.Single(viewport.GetVisualDescendants().OfType<DocumentMinimap>());
            var minimapDock = Assert.IsType<Grid>(minimap.GetVisualParent());
            var verticalScrollBar = Assert.Single(minimapDock.GetVisualChildren().OfType<ViewportScrollBar>());
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => scroll.Viewport.Width > 0
                && view.VisualLinesValid && view.VisualLines.Count > 0);
            Assert.True(editor.WordWrap);
            Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
            Assert.InRange(scroll.Offset.X, 0, 1);

            bool LineWraps() => view.GetVisualPosition(new TextViewPosition(1, line.Length + 1), VisualYPosition.LineMiddle).Y
                > view.GetVisualPosition(new TextViewPosition(1, 1), VisualYPosition.LineMiddle).Y;
            Assert.True(LineWraps());
            AssertViewportControlsDoNotOverlap(editor, minimap, verticalScrollBar, viewport, window);

            Invoke(window, "ToggleWrap");
            await HeadlessTests.WaitForAsync(() => scroll.Extent.Width > scroll.Viewport.Width && !LineWraps());
            var horizontalMaximum = scroll.Extent.Width - scroll.Viewport.Width;
            scroll.Offset = new Vector(horizontalMaximum, scroll.Offset.Y);
            Assert.Equal(horizontalMaximum, scroll.Offset.X, precision: 1);
            AssertViewportControlsDoNotOverlap(editor, minimap, verticalScrollBar, viewport, window);

            Invoke(window, "ToggleWrap");
            await HeadlessTests.WaitForAsync(() => scroll.Extent.Width <= scroll.Viewport.Width + 1 && LineWraps());
            Assert.InRange(scroll.Offset.X, 0, 1);
        }
        finally
        {
            // Both ToggleWrap commands update layout before their settings writes finish.
            var settingsGate = Read<SemaphoreSlim>(Field(window, "_workspace"), "SettingsGate");
            await settingsGate.WaitAsync();
            settingsGate.Release();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task TextMinimapShowsSearchMatchesBeyondTheResultListAndTracksOnlyCurrent() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-minimap.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("video\n", 100))
            + new string('\n', 19) + "video");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            editor.WordWrap = false;
            editor.TextArea.Focus();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "video";
            await HeadlessTests.WaitForAsync(() => editor.SelectedText == "video" && minimap.PreviewHeight >= 240);

            var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size);
            using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = pixels.Lock();
            var lastRow = 3 + (int)minimap.PreviewHeight - 1;
            Capture();
            Assert.Equal(FocusTheme.CurrentMatchMarker.Color, ReadPixel(5, 4));
            Assert.Equal(FocusTheme.MatchMarker.Color, ReadPixel(65, lastRow));
            Assert.Same(FocusTheme.CurrentMatch, editor.TextArea.SelectionBrush);
            Assert.Same(FocusTheme.CurrentMatchOutline, editor.TextArea.SelectionBorder);

            ((ToggleButton)Field(window, "_onlyCurrent")).IsChecked = true;
            Capture();
            Assert.Equal(FocusTheme.CurrentMatchMarker.Color, ReadPixel(5, 4));
            Assert.NotEqual(FocusTheme.MatchMarker.Color, ReadPixel(65, lastRow));

            Press(window, Key.F3, RawInputModifiers.None, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => editor.SelectionStart == 6);
            Capture();
            Assert.Equal(FocusTheme.CurrentMatchMarker.Color, ReadPixel(5, 6));
            Assert.NotEqual(FocusTheme.CurrentMatchMarker.Color, ReadPixel(5, 3));

            Invoke(window, "CloseSearchPanel");
            Capture();
            Assert.NotEqual(FocusTheme.CurrentMatchMarker.Color, ReadPixel(5, 6));
            Assert.NotSame(FocusTheme.CurrentMatch, editor.TextArea.SelectionBrush);

            void Capture()
            {
                bitmap.Render(minimap);
                bitmap.CopyPixels(frame);
            }

            Color ReadPixel(int x, int y)
            {
                var address = frame.Address + y * frame.RowBytes + x * 4;
                return Color.FromRgb(Marshal.ReadByte(address, 2), Marshal.ReadByte(address, 1), Marshal.ReadByte(address));
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, false, 89)]
    [InlineData(true, false, 89)]
    [InlineData(false, true, 89)]
    [InlineData(true, false, 324)]
    public Task TextMinimapAlignsSearchMatchWithItsPositionInTheViewport(bool allowScrollBelowDocument, bool wrap, int line) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "search-viewport.txt");
            var matchLine = wrap ? $"row {line} (" + new string('\t', 200) + "video " + new string('x', 900) : $"row {line} video";
            await File.WriteAllLinesAsync(path, Enumerable.Range(1, 325)
                .Select(i => i == line ? matchLine : $"row {i}"));
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                var view = editor.TextArea.TextView;
                var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
                var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
                editor.Options.AllowScrollBelowDocument = allowScrollBelowDocument;
                editor.WordWrap = wrap;
                editor.TextArea.Focus();
                Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
                ((TextBox)Field(window, "_searchInput")).Text = "video";
                await HeadlessTests.WaitForAsync(() => editor.SelectedText == "video" && view.VisualLinesValid);

                var position = new TextViewPosition(editor.Document.GetLocation(editor.SelectionStart));
                var resultY = view.GetVisualPosition(position, VisualYPosition.LineMiddle).Y;
                scroll.Offset = new Vector(0, resultY - view.Bounds.Height / 4);
                window.UpdateLayout();
                view.EnsureVisualLines();
                resultY = view.GetVisualPosition(position, VisualYPosition.LineMiddle).Y;
                var fraction = (resultY - view.ScrollOffset.Y) / view.Bounds.Height;
                Assert.InRange(fraction, 0.10, 0.35);
                if (line == 324) Assert.True(view.ScrollOffset.Y + view.Bounds.Height > view.DocumentHeight);

                var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
                using var bitmap = new RenderTargetBitmap(size);
                using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using var frame = pixels.Lock();
                bitmap.Render(minimap);
                bitmap.CopyPixels(frame);

                var outline = FindRows(0, FocusTheme.Accent.Color);
                var match = FindRows(5, FocusTheme.CurrentMatchMarker.Color);
                Assert.NotEmpty(outline);
                Assert.NotEmpty(match);
                var expected = outline[0] + fraction * (outline[^1] - outline[0] + 1);
                var actual = (match[0] + match[^1] + 1) / 2d;
                Assert.True(Math.Abs(actual - expected) <= 2,
                    $"Match center {actual:F1}, expected {expected:F1}. Scroll extent {scroll.Extent.Height:F1}, document {view.DocumentHeight:F1}.");

                int[] FindRows(int x, Color color)
                {
                    var packed = color.B | color.G << 8 | color.R << 16 | color.A << 24;
                    return Enumerable.Range(0, size.Height).Where(y =>
                        Marshal.ReadInt32(frame.Address + y * frame.RowBytes + x * 4) == packed).ToArray();
                }
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task TextMinimapShowsVisibleMatchMovingThroughTheMinimumViewportFrame() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-large.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 30_000)
            .Select(line => line == 15_000 ? "needle" : "other row"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.WordWrap = false;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            Assert.Equal("needle", editor.SelectedText);
            var view = editor.TextArea.TextView;
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());

            Assert.InRange(ReadMatchFraction(0.10), 0, 0.30);
            Assert.InRange(ReadMatchFraction(0.90), 0.70, 1);

            double ReadMatchFraction(double offset)
            {
                var position = new TextViewPosition(15_000, 1);
                var y = view.GetVisualPosition(position, VisualYPosition.LineMiddle).Y;
                scroll.Offset = new Vector(0, y - view.Bounds.Height * offset);
                window.UpdateLayout();
                view.EnsureVisualLines();

                Assert.InRange((y - view.ScrollOffset.Y) / view.Bounds.Height, offset - .02, offset + .02);
                var outline = HeadlessTests.FindColorRows(minimap, 0, FocusTheme.Accent.Color);
                var match = HeadlessTests.FindColorRows(minimap, 5, FocusTheme.CurrentMatchMarker.Color);
                Assert.InRange(outline.Length, 6, 9);
                Assert.NotEmpty(match);
                var center = (match[0] + match[^1] + 1) / 2d;
                return (center - outline[0]) / (outline[^1] - outline[0] + 1);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(560)]
    [InlineData(7000)]
    public Task TextMinimapReusesWrappedSearchRowsUntilTheWindowReflows(int repeats) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-reflow.txt");
        var text = "needle " + string.Concat(Enumerable.Repeat("wrap word ", repeats)) + "needle " + new string('x', 1800);
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.WordWrap = true;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            Assert.Equal("needle", editor.SelectedText);
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            var view = editor.TextArea.TextView;
            var field = typeof(DocumentMinimap).GetField("_searchRowPositions", Private)!;
            var cache = (ConditionalWeakTable<VisualLine, Dictionary<int, double>>)field.GetValue(minimap)!;
            var secondMatch = text.LastIndexOf("needle", StringComparison.Ordinal);

            window.UpdateLayout();
            view.EnsureVisualLines();
            var initialLine = Assert.IsType<VisualLine>(view.GetVisualLine(1));
            AssertMarkerPosition();
            Assert.True(cache.TryGetValue(initialLine, out var initialPositions));
            var initialY = initialPositions[secondMatch];

            scroll.Offset = new Vector(0, (view.DocumentHeight - view.Bounds.Height) * .4);
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.True(view.ScrollOffset.Y > 0);
            Assert.Same(initialLine, view.GetVisualLine(1));
            AssertMarkerPosition();
            Assert.True(cache.TryGetValue(initialLine, out var scrolledPositions));
            Assert.Same(initialPositions, scrolledPositions);
            Assert.Equal(initialY, scrolledPositions[secondMatch]);

            var oldWidth = view.Bounds.Width;
            window.Width = window.Bounds.Width - 220;
            await HeadlessTests.WaitForAsync(() => view.Bounds.Width < oldWidth);
            view.EnsureVisualLines();
            var resizedLine = Assert.IsType<VisualLine>(view.GetVisualLine(1));
            Assert.NotSame(initialLine, resizedLine);
            AssertMarkerPosition();
            Assert.True(cache.TryGetValue(resizedLine, out var resizedPositions));
            Assert.NotSame(initialPositions, resizedPositions);
            Assert.NotEqual(initialY, resizedPositions[secondMatch]);

            void AssertMarkerPosition()
            {
                var position = new TextViewPosition(editor.Document.GetLocation(secondMatch));
                var y = view.GetVisualPosition(position, VisualYPosition.LineMiddle).Y;
                var track = Math.Max(view.DocumentHeight, view.ScrollOffset.Y + view.Bounds.Height);
                var projectedY = 3 + y / track * minimap.PreviewHeight;
                var painted = HeadlessTests.FindColorRows(minimap, 62, FocusTheme.MatchMarker.Color);
                Assert.NotEmpty(painted);
                Assert.InRange(projectedY, painted[0] - 1d, painted[^1] + 2d);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapMarksSeparateMatchesOnOneWrappedLine() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-wrapped.txt");
        await File.WriteAllTextAsync(path, "needle " + string.Concat(Enumerable.Repeat("word ", 1000)) + "needle");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.WordWrap = true;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            Assert.Equal(2, ((ListBox)Field(window, "_searchResults")).Items.Count);
            Assert.Equal(0, editor.SelectionStart);
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var active = HeadlessTests.FindColorRows(minimap, 5, FocusTheme.CurrentMatchMarker.Color);
            var passive = HeadlessTests.FindColorRows(minimap, 62, FocusTheme.MatchMarker.Color);
            Assert.NotEmpty(active);
            Assert.NotEmpty(passive);
            Assert.True(passive[0] > active[^1] + minimap.PreviewHeight / 2);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapProjectsFoldedMatchesOntoTheFoldHeader() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-folded.json");
        await File.WriteAllTextAsync(path, """
            {
              "first": "needle",
              "items": [
                "other",
                "needle"
              ],
              "last": true
            }
            """);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.GetService(typeof(FoldingManager)) is FoldingManager m
                && m.AllFoldings.Count() == 2);
            var manager = (FoldingManager)view.GetService(typeof(FoldingManager))!;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            Assert.Equal(2, ((ListBox)Field(window, "_searchResults")).Items.Count);

            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var open = HeadlessTests.FindColorRows(minimap, 62, FocusTheme.MatchMarker.Color);
            Assert.NotEmpty(open);
            var section = manager.AllFoldings.Last();
            section.IsFolded = true;
            window.UpdateLayout();
            view.EnsureVisualLines();
            var folded = HeadlessTests.FindColorRows(minimap, 62, FocusTheme.MatchMarker.Color);
            Assert.NotEmpty(folded);
            var header = new TextViewPosition(editor.Document.GetLocation(section.StartOffset));
            var y = 3 + view.GetVisualPosition(header, VisualYPosition.LineMiddle).Y / view.DocumentHeight * minimap.PreviewHeight;
            Assert.InRange(y, folded[0] - 1d, folded[^1] + 2d);
            Assert.True(folded[0] < open[0]);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapKeepsPassiveAndActiveMarkersForVisibleTextAfterAFold() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-fold-tail.json");
        await File.WriteAllTextAsync(path, """
            [
              "needle",
              [
                "other",
                "text"
              ], "needle",
              true
            ]
            """);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.GetService(typeof(FoldingManager)) is FoldingManager m
                && m.AllFoldings.Count() == 2);
            var manager = (FoldingManager)view.GetService(typeof(FoldingManager))!;
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            Assert.Equal(2, ((ListBox)Field(window, "_searchResults")).Items.Count);
            Assert.Equal(editor.Text.IndexOf("needle", StringComparison.Ordinal), editor.SelectionStart);

            var section = manager.AllFoldings.Last();
            section.IsFolded = true;
            window.UpdateLayout();
            view.EnsureVisualLines();
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var tail = editor.Text.LastIndexOf("needle", StringComparison.Ordinal);
            Assert.True(tail > section.EndOffset);
            var passive = HeadlessTests.FindColorRows(minimap, 62, FocusTheme.MatchMarker.Color);
            Assert.NotEmpty(passive);
            var header = Assert.IsType<VisualLine>(view.GetVisualLine(editor.Document.GetLineByOffset(section.StartOffset).LineNumber));
            var column = header.GetVisualColumn(tail - header.FirstDocumentLine.Offset);
            var row = header.GetTextLine(column, false);
            var y = 3 + header.GetTextLineVisualYPosition(row, VisualYPosition.LineMiddle) / view.DocumentHeight * minimap.PreviewHeight;
            Assert.InRange(y, passive[0] - 1d, passive[^1] + 2d);
            var tailRow = passive[^1];

            Press(window, Key.F3, RawInputModifiers.None, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => editor.SelectionStart == tail);
            Assert.True(section.IsFolded);
            var active = HeadlessTests.FindColorRows(minimap, 5, FocusTheme.CurrentMatchMarker.Color);
            Assert.NotEmpty(active);
            Assert.InRange(tailRow, active[0] - 1, active[^1] + 1);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapShowsTheViewportOutlineWhenAllTextFits() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "short.txt");
        await File.WriteAllTextAsync(path, "a single line");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            await HeadlessTests.WaitForAsync(() => minimap.Bounds.Height > 100 && scroll.Viewport.Height > 0
                && scroll.ScrollBarMaximum.Y == 0);

            var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size);
            using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = pixels.Lock();
            bitmap.Render(minimap);
            bitmap.CopyPixels(frame);
            var edge = frame.Address + 5 * frame.RowBytes;
            var outline = Color.FromRgb(Marshal.ReadByte(edge, 2), Marshal.ReadByte(edge, 1), Marshal.ReadByte(edge));
            Assert.Equal(FocusTheme.Accent.Color, outline);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapRendersCompactJsonWithIndentationAndNavigatesWithinPreview() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "minimap.json");
        var lines = new[] { "{", "  \"Defaults\": {", "    \"OrderId\": 123456", "  },", "  \"Overrides\": [" }
            .Concat(Enumerable.Repeat("    { \"Channel\": \"Example\", \"RegionViews\": \"Mix\" },", 63))
            .Concat(["    { \"Channel\": \"Last\", \"RegionViews\": \"Mix\" }", "  ]", "}"]);
        await File.WriteAllTextAsync(path, string.Join('\n', lines));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.Equal(71, editor.Document.LineCount);
            await HeadlessTests.WaitForAsync(() => minimap.Bounds.Height > 200 && scroll.Extent.Height > scroll.Viewport.Height);
            var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size);
            using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = pixels.Lock();

            Capture();
            var topMarker = ReadPixel(70, 5);
            var belowPreview = ReadPixel(70, 160);
            Assert.NotEqual(belowPreview, topMarker);
            Assert.Equal(topMarker, ReadPixel(3, 5)); // Indent on the second line.
            Assert.NotEqual(topMarker, ReadPixel(5, 5));
            Assert.Equal(topMarker, ReadPixel(17, 7)); // Space after the colon.
            Assert.NotEqual(topMarker, ReadPixel(18, 7));
            Assert.NotEqual(ReadPixel(4, 143), ReadPixel(3, 143)); // Closing brace on line 71.
            Assert.Equal(FocusTheme.Editor.Color, ReadPixel(22, 160));

            var maximum = scroll.Extent.Height - scroll.Viewport.Height;
            var blank = minimap.TranslatePoint(new Point(20, 160), window)!.Value;
            window.MouseDown(blank, MouseButton.Left);
            window.MouseUp(blank, MouseButton.Left);
            Assert.InRange(scroll.Offset.Y, 0, 1);

            var bottom = minimap.TranslatePoint(new Point(20, 145), window)!.Value;
            window.MouseDown(bottom, MouseButton.Left);
            window.MouseUp(bottom, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y >= maximum - 1);
            Capture();
            Assert.Equal(belowPreview, ReadPixel(70, 5));
            Assert.Equal(topMarker, ReadPixel(70, 143));

            editor.Document.Replace(editor.Document.TextLength - 1, 1, " ");
            Capture();
            Assert.Equal(ReadPixel(4, 143), ReadPixel(3, 143));

            void Capture()
            {
                bitmap.Render(minimap);
                bitmap.CopyPixels(frame);
            }

            Color ReadPixel(int x, int y)
            {
                var address = frame.Address + y * frame.RowBytes + x * 4;
                return Color.FromRgb(Marshal.ReadByte(address, 2), Marshal.ReadByte(address, 1), Marshal.ReadByte(address, 0));
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TextMinimapPaintsOffscreenRowsBeforeScrolling(bool wrap) => HeadlessTests.RunAsync(async profile =>
    {
        const int lines = 155;
        var path = Path.Combine(profile, "wrapped-rows.txt");
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { WordWrap = wrap });
        var text = string.Join('\n', Enumerable.Range(0, lines).Select(i => new string('x', 860 + i % 60)));
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            var view = editor.TextArea.TextView;
            Assert.Equal(wrap, editor.WordWrap);
            editor.Options.AllowScrollBelowDocument = false;
            window.Width = 960;
            window.Height = 720;
            window.UpdateLayout();
            view.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => window.Bounds.Width == 960 && window.Bounds.Height == 720
                && view.IsMeasureValid && view.VisualLinesValid && minimap.Bounds.Height > 480);
            Assert.Equal(0, scroll.Offset.Y);
            Assert.True(view.VisualLines.Count < lines);
            var first = LastMinimapInk(minimap);
            var expected = wrap ? (int)minimap.Bounds.Height - 3 : 3 + lines * 2;
            for (var page = 0; page < 6; page++)
            {
                scroll.Offset = new Vector(0, scroll.Offset.Y + scroll.Viewport.Height * .9);
                window.UpdateLayout();
                view.EnsureVisualLines();
            }
            Assert.True(scroll.Offset.Y > 0);
            var later = LastMinimapInk(minimap);
            Assert.True(Math.Abs(first - expected) <= 3 && Math.Abs(later - expected) <= 3,
                $"Last ink before scrolling: {first}, after: {later}, expected near {expected}.");
            if (wrap)
            {
                var middle = minimap.TranslatePoint(new Point(20, minimap.Bounds.Height / 2), window)!.Value;
                await HeadlessTests.WaitForAsync(() => window.InputHitTest(middle) == minimap);
                window.MouseMove(middle);
                window.MouseDown(middle, MouseButton.Left);
                window.MouseUp(middle, MouseButton.Left);
                await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > scroll.ScrollBarMaximum.Y * .4);
                window.UpdateLayout();
                view.EnsureVisualLines();
                var center = view.GetDocumentLineByVisualTop(view.ScrollOffset.Y + view.Bounds.Height / 2);
                Assert.InRange(center.LineNumber, 72, 84);
                Assert.Equal(0, editor.CaretOffset);
            }
            Assert.Equal(text, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    private static int LastMinimapInk(DocumentMinimap minimap)
    {
        var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size);
        using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frame = pixels.Lock();
        bitmap.Render(minimap);
        bitmap.CopyPixels(frame);
        for (var y = size.Height - 1; y >= 0; y--)
        {
            var row = frame.Address + y * frame.RowBytes;
            if (Marshal.ReadInt32(row, 5 * 4) != Marshal.ReadInt32(row, 70 * 4)) return y;
        }
        return -1;
    }

    [Theory]
    [InlineData(12, 8, 1)]
    [InlineData(8, 12, 2)]
    public Task TextMinimapUsesNewFontBeforeFirstScroll(int initial, int size, int rowsPerLine) => HeadlessTests.RunAsync(async profile =>
    {
        const int lines = 130;
        var path = Path.Combine(profile, "font-rows.txt");
        await File.WriteAllTextAsync(path, string.Join("\r\n", Enumerable.Repeat(new string('x', 166), lines)));
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = initial });
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            window.Width = 960;
            window.Height = 720;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Width == 960 && window.Bounds.Height == 720);
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Equal(initial, editor.FontSize);
            Assert.NotEqual(rowsPerLine, view.VisualLines[0].TextLines.Count);

            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(item => item.Title == "Настройки"));
            var dialog = window.OwnedWindows.Single(item => item.Title == "Настройки");
            await SelectSettingsSectionAsync(dialog, "SettingsSectionEditor");
            DialogControl<TextBox>(dialog, "SettingsFontSize").Text = size.ToString();
            Click(DialogControl<Button>(dialog, "SettingsSave"));
            await show;
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Equal(size, editor.FontSize);
            Assert.Equal(0, view.ScrollOffset.Y);
            Assert.Null(view.GetVisualLine(lines));
            Assert.Equal(rowsPerLine, view.VisualLines[0].TextLines.Count);
            var expected = lines * rowsPerLine * 2;
            Assert.InRange(LastMinimapInk(minimap), expected, expected + 3);

            var middle = minimap.TranslatePoint(new Point(20, 3 + minimap.PreviewHeight / 2), window)!.Value;
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(middle) == minimap);
            window.MouseMove(middle);
            window.MouseDown(middle, MouseButton.Left);
            window.MouseUp(middle, MouseButton.Left);
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.InRange(view.VisualLines[0].FirstDocumentLine.LineNumber, lines / 2 - 3, lines / 2 + 3);
            Assert.InRange(LastMinimapInk(minimap), expected, expected + 3);
            Assert.Equal(0, editor.CaretOffset);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TextMinimapKeepsTheEditedRowVisibleAcrossTheWrapEstimateLimit(bool tallRow) => HeadlessTests.RunAsync(async profile =>
    {
        const int lines = 2048;
        var path = Path.Combine(profile, "wrap-limit.txt");
        var rows = Enumerable.Repeat(new string('x', 450), lines).ToArray();
        if (tallRow) rows[lines / 2] = new string('x', 11_200);
        var text = string.Join('\n', rows);
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            Assert.True(editor.WordWrap);
            var width = tallRow ? 1100 : 960;
            window.Width = width;
            window.Height = 720;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Width == width && window.Bounds.Height == 720);
            await ClickAt(minimap, tallRow ? .5 : .6);
            await ClickAt(view, tallRow ? .4 : .6);
            var line = editor.TextArea.Caret.Line;
            if (tallRow)
            {
                Assert.Equal(lines / 2 + 1, line);
                Assert.True(view.ScrollOffset.Y - view.GetVisualTopByDocumentLine(line) > view.DefaultLineHeight);
            }
            else Assert.InRange(line, 1100, 1300);
            Assert.NotNull(view.GetVisualLine(line));

            editor.TextArea.PerformTextInput("\n");
            await Flush();
            Assert.Equal(lines + 1, editor.Document.LineCount);
            Assert.Equal(line + 1, editor.TextArea.Caret.Line);
            var afterEnter = CaretInView();

            editor.Undo();
            await Flush();
            Assert.Equal(text, editor.Text);
            Assert.Equal(line, editor.TextArea.Caret.Line);
            var afterUndo = CaretInView();
            Assert.True(afterEnter && afterUndo, $"Edited row visible after Enter: {afterEnter}, after Undo: {afterUndo}");

            bool CaretInView() => view.GetVisualLine(editor.TextArea.Caret.Line) != null
                && new Rect(view.Bounds.Size).Contains(editor.TextArea.Caret.CalculateCaretRectangle().Center - view.ScrollOffset);

            async Task ClickAt(Control control, double fraction)
            {
                var point = control.TranslatePoint(new Point(34, control.Bounds.Height * fraction), window)!.Value;
                await HeadlessTests.WaitForAsync(() => window.InputHitTest(point) is Visual target
                    && (target == control || control.IsVisualAncestorOf(target)));
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Flush();
            }

            async Task Flush()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                view.EnsureVisualLines();
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapKeepsTheViewportOutlineOnTheWrappedPreview() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "wrapped-preview.txt");
        var lines = Enumerable.Range(1, 101).Select(i => i % 4 == 0 ? new string('x', 230) : $"row {i}");
        await File.WriteAllTextAsync(path, string.Join('\n', lines));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            await HeadlessTests.WaitForAsync(() => minimap.Bounds.Height > 450 && scroll.ScrollBarMaximum.Y > 0);
            scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
            window.UpdateLayout();

            var view = editor.TextArea.TextView;
            var previewEnd = 3 + (int)minimap.PreviewHeight;
            Assert.InRange(previewEnd, 210, (int)minimap.Bounds.Height - 10);
            var visibleEnd = Math.Max(view.DocumentHeight, view.ScrollOffset.Y + view.Bounds.Height);
            var textEnd = 3 + (int)(minimap.PreviewHeight * view.DocumentHeight / visibleEnd);
            var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size);
            using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = pixels.Lock();
            bitmap.Render(minimap);
            bitmap.CopyPixels(frame);

            Assert.NotEqual(FocusTheme.Editor.Color, ReadPixel(0, previewEnd - 6));
            Assert.Contains(Enumerable.Range(textEnd - 6, 6), y => ReadPixel(65, y) != ReadPixel(3, y));
            Assert.Equal(FocusTheme.Editor.Color, ReadPixel(0, previewEnd + 2));

            Color ReadPixel(int x, int y)
            {
                var address = frame.Address + y * frame.RowBytes + x * 4;
                return Color.FromRgb(Marshal.ReadByte(address, 2), Marshal.ReadByte(address, 1), Marshal.ReadByte(address, 0));
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapUsesVisibleRowsWhenFoldingOffsetsWrapping() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "folded-wrap.json");
        await File.WriteAllTextAsync(path, "[\n [\n      1,\n      2,\n      3\n ],\ntrue,\n\"x\"\n]");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            await HeadlessTests.WaitForAsync(() => view.Bounds.Width > 200
                && view.GetService(typeof(FoldingManager)) is FoldingManager m && m.AllFoldings.Count() == 2);
            var manager = (FoldingManager)view.GetService(typeof(FoldingManager))!;
            manager.AllFoldings.Last().IsFolded = true;
            var line = editor.Document.GetLineByNumber(8);
            editor.Document.Replace(line.Offset + 1, 1, new string('x', (int)(4.3 * view.Bounds.Width / view.WideSpaceWidth)));
            window.UpdateLayout();
            Assert.Equal(editor.Document.LineCount, (int)Math.Round(view.DocumentHeight / view.DefaultLineHeight));
            Assert.Equal(7, view.GetDocumentLineByVisualTop(2.5 * view.DefaultLineHeight).LineNumber);

            var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size);
            using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var frame = pixels.Lock();
            bitmap.Render(minimap);
            bitmap.CopyPixels(frame);
            var thirdRow = frame.Address + 7 * frame.RowBytes;
            // The visible row starts with "true,", not the six spaces of the folded line.
            Assert.NotEqual(Marshal.ReadInt32(thirdRow, 50 * 4), Marshal.ReadInt32(thirdRow, 3 * 4));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapNavigatesWithinWrappedSingleLine() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "wrapped-line.txt");
        var line = string.Concat(Enumerable.Repeat("word ", 2_000));
        await File.WriteAllTextAsync(path, line);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.VisualLinesValid
                && scroll.Extent.Height > scroll.Viewport.Height * 2);

            var navigationHeight = minimap.PreviewHeight;
            Assert.True(navigationHeight > 100);
            Assert.True(view.GetVisualPosition(new TextViewPosition(1, line.Length + 1), VisualYPosition.LineMiddle).Y
                > view.GetVisualPosition(new TextViewPosition(1, 1), VisualYPosition.LineMiddle).Y);

            JumpTo(.25);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y / (scroll.Extent.Height - scroll.Viewport.Height)
                is >= .23 and <= .27);

            JumpTo(.75);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y / (scroll.Extent.Height - scroll.Viewport.Height)
                is >= .73 and <= .77);

            void JumpTo(double fraction)
            {
                var point = minimap.TranslatePoint(new Point(12, 3 + navigationHeight * fraction), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapNavigationStaysStableWhenLaterLineWraps() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "wrapped-last-line.txt");
        var longLine = string.Concat(Enumerable.Repeat("word ", 2_000));
        var lines = Enumerable.Repeat("short line", 40).Append(longLine);
        await File.WriteAllTextAsync(path, string.Join('\n', lines));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.VisualLinesValid
                && scroll.Extent.Height > scroll.Viewport.Height * 2);

            JumpTo(.75);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > 0);

            scroll.Offset = new Vector(scroll.Offset.X, scroll.ScrollBarMaximum.Y);
            await HeadlessTests.WaitForAsync(() => Math.Abs(scroll.Offset.Y - scroll.ScrollBarMaximum.Y) < 1);

            scroll.Offset = default;
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y < 1);
            JumpTo(.75);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y / (scroll.Extent.Height - scroll.Viewport.Height)
                is >= .73 and <= .77);

            JumpTo(.25);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y / (scroll.Extent.Height - scroll.Viewport.Height)
                is >= .23 and <= .27);

            void JumpTo(double fraction)
            {
                window.UpdateLayout();
                var point = minimap.TranslatePoint(new Point(12, 3 + minimap.PreviewHeight * fraction), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TextMinimapNavigatesWhenLastLineWrapsToTwoRows() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "two-row-wrap.txt");
        await File.WriteAllTextAsync(path, string.Join('\n', Enumerable.Repeat("short line", 40).Append("x")));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>());
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.Bounds.Width > 100 && scroll.Extent.Height > scroll.Viewport.Height);

            var lineLength = (int)(view.Bounds.Width / view.WideSpaceWidth * 1.2);
            var lastLine = editor.Document.GetLineByNumber(editor.Document.LineCount);
            editor.Document.Replace(lastLine.Offset, lastLine.Length, new string('W', lineLength));
            await HeadlessTests.WaitForAsync(() =>
            {
                var firstY = view.GetVisualPosition(new TextViewPosition(lastLine.LineNumber, 1), VisualYPosition.LineMiddle).Y;
                var lastY = view.GetVisualPosition(new TextViewPosition(lastLine.LineNumber, lineLength + 1), VisualYPosition.LineMiddle).Y;
                return view.VisualLinesValid && lastY > firstY && lastY - firstY < 1.8 * view.DefaultLineHeight;
            });

            var maximum = scroll.Extent.Height - scroll.Viewport.Height;
            Assert.True(maximum > 0);
            var point = minimap.TranslatePoint(new Point(12, 3 + minimap.PreviewHeight * .75), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y / (scroll.Extent.Height - scroll.Viewport.Height)
                is >= .73 and <= .77);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ThinViewportScrollbarKeepsItsWiderDragAreaAndTrackPaging() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "scrollbar.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 240).Select(row => $"Строка {row}"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            var bar = Assert.Single(window.GetVisualDescendants().OfType<ViewportScrollBar>());
            await HeadlessTests.WaitForAsync(() => bar.Maximum > 0
                && bar.GetVisualDescendants().OfType<Thumb>().Any(thumb => thumb.Bounds.Height > 0));
            var track = Assert.Single(bar.GetVisualDescendants().OfType<Track>());
            var thumb = Assert.IsType<Thumb>(track.Thumb);
            var rail = bar.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "Rail");
            var grip = thumb.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "Grip");

            Assert.Equal(13, bar.Bounds.Width);
            Assert.Equal(bar.Bounds.Width, thumb.Bounds.Width);
            Assert.Equal(7, grip.Bounds.Width);
            Assert.Equal(new CornerRadius(3.5), grip.CornerRadius);
            Assert.Equal(3, grip.TranslatePoint(default, thumb)!.Value.X);
            Assert.Equal(grip.Bounds.Width, rail.Bounds.Width);
            Assert.Equal(new Thickness(0, 4), rail.Margin);
            Assert.Equal(2, bar.GetVisualDescendants().OfType<RepeatButton>().Count());
            Assert.NotNull(bar.ContextFlyout);

            var point = thumb.TranslatePoint(new Point(1, thumb.Bounds.Height / 2), window)!.Value;
            var normalOpacity = thumb.Opacity;
            window.MouseMove(point);
            Assert.True(thumb.Opacity > normalOpacity);
            window.MouseDown(point, MouseButton.Left);
            var target = point + new Vector(0, (track.Bounds.Height - thumb.Bounds.Height) / 3);
            window.MouseMove(target, RawInputModifiers.LeftMouseButton);
            window.MouseUp(target, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > 0);
            Assert.InRange(scroll.Offset.Y, bar.Maximum * .31, bar.Maximum * .35);
            Assert.InRange(bar.Value, scroll.Offset.Y - 1, scroll.Offset.Y + 1);

            var beforePage = scroll.Offset.Y;
            var pagePoint = track.TranslatePoint(new Point(1, track.Bounds.Height * .9), window)!.Value;
            window.MouseMove(pagePoint);
            Assert.InRange(scroll.Offset.Y, beforePage - 1, beforePage + 1);
            var expected = Math.Min(bar.Maximum, beforePage + bar.LargeChange);
            window.MouseDown(pagePoint, MouseButton.Left);
            window.MouseUp(pagePoint, MouseButton.Left);
            Assert.True(scroll.Offset.Y > beforePage);
            Assert.InRange(scroll.Offset.Y, expected - 1, expected + 1);

            var beforeWheel = scroll.Offset.Y;
            window.MouseWheel(pagePoint, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > beforeWheel);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task TextMinimapClickDragAndWheelKeepCaretAndSelection() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "scroll.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 1500).Select(index => $"Строка {index} · пример текста"));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var viewport = editor.GetVisualParent()!;
            var minimap = Assert.Single(viewport.GetVisualDescendants().OfType<DocumentMinimap>());
            var minimapDock = Assert.IsType<Grid>(minimap.GetVisualParent());
            var verticalScrollBar = Assert.Single(minimapDock.GetVisualChildren().OfType<ViewportScrollBar>());
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            await HeadlessTests.WaitForAsync(() => scroll.Extent.Height > scroll.Viewport.Height && minimap.Bounds.Height > 10);
            Assert.Equal(ScrollBarVisibility.Hidden, editor.VerticalScrollBarVisibility);
            Assert.True(verticalScrollBar.IsVisible);
            AssertViewportControlsDoNotOverlap(editor, minimap, verticalScrollBar, viewport, window);
            editor.Select(3, 5);
            editor.CaretOffset = 8;
            var top = minimap.TranslatePoint(new Point(20, 1), window)!.Value;
            var middle = minimap.TranslatePoint(new Point(20, minimap.Bounds.Height / 2), window)!.Value;
            var bottom = minimap.TranslatePoint(new Point(20, minimap.Bounds.Height + 2), window)!.Value;
            var maximum = scroll.Extent.Height - scroll.Viewport.Height;

            verticalScrollBar.Value = maximum / 2;
            await HeadlessTests.WaitForAsync(() => Math.Abs(scroll.Offset.Y - maximum / 2) < 1);
            Assert.InRange(verticalScrollBar.Value, maximum * .49, maximum * .51);
            verticalScrollBar.Value = 0;
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y < 1);

            var editorPoint = editor.TranslatePoint(new Point(editor.Bounds.Width / 2, editor.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(editorPoint, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > 0);
            Assert.InRange(verticalScrollBar.Value, scroll.Offset.Y - 1, scroll.Offset.Y + 1);
            var previousWheelOffset = scroll.Offset.Y;
            var barPoint = verticalScrollBar.TranslatePoint(
                new Point(verticalScrollBar.Bounds.Width / 2, verticalScrollBar.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(barPoint, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > previousWheelOffset);

            window.MouseDown(middle, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y is > 0);
            Assert.InRange(scroll.Offset.Y, maximum * .45, maximum * .55);
            window.MouseMove(bottom, RawInputModifiers.LeftMouseButton);
            Assert.InRange(scroll.Offset.Y, maximum - 1, maximum + 1);
            window.MouseUp(bottom, MouseButton.Left);
            window.MouseWheel(middle, new Vector(0, 1));
            Assert.True(scroll.Offset.Y < maximum - 1);
            window.MouseDown(top, MouseButton.Left);
            window.MouseUp(top, MouseButton.Left);
            Assert.InRange(scroll.Offset.Y, 0, maximum * .01);
            Assert.Equal(3, editor.SelectionStart);
            Assert.Equal(5, editor.SelectionLength);
            Assert.Equal(8, editor.CaretOffset);

            var tab = ActiveTab(window);
            Invoke(window, "ShowEditorLevelFilter", tab);
            var filter = Assert.IsType<EditorLogFilter>(Property(tab, "EditorLogFilter"));
            filter.PanelControl.SetLevels(LogLevel.Error);
            Assert.False(minimapDock.IsVisible);
            Assert.False(verticalScrollBar.IsEffectivelyVisible);
            filter.PanelControl.SetLevels(LogLevel.All);
            Assert.True(minimapDock.IsVisible);
            Assert.True(verticalScrollBar.IsEffectivelyVisible);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public void JsonTokensDistinguishKeysValuesAndEscapedQuotes()
    {
        const string line = """{"meta": {"say": "a\"b", "n": -1.25e+2, "flags": [true, false, null]}}""";
        var tokens = JsonColorizer.Tokenize(line)
            .Where(token => token.Kind != JsonTokenKind.Punctuation)
            .Select(token => (line.Substring(token.Start, token.Length), token.Kind)).ToArray();
        Assert.Equal(
            [("meta", JsonTokenKind.Key), ("say", JsonTokenKind.Key), ("""a\"b""", JsonTokenKind.String),
             ("n", JsonTokenKind.Key), ("-1.25e+2", JsonTokenKind.Number), ("flags", JsonTokenKind.Key),
             ("true", JsonTokenKind.Literal), ("false", JsonTokenKind.Literal), ("null", JsonTokenKind.Literal)],
            tokens);
        Assert.Contains(JsonColorizer.Tokenize(""" "key"  """, _ => true), token => token.Kind == JsonTokenKind.Key);
        Assert.Contains(JsonColorizer.Tokenize(""" {"value": "unterminated"""), token => token.Kind == JsonTokenKind.String);

        const string commented = """[1] */ "key" /* note */ : "https://example.test" // true""";
        Assert.Equal(
            [("[1] */", JsonTokenKind.Comment), ("key", JsonTokenKind.Key), ("/* note */", JsonTokenKind.Comment),
             ("https://example.test", JsonTokenKind.String), ("// true", JsonTokenKind.Comment)],
            JsonColorizer.Tokenize(commented, inBlockComment: true).Where(token => token.Kind != JsonTokenKind.Punctuation)
                .Select(token => (commented.Substring(token.Start, token.Length), token.Kind)));
    }

    [Theory]
    [InlineData("events.jsonl", true)]
    [InlineData("events.NDJSON", true)]
    [InlineData("events.log", false)]
    public Task JsonLinesValidatesAndFormatsEachRecord(string name, bool highlight) => HeadlessTests.RunAsync(async profile =>
    {
        const string first = """{ "kind": "start" }""";
        const string valid = """{ "kind": "имя", "value": true }""";
        const string invalid = """{"kind":"имя🚀","value": }""";
        var path = Path.Combine(profile, name);
        await File.WriteAllTextAsync(path, first + "\r\n" + valid + "\r\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            await HeadlessTests.WaitForAsync(() => Property(tab, "JsonCancellation") is null);
            Assert.Null(Property(tab, "JsonError"));
            Assert.Equal(highlight, Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<JsonColorizer>()).Enabled);

            editor.Document.Replace(first.Length + 1, valid.Length, invalid);
            await HeadlessTests.WaitForAsync(() => Property(tab, "JsonError") is not null);
            var error = Read<JsonProblem>(tab, "JsonError");
            Assert.Equal(2, error.Line);
            Assert.Equal(invalid.Length, error.Column);
            Assert.Equal(first.Length + 1 + invalid.Length - 1, error.Offset);

            editor.Document.Replace(first.Length + 1, invalid.Length, valid);
            await CallAsync(window, "FormatJsonAsync");
            Assert.Equal("{\"kind\":\"start\"}\n{\"kind\":\"имя\",\"value\":true}\n", editor.Text);
            await HeadlessTests.WaitForAsync(() => Property(tab, "JsonCancellation") is null);
            Assert.Null(Property(tab, "JsonError"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task PlainTypingSkipsJsonWorkAndEditingThePrefixStillEnablesValidation() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "  заметка");
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, "!");
            Assert.Null(Property(tab, "JsonCancellation"));

            editor.Document.Replace(0, editor.Document.TextLength, new string(' ', 90) + "{broken");
            await HeadlessTests.WaitForAsync(() => Property(tab, "JsonError") is not null);
            editor.Document.Insert(0, "текст");
            Assert.Null(Property(tab, "JsonError"));
            Assert.False(Read<Border>(tab, "JsonBanner").IsVisible);
            Assert.Null(Property(tab, "JsonCancellation"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AnonymousJsonKeepsHighlightingWithValidationSelectionAndSearch() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", """{"enabled": true, "labels": ["имя", "🚀"]}""");
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.True(Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<JsonColorizer>()).Enabled);
            editor.Select(2, 3);
            editor.CaretOffset = 5;
            editor.Document.Insert(editor.Document.TextLength - 1, ",");
            await HeadlessTests.WaitForAsync(() => Property(tab, "JsonError") is not null);
            ((TextBox)Field(window, "_searchInput")).Text = "labels";
            await CallAsync(window, "FindAsync");
            Assert.Single(((ListBox)Field(window, "_searchResults")).Items);
            Assert.True(Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<JsonColorizer>()).Enabled);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task DialogUsesTheWorkspacePalette() => HeadlessTests.RunAsync(async _ =>
    {
        var main = await OpenWorkspaceAsync();
        try
        {
            var dialogTask = CallAsync(main, "ShowSettingsAsync");
            var dialog = Assert.Single(main.OwnedWindows);
            Assert.Equal(SolidColor(FocusTheme.Editor), SolidColor(main.Background));
            Assert.Equal(SolidColor(FocusTheme.Panel), SolidColor(dialog.Background));
            Assert.Equal(((ISolidColorBrush)main.Foreground!).Color, ((ISolidColorBrush)dialog.Foreground!).Color);
            Assert.NotEqual(Colors.Black, ((ISolidColorBrush)dialog.Background!).Color);
            dialog.Close();
            await dialogTask;
        }
        finally
        {
            await CloseAsync(main);
        }
    });

    [Fact]
    public Task SearchFlagsShareCheckedStyleAndInitiallyHighlightAllHits() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search.txt");
        await File.WriteAllTextAsync(path, "term term");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            Invoke(window, "OpenSearchPanel", false);
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<ToggleButton>()
                .Any(button => button.Classes.Contains("search-option")));
            var flags = window.GetVisualDescendants().OfType<ToggleButton>()
                .Where(button => button.Classes.Contains("search-option")).ToArray();
            Assert.Equal(new[] { ".*", "Aa", "«»", "Все вкладки", "Только текущее", "Замена" },
                flags.Select(button => (string)button.Content!));
            var current = Assert.Single(flags, flag => Equals(flag.Content, "Только текущее"));
            Assert.False(current.IsChecked);
            ((TextBox)Field(window, "_searchInput")).Text = "term";
            await CallAsync(window, "FindAsync");
            var highlights = Read<SearchHighlights>(ActiveTab(window), "Highlights");
            Assert.Equal(2, highlights.Pattern!.Matches("term term").Count);
            Assert.False(highlights.OnlyCurrent);
            current.IsChecked = true;
            Assert.True(highlights.OnlyCurrent);
            current.IsChecked = false;
            Assert.False(highlights.OnlyCurrent);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TabAliasAndOptionalDraftCountSurviveCloseAndRestore(bool file) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "original.txt");
        const string content = "one\ntwo";
        await File.WriteAllTextAsync(path, content);
        var window = file ? await OpenWorkspaceAsync(path) : await OpenWorkspaceAsync();
        try
        {
            if (!file)
            {
                Invoke(window, "ShowGroups");
                Invoke(window, "NewTab", content);
            }
            var tab = ActiveTab(window);
            var count = Read<TextBlock>(tab, "LineCountLabel");
            Assert.Equal(!file, count.IsVisible);
            if (!file)
            {
                Assert.Equal("2 стр.", count.Text);
                Read<TextEditor>(tab, "Editor").Document.Insert(0, "zero\n");
                Assert.Equal("3 стр.", count.Text);
            }
            var menu = HeadlessTests.TabCommands(Read<TabItem>(tab, "Item"));
            Assert.IsType<Button>(TabMenuAction(menu, "Переименовать вкладку…"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog = Assert.Single(window.OwnedWindows);
            await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<TextBox>().Any());
            dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "Моя вкладка";
            Click(dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "OK")));
            await HeadlessTests.WaitForAsync(() => Read<TextBlock>(tab, "Label").Text == "Моя вкладка");
            var settingsTask = CallAsync(window, "ShowSettingsAsync");
            var settings = Assert.Single(window.OwnedWindows);
            await SelectSettingsSectionAsync(settings, "SettingsSectionDraftArchive");
            DialogControl<CheckBox>(settings, "SettingsShowDraftLines").IsChecked = false;
            Click(DialogControl<Button>(settings, "SettingsSave"));
            await settingsTask;
            Assert.False(count.IsVisible);
            await CallAsync(window, "CloseTabAsync", tab);
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            var saved = Assert.Single((List<SessionTab>)Field(window, "_closedTabs"));
            Assert.Equal("Моя вкладка", saved.CustomTitle);
            Assert.Equal(file ? path : null, saved.Path);
            await CallAsync(window, "RestoreClosedAsync", saved);
            var reopened = ActiveTab(window);
            Assert.Equal("Моя вкладка", Read<TextBlock>(reopened, "Label").Text);
            Assert.False(Read<TextBlock>(reopened, "LineCountLabel").IsVisible);
            Assert.Equal(file ? content : "zero\n" + content, Read<TextEditor>(reopened, "Editor").Text);
            Assert.Equal(content, await File.ReadAllTextAsync(path));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Fact]
    public Task SearchInEditorUsesFilteredUnsavedLinesAndKeepsTheFilter() => HeadlessTests.RunAsync(async profile =>
    {
        const string onDisk = "INFO needle\nERROR needle-first\nINFO unrelated\n";
        var path = Path.Combine(profile, "filtered-editor.log");
        await File.WriteAllTextAsync(path, onDisk);
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, "ERROR needle-unsaved");
            Invoke(window, "ShowEditorLevelFilter", tab);
            var panel = Assert.Single(window.GetVisualDescendants().OfType<LogLevelFilterPanel>());
            panel.SetLevels(LogLevel.Error);
            var filtered = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>(), view => view.IsEffectivelyVisible);
            await HeadlessTests.WaitForAsync(() => filtered.Text == "ERROR needle-first\nERROR needle-unsaved");

            filtered.TextArea.Focus();
            Press(window, Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyTextInput("needle");
            var status = (TextBlock)Field(window, "_searchStatus");
            var results = (ListBox)Field(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 2" && filtered.SelectedText == "needle");
            Assert.StartsWith("Строка 2 · Выделено 6 симв., строк: 1", window.FindControl<TextBlock>("FormatText")!.Text);
            Assert.Equal("ERROR ".Length, filtered.SelectionStart);
            Assert.Equal(new[] { "filtered-editor.log · 2: ERROR needle-first", "filtered-editor.log · 4: ERROR needle-unsaved" },
                results.Items.OfType<ListBoxItem>().Select(item => item.Content!.ToString()));
            Assert.False(((Button)Field(window, "_findAll")).IsEnabled);

            Press(window, Key.F3, RawInputModifiers.None, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => filtered.SelectionStart > filtered.Document.GetLineByNumber(2).Offset);
            Press(window, Key.F3, RawInputModifiers.Shift, PhysicalKey.F3);
            await HeadlessTests.WaitForAsync(() => filtered.SelectionStart == "ERROR ".Length);
            Assert.Equal(LogLevel.Error, panel.SelectedLevels);
            Assert.True(filtered.IsEffectivelyVisible);

            filtered.SelectAll();
            Assert.Contains(", строк: 2", window.FindControl<TextBlock>("FormatText")!.Text);
            panel.SetLevels(LogLevel.Info);
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 1");
            Assert.Contains("1: INFO needle", Assert.IsType<ListBoxItem>(results.Items[0]).Content!.ToString());
            panel.SetLevels(LogLevel.All);
            await HeadlessTests.WaitForAsync(() => status.Text == "Найдено 3");
            Assert.True(editor.IsEffectivelyVisible);
            Assert.False(editor.IsReadOnly);
            Assert.Equal(onDisk, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EnteringReplaceModeFromFilteredSearchOpensTheEditableSource(bool keyboard) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "replace-mode.log");
        const string content = "INFO one\nERROR two";
        await File.WriteAllTextAsync(path, content);
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Invoke(window, "ShowEditorLevelFilter", tab);
            var levels = Assert.Single(window.GetVisualDescendants().OfType<LogLevelFilterPanel>());
            levels.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => Property(tab, "SearchEditor") is TextEditor visible && visible.Text == "ERROR two");
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = "two";
            if (keyboard) Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            else ((ToggleButton)Field(window, "_replaceMode")).IsChecked = true;
            Assert.True(editor.IsEffectivelyVisible);
            Assert.False(editor.IsReadOnly);
            ((TextBox)Field(window, "_replacement")).Text = "updated";
            await CallAsync(window, "ReplaceAsync", true);
            Assert.Equal("INFO one\nERROR updated", editor.Text);
            Assert.Equal(content, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AbandonedFilteredEditorJumpKeepsTheNewSelection(bool closePanel) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "abandoned-editor-search.log");
        await File.WriteAllTextAsync(path, "INFO hidden\n" + string.Concat(Enumerable.Repeat("ERROR aa\n", 8000)));
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            Invoke(window, "ShowEditorLevelFilter", tab);
            var levels = Assert.Single(window.GetVisualDescendants().OfType<LogLevelFilterPanel>());
            levels.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => Property(tab, "SearchEditor") is TextEditor visible && visible.Document.LineCount == 8000);
            var filtered = Read<TextEditor>(tab, "SearchEditor");
            Invoke(window, "OpenSearchPanel", false);
            var input = (TextBox)Field(window, "_searchInput");
            input.Text = "a{2}";
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            var jump = CallAsync(window, "NavigateSearchAsync", true);
            if (closePanel) Invoke(window, "CloseSearchPanel");
            else
            {
                input.Text = "unrelated";
                input.Text = "a{2}";
                filtered.TextArea.Focus();
            }
            filtered.Select(0, 5);
            await jump;
            Assert.Equal("ERROR", filtered.SelectedText);
            // A new F3 request can still use the same search term.
            await CallAsync(window, "NavigateSearchAsync", true);
            Assert.Equal("aa", filtered.SelectedText);
            Assert.Equal(LogLevel.Error, levels.SelectedLevels);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ReplaceShortcutUsesTheVisibleFilteredSelection() => HeadlessTests.RunAsync(async profile =>
    {
        const string content = "INFO old\nERROR new";
        var path = Path.Combine(profile, "selection-seed.log");
        await File.WriteAllTextAsync(path, content);
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Select("INFO ".Length, 3);
            Invoke(window, "ShowEditorLevelFilter", tab);
            var levels = Assert.Single(window.GetVisualDescendants().OfType<LogLevelFilterPanel>());
            levels.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => Property(tab, "SearchEditor") is TextEditor visible && visible.Text == "ERROR new");
            var filtered = Read<TextEditor>(tab, "SearchEditor");
            filtered.TextArea.Focus();
            filtered.Select("ERROR ".Length, 3);
            Press(window, Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            Assert.Equal("new", ((TextBox)Field(window, "_searchInput")).Text);
            ((TextBox)Field(window, "_replacement")).Text = "updated";
            await CallAsync(window, "ReplaceAsync", true);
            Assert.Equal("INFO old\nERROR updated", editor.Text);
            Assert.Equal(content, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task LevelFilterInEditorUsesUnsavedContent() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "editing.log");
        await File.WriteAllTextAsync(path, "INFO on disk\nWARN disk warning\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.True(Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<LogLevelColorizer>()).Enabled);
            editor.Document.Insert(editor.Document.TextLength, "ERR unsaved");
            editor.Select(0, 3);
            var document = editor.Document;
            var command = HeadlessTests.TabCommands(Read<TabItem>(tab, "Item")).Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Фильтр по уровню…"));
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var panel = Assert.Single(window.GetVisualDescendants().OfType<LogLevelFilterPanel>());
            Assert.Empty(window.OwnedWindows);
            Assert.True(editor.IsVisible);
            Assert.False(editor.IsReadOnly);
            Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            await HeadlessTests.WaitForAsync(() => panel.GetVisualDescendants().OfType<ToggleButton>().Count() == 7);
            foreach (var level in new[] { "Fatal", "Warn", "Info", "Debug", "Trace", "Без уровня" })
            {
                var toggle = panel.GetVisualDescendants().OfType<ToggleButton>().Single(button =>
                    AutomationProperties.GetName(button) == $"Показывать строки · {level}");
                toggle.IsChecked = false;
                Assert.False(toggle.IsChecked);
            }
            var projection = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>(), view =>
                view.IsReadOnly && !ReferenceEquals(view, editor));
            await HeadlessTests.WaitForAsync(() => projection.Text.Contains("ERR unsaved", StringComparison.Ordinal)
                && !projection.Text.Contains("INFO on disk", StringComparison.Ordinal));
            Assert.Equal("ERR unsaved", projection.Text);
            var lineNumberMargin = Assert.Single(projection.TextArea.LeftMargins.OfType<GroupedLineNumberMargin>());
            Assert.Equal(new[] { 3 }, ((IReadOnlyList<int>)typeof(GroupedLineNumberMargin)
                .GetField("_sourceLines", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lineNumberMargin)!).ToArray());
            Assert.False(editor.IsVisible);
            Assert.True(editor.IsReadOnly);
            Assert.Same(document, editor.Document);
            Assert.Equal("INFO on disk\nWARN disk warning\nERR unsaved", editor.Text);
            projection.Focus();
            Press(window, Key.Z, RawInputModifiers.Control, PhysicalKey.Z);
            Assert.Equal("INFO on disk\nWARN disk warning\nERR unsaved", editor.Text);

            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("INFO on disk\nWARN disk warning\nERR unsaved", await File.ReadAllTextAsync(path));
            foreach (var level in new[] { "Fatal", "Warn", "Info", "Debug", "Trace", "Без уровня" })
            {
                var toggle = panel.GetVisualDescendants().OfType<ToggleButton>().Single(button =>
                    AutomationProperties.GetName(button) == $"Показывать строки · {level}");
                toggle.IsChecked = true;
            }
            Assert.True(editor.IsVisible);
            Assert.False(editor.IsReadOnly);
            Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Click(panel.GetVisualDescendants().OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Сбросить и закрыть фильтр уровней"));
            Assert.Same(editor, Read<TextEditor>(tab, "Editor"));
            Assert.Same(document, editor.Document);
            Assert.True(editor.IsVisible);
            Assert.False(editor.IsReadOnly);
            Assert.Equal(3, editor.CaretOffset);
            Assert.Equal(0, editor.SelectionStart);
            Assert.Equal(3, editor.SelectionLength);
            document.UndoStack.Undo();
            Assert.Equal("INFO on disk\nWARN disk warning\n", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    private static Border TabSurface(TabItem item) => Assert.Single(item.GetVisualDescendants().OfType<Border>(), border => border.Name == "TabSurface");
    private static void Press(MainWindow window, Key key, RawInputModifiers modifiers, PhysicalKey physicalKey, string? symbol = null)
    {
        window.KeyPress(key, modifiers, physicalKey, symbol);
        window.KeyRelease(key, modifiers, physicalKey, symbol);
    }

    [Fact]
    public Task FileViewsShareEditsAndSaveStateAndPreserveOneDraftOnExternalChange() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "shared.txt");
        await File.WriteAllTextAsync(path, "original");
        var first = await OpenWorkspaceAsync(path);
        MainWindow? second = null;
        try
        {
            var firstTab = ActiveTab(first);
            var originalEditor = Read<TextEditor>(firstTab, "Editor");
            originalEditor.Document.Insert(0, "local ");
            Invoke(first, "NewTab", "scratch");
            Invoke(first, "OpenTabWindow", ActiveTab(first), null);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());
            await CallAsync(second, "OpenPathAsync", path, false, null);
            var secondTab = ActiveTab(second);
            var secondEditor = Read<TextEditor>(secondTab, "Editor");
            Assert.Same(originalEditor.Document, secondEditor.Document);
            Assert.Equal("local original", secondEditor.Text);
            Assert.True(Read<bool>(secondTab, "Dirty"));
            secondEditor.Document.UndoStack.Undo();
            Assert.Equal("original", originalEditor.Text);
            secondEditor.Document.Insert(0, "saved ");
            await CallAsync(second, "SaveAsync", false);
            Assert.Equal("saved original", await File.ReadAllTextAsync(path));
            Assert.False(Read<bool>(firstTab, "Dirty"));
            Assert.False(Read<bool>(secondTab, "Dirty"));
            Assert.Equal(Property(firstTab, "Stamp"), Property(secondTab, "Stamp"));

            originalEditor.Document.Remove(0, 1);
            Assert.True(Read<bool>(firstTab, "Dirty"));
            Assert.True(Read<bool>(secondTab, "Dirty"));
            secondEditor.Document.Insert(0, "s");
            Assert.False(Read<bool>(firstTab, "Dirty"));
            Assert.False(Read<bool>(secondTab, "Dirty"));

            originalEditor.Document.Insert(0, "new ");
            await File.WriteAllTextAsync(path, "external");
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(firstTab, "Editor").Text == "external"
                && Read<TextEditor>(secondTab, "Editor").Text == "external");
            Assert.Same(Read<TextEditor>(firstTab, "Editor").Document, Read<TextEditor>(secondTab, "Editor").Document);
            Assert.Single(Tabs(first).Concat(Tabs(second)), tab => Property(tab, "Path") is null
                && Read<TextEditor>(tab, "Editor").Text == "new saved original");
        }
        finally
        {
            if (second is { IsVisible: true }) await CloseAsync(second);
            if (first.IsVisible) await CloseAsync(first);
        }
    });

    [Fact]
    public Task UndoableRefreshKeepsForcedEncodingOfSharedView() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "shared-encoding.txt");
        await File.WriteAllTextAsync(path, "original");
        var first = await OpenWorkspaceAsync(path);
        MainWindow? second = null;
        try
        {
            var firstTab = ActiveTab(first);
            var autoEditor = Read<TextEditor>(firstTab, "Editor");
            autoEditor.Document.Insert(0, "local ");
            Invoke(first, "NewTab", "scratch");
            Invoke(first, "OpenTabWindow", ActiveTab(first), null);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());
            await CallAsync(second, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            var forcedTab = ActiveTab(second);
            var forcedEditor = Read<TextEditor>(forcedTab, "Editor");
            Assert.Same(autoEditor.Document, forcedEditor.Document);
            Assert.False(Read<bool>(forcedTab, "AutoDetectEncoding"));
            Assert.Equal("local original", forcedEditor.Text);

            await File.WriteAllTextAsync(path, "новый текст", System.Text.Encoding.Unicode);
            await HeadlessTests.WaitForAsync(() => Read<TextEditor>(firstTab, "Editor").Text == "новый текст");

            var refreshed = Read<TextEditor>(firstTab, "Editor");
            Assert.Equal(TextEncodingKind.Utf16LittleEndian, Read<EditorFileFormat>(firstTab, "Format").Encoding);
            Assert.NotSame(refreshed.Document, forcedEditor.Document);
            Assert.Equal(TextEncodingKind.Utf8, Read<EditorFileFormat>(forcedTab, "Format").Encoding);
            Assert.False(Read<bool>(forcedTab, "AutoDetectEncoding"));
            Assert.Equal("local original", forcedEditor.Text);
            Assert.True(Read<bool>(forcedTab, "Dirty"));
            refreshed.Undo();
            Assert.Equal("local original", refreshed.Text);
            Assert.Equal(TextEncodingKind.Utf8, Read<EditorFileFormat>(firstTab, "Format").Encoding);
        }
        finally
        {
            if (second is { IsVisible: true }) await CloseAsync(second);
            if (first.IsVisible) await CloseAsync(first);
        }
    });

    [Fact]
    public Task SecondExternalRefreshKeepsUndoableLocalEdits() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "undoable-twice.txt");
        await File.WriteAllTextAsync(path, "disk");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");

            await File.WriteAllTextAsync(path, "v1");
            await HeadlessTests.WaitForAsync(() => editor.Text == "v1");
            Assert.False(Read<bool>(tab, "Dirty"));
            await File.WriteAllTextAsync(path, "v2");
            await HeadlessTests.WaitForAsync(() => editor.Text == "v2");
            Assert.False(Read<bool>(tab, "Dirty"));

            editor.Undo();
            Assert.Equal("v1", editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.Undo();
            Assert.Equal("disk + local", editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            editor.Redo();
            Assert.Equal("v1", editor.Text);
            editor.Redo();
            Assert.Equal("v2", editor.Text);
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task UndoableRefreshPreservesEditsWhenFileSwitchesToLogView() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "undoable-growing.txt");
        await File.WriteAllTextAsync(path, "short");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");
            await File.WriteAllTextAsync(path, "v1");
            await HeadlessTests.WaitForAsync(() => editor.Text == "v1");
            await File.WriteAllTextAsync(path, new string('x', 65_537));

            await HeadlessTests.WaitForAsync(() => Property(tab, "Log") is LogView);
            var draft = Assert.Single(Tabs(window), candidate => Property(candidate, "Path") is null);
            var draftEditor = Read<TextEditor>(draft, "Editor");
            Assert.Equal("v1", draftEditor.Text);
            draftEditor.Undo();
            Assert.Equal("short + local", draftEditor.Text);
            Assert.True(Read<bool>(draft, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TransferNoticeStopsTimeoutWhenDetached() => HeadlessTests.RunAsync(async _ =>
    {
        var panel = new Panel();
        var notice = new DraftTransferNotice("Черновик", "Текст");
        panel.Children.Add(notice);
        var window = new Window { Content = panel, Width = 320, Height = 200 };
        window.Show();
        try
        {
            notice.Show();
            var timer = (DispatcherTimer)typeof(DraftTransferNotice).GetField("_timeout", Private)!.GetValue(notice)!;
            Assert.True(timer.IsEnabled);
            window.Close();
            await HeadlessTests.WaitForAsync(() => !timer.IsEnabled);
            Assert.False(timer.IsEnabled);
        }
        finally { if (window.IsVisible) window.Close(); }
    });

    [Fact]
    public Task BackgroundConsoleDisconnectRefreshesFinalOutputAndKeepsItsIndicator() => HeadlessTests.RunAsync(async profile =>
    {
        var consolePath = Path.Combine(profile, "console.log");
        var otherPath = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(consolePath, "first capture frame\n");
        await File.WriteAllTextAsync(otherPath, "selected document");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", consolePath, true, null, false);
            var consoleTab = ActiveTab(window);
            var log = Read<LogView>(consoleTab, "Log");
            var live = (TextBlock)typeof(LogView).GetField("_liveLabel", Private)!.GetValue(log)!;
            await log.InitialPageLoad;

            await CallAsync(window, "OpenSinglePathAsync", otherPath, false, null, false);
            var status = window.FindControl<TextBlock>("StatusText")!;
            var selectedTabStatus = status.Text;

            await File.AppendAllTextAsync(consolePath, "final capture frame\n");
            log.ReportConsoleDisconnected("Подключённый процесс завершил работу.");

            await HeadlessTests.WaitForAsync(() => !log.AutoRefresh
                && LogText(log).Text?.Contains("final capture frame", StringComparison.Ordinal) == true);
            Assert.Equal(selectedTabStatus, status.Text);
            Assert.Equal("● Источник отключён", live.Text);

            Invoke(window, "Select", consoleTab);
            Assert.Equal("Подключённый процесс завершил работу.", status.Text);
            log.SetAutoRefresh(false);
            Assert.Equal("● Источник отключён", live.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task PausedConsoleDisconnectPreservesFollowedPageAndReportsStatus() => HeadlessTests.RunAsync(async profile =>
    {
        var consolePath = Path.Combine(profile, "console.log");
        await File.WriteAllTextAsync(consolePath,
            string.Join('\n', Enumerable.Range(1, 180).Select(line => $"capture row {line:D3}")) + "\n");
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", consolePath, true, null, false);
            var log = Read<LogView>(ActiveTab(window), "Log");
            await log.InitialPageLoad;
            await (Task)typeof(LogView).GetMethod("GoToEndAsync", Private)!.Invoke(log, null)!;
            Assert.True(log.CaptureState().FollowEnd);
            log.SetAutoRefresh(false);

            var pausedOffset = log.CurrentOffset;
            var pausedText = LogText(log).Text;
            var appendedRows = string.Concat(Enumerable.Repeat("final capture row\n", 3200));
            await File.AppendAllTextAsync(consolePath, appendedRows);
            log.ReportConsoleDisconnected("Подключённый процесс завершил работу.");

            Assert.False(log.AutoRefresh);
            Assert.Equal(pausedOffset, log.CurrentOffset);
            Assert.Equal(pausedText, LogText(log).Text);
            Assert.True(log.CaptureState().FollowEnd);
            Assert.Equal("Подключённый процесс завершил работу.", log.StatusText);
            Assert.Equal("Подключённый процесс завершил работу.", window.FindControl<TextBlock>("StatusText")!.Text);
        }
        finally { await CloseAsync(window); }
    });

    private static Color SolidColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static void AssertViewportControlsDoNotOverlap(TextEditor editor, DocumentMinimap minimap,
        ViewportScrollBar verticalScrollBar, Visual viewport, Window window)
    {
        var editorOrigin = editor.TranslatePoint(default, window)!.Value;
        var minimapOrigin = minimap.TranslatePoint(default, window)!.Value;
        Assert.True(editorOrigin.X + editor.Bounds.Width <= minimapOrigin.X);
        if (!verticalScrollBar.IsEffectivelyVisible) return;

        var scrollBarOrigin = verticalScrollBar.TranslatePoint(default, window)!.Value;
        var viewportOrigin = viewport.TranslatePoint(default, window)!.Value;
        Assert.True(minimapOrigin.X + minimap.Bounds.Width <= scrollBarOrigin.X);
        Assert.True(scrollBarOrigin.X + verticalScrollBar.Bounds.Width <= viewportOrigin.X + viewport.Bounds.Width);
    }

    [Fact]
    public Task LongFirstLineAt112DpiKeepsFullWidthAndSelectionAfterResize() => HeadlessTests.RunAsync(async profile =>
    {
        const double scale = 112d / 96;
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = 12 });
        var path = Path.Combine(profile, "dpi-boundary.txt");
        await File.WriteAllTextAsync(path, new string('x', 65536));
        var window = new MainWindow([path]) { Width = 1190d / scale, Height = 690 };
        window.SetRenderScaling(scale);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => view.VisualLinesValid && view.VisualLines.Count > 0);

            Check(128, 512);
            await Resize(1191d / scale);
            Check(128, 512);
            await Resize(1190d / scale);
            Check(128, 512);

            void Check(int selection, int rows)
            {
                EditingCommands.SelectToLineEnd.Execute(null, editor.TextArea);
                view.EnsureVisualLines();
                Assert.Equal(selection, editor.SelectionLength);
                Assert.Equal(rows, view.VisualLines[0].TextLines.Count);
                Assert.Equal(selection, view.VisualLines[0].TextLines[0].Length);
                Assert.False(view.VisualLines[0].TextLines[0].HasOverflowed);
                editor.Select(0, 0);
            }

            async Task Resize(double width)
            {
                window.Width = width;
                await HeadlessTests.WaitForAsync(() => Math.Abs(window.Bounds.Width - width) < 1);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MoveTabToWorkspaceMenuMovesOnlyRightClickedDraftAndPersistsBothSessions(bool split) => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var target = await catalog.CreateAsync("Логи_1");
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "перенести");
            var tab = ActiveTab(window);
            await CallAsync(window, "ToggleTabPinAsync", tab);
            Invoke(window, "NewTab", "оставить");
            var current = ActiveTab(window);
            if (split) Invoke(window, "SplitGroup", Read<object>(tab, "Group"), Orientation.Horizontal);
            var item = Read<TabItem>(tab, "Item");
            var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, item);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
            Assert.True(menu.IsOpen);
            var group = Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Рабочие пространства"));
            Assert.True(group.IsEnabled);
            var move = Assert.IsType<MenuItem>(Assert.Single(group.Items));
            Assert.Equal("Переместить в «Логи_1»", Assert.IsType<TextBlock>(move.Header).Text);
            menu.Close();
            move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => Tabs(window).Count() == 1);
            Assert.Same(current, ActiveTab(window));
            Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, Field(window, "_workspaceId"));
            Assert.Equal(2, (await catalog.LoadAsync()).Workspaces.Count);
            var source = StorageService.OpenDefault();
            var state = (await source.LoadSessionAsync())!;
            Assert.Equal("оставить", await source.LoadDraftAsync(Assert.Single(state.Tabs)));
            Assert.Empty(state.ClosedTabs ?? []);
            var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var saved = Assert.Single((await destination.LoadSessionAsync())!.Tabs);
            Assert.True(saved.IsPinned);
            Assert.Equal("перенести", await destination.LoadDraftAsync(saved));
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Assert.Equal("перенести", Read<TextEditor>(ActiveTab(window), "Editor").Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MoveTabToWorkspacePreservesUnsavedFileAndCachedTarget(bool empty) => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Работа");
        var path = Path.Combine(profile, "original.txt");
        await File.WriteAllTextAsync(path, "disk");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            if (!empty) Invoke(window, "NewTab", "previous");
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Read<TextEditor>(tab, "Editor").Text = "changed";
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Empty(Tabs(window));
            Assert.True((bool)Field(window, "_home"));
            var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var state = (await destination.LoadSessionAsync())!;
            var savedFile = Assert.Single(state.Tabs, saved => saved.Path == path);
            Assert.Contains(savedFile.Id, state.Layout!.Tabs!);
            Assert.Equal("changed", await destination.LoadDraftAsync(savedFile));
            if (!empty) Assert.Equal("previous", await destination.LoadDraftAsync(Assert.Single(state.Tabs, saved => saved.Path is null)));
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Assert.False((bool)Field(window, "_home"));
            var moved = Assert.Single(Tabs(window), entry => Read<string?>(entry, "Path") == path);
            if (!empty) Assert.Equal("previous", Read<TextEditor>(ActiveTab(window), "Editor").Text);
            else Assert.Same(moved, ActiveTab(window));
            Invoke(window, "Select", moved);
            await HeadlessTests.WaitForAsync(() => Property(moved, "Editor") is TextEditor);
            Assert.Equal("changed", Read<TextEditor>(moved, "Editor").Text);
            Assert.True(Read<bool>(moved, "Dirty"));
            Assert.Equal("disk", await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MoveTabToWorkspaceRejectsDuplicateFileWithoutReplacingEitherVersion(bool cached) => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Логи");
        var path = Path.Combine(profile, "duplicate.txt");
        await File.WriteAllTextAsync(path, "disk");
        var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var saved = new SessionTab(7, path, TextEncodingKind.Utf8);
        await destination.SaveSessionAsync(new SessionState([saved]), new Dictionary<long, string> { [7] = "target" });
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            if (cached)
            {
                await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
                await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            }
            Read<TextEditor>(tab, "Editor").Text = "source";
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.Equal("source", Read<TextEditor>(tab, "Editor").Text);
            Assert.Equal("Файл уже открыт в выбранном рабочем пространстве.", window.FindControl<TextBlock>("StatusText")!.Text);
            var state = (await destination.LoadSessionAsync())!;
            Assert.Single(state.Tabs, entry => entry.Path == path);
            var drafts = await Task.WhenAll(state.Tabs.Select(entry => destination.LoadDraftAsync(entry)));
            Assert.Contains("target", drafts);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MoveTabToWorkspaceKeepsOriginalOnWriteFailureAndDoesNotDuplicateOnRetry(bool lockSource) => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Логи");
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "important");
            var tab = ActiveTab(window);
            await CallAsync(window, "SaveSessionAsync");
            var source = StorageService.OpenDefault();
            var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var blocked = lockSource ? source : destination;
            using (File.Open(Path.Combine(blocked.RootDirectory, "session", "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
                Assert.Same(tab, ActiveTab(window));
                Assert.False(Read<bool>(tab, "Closing"));
                Assert.True(Read<TextEditor>(tab, "Editor").IsEnabled);
                Assert.Equal("important", Read<TextEditor>(tab, "Editor").Text);
                Assert.Equal("important", await source.LoadDraftAsync(Assert.Single((await source.LoadSessionAsync())!.Tabs)));
                if (!lockSource) Assert.False(destination.HasSessionCheckpoint);
            }
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            var saved = Assert.Single((await destination.LoadSessionAsync())!.Tabs);
            Assert.Equal("important", await destination.LoadDraftAsync(saved));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task MoveTabToWorkspaceCopiesDeferredDraftAcrossStorageAndAvoidsIdCollisions() => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Логи");
        var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var saved = new SessionTab(42, null, TextEncodingKind.Utf8) { CustomTitle = "from source", IsPinned = true };
        await StorageService.OpenDefault().SaveSessionAsync(new SessionState([new SessionTab(1, null, TextEncodingKind.Utf8), saved]),
            new Dictionary<long, string> { [1] = "keep", [42] = "moved" });
        await destination.SaveSessionAsync(new SessionState([saved with { CustomTitle = "old" }], [saved with { Id = 44 }]),
            new Dictionary<long, string> { [42] = "old", [44] = "closed" });
        var window = await OpenWorkspaceAsync();
        try
        {
            var tab = Tabs(window).Single(entry => Read<long>(entry, "Id") == 42);
            Assert.NotNull(Property(tab, "Deferred"));
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Single(Tabs(window));
            var state = (await destination.LoadSessionAsync())!;
            var moved = Assert.Single(state.Tabs, entry => entry.CustomTitle == "from source");
            Assert.True(moved.IsPinned);
            Assert.True(moved.Id > 44);
            Assert.Equal("moved", await destination.LoadDraftAsync(moved));
            Assert.Equal("old", await destination.LoadDraftAsync(Assert.Single(state.Tabs, entry => entry.Id == 42)));
            Assert.Equal("closed", await destination.LoadDraftAsync(Assert.Single(state.ClosedTabs!)));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task MoveTabToWorkspaceMenuRefreshesLanguageAndRejectsRemovedDestination() => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var window = await OpenWorkspaceAsync();
        var language = Ui.Language;
        try
        {
            Invoke(window, "NewTab", "note");
            var tab = ActiveTab(window);
            var item = Read<TabItem>(tab, "Item");
            var menu = item.ContextMenu!;
            menu.Open(item);
            var group = Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Рабочие пространства"));
            Assert.False(group.IsEnabled);
            menu.Close();
            var target = await catalog.CreateAsync("New");
            Invoke(window, "PublishWorkspaceCatalog", await catalog.LoadAsync());
            Invoke(window, "ApplyLanguage", "en");
            menu.Open(item);
            Assert.Equal("Workspaces", group.Header);
            Assert.True(group.IsEnabled);
            var move = Assert.IsType<MenuItem>(Assert.Single(group.Items));
            Assert.Equal("Move to “New”", Assert.IsType<TextBlock>(move.Header).Text);
            menu.Close();
            await catalog.DeleteAsync(target.Id, 0);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, ActiveTab(window));
            Assert.False(Directory.Exists(catalog.GetWorkspaceDirectory(target.Id)));
        }
        finally
        {
            Invoke(window, "ApplyLanguage", language);
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task MoveTabToWorkspaceRejectsDamagedDestinationAndPreservesCurrentDraft() => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Логи");
        var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var state = new SessionState([new SessionTab(5, null, TextEncodingKind.Utf8)]);
        await destination.SaveSessionAsync(state, new Dictionary<long, string> { [5] = "previous" });
        await destination.SaveSessionAsync(state, new Dictionary<long, string> { [5] = "latest" });
        var pointer = Path.Combine(destination.RootDirectory, "session", "latest.json");
        await File.WriteAllTextAsync(pointer, "broken");
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "important");
            var tab = ActiveTab(window);
            await Assert.ThrowsAsync<InvalidDataException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, ActiveTab(window));
            Assert.Equal("important", Read<TextEditor>(tab, "Editor").Text);
            Assert.Equal("broken", await File.ReadAllTextAsync(pointer));
            Assert.Equal("previous", await destination.LoadDraftAsync(Assert.Single((await destination.LoadSessionAsync())!.Tabs)));
        }
        finally { await CloseAsync(window); }
    });

    private static async Task<MainWindow> OpenMoveSourceAsync(MainWindow primary, string workspaceId)
    {
        Invoke(primary, "NewTab", "detach");
        Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
        var source = Assert.Single(Read<List<MainWindow>>(Field(primary, "_workspace"), "Windows"), window => window != primary);
        await HeadlessTests.WaitForAsync(() => (bool)Field(source, "_restoreFinished"));
        await CallAsync(source, "SwitchWorkspaceAsync", workspaceId);
        return source;
    }

    [Fact]
    public Task MoveTabToWorkspaceUsesRemainingGroupWhenTargetGroupClosesDuringSave() => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Source");
        var primary = await OpenWorkspaceAsync();
        MainWindow? source = null;
        try
        {
            Invoke(primary, "NewTab", "keep");
            source = await OpenMoveSourceAsync(primary, workspace.Id);
            Invoke(primary, "SplitGroup", Field(primary, "_active"), Orientation.Horizontal);
            var closing = Field(primary, "_active");
            Invoke(source, "NewTab", "moving draft");
            var tab = ActiveTab(source);
            Read<TextEditor>(tab, "Editor").PropertyChanged += (_, e) =>
            {
                if (e.Property == Control.IsEnabledProperty && e.NewValue is false)
                    Dispatcher.UIThread.Post(() => Invoke(primary, "CloseGroup", closing), DispatcherPriority.Send);
            };
            await CallAsync(source, "MoveTabToWorkspaceAsync", tab, WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.Empty(Tabs(source));
            var remaining = Assert.Single(Groups(primary));
            Assert.NotSame(closing, remaining);
            await CallAsync(primary, "SaveSessionAsync");
            var storage = StorageService.OpenDefault();
            var moved = Assert.Single((await storage.LoadSessionAsync())!.Tabs,
                saved => saved.SearchDraftId == Read<Guid>(tab, "SearchDraftId"));
            Assert.Equal("moving draft", await storage.LoadDraftAsync(moved));
        }
        finally
        {
            if (source is { IsVisible: true }) await CloseAsync(source);
            await CloseAsync(primary);
        }
    });

    [Fact]
    public Task MoveTabToWorkspaceRestoresSourceCheckpointOnSharedEditDuringRemoval() => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var path = Path.Combine(profile, "shared.txt");
        await File.WriteAllTextAsync(path, "disk");
        var primary = await OpenWorkspaceAsync(path);
        MainWindow? detached = null;
        try
        {
            var tab = ActiveTab(primary);
            await CallAsync(primary, "SwitchWorkspaceAsync", target.Id);
            Invoke(primary, "NewTab", "keep");
            var targetTabs = Read<TabControl>(Field(primary, "_active"), "Tabs");
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Invoke(primary, "NewTab", "detach");
            Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
            detached = Assert.Single(Read<List<MainWindow>>(Field(primary, "_workspace"), "Windows"), window => window != primary);
            await CallAsync(detached, "OpenPathAsync", path, false, null);
            var other = Read<TextEditor>(ActiveTab(detached), "Editor");
            Assert.Same(Read<TextEditor>(tab, "Editor").Document, other.Document);
            other.Document.Insert(4, " first");
            await CallAsync(primary, "SaveSessionAsync");
            // Dispatch the edit after the copy appears, while the source checkpoint is being written.
            var inputBlocked = false;
            targetTabs.Items.CollectionChanged += (_, e) =>
            {
                if (e.NewItems is not null)
                    Dispatcher.UIThread.Post(() =>
                    {
                        inputBlocked = !other.IsEnabled;
                        other.Document.Insert(other.Document.TextLength, " latest");
                    }, DispatcherPriority.Send);
            };
            await Assert.ThrowsAsync<IOException>(() => CallAsync(primary, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.True(inputBlocked);
            Assert.True(other.IsEnabled);
            Assert.Same(tab, Assert.Single(Tabs(primary)));
            Assert.Equal("disk first latest", Read<TextEditor>(tab, "Editor").Text);
            var storage = StorageService.OpenDefault();
            var saved = Assert.Single((await storage.LoadSessionAsync())!.Tabs, item => item.Id == Read<long>(tab, "Id"));
            Assert.Equal("disk first latest", await storage.LoadDraftAsync(saved));
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            await CloseAsync(primary);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MoveTabToWorkspaceKeepsCleanEditorWhenDiskVersionIsLost(bool deleted) => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var path = Path.Combine(profile, "clean.txt");
        await File.WriteAllTextAsync(path, "original");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            Invoke(window, "SetTabAutoRefresh", tab, false);
            var timestamp = File.GetLastWriteTimeUtc(path);
            if (deleted) File.Delete(path);
            else
            {
                await File.WriteAllTextAsync(path, "external");
                File.SetLastWriteTimeUtc(path, timestamp);
            }
            Assert.False(Read<bool>(tab, "Dirty"));
            await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.Equal("original", Read<TextEditor>(tab, "Editor").Text);
            Assert.True(Read<TextEditor>(tab, "Editor").IsEnabled);
            var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
            Assert.False(destination.HasSessionCheckpoint);

            await File.WriteAllTextAsync(path, "original");
            File.SetLastWriteTimeUtc(path, timestamp);
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Empty(Tabs(window));
            var saved = Assert.Single((await destination.LoadSessionAsync())!.Tabs);
            Assert.Equal(path, saved.Path);
            Assert.Null(saved.DraftRef);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MoveTabToWorkspaceRejectsPathOpenedDuringCheckpoint(bool duringRemoval) => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Source");
        var path = Path.Combine(profile, "race.txt");
        await File.WriteAllTextAsync(path, "disk");
        var primary = await OpenWorkspaceAsync();
        MainWindow? source = null;
        try
        {
            Invoke(primary, "NewTab", "keep");
            source = await OpenMoveSourceAsync(primary, workspace.Id);
            await CallAsync(source, "OpenPathAsync", path, false, null);
            var tab = ActiveTab(source);
            var editor = Read<TextEditor>(tab, "Editor");
            await CallAsync(source, "SaveSessionAsync");
            editor.Text = "source only";
            Task? opening = null;
            // A log view can open the same path even after the incoming editor has been added.
            void OpenFile() => opening ??= CallAsync(primary, "OpenPathAsync", path, duringRemoval, null);
            if (duringRemoval)
            {
                var target = Read<TabControl>(Field(primary, "_active"), "Tabs");
                target.Items.CollectionChanged += (_, e) =>
                {
                    if (e.NewItems is not null) Dispatcher.UIThread.Post(OpenFile, DispatcherPriority.Send);
                };
            }
            else
            {
                editor.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Control.IsEnabledProperty && e.NewValue is false)
                        Dispatcher.UIThread.Post(OpenFile, DispatcherPriority.Send);
                };
            }
            await CallAsync(source, "MoveTabToWorkspaceAsync", tab, WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.NotNull(opening);
            await opening;
            Assert.Same(tab, Assert.Single(Tabs(source)));
            Assert.Equal("source only", editor.Text);
            Assert.True(editor.IsEnabled);
            var existing = Assert.Single(Tabs(primary), item => Equals(Property(item, "Path"), path));
            Assert.Equal(duringRemoval, Read<bool>(existing, "IsLog"));
            var storage = (StorageService)Property(source, "SessionStorage", Private)!;
            var saved = Assert.Single((await storage.LoadSessionAsync())!.Tabs);
            Assert.Equal("source only", await storage.LoadDraftAsync(saved));
            var destination = await StorageService.OpenDefault().LoadSessionAsync();
            Assert.Equal(Read<long>(existing, "Id"), Assert.Single(destination!.Tabs, item => item.Path == path).Id);
        }
        finally
        {
            if (source is { IsVisible: true }) await CloseAsync(source);
            await CloseAsync(primary);
        }
    });

    private static async Task<MainWindow> OpenWorkspaceAsync(params string[] paths)
    {
        var window = new MainWindow(paths);
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        return window;
    }

    private static RectangleSelection CreateColumnSelection(TextArea area, int rows)
    {
        var selection = new RectangleSelection(area, new TextViewPosition(1, 2), new TextViewPosition(1, 1));
        // AvaloniaEdit builds a visual line for every row in RectangleSelection (O(rows^2)).
        // Only the segment count and offsets matter for the caret-limit mouse check.
        var segments = Assert.IsAssignableFrom<IList<SelectionSegment>>(selection.Segments);
        segments.Clear();
        for (var lineNumber = 1; lineNumber <= rows; lineNumber++)
        {
            var line = area.Document.GetLineByNumber(lineNumber);
            segments.Add(new SelectionSegment(line.Offset, line.Offset + Math.Min(1, line.Length)));
        }
        return selection;
    }

    private static async Task KeepDraftsDialogAsync(MainWindow window)
    {
        await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
            .Any(dialog => dialog.Title == "Переключить рабочее пространство?"));
        var dialog = window.OwnedWindows.OfType<Window>()
            .Single(item => item.Title == "Переключить рабочее пространство?");
        var keep = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Оставить черновики"));
        Click(keep);
    }

    private static async Task SwitchKeepingDraftsAsync(MainWindow window, string workspaceId)
    {
        var switching = CallAsync(window, "SwitchWorkspaceAsync", workspaceId);
        await KeepDraftsDialogAsync(window);
        await switching;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible ||
            window.FindControl<TextBlock>("StatusText")?.Text?.StartsWith("Не удалось записать сессию.", StringComparison.Ordinal) == true);
        Assert.False(window.IsVisible, window.FindControl<TextBlock>("StatusText")?.Text);
    }

    private static object ActiveTab(MainWindow window) => Property(window, "ActiveTab", Private)!;
    private static object[] Groups(MainWindow window) => ((System.Collections.IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>().ToArray();
    private static IEnumerable<object> Tabs(MainWindow window) => ((System.Collections.IDictionary)Field(window, "_tabs")).Values.Cast<object>();

    private static string[] TabTexts(MainWindow window, object group) => Read<TabControl>(group, "Tabs")
        .Items.OfType<TabItem>().Select(item => Read<TextEditor>(
            Tabs(window).Single(tab => ReferenceEquals(Read<TabItem>(tab, "Item"), item)), "Editor").Text).ToArray();

    private static Button GroupButton(object group, string name)
    {
        var tools = Assert.IsAssignableFrom<Panel>(Read<WorkspaceTabs>(group, "Tabs").HeaderActions);
        return Assert.Single(tools.Children.OfType<Button>(), button => Equals(button.Content, name)
            || string.Equals(Avalonia.Automation.AutomationProperties.GetName(button), name, StringComparison.Ordinal));
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Control TabMenuAction(ContextMenu menu, string label) =>
        Assert.Single(menu.Items.OfType<MenuItem>()
                .SelectMany(item => item.Header is Panel panel ? panel.Children : []),
            control => Equals(ToolTip.GetTip(control), label));

    private static MenuItem FormattingCommand(MainWindow window, string label)
    {
        var tools = window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, "_Инструменты"));
        return tools.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Форматирование и данные"))
            .Items.OfType<MenuItem>().Single(item => Equals(item.Header, label));
    }

    private static async Task SelectSettingsSectionAsync(Window dialog, string id)
    {
        await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<ListBoxItem>()
            .Any(item => AutomationProperties.GetAutomationId(item) == id));
        DialogControl<ListBoxItem>(dialog, id).IsSelected = true;
    }

    private static T DialogControl<T>(Window dialog, string id) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>()
            .Single(control => AutomationProperties.GetAutomationId(control) == id);

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object Field(MainWindow window, string name) => typeof(MainWindow).GetField(name, Private)!.GetValue(window)!;
    private static object? Invoke(MainWindow window, string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args);

    private static Task CallAsync(MainWindow window, string name, params object?[] args) => (Task)Invoke(window, name, args)!;
    private static object? Property(object target, string name, BindingFlags binding = BindingFlags.Instance | BindingFlags.Public) =>
        target.GetType().GetProperty(name, binding)!.GetValue(target);

    private static T Read<T>(object target, string name) => (T)Property(target, name)!;
}

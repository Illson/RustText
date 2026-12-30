using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class MainWindowTabCloseMenuTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string CloseOthers = "Закрыть все, кроме текущей";
    private const string CloseUnpinned = "Закрыть все, кроме закреплённых";
    private const string CloseLeft = "Закрыть все вкладки слева";
    private const string CloseRight = "Закрыть все вкладки справа";
    private const string CloseUnchanged = "Закрыть все без изменений";

    [Theory]
    [InlineData("document")]
    [InlineData("processes")]
    [InlineData("proxy")]
    public Task AutomationOpensTheFullMenuOnFirstAndSubsequentRequests(string kind) => HeadlessTests.RunAsync(async profile =>
    {
        var path = await WriteFixtureAsync(profile, "automation.txt");
        var other = await WriteFixtureAsync(profile, "other.txt");
        var window = await OpenWindowAsync(path, other);
        try
        {
            if (kind == "processes") Invoke(window, "ShowProcessFinder");
            if (kind == "proxy") Invoke(window, "ShowProxyChecker");
            var tab = kind == "document" ? FileTab(window, path) : ActiveTab(window);
            var item = Item(tab);
            var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
            Assert.Empty(menu.Items);
            object?[]? commands = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ControlAutomationPeer.CreatePeerForElement(item)!.ShowContextMenu();
                Assert.True(menu.IsOpen);
                Assert.Equal(kind == "document" ? 13 : 3, menu.Items.Count);
                window.UpdateLayout();
                Assert.Contains(menu.GetVisualDescendants().OfType<MenuItem>(),
                    command => Equals(command.Header, "Закрытие вкладок"));
                Assert.True(FindTabAction(menu, "Закрыть вкладку").IsEnabled);
                if (commands is not null) Assert.Equal(commands, menu.Items.ToArray());
                commands = menu.Items.ToArray();
                Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Закрытие вкладок"));
                if (kind == "document")
                {
                    Assert.False(FindItem(menu, "Рабочие пространства").IsEnabled);
                    Assert.True(Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Скопировать путь")).IsVisible);
                    Assert.True(Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Сохранять версии этого файла")).IsChecked);
                    Assert.False(Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Режим лога")).IsChecked);
                    Assert.False(Assert.Single(menu.Items.OfType<MenuItem>(), command => Equals(command.Header, "Просмотр Markdown")).IsVisible);
                    var pin = Assert.IsType<ToggleButton>(FindTabAction(menu, attempt == 0 ? "Закрепить вкладку" : "Открепить вкладку"));
                    Assert.Equal(attempt == 1, pin.IsChecked);
                    Assert.True(pin.IsEnabled);
                }
                else Assert.False(FindTabAction(menu, "Закрепить вкладку").IsVisible);
                menu.Close();
                if (attempt == 0 && kind == "document") await (Task)Invoke(window, "ToggleTabPinAsync", tab)!;
            }
            if (kind == "document")
            {
                var mouseMenu = OpenMenu(window, tab);
                Assert.Equal(commands, mouseMenu.Items.ToArray());
                mouseMenu.Close();
                item.RaiseEvent(new ContextRequestedEventArgs());
                Assert.Equal(commands, menu.Items.ToArray());
                menu.Close();
            }
            Assert.Empty(Item(FileTab(window, other)).ContextMenu!.Items);
        }
        finally { await CloseWindowAsync(window); }
    });

    [Fact]
    public Task OnlyRequestedTabBuildsCommandsAndReusesThemForMouseAndKeyboard() => HeadlessTests.RunAsync(async profile =>
    {
        var path = await WriteFixtureAsync(profile, "first.txt");
        var other = await WriteFixtureAsync(profile, "other.txt");
        var window = await OpenWindowAsync(path, other);
        try
        {
            var tab = FileTab(window, path);
            Assert.Empty(Item(tab).ContextMenu!.Items);
            var commands = HeadlessTests.TabCommands(Item(tab)).Items.ToArray();
            Assert.NotEmpty(commands);
            var menu = OpenMenu(window, tab);
            Assert.Equal(commands, menu.Items.ToArray());
            menu.Close();
            Assert.Empty(Item(FileTab(window, other)).ContextMenu!.Items);
        }
        finally { await CloseWindowAsync(window); }
    });

    [Fact]
    public Task TabContextMenuShowsCompactHorizontalActionStripWithTooltips() => HeadlessTests.RunAsync(async profile =>
    {
        var path = await WriteFixtureAsync(profile, "strip.txt");
        var window = await OpenWindowAsync(path);
        try
        {
            var menu = OpenMenu(window, FileTab(window, path));
            var stripItem = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Header is StackPanel);
            Assert.True(stripItem.StaysOpenOnClick);
            var strip = Assert.IsType<StackPanel>(stripItem.Header);
            Assert.Equal(Orientation.Horizontal, strip.Orientation);
            var actions = strip.Children.ToArray();
            Assert.Equal(new[] { "TabMenuClose", "TabMenuPin", "TabMenuReveal", "TabMenuRename", "TabMenuColor",
                "TabMenuAutoRefresh" }, actions.Select(AutomationProperties.GetAutomationId));
            Assert.Equal(new[] { "Закрыть вкладку", "Закрепить вкладку", "Показать в Проводнике",
                "Переименовать вкладку…", "Применить цвет к вкладке", "Автообновление с диска" },
                actions.Select(action => ToolTip.GetTip(action)));
            foreach (var action in actions)
            {
                Assert.True(action.IsVisible);
                Assert.Equal(28, action.Width);
                Assert.Equal(28, action.Height);
                Assert.Equal(action.Width, action.Height);
                Assert.Contains("tab-menu-action", action.Classes);
            }
            var pin = Assert.IsType<ToggleButton>(actions[1]);
            var pinIcon = Assert.IsType<Avalonia.Controls.Shapes.Path>(pin.Content);
            var pinBounds = pinIcon.Data!.Bounds;
            Assert.Equal(8, pinBounds.X + pinBounds.Width / 2, 3);
            Assert.Equal(8, pinBounds.Y + pinBounds.Height / 2, 3);
            Assert.Same(FocusTheme.Toolbar, pinIcon.Stroke);
            pin.IsChecked = true;
            Assert.Same(FocusTheme.Text, pinIcon.Stroke);
            pin.IsChecked = false;
            Assert.Same(FocusTheme.Toolbar, pinIcon.Stroke);
            var popup = TopLevel.GetTopLevel(pin)!;
            var pinPoint = pin.TranslatePoint(new Point(pin.Bounds.Width / 2, pin.Bounds.Height / 2), popup)!.Value;
            await HeadlessTests.WaitForAsync(() => { popup.MouseMove(pinPoint); return pin.IsPointerOver; });
            Assert.Same(FocusTheme.Text, pinIcon.Stroke);
            var color = Assert.IsType<Button>(actions[4]);
            var colorRing = Assert.IsType<Border>(color.Content);
            Assert.Same(FocusTheme.Toolbar, colorRing.BorderBrush);
            var colorPoint = color.TranslatePoint(new Point(color.Bounds.Width / 2, color.Bounds.Height / 2), popup)!.Value;
            await HeadlessTests.WaitForAsync(() => { popup.MouseMove(colorPoint); return color.IsPointerOver; });
            Assert.Same(FocusTheme.Text, colorRing.BorderBrush);
            TopLevel.GetTopLevel(strip)!.UpdateLayout();
            var itemLeft = actions[0].TranslatePoint(default, stripItem)!.Value.X;
            var itemRight = stripItem.Bounds.Width - actions[^1].TranslatePoint(
                new Point(actions[^1].Bounds.Width, 0), stripItem)!.Value.X;
            Assert.InRange(Math.Abs(itemLeft - itemRight), 0, 1);
            menu.Close();
        }
        finally { await CloseWindowAsync(window); }
    });

    [Theory]
    [InlineData(CloseOthers)]
    [InlineData(CloseLeft)]
    [InlineData(CloseRight)]
    public Task BulkCloseUsesTheClickedTabAndVisualOrderWithinItsGroup(string command) =>
        HeadlessTests.RunAsync(async _ =>
        {
            var window = await OpenWindowAsync();
            try
            {
                var first = NewTab(window);
                var anchor = NewTab(window);
                var moved = NewTab(window);
                var last = NewTab(window);
                var separate = NewTab(window);
                var group = Read<object>(anchor, "Group");
                Invoke(window, "SplitGroup", group, Orientation.Vertical);
                Assert.NotSame(group, Read<object>(separate, "Group"));
                Invoke(window, "MoveTab", moved, group, first);
                Invoke(window, "Select", last);
                var items = Read<TabControl>(group, "Tabs").Items;
                Assert.Equal(new[] { Item(moved), Item(first), Item(anchor), Item(last) }, items.OfType<TabItem>());

                var menu = OpenMenu(window, anchor);
                Assert.Same(last, ActiveTab(window));
                ClickClose(menu, command);

                TabItem[] remaining = command switch
                {
                    CloseLeft => [Item(anchor), Item(last)],
                    CloseRight => [Item(moved), Item(first), Item(anchor)],
                    _ => [Item(anchor)]
                };
                await HeadlessTests.WaitForAsync(() => items.Count == remaining.Length);
                Assert.Equal(remaining, items.OfType<TabItem>());
                Assert.Contains(separate, Tabs(window));
            }
            finally { await CloseWindowAsync(window); }
        });

    [Fact]
    public Task PinSurvivesRestartAndKeepsThatTabDuringCloseUnpinned() => HeadlessTests.RunAsync(async profile =>
    {
        var pinnedPath = await WriteFixtureAsync(profile, "pinned.txt");
        var otherPath = await WriteFixtureAsync(profile, "other.txt");
        var window = await OpenWindowAsync(pinnedPath, otherPath);
        try
        {
            var pinned = FileTab(window, pinnedPath);
            Invoke(window, "Select", FileTab(window, otherPath));
            ClickTop(OpenMenu(window, pinned), "Закрепить вкладку");
            Assert.True(Read<bool>(pinned, "IsPinned"));

            await CloseWindowAsync(window);
            window = await OpenWindowAsync();
            pinned = FileTab(window, pinnedPath);
            var menu = OpenMenu(window, pinned);
            Assert.True(FindTabAction(menu, "Открепить вкладку").IsEnabled);
            menu.Close();

            ClickClose(OpenMenu(window, FileTab(window, otherPath)), CloseUnpinned);
            await HeadlessTests.WaitForAsync(() => Tabs(window).Length == 1);
            Assert.Same(pinned, Assert.Single(Tabs(window)));

            ClickTop(OpenMenu(window, pinned), "Открепить вкладку");
            Assert.False(Read<bool>(pinned, "IsPinned"));
            ClickTop(OpenMenu(window, pinned), "Закрыть");
            await HeadlessTests.WaitForAsync(() => Tabs(window).Length == 0);
        }
        finally { await CloseWindowAsync(window); }
    });

    [Fact]
    public Task CloseUnchangedClosesLoadedAndDeferredCleanTabsAfterRestart() => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = await WriteFixtureAsync(profile, "first.txt");
        var secondPath = await WriteFixtureAsync(profile, "second.txt");
        var window = await OpenWindowAsync(firstPath, secondPath);
        try
        {
            Invoke(window, "Select", FileTab(window, firstPath));
            await CloseWindowAsync(window);
            window = await OpenWindowAsync();

            var first = FileTab(window, firstPath);
            var second = FileTab(window, secondPath);
            Assert.Same(first, ActiveTab(window));
            Assert.NotNull(Read<TextEditor>(first, "Editor"));
            Assert.NotNull(Read<object?>(second, "Deferred"));
            Assert.False(Read<bool>(second, "Loading"));

            ClickClose(OpenMenu(window, first), CloseUnchanged);
            await HeadlessTests.WaitForAsync(() => !Field<bool>(window, "_closingTabBatch"));

            Assert.Empty(Tabs(window));
            Assert.Equal("first.txt", await File.ReadAllTextAsync(firstPath));
            Assert.Equal("second.txt", await File.ReadAllTextAsync(secondPath));
        }
        finally { await CloseWindowAsync(window); }
    });

    [Fact]
    public Task CloseUnchangedPreservesDeferredDraftLiveEditsAndToolTab() => HeadlessTests.RunAsync(async profile =>
    {
        var deferredPath = await WriteFixtureAsync(profile, "deferred.txt");
        var cleanPath = await WriteFixtureAsync(profile, "unchanged.txt");
        var window = await OpenWindowAsync(deferredPath, cleanPath);
        try
        {
            Read<TextEditor>(FileTab(window, deferredPath), "Editor").Document.Insert(0, "unsaved ");
            Invoke(window, "Select", FileTab(window, cleanPath));
            await CloseWindowAsync(window);
            window = await OpenWindowAsync();

            var deferred = FileTab(window, deferredPath);
            Assert.NotNull(Read<object?>(deferred, "Deferred"));
            Assert.False(Read<bool>(deferred, "Dirty"));
            var dirty = NewTab(window, "live draft");
            Invoke(window, "ShowProcessFinder");
            var tool = ActiveTab(window);
            Assert.True(Read<bool>(tool, "IsTransient"));
            ClickClose(OpenMenu(window, FileTab(window, cleanPath)), CloseUnchanged);
            await HeadlessTests.WaitForAsync(() => Tabs(window).Length == 3);

            Assert.Contains(deferred, Tabs(window));
            Assert.Contains(tool, Tabs(window));
            Assert.Equal("live draft", Read<TextEditor>(dirty, "Editor").Text);
            Assert.Equal("deferred.txt", await File.ReadAllTextAsync(deferredPath));
            await (Task)Invoke(window, "ActivateDeferredAsync", deferred)!;
            Assert.Equal("unsaved deferred.txt", Read<TextEditor>(deferred, "Editor").Text);
        }
        finally { await CloseWindowAsync(window); }
    });

    [Fact]
    public Task CloseUnchangedOnlyClosesVerifiedEmptyUntitledDraftsAfterRestart() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await WriteFixtureAsync(profile, "named.txt");
            var window = await OpenWindowAsync();
            try
            {
                var emptyId = Read<long>(NewTab(window), "Id");
                var spaceId = Read<long>(NewTab(window, " "), "Id");
                await (Task)Invoke(window, "OpenPathAsync", path, false, null)!;
                await CloseWindowAsync(window);
                window = await OpenWindowAsync();

                var storage = Read<StorageService>(window, "SessionStorage");
                var empty = Read<SessionTab>(Assert.Single(Tabs(window), tab => Read<long>(tab, "Id") == emptyId), "Deferred");
                var space = Read<SessionTab>(Assert.Single(Tabs(window), tab => Read<long>(tab, "Id") == spaceId), "Deferred");
                Assert.NotNull(empty.DraftRef);
                Assert.Equal(0L, storage.GetDraftLength(empty));
                Assert.Equal(1L, storage.GetDraftLength(space));

                ClickClose(OpenMenu(window, FileTab(window, path)), CloseUnchanged);
                await HeadlessTests.WaitForAsync(() => !Field<bool>(window, "_closingTabBatch"));

                Assert.Equal(spaceId, Read<long>(Assert.Single(Tabs(window)), "Id"));
                Assert.Equal(" ", await storage.LoadDraftAsync(space));
            }
            finally { await CloseWindowAsync(window); }
        });

    [Fact]
    public Task CloseUnchangedPreservesAnEditedLogPage() => HeadlessTests.RunAsync(async profile =>
    {
        var cleanPath = await WriteFixtureAsync(profile, "clean.txt");
        var logPath = await WriteFixtureAsync(profile, "edited.log");
        var window = await OpenWindowAsync(cleanPath);
        LogView? log = null;
        try
        {
            await (Task)Invoke(window, "OpenSinglePathAsync", logPath, true, null, false)!;
            var logTab = FileTab(window, logPath);
            log = Read<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            await (Task)Invoke(log, "TogglePageEditAsync")!;
            var editor = Field<TextEditor>(log, "_pageEditor");
            editor.Text = "unsaved page";
            Assert.True(log.HasPendingEdit);

            ClickClose(OpenMenu(window, FileTab(window, cleanPath)), CloseUnchanged);
            await HeadlessTests.WaitForAsync(() => Tabs(window).Length == 1);

            Assert.Same(logTab, Assert.Single(Tabs(window)));
            Assert.True(log.HasPendingEdit);
            Assert.Equal("unsaved page", editor.Text);
            Assert.Equal("edited.log", await File.ReadAllTextAsync(logPath));
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseWindowAsync(window);
        }
    });

    [Fact]
    public Task CloseOthersLeavesARestoringDraftOpenDuringSessionSave() => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = await WriteFixtureAsync(profile, "first.txt");
        var draftPath = await WriteFixtureAsync(profile, "draft.txt");
        var anchorPath = await WriteFixtureAsync(profile, "anchor.txt");
        var window = await OpenWindowAsync(firstPath, draftPath, anchorPath);
        try
        {
            var edits = "unsaved " + new string('x', 5000);
            Read<TextEditor>(FileTab(window, draftPath), "Editor").Document.Insert(0, edits);
            Invoke(window, "Select", FileTab(window, firstPath));
            await CloseWindowAsync(window);
            window = await OpenWindowAsync();

            var first = FileTab(window, firstPath);
            var draft = FileTab(window, draftPath);
            var anchor = FileTab(window, anchorPath);
            Assert.Same(first, ActiveTab(window));
            Assert.NotNull(Read<SessionTab>(draft, "Deferred").DraftRef);
            Assert.False(Read<bool>(draft, "Dirty"));

            var saveGate = Read<SemaphoreSlim>(Field<object>(window, "_workspace"), "SaveGate");
            Task? checkpoint = null;
            Item(draft).PropertyChanged += (_, args) =>
            {
                if (args.Property != ContentControl.ContentProperty || !Read<bool>(draft, "Loading") || checkpoint is not null)
                    return;
                // Keep the checkpoint queued until the draft has finished loading.
                Assert.True(saveGate.Wait(0));
                checkpoint = (Task)Invoke(window, "SaveSessionAsync")!;
            };
            try
            {
                ClickClose(OpenMenu(window, anchor), CloseOthers);
                await HeadlessTests.WaitForAsync(() => checkpoint is not null && !Read<bool>(draft, "Loading"));
            }
            finally { if (checkpoint is not null) saveGate.Release(); }
            await checkpoint!;
            await HeadlessTests.WaitForAsync(() => !Field<bool>(window, "_closingTabBatch"));

            Assert.DoesNotContain(first, Tabs(window));
            Assert.Contains(draft, Tabs(window));
            Assert.True(Read<bool>(draft, "Dirty"));
            Assert.Equal(edits + "draft.txt", Read<TextEditor>(draft, "Editor").Text);
        }
        finally { await CloseWindowAsync(window); }
    });

    [Fact]
    public Task CancellingDirtyFileConfirmationStopsTheRemainingBatch() => HeadlessTests.RunAsync(async profile =>
    {
        var anchorPath = await WriteFixtureAsync(profile, "anchor.txt");
        var dirtyPath = await WriteFixtureAsync(profile, "dirty.txt");
        var tailPath = await WriteFixtureAsync(profile, "tail.txt");
        var window = await OpenWindowAsync(anchorPath, dirtyPath, tailPath);
        var dirty = FileTab(window, dirtyPath);
        try
        {
            var editor = Read<TextEditor>(dirty, "Editor");
            editor.Document.Insert(0, "unsaved ");
            ClickClose(OpenMenu(window, FileTab(window, anchorPath)), CloseRight);
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any());
            var dialog = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
            Assert.Equal("Закрыть без сохранения?", dialog.Title);
            var cancel = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Отмена"));
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => !Read<bool>(dirty, "Closing"));

            Assert.Equal(3, Tabs(window).Length);
            Assert.Equal("unsaved dirty.txt", editor.Text);
            Assert.Equal("dirty.txt", await File.ReadAllTextAsync(dirtyPath));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<Window>().ToArray()) dialog.Close(false);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(dirty, "Closing"));
            await CloseWindowAsync(window);
        }
    });

    private static ContextMenu OpenMenu(MainWindow window, object tab)
    {
        window.UpdateLayout();
        var item = Item(tab);
        var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
        var surface = Assert.Single(item.GetVisualDescendants().OfType<Border>(), b => b.Name == "TabSurface");
        var point = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static MenuItem FindItem(ItemsControl parent, string label) =>
        Assert.Single(parent.Items.OfType<MenuItem>(), item => Equals(item.Header, label));

    private static Control FindTabAction(ContextMenu menu, string label) =>
        Assert.Single(menu.Items.OfType<MenuItem>()
                .SelectMany(item => item.Header is Panel panel ? panel.Children : []),
            control => Equals(ToolTip.GetTip(control), label));

    private static void ClickTop(ContextMenu menu, string label)
    {
        if (menu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, label)) is { } item)
        {
            Click(menu, item);
            return;
        }
        var action = FindTabAction(menu, label == "Закрыть" ? "Закрыть вкладку" : label);
        Assert.True(action.IsEnabled);
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void ClickClose(ContextMenu menu, string label) => Click(menu, FindItem(FindItem(menu, "Закрытие вкладок"), label));

    private static void Click(ContextMenu menu, MenuItem item)
    {
        Assert.True(item.IsEnabled);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
    }

    private static async Task<string> WriteFixtureAsync(string profile, string file)
    {
        var path = Path.Combine(profile, file);
        await File.WriteAllTextAsync(path, file);
        return path;
    }

    private static async Task<MainWindow> OpenWindowAsync(params string[] paths)
    {
        var window = new MainWindow(paths) { Width = 1100, Height = 760 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        return window;
    }

    private static async Task CloseWindowAsync(MainWindow window)
    {
        if (!window.IsVisible) return;
        window.Close();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
    }

    private static object NewTab(MainWindow window, string text = "")
    {
        Invoke(window, "NewTab", text);
        return ActiveTab(window);
    }

    private static object FileTab(MainWindow window, string path) =>
        Assert.Single(Tabs(window), tab => string.Equals(Read<string?>(tab, "Path"), path, StringComparison.Ordinal));

    private static object ActiveTab(MainWindow window) => Read<object>(window, "ActiveTab");
    private static TabItem Item(object tab) => Read<TabItem>(tab, "Item");
    private static object[] Tabs(MainWindow window) => Field<IDictionary>(window, "_tabs").Values.Cast<object>().ToArray();

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, Private)!.GetValue(target)!;

    private static T Read<T>(object target, string name) =>
        (T)target.GetType().GetProperty(name, BindingFlags.Public | Private)!.GetValue(target)!;

    private static object? Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, Private)!.Invoke(target, args);
}

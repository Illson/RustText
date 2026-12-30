using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo.Editor;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class IdleUnloadTests
{
    [Fact]
    public Task IdleUnloadPersistsAndRehydratesDirtyBackgroundEditor() => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = Path.Combine(profile, "first.txt");
        var secondPath = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(firstPath, "first document");
        await File.WriteAllTextAsync(secondPath, "visible document");
        var window = await OpenWorkspaceAsync(firstPath, secondPath);
        try
        {
            var tab = Tabs(window).Single(item => Equals(Property(item, "Path"), firstPath));
            var editor = (TextEditor)Property(tab, "Editor")!;
            editor.Text += " with unsaved edits";
            SetProperty(tab, "LastWorked", DateTimeOffset.Now - TimeSpan.FromMinutes(10));

            await CallAsync(window, "UnloadIdleEditorsAsync");

            Assert.Null(Property(tab, "Editor"));
            Assert.Equal(0, editor.Document.TextLength);
            var deferred = Assert.IsType<SessionTab>(Property(tab, "Deferred"));
            Assert.NotNull(deferred.DraftRef);
            var storage = StorageService.OpenForTesting(profile);
            Assert.Equal("first document with unsaved edits", await storage.LoadDraftAsync(deferred));

            await CallAsync(window, "ActivateDeferredAsync", tab);
            var restored = Assert.IsAssignableFrom<TextEditor>(Property(tab, "Editor"));
            Assert.Equal("first document with unsaved edits", restored.Text);
            Assert.True((bool)Property(tab, "Dirty")!);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task IdleUnloadKeepsLocalTextRecoverableWithUndoAfterExternalRefresh() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "undoable.txt");
        var neighbor = Path.Combine(profile, "visible.txt");
        await File.WriteAllTextAsync(path, "disk");
        await File.WriteAllTextAsync(neighbor, "visible");
        var window = await OpenWorkspaceAsync(path, neighbor);
        try
        {
            var tab = Tabs(window).Single(item => Equals(Property(item, "Path"), path));
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(tab, "Editor"));
            editor.Document.Insert(editor.Document.TextLength, " + unsaved");
            await File.WriteAllTextAsync(path, "external");
            await HeadlessTests.WaitForAsync(() => editor.Text == "external");
            Assert.Equal(false, Property(tab, "Dirty"));
            Assert.True(editor.CanUndo);
            Assert.False(((TabItem)Property(tab, "Item")!).IsSelected);
            SetProperty(tab, "LastWorked", DateTimeOffset.Now.AddMinutes(-10));

            await CallAsync(window, "UnloadIdleEditorsAsync");

            Assert.Same(editor, Property(tab, "Editor"));
            Assert.Null(Property(tab, "Deferred"));
            Assert.True(editor.CanUndo);
            editor.Undo();
            Assert.Equal("disk + unsaved", editor.Text);
            Assert.Equal("external", await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("note.md", true, false, false)]
    [InlineData("note.md", true, true, false)]
    [InlineData("note.md", false, false, false)]
    [InlineData("note.txt", true, false, false)]
    [InlineData("note.md", true, false, true)]
    public Task IdleUnloadRestoresMarkdownMode(string name, bool preview, bool toggle, bool detach) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, name);
        var plain = Path.Combine(profile, "plain.txt");
        await File.WriteAllTextAsync(path, "# Title");
        await File.WriteAllTextAsync(plain, "Plain");
        var window = await OpenWorkspaceAsync(plain, path);
        MainWindow? detached = null;
        try
        {
            var tab = Tabs(window).Single(t => Equals(Property(t, "Path"), path));
            var item = (TabItem)Property(tab, "Item")!;
            Assert.True(item.IsSelected);
            if (preview)
            {
                ((Button)Property(tab, "MarkdownButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.NotNull(Property(tab, "MarkdownPreview"));
            }
            var neighbor = Tabs(window).Single(t => t != tab);
            ((TabItem)Property(neighbor, "Item")!).IsSelected = true;
            SetProperty(tab, "LastWorked", DateTimeOffset.Now.AddMinutes(-10));
            await CallAsync(window, "UnloadIdleEditorsAsync");
            Assert.Null(Property(tab, "Editor"));
            Assert.Null(Property(tab, "MarkdownPreview"));

            var changed = name == "note.txt";
            if (changed) await File.WriteAllTextAsync(path, "Plain text");
            if (toggle)
            {
                var command = HeadlessTests.TabCommands(item).Items.OfType<MenuItem>()
                    .Single(menu => Equals(menu.Header, "Просмотр Markdown"));
                Assert.True(command.IsChecked);
                command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            else if (detach)
            {
                typeof(MainWindow).GetMethod("OpenTabWindow", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [tab, null]);
                detached = Assert.IsType<MainWindow>(window.FindOtherWindow());
                tab = Assert.Single(Tabs(detached));
                item = (TabItem)Property(tab, "Item")!;
            }
            else item.IsSelected = true;
            await HeadlessTests.WaitForAsync(() => item.IsSelected && Property(tab, "Editor") is DocumentEditor);
            var restored = Assert.IsType<DocumentEditor>(Property(tab, "Editor"));
            Assert.Equal(changed ? "Plain text" : "# Title", restored.Text);
            var expected = preview && !toggle && !changed;
            Assert.Equal(expected, restored.IsReadOnly);
            Assert.Equal(!expected, restored.IsVisible);
            Assert.Equal(expected, Property(tab, "MarkdownPreview") is MarkdownPreview);
        }
        finally
        {
            if (detached is not null) await CloseAsync(detached);
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FindWhileRestoringIdleMarkdownShowsSource(bool noMatches) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "note.md");
        var plain = Path.Combine(profile, "plain.txt");
        await File.WriteAllTextAsync(path, "# Title");
        await File.WriteAllTextAsync(plain, "Plain");
        var window = await OpenWorkspaceAsync(plain, path);
        try
        {
            window.Activate();
            var tab = Tabs(window).Single(t => Equals(Property(t, "Path"), path));
            var neighbor = Tabs(window).Single(t => t != tab);
            await CallAsync(window, "ToggleMarkdownAsync", tab);
            Assert.NotNull(Property(tab, "MarkdownPreview"));
            ((TabItem)Property(neighbor, "Item")!).IsSelected = true;
            SetProperty(tab, "LastWorked", DateTimeOffset.Now.AddMinutes(-10));
            await CallAsync(window, "UnloadIdleEditorsAsync");
            Assert.NotNull(Property(tab, "DeferredMarkdownOffset"));

            ((TabItem)Property(tab, "Item")!).IsSelected = true;
            Assert.Equal(true, Property(tab, "Loading"));
            Assert.Null(Property(tab, "Editor"));
            window.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = KeyModifiers.Control
            });
            var input = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.True(input.IsFocused);
            if (noMatches) input.Text = "not in the document";

            await HeadlessTests.WaitForAsync(() => Property(tab, "Loading") is false);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = Assert.IsType<DocumentEditor>(Property(tab, "Editor"));
            Assert.Equal("# Title", editor.Text);
            Assert.True(editor.IsEffectivelyVisible);
            Assert.False(editor.IsReadOnly);
            Assert.Null(Property(tab, "MarkdownPreview"));
            Assert.True(input.IsFocused);
            Assert.Equal(noMatches ? "not in the document" : "", input.Text ?? "");
            var results = Assert.IsType<ListBox>(Field(window, "_searchResults"));
            Assert.Empty(results.Items);
            input.Text = "Title";
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 1);
            Assert.True(editor.IsEffectivelyVisible && input.IsFocused);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IdleUnloadRestoresMarkdownScrollWithinNewRange(bool shorten) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "note.md");
        var plain = Path.Combine(profile, "plain.txt");
        static string Note(int count) => string.Concat(Enumerable.Repeat("Paragraph\n\n", count));
        await File.WriteAllTextAsync(path, Note(150));
        await File.WriteAllTextAsync(plain, "Plain");
        var window = await OpenWorkspaceAsync(plain, path);
        try
        {
            var tab = Tabs(window).Single(t => Equals(Property(t, "Path"), path));
            var neighbor = Tabs(window).Single(t => t != tab);
            await CallAsync(window, "ToggleMarkdownAsync", tab);
            var preview = await ReadyPreviewAsync();
            const double readingOffset = 2500;
            preview.Offset = new(0, readingOffset);
            window.UpdateLayout();
            Assert.Equal(readingOffset, preview.Offset.Y);

            ((TabItem)Property(neighbor, "Item")!).IsSelected = true;
            SetProperty(tab, "LastWorked", DateTimeOffset.Now.AddMinutes(-10));
            await CallAsync(window, "UnloadIdleEditorsAsync");
            Assert.Null(Property(tab, "Editor"));
            Assert.Null(Property(tab, "MarkdownPreview"));
            Assert.Null(Property(tab, "RestoreMarkdownSourceScroll"));
            if (shorten) await File.WriteAllTextAsync(path, Note(50));

            ((TabItem)Property(tab, "Item")!).IsSelected = true;
            var restored = await ReadyPreviewAsync();
            Assert.NotSame(preview, restored);
            if (shorten) Assert.InRange(restored.ScrollBarMaximum.Y, 1, readingOffset - 1);
            Assert.Equal(shorten ? restored.ScrollBarMaximum.Y : readingOffset, restored.Offset.Y);

            async Task<MarkdownPreview> ReadyPreviewAsync()
            {
                await HeadlessTests.WaitForAsync(() => Property(tab, "MarkdownPreview") is MarkdownPreview { ScrollBarMaximum.Y: > 0 });
                window.UpdateLayout();
                return Assert.IsType<MarkdownPreview>(Property(tab, "MarkdownPreview"));
            }
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task SearchAllTabsFindsAndOpensAnUnloadedLargeDraft() => HeadlessTests.RunAsync(async profile =>
    {
        var firstPath = Path.Combine(profile, "first.txt");
        var secondPath = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(firstPath, "first document");
        await File.WriteAllTextAsync(secondPath, "visible document");
        var window = await OpenWorkspaceAsync(firstPath, secondPath);
        try
        {
            var anchor = Tabs(window).Single(item => Equals(Property(item, "Path"), secondPath));
            typeof(MainWindow).GetMethod("NewTab", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [new string('x', 8 * 1024 * 1024) + "unique-needle"]);
            var tab = Tabs(window).Single(item => Property(item, "Path") is null
                && Property(item, "Editor") is TextEditor);
            typeof(MainWindow).GetMethod("Select", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [anchor]);
            SetProperty(tab, "LastWorked", DateTimeOffset.Now - TimeSpan.FromMinutes(10));
            await CallAsync(window, "UnloadIdleEditorsAsync");

            var deferred = Assert.IsType<SessionTab>(Property(tab, "Deferred"));
            Assert.Equal(false, deferred.DraftLogMode);
            Assert.True(StorageService.OpenForTesting(profile).GetDraftLength(deferred) > 8 * 1024 * 1024);
            ((TextBox)Field(window, "_searchInput")!).Text = "unique-needle";
            ((ToggleButton)Field(window, "_allTabs")!).IsChecked = true;
            await CallAsync(window, "FindMatchesAsync", false, false);

            var results = (ListBox)Field(window, "_searchResults")!;
            Assert.Single(results.Items);
            results.SelectedItem = Assert.IsType<ListBoxItem>(Assert.Single(results.Items));
            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor restored
                && restored.SelectedText == "unique-needle");
        }
        finally
        {
            if (Tabs(window).SingleOrDefault(item => Property(item, "Path") is null) is { } draftTab
                && Property(draftTab, "Editor") is TextEditor restored)
                restored.Text = string.Empty;
            await CloseAsync(window);
        }
    });

    private static async Task<MainWindow> OpenWorkspaceAsync(params string[] paths)
    {
        var window = new MainWindow(paths);
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }

    private static IEnumerable<object> Tabs(MainWindow window) =>
        ((System.Collections.IDictionary)Field(window, "_tabs")!).Values.Cast<object>();

    private static object? Field(MainWindow window, string name) =>
        typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);

    private static object? Property(object target, string name) =>
        target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)!.GetValue(target);

    private static void SetProperty(object target, string name, object value) =>
        target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)!.SetValue(target, value);

    private static Task CallAsync(MainWindow window, string name, params object?[] args) =>
        (Task)typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;
}

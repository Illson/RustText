using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SearchHistoryReviewTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HistoryFiltersEditorAndLogAndRestoresSearchOptions(bool asLog) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, asLog ? "current.log" : "current.txt");
        await File.WriteAllTextAsync(path, "hosts other");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            var tab = ActiveTab(window);
            var logProperty = tab.GetType().GetProperty("Log")!;
            if (asLog && logProperty.GetValue(tab) is null)
                await (Task)Invoke(window, "ToggleLogModeAsync", tab)!;
            var view = asLog ? Assert.IsType<LogView>(logProperty.GetValue(tab)) : null;
            if (view is not null) view.FocusSearch();
            else Invoke(window, "OpenSearchPanel", false);

            var storage = Field<StorageService>(window, "_storage");
            await storage.RecordSearchAsync(new(null, "global", false, false, false), CancellationToken.None);
            await storage.RecordSearchAsync(new(Path.Combine(profile, "another.txt"), "another", false, false, false), CancellationToken.None);
            var relativePath = Path.Combine(profile, "sub", "..", Path.GetFileName(path));
            await storage.RecordSearchAsync(new(relativePath, "hosts", true, true, true), CancellationToken.None);

            var action = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "История поиска")
                && button.IsEffectivelyVisible);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            var onlyCurrent = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
            var use = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Подставить запрос"));
            Assert.Equal(3, list.Items.Count);
            list.SelectedIndex = 0;
            Assert.True(use.IsEnabled);
            onlyCurrent.IsChecked = true;
            Assert.Null(list.SelectedItem);
            Assert.False(use.IsEnabled);
            var current = Assert.IsType<ListBoxItem>(Assert.Single(list.Items));
            Assert.Equal(path, Assert.IsType<SearchHistoryEntry>(current.Tag).Path);
            list.SelectedItem = current;
            use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            object owner = view is null ? window : view;
            Assert.Equal("hosts", Field<TextBox>(owner, asLog ? "_searchBox" : "_searchInput").Text);
            Assert.True(Field<ToggleButton>(owner, asLog ? "_regexBox" : "_regexOption").IsChecked);
            Assert.True(Field<ToggleButton>(owner, asLog ? "_caseBox" : "_caseOption").IsChecked);
            Assert.True(Field<ToggleButton>(owner, asLog ? "_wholeWordBox" : "_wordOption").IsChecked);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DebouncedQueriesReplaceOnlyTheCurrentInputSeries(bool asLog) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, asLog ? "current.log" : "current.txt");
        await File.WriteAllTextAsync(path, "hosts-extra\nthird\n");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            var tab = ActiveTab(window);
            var logProperty = tab.GetType().GetProperty("Log")!;
            if (asLog && logProperty.GetValue(tab) is null)
                await (Task)Invoke(window, "ToggleLogModeAsync", tab)!;
            var view = asLog ? Assert.IsType<LogView>(logProperty.GetValue(tab)) : null;
            if (view is not null) view.FocusSearch();
            else Invoke(window, "OpenSearchPanel", false);
            object owner = view is null ? window : view;
            var input = Field<TextBox>(owner, asLog ? "_searchBox" : "_searchInput");
            var storage = Field<StorageService>(window, "_storage");

            await SearchAsync("ho");
            await SearchAsync("hosts");
            Assert.Equal("hosts", Assert.Single(await storage.LoadSearchHistoryAsync(CancellationToken.None)).Pattern);
            await window.Clipboard!.SetTextAsync("hosts-extra");
            input.SelectAll();
            input.Paste();
            await HeadlessTests.WaitForAsync(() => input.Text == "hosts-extra");
            await WaitForMatchAsync();
            Assert.Equal(new[] { "hosts-extra", "hosts" },
                (await storage.LoadSearchHistoryAsync(CancellationToken.None)).Select(entry => entry.Pattern));

            input.Text = "";
            await SearchAsync("third");
            Assert.Equal(new[] { "third", "hosts-extra", "hosts" },
                (await storage.LoadSearchHistoryAsync(CancellationToken.None)).Select(entry => entry.Pattern));

            async Task SearchAsync(string query)
            {
                input.Text = query;
                await WaitForMatchAsync();
            }

            Task WaitForMatchAsync() => HeadlessTests.WaitForAsync(() =>
                Field<TextBlock>(owner, asLog ? "_searchStatusText" : "_searchStatus").Text?.Contains("1", StringComparison.Ordinal) == true);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NavigatingBeforeTheDebounceRecordsTheQueryOnce(bool asLog) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, asLog ? "current.log" : "current.txt");
        await File.WriteAllTextAsync(path, "needle\nneedle\n");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            var tab = ActiveTab(window);
            var logProperty = tab.GetType().GetProperty("Log")!;
            if (asLog && logProperty.GetValue(tab) is null)
                await (Task)Invoke(window, "ToggleLogModeAsync", tab)!;
            var view = asLog ? Assert.IsType<LogView>(logProperty.GetValue(tab)) : null;
            if (view is not null) view.FocusSearch();
            else Invoke(window, "OpenSearchPanel", false);

            object owner = view is null ? window : view;
            Field<TextBox>(owner, asLog ? "_searchBox" : "_searchInput").Text = "needle";
            Field<DispatcherTimer>(owner, "_searchDebounce").Stop();
            await (Task)Invoke(window, "NavigateSearchAsync", false)!;
            await (Task)Invoke(window, "NavigateSearchAsync", false)!;
            var history = await Field<StorageService>(window, "_storage").LoadSearchHistoryAsync(CancellationToken.None);
            Assert.Equal("needle", Assert.Single(history, entry => entry.IsFor(path, null)).Pattern);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task RestoredAndDetachedDraftKeepsItsSearchScope() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "remaining.txt");
        await File.WriteAllTextAsync(path, "other file");
        var window = new MainWindow([path]);
        MainWindow? detached = null;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            Invoke(window, "NewTab", "draft needle");
            Invoke(window, "OpenSearchPanel", false);
            Field<TextBox>(window, "_searchInput").Text = "needle";
            await (Task)Invoke(window, "FindAsync")!;
            var storage = Field<StorageService>(window, "_storage");
            Assert.Equal("needle", Assert.Single(await storage.LoadSearchHistoryAsync(CancellationToken.None)).Pattern);
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);

            window = new MainWindow([]);
            window.Show();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            await AssertDraftHistoryAsync(window);
            Invoke(window, "OpenTabWindow", ActiveTab(window), null);
            detached = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await AssertDraftHistoryAsync(detached);
        }
        finally
        {
            if (detached is { IsVisible: true })
            {
                detached.Close();
                await HeadlessTests.WaitForAsync(() => !detached.IsVisible);
            }
            if (window.IsVisible)
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        }

        async Task AssertDraftHistoryAsync(MainWindow owner)
        {
            var tab = ActiveTab(owner);
            Assert.Equal("draft needle", ((TextEditor)tab.GetType().GetProperty("Editor")!.GetValue(tab)!).Text);
            var history = await Field<StorageService>(owner, "_storage").LoadSearchHistoryAsync(CancellationToken.None);
            var id = (Guid)tab.GetType().GetProperty("SearchDraftId")!.GetValue(tab)!;
            Assert.Equal("needle", Assert.Single(history, entry => entry.IsFor(null, id)).Pattern);
        }
    });

    [Fact]
    public async Task CorruptHistoryRecoversAndQueuedWritesWinInInputOrder()
    {
        using var profile = new TempDirectory();
        var storage = StorageService.OpenForTesting(profile.Path);
        var file = Path.Combine(storage.RootDirectory, "search-history.json");
        await File.WriteAllTextAsync(file, "{ truncated");
        Assert.Empty(await storage.LoadSearchHistoryAsync(CancellationToken.None));
        var draft = Guid.NewGuid();
        var series = Guid.NewGuid();
        var first = storage.RecordSearchAsync(new(null, "h", false, false, false, draft, series), CancellationToken.None);
        var other = storage.RecordSearchAsync(new(null, "other draft", false, false, false, Guid.NewGuid(), series), CancellationToken.None);
        var final = storage.RecordSearchAsync(new(null, "hosts", false, false, false, draft, series), CancellationToken.None);
        var saved = await storage.LoadSearchHistoryAsync(CancellationToken.None);
        Assert.Equal(new[] { "hosts", "other draft" }, saved.Select(entry => entry.Pattern));
        Assert.Equal("hosts", Assert.Single(saved, entry => entry.IsFor(null, draft)).Pattern);
        await Task.WhenAll(first, other, final);

        var pending = storage.RecordSearchAsync(new(null, "pending", false, false, false, draft), CancellationToken.None);
        await storage.RemoveSearchHistoryAsync(new HashSet<string>(), new HashSet<Guid> { draft }, CancellationToken.None);
        await pending;
        Assert.Equal("other draft", Assert.Single(await storage.LoadSearchHistoryAsync(CancellationToken.None)).Pattern);
    }

    private static object ActiveTab(MainWindow window) =>
        typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, Private)!.GetValue(target)!;

    private static object? Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, Private)!.Invoke(target, args);
}

using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class HomeHistoryTests
{
    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    [InlineData(TextEncodingKind.Windows1251)]
    public async Task HomeSearchFindsContentAndTreatsExtensionIndependently(TextEncodingKind encoding)
    {
        using var profile = new TempDirectory();
        var path = Path.Combine(profile.Path, "sample.JSON");
        await DocumentFiles.SaveAsync(path, "{\"name\":\"Нужная строка\"}\n", encoding, LineEndingKind.CrLf, null);
        Assert.True(MainWindow.MatchesHistoryExtension(path, ".json"));
        Assert.True(MainWindow.MatchesHistoryExtension(path, "JSON"));
        Assert.False(MainWindow.MatchesHistoryExtension(path, "js"));
        var savedEncoding = encoding == TextEncodingKind.Windows1251 ? encoding : (TextEncodingKind?)null;
        Assert.Equal((true, false), MainWindow.SearchHistoryFile(path, "нужная строка", CancellationToken.None, savedEncoding));
        Assert.Equal((false, false), MainWindow.SearchHistoryFile(path, "sample", CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => MainWindow.SearchHistoryFile(path, "строка", new CancellationToken(true)));
    }

    [Fact]
    public async Task HomeSearchFindsContentOnAnOversizedJsonLine()
    {
        using var profile = new TempDirectory();
        var path = Path.Combine(profile.Path, "minified.json");
        const string prefix = "{\"name\":\"";
        const string marker = "key:Нужная строка";
        // Split both the marker and its first Cyrillic character at a read boundary.
        var padding = new string('x', 2 * 1024 * 1024 - prefix.Length - "key:".Length - 1);
        await File.WriteAllTextAsync(path, prefix + padding + marker + "\"}");

        Assert.Equal((true, false), MainWindow.SearchHistoryFile(path, "KEY:нужная строка", CancellationToken.None));
        Assert.Equal((false, false), MainWindow.SearchHistoryFile(path, "нет совпадений", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ContentSearchShowsEachPathOnceEvenAfterReopening(bool extendedRecent) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var path = Path.Combine(profile, "sample.txt");
        var alias = @"\\?\" + path;
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "other")).FullName, "sample.txt");
        await File.WriteAllTextAsync(path, "match");
        await File.WriteAllTextAsync(other, "match");
        await storage.AddRecentAsync(new RecentFileEntry(extendedRecent ? alias : path, TextEncodingKind.Utf8));
        await storage.SaveSessionAsync(new SessionState([], [new SessionTab(11, extendedRecent ? path : alias, TextEncodingKind.Utf8),
            new SessionTab(12, path.ToUpperInvariant(), TextEncodingKind.Utf8), new SessionTab(13, other, TextEncodingKind.Utf8),
            new SessionTab(14, other, TextEncodingKind.Utf8)]));
        var window = await OpenWorkspaceAsync();
        try
        {
            await SearchAsync();
            Click(HomeButtons(window).Last(button => AutomationProperties.GetName(button) == "sample.txt"));
            await HeadlessTests.WaitForAsync(() => ActiveEditor(window)?.Text == "match");
            await CallAsync(window, "ShowHomeAsync");
            await SearchAsync();

            async Task SearchAsync()
            {
                await HeadlessTests.WaitForAsync(() => HasButton(window, "sample.txt"));
                var input = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), control =>
                    Equals(control.PlaceholderText, "Текст внутри файлов"));
                input.Text = "match";
                Click(Assert.Single(HomeButtons(window), control => Equals(control.Content, "Найти в файлах")));
                Assert.Equal("Найдено файлов: 2", await WaitForContentSearchAsync(window));
                Assert.Equal(2, HomeButtons(window).Count(button => AutomationProperties.GetName(button) == "sample.txt"));
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentFileUpdatesUseBothDriveSpellings(bool extendedFirst)
    {
        using var profile = new TempDirectory();
        var storage = StorageService.OpenForTesting(profile.Path);
        var normal = Path.Combine(profile.Path, "sample.txt");
        var extended = @"\\?\" + normal;
        var (first, second) = extendedFirst ? (extended, normal) : (normal, extended);
        await storage.AddRecentAsync(new RecentFileEntry(first, TextEncodingKind.Utf8));
        await storage.AddRecentAsync(new RecentFileEntry(second, TextEncodingKind.Utf8));
        Assert.Equal(second, Assert.Single(await storage.GetRecentFilesAsync()).Path);
        Assert.Empty(await storage.RemoveRecentAsync(first));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false, true)]
    public Task RestoringTheLastClosedFileKeepsItsDiskContentSearchable(bool withDraft, bool blockRecent,
        bool detach = false, bool move = false) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var path = Path.Combine(profile, "only-closed.txt");
        const string diskText = "needle on disk";
        const string draftText = "unsaved editor text";
        var editorText = withDraft ? draftText : diskText;
        await File.WriteAllTextAsync(path, diskText);
        var saved = new SessionTab(42, path, TextEncodingKind.Utf8, Stamp: await DocumentFiles.GetStampAsync(path));
        if (withDraft) saved = await storage.SaveClosedDraftAsync(saved, draftText);
        await storage.SaveSessionAsync(new SessionState([], [saved]));
        var target = move ? await new WorkspaceCatalogStore(profile).CreateAsync("Target") : null;
        var window = await OpenWorkspaceAsync();
        try
        {
            Assert.Empty(await storage.GetRecentFilesAsync());
            await FindDiskTextAsync(window);
            var closed = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            var recent = Path.Combine(storage.RootDirectory, "recent-files.json");
            if (blockRecent) await File.WriteAllTextAsync(recent, "[]");
            using (blockRecent ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
                await CallAsync(window, "RestoreClosedAsync", Assert.Single(closed));
            Assert.Empty(closed);
            var editor = Assert.IsAssignableFrom<TextEditor>(ActiveEditor(window));
            Assert.Equal(editorText, editor.Text);
            if (detach)
            {
                var previous = window;
                Invoke(previous, "OpenTabWindow", ActiveTab(previous), null);
                window = Assert.IsType<MainWindow>(previous.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => !previous.IsVisible);
                editor = Assert.IsAssignableFrom<TextEditor>(ActiveEditor(window));
            }
            if (target is not null)
            {
                await CallAsync(window, "MoveTabToWorkspaceAsync", ActiveTab(window), target.Id);
                await FindDiskTextAsync(window);
                await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
                await HeadlessTests.WaitForAsync(() => ActiveEditor(window) is TextEditor);
                editor = Assert.IsAssignableFrom<TextEditor>(ActiveEditor(window));
            }
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window);
            Assert.Equal(path, Assert.Single(await storage.GetRecentFilesAsync()).Path);
            Click(FindButton(window, "only-closed.txt"));
            await HeadlessTests.WaitForAsync(() => !(bool)Field(window, "_home")!);
            Assert.Same(editor, ActiveEditor(window));
            Assert.Equal(editorText, editor.Text);
            Assert.Equal(diskText, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public Task ClosedSearchResultKeepsMovedDraftAndDiskHistory(bool blockRecent, bool cancelFirst = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "only-closed.txt");
        var bytes = "на диске"u8.ToArray();
        await File.WriteAllBytesAsync(path, bytes);
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var storage = StorageService.OpenDefault();
        var window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            // The draft uses a different decoder from the closed file found by Home.
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            ActiveEditor(window)!.Document.Text = "private text";
            await CallAsync(window, "MoveTabToWorkspaceAsync", ActiveTab(window), target.Id);
            await CallAsync(window, "ForgetRecentFileAsync", path);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            var anchor = ActiveTab(window);
            var tabs = Assert.IsAssignableFrom<System.Collections.IDictionary>(Field(window, "_tabs"));
            var moved = tabs.Values.Cast<object>().Single(tab => Equals(Property(tab, "Path"), path));
            Assert.NotNull(Assert.IsType<SessionTab>(Property(moved, "Deferred")).DraftRef);
            Assert.Empty(await storage.GetRecentFilesAsync());
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window, query: "на диске");
            if (cancelFirst)
            {
                Click(FindButton(window, "only-closed.txt"));
                Assert.IsAssignableFrom<CancellationTokenSource>(Property(moved, "LoadCancellation")).Cancel();
                await HeadlessTests.WaitForAsync(() => !(bool)Property(moved, "Loading")!
                    && (int)Field(window, "_closedTabRestoreOperations")! == 0);
                Assert.NotNull(Property(moved, "Deferred"));
                Assert.Single(Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs")));
                await CallAsync(window, "ShowHomeAsync");
                Assert.Empty(await storage.GetRecentFilesAsync());
                await FindDiskTextAsync(window, query: "на диске");
            }
            var recent = Path.Combine(storage.RootDirectory, "recent-files.json");
            using (blockRecent ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                Click(FindButton(window, "only-closed.txt"));
                if (blockRecent)
                {
                    Assert.True((bool)Property(moved, "Loading")!);
                    Invoke(window, "Select", anchor);
                }
                await HeadlessTests.WaitForAsync(() => Property(moved, "Deferred") is null
                    && (int)Field(window, "_closedTabRestoreOperations")! == 0);
                Assert.Same(blockRecent ? anchor : moved, ActiveTab(window));
                Assert.Equal("private text", Assert.IsAssignableFrom<TextEditor>(Property(moved, "Editor")).Text);
                Assert.Equal(TextEncodingKind.Windows1251, Property(moved, "ReadEncoding"));
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window, query: "на диске");
                if (blockRecent) Assert.Empty(await storage.GetRecentFilesAsync());
            }
            await CallAsync(window, "ShowHomeAsync");
            var entry = Assert.Single(await storage.GetRecentFilesAsync());
            Assert.Equal(path, entry.Path);
            Assert.Equal(TextEncodingKind.Utf8, entry.Encoding);
            await CallAsync(window, "SaveSessionAsync");
            var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var state = Assert.IsType<SessionState>(await destination.LoadSessionAsync());
            Assert.Empty(state.ClosedTabs ?? []);
            Assert.Equal("private text", await destination.LoadDraftAsync(state.Tabs.Single(tab => tab.Path == path)));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public Task SavingRestoredDraftUpdatesHistoryDecoderEvenWhenRecentIsLocked(bool blockRestore, bool blockSave,
        bool closeBeforeRetry = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var recent = Path.Combine(storage.RootDirectory, "recent-files.json");
        var path = Path.Combine(profile, "only-closed.txt");
        var original = "на диске"u8.ToArray();
        await File.WriteAllBytesAsync(path, original);
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var tab = ActiveTab(window);
            var editor = ActiveEditor(window)!;
            editor.Document.Text = "новая правка";
            await CallAsync(window, "ForgetRecentFileAsync", path);
            using (blockRestore ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                Assert.Same(tab, ActiveTab(window));
                Assert.Empty(Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs")));
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window, query: "на диске");
                Assert.Equal(original, await File.ReadAllBytesAsync(path));
                Assert.Equal(blockRestore ? 0 : 1, (await storage.GetRecentFilesAsync()).Count);
            }
            Invoke(window, "Select", tab);
            using (blockSave ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                await CallAsync(window, "SaveAsync", false);
                Assert.Equal(DocumentFiles.Encode("новая правка", TextEncodingKind.Windows1251, LineEndingKind.CrLf),
                    await File.ReadAllBytesAsync(path));
                if (closeBeforeRetry) await CallAsync(window, "CloseTabAsync", tab);
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window, query: "новая правка");
                if (closeBeforeRetry)
                {
                    var fileMenu = OpenTopMenu(window, "_Файл");
                    var list = Assert.IsType<MenuItem>(Field(window, "_recentMenu"));
                    await OpenSubmenuAsync(list);
                    var item = Assert.Single(list.Items.OfType<MenuItem>(), item => item.Header is string title
                        && title.StartsWith("only-closed.txt", StringComparison.Ordinal));
                    await HoverPreviewAsync(item, "новая правка");
                    fileMenu.IsSubMenuOpen = false;
                }
            }
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window, query: "новая правка");
            var entry = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(path, entry.Path);
            Assert.Equal(TextEncodingKind.Windows1251, entry.Encoding);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PeerHomeCanRetryOrForgetSavedFileAfterTabCloses(bool forget) => HeadlessTests.RunAsync(async profile =>
    {
        var (storage, path, _, recent) = await SeedClosedDraftAsync(profile);
        var window = await OpenWorkspaceAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "detach");
            await CallAsync(window, "OpenTabWindow", ActiveTab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(peer, "ShowHomeAsync");
            using (File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                Assert.Equal("editor-v2", ActiveEditor(window)?.Text);
                await CallAsync(window, "SaveAsync", false);
                await CallAsync(window, "CloseTabAsync", ActiveTab(window));
                await FindDiskTextAsync(peer, query: "editor-v2");
                Assert.Empty(await storage.GetRecentFilesAsync());
            }
            if (forget) await CallAsync(peer, "ForgetRecentFileAsync", path);
            await CallAsync(peer, "ShowHomeAsync");
            await CallAsync(window, "ShowHomeAsync");
            var entries = await StorageService.OpenDefault().GetRecentFilesAsync();
            if (forget) Assert.Empty(entries);
            else Assert.Equal(path, Assert.Single(entries).Path);
            Assert.Equal("editor-v2", await File.ReadAllTextAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FirstHomeAfterFailedRecentWriteFindsReopenedDraft(bool restart) => HeadlessTests.RunAsync(async profile =>
    {
        var (storage, path, original, recent) = await SeedClosedDraftAsync(profile);
        var window = await OpenWorkspaceAsync();
        MainWindow? detached = null;
        try
        {
            if (!restart) Invoke(window, "NewTab", "stay");
            var closed = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            using (File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                await CallAsync(window, "RestoreClosedAsync", Assert.Single(closed));
            Assert.Empty(closed);
            Assert.Empty(await storage.GetRecentFilesAsync());
            Assert.Equal("editor-v2", ActiveEditor(window)?.Text);

            if (restart)
            {
                await CloseAsync(window);
                window = await OpenWorkspaceAsync();
                await HeadlessTests.WaitForAsync(() => ActiveEditor(window)?.Text == "editor-v2");
            }
            else
            {
                await CallAsync(window, "OpenTabWindow", ActiveTab(window), null);
                detached = Assert.IsType<MainWindow>(window.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_restoreFinished")!);
                Assert.True(window.IsVisible);
            }

            var editor = Assert.IsAssignableFrom<TextEditor>(ActiveEditor(detached ?? window));
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window);
            Assert.Equal(path, Assert.Single(await storage.GetRecentFilesAsync()).Path);
            Assert.Equal("editor-v2", editor.Text);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExistingHomeKeepsSearchResultWhenPeerRestoresDraft(bool blockWrite) => HeadlessTests.RunAsync(async profile =>
    {
        var (storage, path, original, recent) = await SeedClosedDraftAsync(profile);
        var window = await OpenWorkspaceAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "detach");
            await CallAsync(window, "OpenTabWindow", ActiveTab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "ShowHomeAsync");
            await CallAsync(peer, "ShowHomeAsync");
            await FindDiskTextAsync(window);
            await FindDiskTextAsync(peer);
            var search = Assert.Single(HomeButtons(window), b => Equals(b.Content, "Найти в файлах"));
            using (blockWrite ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                Click(FindButton(peer, "only-closed.txt"));
                await HeadlessTests.WaitForAsync(() => ActiveEditor(peer)?.Text == "editor-v2"
                    && (int)Field(peer, "_closedTabRestoreOperations")! == 0);
            }
            Assert.Equal(blockWrite ? 0 : 1, (await storage.GetRecentFilesAsync()).Count);
            window.UpdateLayout();
            var retained = HasButton(window, "only-closed.txt");
            await FindDiskTextAsync(window);
            Assert.True(retained);
            Assert.Same(search, Assert.Single(HomeButtons(window), b => Equals(b.Content, "Найти в файлах")));
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window);
            Assert.Equal(path, Assert.Single(await storage.GetRecentFilesAsync()).Path);
            Assert.Equal("editor-v2", ActiveEditor(peer)?.Text);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PendingRecentIsSearchableWhileLockedButDoesNotOverrideRemoval(bool forget) => HeadlessTests.RunAsync(async profile =>
    {
        var (storage, path, original, recent) = await SeedClosedDraftAsync(profile);
        var window = await OpenWorkspaceAsync();
        try
        {
            using (File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                Assert.Equal("editor-v2", ActiveEditor(window)?.Text);
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window);
                Assert.Empty(await storage.GetRecentFilesAsync());
                if (!forget)
                {
                    await CloseAsync(window);
                    Assert.Empty(await storage.GetRecentFilesAsync());
                }
            }
            if (forget)
            {
                Click(FindButton(window, "Удалить из недавних: only-closed.txt"));
                await HeadlessTests.WaitForAsync(() => !HasButton(window, "only-closed.txt"));
                await CloseAsync(window);
            }
            var state = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            Assert.Empty(state.ClosedTabs ?? []);
            Assert.Equal("editor-v2", await storage.LoadDraftAsync(Assert.Single(state.Tabs)));
            if (forget)
            {
                window = await OpenWorkspaceAsync();
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window, expected: 0);
                Assert.Empty(await storage.GetRecentFilesAsync());
            }
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    private static async Task<(StorageService Storage, string Path, byte[] Original, string Recent)> SeedClosedDraftAsync(string profile)
    {
        var storage = StorageService.OpenForTesting(profile);
        var path = Path.Combine(profile, "only-closed.txt");
        var original = "needle on disk\r\n"u8.ToArray();
        await File.WriteAllBytesAsync(path, original);
        var saved = new SessionTab(42, path, TextEncodingKind.Utf8, Stamp: await DocumentFiles.GetStampAsync(path));
        await storage.SaveSessionAsync(new([], [await storage.SaveClosedDraftAsync(saved, "editor-v2")]));
        var recent = Path.Combine(storage.RootDirectory, "recent-files.json");
        await File.WriteAllTextAsync(recent, "[]");
        return (storage, path, original, recent);
    }

    private static async Task FindDiskTextAsync(MainWindow window, int expected = 1, string query = "needle")
    {
        var input = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), control =>
            Equals(control.PlaceholderText, "Текст внутри файлов"));
        input.Text = query;
        Click(Assert.Single(HomeButtons(window), control => Equals(control.Content, "Найти в файлах")));
        Assert.Equal($"Найдено файлов: {expected}", await WaitForContentSearchAsync(window));
        Assert.Equal(expected, HomeButtons(window).Count(button => AutomationProperties.GetName(button) == "only-closed.txt"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public Task ClosingPausedPeerDoesNotReplaceNewerDiskHistory(bool blockSave, bool closeAfterSave, bool sameDecoder = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var recent = Path.Combine(storage.RootDirectory, "recent-files.json");
        var path = Path.Combine(profile, "only-closed.txt");
        var oldEncoding = sameDecoder ? TextEncodingKind.Windows1251 : TextEncodingKind.Utf8;
        await File.WriteAllBytesAsync(path, DocumentFiles.Encode("на диске", oldEncoding, LineEndingKind.CrLf));
        var window = await OpenWorkspaceAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", ActiveTab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            ActiveEditor(window)!.Document.Text = "новая правка";
            await CallAsync(peer, "OpenPathAsync", path, true, oldEncoding);
            var old = ActiveTab(peer);
            var log = Assert.IsType<LogView>(Property(old, "Log"));
            await log.InitialPageLoad;
            Invoke(peer, "SetTabAutoRefresh", old, false);
            using (blockSave ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                if (!closeAfterSave) await CallAsync(peer, "CloseTabAsync", old);
                await CallAsync(window, "SaveAsync", false);
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window, query: "новая правка");
                if (closeAfterSave)
                {
                    Assert.Contains("на диске", log.VisibleLogText.Text);
                    await CallAsync(peer, "CloseTabAsync", old);
                    await FindDiskTextAsync(window, query: "новая правка");
                }
            }
            await CallAsync(peer, "ShowHomeAsync");
            await FindDiskTextAsync(peer, query: "новая правка");
            var entry = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(TextEncodingKind.Windows1251, entry.Encoding);
            Assert.Null(entry.Log);
            Assert.Equal(DocumentFiles.Encode("новая правка", TextEncodingKind.Windows1251, LineEndingKind.CrLf),
                await File.ReadAllBytesAsync(path));
            await CallAsync(peer, "RestoreLastClosedAsync");
            var reopened = Assert.IsType<LogView>(Property(ActiveTab(peer), "Log"));
            await reopened.InitialPageLoad;
            Assert.Equal("новая правка", reopened.VisibleLogText.Text);
            await CallAsync(peer, "CloseTabAsync", ActiveTab(peer));
            await FindDiskTextAsync(window, query: "новая правка");
            var closed = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(TextEncodingKind.Windows1251, closed.Log?.Encoding);
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    public Task MovedLogReadsNewEncodingWithoutWaitingForCheckpoint(bool pageWriter, bool checkpoint, bool loadLater = false, bool save = true)
        => CheckMovedLogAsync(pageWriter, checkpoint, loadLater, save);

    [Theory]
    [InlineData(false, true, "")]
    [InlineData(true, true, "")]
    [InlineData(false, false, "append")]
    [InlineData(true, false, "append")]
    [InlineData(false, true, "append")]
    [InlineData(true, true, "append")]
    [InlineData(false, false, "rotate")]
    [InlineData(true, false, "rotate")]
    [InlineData(false, false, "rewrite")]
    [InlineData(true, false, "rewrite")]
    [InlineData(false, false, "rewrite-close")]
    [InlineData(true, false, "rewrite-close")]
    [InlineData(false, false, "append-close")]
    [InlineData(true, false, "append-close")]
    [InlineData(false, true, "locked")]
    [InlineData(true, true, "locked")]
    public Task DeferredLogUsesSavedEncodingOnlyForTheSavedFile(bool pageWriter, bool closeFirst, string change)
        => CheckMovedLogAsync(pageWriter, checkpoint: false, loadLater: true, save: true, closeFirst, change);

    [Theory]
    [InlineData(false, false, false, "rotate")]
    [InlineData(true, false, false, "rewrite")]
    [InlineData(false, true, false, "rewrite-close")]
    [InlineData(true, true, false, "rotate")]
    [InlineData(false, false, true, "rewrite")]
    [InlineData(true, false, true, "rotate")]
    [InlineData(false, true, true, "rotate")]
    [InlineData(true, true, true, "rewrite-close")]
    [InlineData(true, true, true, "append-close")]
    [InlineData(false, false, true, "append")]
    [InlineData(true, false, false, "append")]
    [InlineData(false, true, true, "locked")]
    public Task MountedLogChecksTheSavedRevisionAtFirstUse(bool pageWriter, bool checkpoint, bool closeFirst, string change)
        => CheckMovedLogAsync(pageWriter, checkpoint, loadLater: false, save: true, closeFirst, change);

    [Theory]
    [InlineData(false, false, "rotate", false)]
    [InlineData(true, true, "rewrite", false)]
    [InlineData(false, true, "rewrite", true)]
    [InlineData(true, false, "rotate", true)]
    [InlineData(false, true, "append", true)]
    [InlineData(true, false, "rewrite", true, true)]
    [InlineData(false, true, "rotate", true, true)]
    [InlineData(false, false, "rewrite-utf8", false)]
    [InlineData(true, true, "rewrite-utf8", true)]
    [InlineData(true, true, "append", false)]
    public Task VerifiedLogOutlivesOldWriterAndPendingHistory(bool pageWriter, bool closeFirst, string change,
        bool blockHistory, bool unlockAfterClose = false)
        => CheckMovedLogAsync(pageWriter, checkpoint: true, loadLater: false, save: true, closeFirst, change,
            closeWriterLast: true, blockHistory, unlockAfterClose);

    private static Task CheckMovedLogAsync(bool pageWriter, bool checkpoint, bool loadLater, bool save,
        bool closeFirst = false, string change = "", bool closeWriterLast = false, bool blockHistory = false,
        bool unlockAfterClose = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "only-closed.txt");
        await File.WriteAllTextAsync(path, "source");
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var window = await OpenWorkspaceAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            if (loadLater && closeFirst)
            {
                Invoke(window, "NewTab", "receiver");
                await CallAsync(window, "MoveTabToWorkspaceAsync", ActiveTab(window), target.Id);
            }
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", ActiveTab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            if (!loadLater)
            {
                await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
                Invoke(window, "NewTab", "receiver");
            }
            await CallAsync(peer, "OpenPathAsync", path, true, TextEncodingKind.Utf8);
            await Assert.IsType<LogView>(Property(ActiveTab(peer), "Log")).InitialPageLoad;
            await CallAsync(peer, "MoveTabToWorkspaceAsync", ActiveTab(peer), target.Id);
            object MovedTab() => Assert.IsAssignableFrom<System.Collections.IDictionary>(Field(window, "_tabs"))
                .Values.Cast<object>().Single(tab => Equals(Property(tab, "Path"), path));
            if (!loadLater)
            {
                Assert.NotSame(MovedTab(), ActiveTab(window));
                Assert.Equal(TextEncodingKind.Utf8, Assert.IsType<SessionTab>(Property(MovedTab(), "Deferred")).Log?.Encoding);
            }
            else
            {
                var store = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
                var previous = Assert.Single((await store.LoadSessionAsync())!.Tabs, item => item.Path == path);
                Assert.Equal(TextEncodingKind.Utf8, previous.Log?.Encoding);
                Assert.NotNull(previous.Log!.Identity);
            }

            var writerEncoding = change == "rewrite-utf8" ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251;
            await CallAsync(peer, "OpenSinglePathAsync", path, false, writerEncoding, pageWriter);
            var writer = ActiveTab(peer);
            var log = Property(writer, "Log") as LogView;
            if (pageWriter) await Assert.IsType<LogView>(log).InitialPageLoad;
            var editor = pageWriter ? log!.VisiblePageEditor! : ActiveEditor(peer)!;
            Assert.Equal("source", editor.Text);
            var expected = save ? "сохранено" : "source";
            using var historyLock = blockHistory ? File.Open(Path.Combine(StorageService.OpenDefault().RootDirectory,
                "recent-files.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
            if (save)
            {
                editor.Document.Text = expected;
                await CallAsync(peer, "SaveAsync", false);
            }
            if (checkpoint) await CallAsync(window, "SaveSessionAsync");
            if (change != "") Invoke(peer, "SetTabAutoRefresh", ActiveTab(peer), false);
            if (change == "locked") await CallAsync(peer, "CloseTabAsync", writer);
            await CallAsync(peer, "ShowHomeAsync");
            await FindDiskTextAsync(peer, query: expected);
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(writerEncoding, recent.Encoding);
            var pending = Assert.IsAssignableFrom<System.Collections.IDictionary>(Property(Field(window, "_workspace")!, "PendingSaves"));
            Assert.Equal(blockHistory, pending.Contains(path));
            var expectedEncoding = save ? writerEncoding : TextEncodingKind.Utf8;
            var appended = change is "append" or "append-close";
            if (change is not ("" or "locked"))
            {
                await HeadlessTests.WaitForAsync(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > recent.LastWorkedMs + 10);
                if (appended)
                {
                    await File.AppendAllTextAsync(path, "\r\nnext");
                    expected += "\r\nnext";
                }
                else
                {
                    if (change == "rotate") File.Move(path, path + ".old");
                    expected = "новый журнал";
                    expectedEncoding = TextEncodingKind.Utf8;
                    await File.WriteAllTextAsync(path, expected);
                }
                Assert.True(new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds() > recent.LastWorkedMs);
                if (change.EndsWith("-close", StringComparison.Ordinal))
                {
                    await CallAsync(peer, "CloseTabAsync", writer);
                    await CallAsync(peer, "ShowHomeAsync");
                    var refreshed = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
                    Assert.True(refreshed.LastWorkedMs >= new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds());
                }
            }
            if (!unlockAfterClose) historyLock?.Dispose();
            if (loadLater) await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            var moved = MovedTab();
            async Task CheckFirstCloseAsync()
            {
                await FindDiskTextAsync(peer, query: appended ? "сохранено" : expected);
                if (!unlockAfterClose) return;
                Assert.True(pending.Contains(path));
                historyLock!.Dispose();
                await CallAsync(peer, "ShowHomeAsync");
                await FindDiskTextAsync(peer, query: expected);
            }
            if (closeFirst)
            {
                Assert.NotSame(moved, ActiveTab(window));
                Assert.NotNull(Property(moved, "Deferred"));
                using (change == "locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                    await CallAsync(window, "CloseTabAsync", moved);
                Assert.Null(Property(moved, "Log"));
                await CheckFirstCloseAsync();
                await CallAsync(window, "SaveSessionAsync");
                var store = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
                var closed = Assert.Single((await store.LoadSessionAsync())!.ClosedTabs!, item => item.Path == path);
                Assert.Equal(change == "locked" ? TextEncodingKind.Utf8 : expectedEncoding, closed.Log?.Encoding);
                var after = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
                Assert.Equal(expectedEncoding, after.Encoding);
                if (!pageWriter && (change == "locked" || blockHistory && appended)) Assert.Null(after.Log);
                else Assert.Equal(expectedEncoding, after.Log?.Encoding);
                if (closeWriterLast && !appended) Assert.Equal(new FileInfo(path).Length, after.Log?.Size);
                await CallAsync(window, "RestoreLastClosedAsync");
                moved = ActiveTab(window);
            }
            else Invoke(window, "Select", moved);
            await HeadlessTests.WaitForAsync(() => Property(moved, "Deferred") is null);
            var current = Assert.IsType<LogView>(Property(moved, "Log"));
            await current.InitialPageLoad;
            Assert.Equal(expected.ReplaceLineEndings(), current.VisibleLogText.Text?.ReplaceLineEndings());
            if (closeWriterLast && !appended)
            {
                if (!closeFirst && unlockAfterClose)
                {
                    var menu = OpenTopMenu(window, "_Файл");
                    var list = Assert.IsType<MenuItem>(Field(window, "_recentMenu"));
                    await OpenSubmenuAsync(list);
                    await HoverPreviewAsync(Assert.IsType<MenuItem>(list.Items[0]), expected);
                    menu.IsSubMenuOpen = false;
                }
                current.FocusSearch();
                Assert.True(current.CaptureState().SearchVisible);
            }
            await CallAsync(window, "CloseTabAsync", moved);
            if (!closeFirst) await CheckFirstCloseAsync();
            else await FindDiskTextAsync(peer, query: appended ? "сохранено" : expected);
            var entry = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(expectedEncoding, entry.Log?.Encoding);
            if (closeWriterLast)
            {
                Assert.False(pending.Contains(path));
                Assert.Equal(new FileInfo(path).Length, entry.Log?.Size);
                Assert.NotNull(entry.Log?.Identity);
                Assert.NotNull(entry.Log?.Fingerprint);
                await CallAsync(window, "ShowHomeAsync");
                await CallAsync(peer, "CloseTabAsync", writer);
                await CallAsync(peer, "ShowHomeAsync");
                await FindDiskTextAsync(window, query: appended ? "сохранено" : expected);
                await FindDiskTextAsync(peer, query: appended ? "сохранено" : expected);
                var final = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
                Assert.Equal(expectedEncoding, final.Encoding);
                if (!appended)
                {
                    Assert.True(final.Log?.SearchVisible);
                    Assert.Equal(entry.Log.Identity.Id, final.Log?.Identity?.Id);
                    Assert.Equal(entry.Log.Fingerprint.Digest, final.Log?.Fingerprint?.Digest);
                    await CallAsync(peer, "RestoreLastClosedAsync");
                    if (pageWriter)
                    {
                        var reopened = Assert.IsType<LogView>(Property(ActiveTab(peer), "Log"));
                        await reopened.InitialPageLoad;
                        Assert.Equal(expected, reopened.VisiblePageEditor?.Text);
                    }
                    else Assert.Equal(expected, ActiveEditor(peer)?.Text);
                }
            }
            Assert.Equal(DocumentFiles.Encode(expected, expectedEncoding, LineEndingKind.CrLf),
                await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, true, "rotate", false)]
    [InlineData(true, false, "rotate", true)]
    [InlineData(false, false, "rewrite", true)]
    [InlineData(true, true, "rewrite", false)]
    [InlineData(true, true, "append", false)]
    [InlineData(false, false, "append", false)]
    [InlineData(false, true, "unchanged", false)]
    [InlineData(true, false, "unchanged", false)]
    [InlineData(false, true, "rewrite", false, false)]
    [InlineData(true, false, "rotate", false, false)]
    [InlineData(true, true, "rewrite", true, false)]
    [InlineData(false, false, "rotate", true, false)]
    [InlineData(false, false, "rewrite", false, true, true)]
    [InlineData(true, true, "rotate", true, true, true)]
    [InlineData(true, false, "rewrite", false, false, true)]
    [InlineData(false, true, "rotate", true, false, true)]
    [InlineData(false, true, "rotate", false, false, false, true)]
    [InlineData(true, false, "rewrite", true, false, false, true)]
    [InlineData(false, false, "append", false, false, false, true)]
    [InlineData(false, false, "rewrite", true, false, false, false, true)]
    [InlineData(true, true, "rotate", false, false, false, false, true)]
    [InlineData(true, false, "rewrite", false, true, false, false, true)]
    [InlineData(false, true, "append", false, false, false, false, true)]
    [InlineData(false, false, "rotate", true, false, true, false, true)]
    public Task ClosedLogFollowsVerifiedReplacementAcrossPeerSave(bool pageWriter, bool closeBeforeSave,
        string change, bool auto, bool verifyInPeer = true, bool blockHistory = false, bool reuse = false,
        bool readBeforeChange = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "only-closed.txt");
        await File.WriteAllTextAsync(path, "source");
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var window = await OpenWorkspaceAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", ActiveTab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Invoke(window, "NewTab", "receiver");
            await CallAsync(peer, "OpenPathAsync", path, true, auto ? null : TextEncodingKind.Utf8);
            await Assert.IsType<LogView>(Property(ActiveTab(peer), "Log")).InitialPageLoad;
            await CallAsync(peer, "MoveTabToWorkspaceAsync", ActiveTab(peer), target.Id);
            var old = Assert.IsAssignableFrom<System.Collections.IDictionary>(Field(window, "_tabs"))
                .Values.Cast<object>().Single(tab => Equals(Property(tab, "Path"), path));
            Assert.NotSame(old, ActiveTab(window));
            Assert.NotNull(Property(old, "Deferred"));
            if (closeBeforeSave) await CallAsync(window, "CloseTabAsync", old);

            const TextEncodingKind encoding = TextEncodingKind.Windows1251;
            await CallAsync(peer, "OpenSinglePathAsync", path, false, encoding, pageWriter);
            var writer = ActiveTab(peer);
            var log = Property(writer, "Log") as LogView;
            if (pageWriter) await Assert.IsType<LogView>(log).InitialPageLoad;
            var editor = pageWriter ? log!.VisiblePageEditor! : ActiveEditor(peer)!;
            editor.Document.Text = "сохранено";
            using var historyLock = blockHistory ? File.Open(Path.Combine(StorageService.OpenDefault().RootDirectory,
                "recent-files.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
            await CallAsync(peer, "SaveAsync", false);
            Invoke(peer, "SetTabAutoRefresh", writer, false);
            if (!closeBeforeSave) await CallAsync(window, "CloseTabAsync", old);
            await CallAsync(window, "SaveSessionAsync");
            var storage = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var closed = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.Path == path);
            Assert.Equal(encoding, closed.Log?.Encoding);
            Assert.NotNull(closed.Log!.Identity);
            Assert.NotNull(closed.Log.Fingerprint);
            Assert.Equal(new FileInfo(path).Length, closed.Log.Size);
            Assert.Equal(auto ? null : TextEncodingKind.Utf8, Assert.IsType<LogReadPreference>(closed.OriginalLogRead).Encoding);
            var pending = Assert.IsAssignableFrom<System.Collections.IDictionary>(Property(Field(window, "_workspace")!, "PendingSaves"));
            Assert.Equal(blockHistory, pending.Contains(path));

            if (readBeforeChange)
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                var first = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
                await first.InitialPageLoad;
                Assert.Equal("сохранено", first.VisibleLogText.Text);
                await CallAsync(window, "SaveSessionAsync");
                var live = Assert.Single((await storage.LoadSessionAsync())!.Tabs, tab => tab.Path == path);
                Assert.Equal(closed.OriginalLogRead, live.OriginalLogRead);
                await CallAsync(window, "CloseTabAsync", ActiveTab(window));
                await CallAsync(window, "SaveSessionAsync");
                var again = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.Path == path);
                Assert.Equal(closed.OriginalLogRead, again.OriginalLogRead);
            }

            object? existing = null;
            if (reuse)
            {
                await CallAsync(window, "OpenPathAsync", path, true, encoding);
                existing = ActiveTab(window);
                var previous = Assert.IsType<LogView>(Property(existing, "Log"));
                await previous.InitialPageLoad;
                Assert.Equal("сохранено", previous.VisibleLogText.Text);
                Invoke(window, "SetTabAutoRefresh", existing, false);
            }
            var appended = change == "append";
            var unchanged = change == "unchanged";
            if (change == "rotate") File.Move(path, path + ".old");
            if (appended) await File.AppendAllTextAsync(path, "\r\nnext");
            else if (!unchanged) await File.WriteAllTextAsync(path, "новый журнал");
            var bytes = await File.ReadAllBytesAsync(path);
            var expected = appended ? "сохранено\r\nnext" : unchanged ? "сохранено" : "новый журнал";
            var query = appended ? "сохранено" : expected;
            TextEncodingKind? decoder = auto ? null : appended ? encoding : TextEncodingKind.Utf8;
            if (verifyInPeer)
            {
                await CallAsync(peer, "OpenPathAsync", path, true, decoder);
                var fresh = Assert.IsType<LogView>(Property(ActiveTab(peer), "Log"));
                await fresh.InitialPageLoad;
                if (unchanged) Assert.NotEqual(expected, fresh.VisibleLogText.Text);
                else Assert.Equal(expected.ReplaceLineEndings(), fresh.VisibleLogText.Text?.ReplaceLineEndings());
                await CallAsync(peer, "CloseTabAsync", ActiveTab(peer));
            }
            await CallAsync(peer, "ShowHomeAsync");
            if (verifyInPeer && !unchanged) await FindDiskTextAsync(peer, query: query);

            await CallAsync(window, "RestoreLastClosedAsync");
            if (reuse) Assert.Same(existing, ActiveTab(window));
            var restored = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            await restored.InitialPageLoad;
            Assert.Equal(expected.ReplaceLineEndings(), restored.VisibleLogText.Text?.ReplaceLineEndings());
            if (!unchanged) await FindDiskTextAsync(peer, query: query);
            if (blockHistory)
            {
                Assert.True(pending.Contains(path));
                historyLock!.Dispose();
                await CallAsync(peer, "ShowHomeAsync");
                Assert.False(pending.Contains(path));
                Assert.Equal(decoder, Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync()).Encoding);
            }
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await FindDiskTextAsync(peer, query: query);
            if (!appended && !unchanged) await CallAsync(peer, "CloseTabAsync", writer);
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window, query: query);
            var entry = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(unchanged ? encoding : decoder, entry.Encoding);
            Assert.Equal(bytes.Length, entry.Log?.Size);
            using var file = DocumentFiles.OpenForRead(path);
            Assert.Equal(LogDataReader.ComputeBookmarkDigest(file, bytes.Length).Select(b => (int)b), entry.Log?.Fingerprint?.Digest);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, null, TextEncodingKind.Windows1251)]
    [InlineData(true, null, TextEncodingKind.Windows1251)]
    [InlineData(false, TextEncodingKind.Utf8, TextEncodingKind.Windows1251)]
    [InlineData(true, TextEncodingKind.Utf8, TextEncodingKind.Windows1251)]
    [InlineData(true, TextEncodingKind.Windows1251, TextEncodingKind.Windows1251)]
    public Task ReopeningClosedPageKeepsDiskSearchAndPendingEdit(bool paged, TextEncodingKind? original, TextEncodingKind current)
        => CheckRestoredPageAsync(paged, original, current, save: false, blockSave: false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task SavingRestoredPageUpdatesDiskSearchAndBookmark(bool paged, bool blockSave)
        => CheckRestoredPageAsync(paged, TextEncodingKind.Utf8, TextEncodingKind.Windows1251, save: true, blockSave);

    private static Task CheckRestoredPageAsync(bool paged, TextEncodingKind? original, TextEncodingKind current,
        bool save, bool blockSave)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "only-closed.txt");
        var bytes = DocumentFiles.Encode("abc\nна диске\n", original ?? TextEncodingKind.Utf8, LineEndingKind.CrLf);
        await File.WriteAllBytesAsync(path, bytes);
        var window = await OpenWorkspaceAsync();
        LogView? log = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "OpenSinglePathAsync", path, !paged, original, paged);
            await Assert.IsType<LogView>(Property(ActiveTab(window), "Log")).InitialPageLoad;
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "OpenSinglePathAsync", path, !paged, current, paged);
            log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            await log.InitialPageLoad;
            if (!paged) Click(log.GetVisualDescendants().OfType<Button>().Single(button =>
                Equals(ToolTip.GetTip(button), "Открыть текущую страницу для правок")));
            await HeadlessTests.WaitForAsync(() => log.VisiblePageEditor is { } editor && TopLevel.GetTopLevel(editor) == window);
            var page = log.VisiblePageEditor!;
            page.TextArea.Focus();
            page.Select(0, 0);
            window.KeyTextInput("KEEP");
            Assert.True(log.HasPendingEdit);
            var edited = page.Text;
            Assert.StartsWith("KEEP", edited);

            await CallAsync(window, "ForgetRecentFileAsync", path);
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window, query: "на диске");
            Click(FindButton(window, "only-closed.txt"));
            await HeadlessTests.WaitForAsync(() => !(bool)Field(window, "_home")!
                && (int)Field(window, "_closedTabRestoreOperations")! == 0);
            Assert.Empty(Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs")));
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window, query: "на диске");
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.True(recent.ViewAsLog);
            var bookmark = Assert.IsType<LogTabState>(recent.Log);
            Assert.Equal(paged, bookmark.EditPages);
            Assert.Equal(original, bookmark.Encoding);
            Assert.Equal(original, recent.Encoding);
            await CallAsync(window, "OpenRecentAsync", recent);
            Assert.Same(log, Property(ActiveTab(window), "Log"));
            Assert.Equal(current, log.CaptureState().Encoding);
            Assert.True(log.HasPendingEdit);
            Assert.Equal(edited, page.Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            if (!save) return;

            page.Select(0, page.Text.Length);
            Assert.True(page.TextArea.Focus());
            window.KeyTextInput("новая правка");
            var recentPath = Path.Combine(StorageService.OpenDefault().RootDirectory, "recent-files.json");
            var before = await File.ReadAllBytesAsync(recentPath);
            using (DocumentFiles.AcquireSaveLock(path))
            {
                await CallAsync(window, "SaveAsync", false);
                Assert.True(log.HasPendingEdit);
                Assert.Equal("новая правка", page.Text);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
                Assert.Equal(before, await File.ReadAllBytesAsync(recentPath));
            }
            using (blockSave ? File.Open(recentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                if (blockSave) Click(log.GetVisualDescendants().OfType<Button>().Single(button =>
                    Equals(button.Content, "Сохранить страницу")));
                else await CallAsync(window, "SaveAsync", false);
                await HeadlessTests.WaitForAsync(() => !log.HasPendingEdit
                    && (paged ? log.VisiblePageEditor?.Text : log.VisibleLogText.Text) == "новая правка");
                Assert.Equal(DocumentFiles.Encode("новая правка", current, LineEndingKind.CrLf), await File.ReadAllBytesAsync(path));
                await CallAsync(window, "ShowHomeAsync");
                await FindDiskTextAsync(window, query: "новая правка");
            }
            await CallAsync(window, "ShowHomeAsync");
            await FindDiskTextAsync(window, query: "новая правка");
            var saved = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(current, saved.Encoding);
            Assert.Equal(current, saved.Log?.Encoding);
            Assert.Equal(paged, saved.Log?.EditPages);
            Assert.Equal(new FileInfo(path).Length, saved.Log?.Size);
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReopeningNamedPagedDraftKeepsOriginalDiskContentSearchable(bool viewDraftAsLog) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var path = Path.Combine(profile, "only-closed.log");
        var original = DocumentFiles.Encode("needle на диске\n", TextEncodingKind.Windows1251, LineEndingKind.CrLf);
        const string draftText = "черновик 🌿\n";
        await File.WriteAllBytesAsync(path, original);
        var saved = new SessionTab(42, path, TextEncodingKind.Utf8, Stamp: await DocumentFiles.GetStampAsync(path))
        {
            AutoDetectEncoding = false, DiskEncoding = TextEncodingKind.Windows1251,
            DraftLogMode = viewDraftAsLog, DraftOffset = 0
        };
        saved = await storage.SaveClosedDraftAsync(saved, draftText);
        await storage.SaveSessionAsync(new SessionState([], [saved]));
        var window = await OpenWorkspaceAsync();
        try
        {
            Assert.Empty(await storage.GetRecentFilesAsync());
            await FindOriginalAsync();
            var closed = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            await CallAsync(window, "RestoreClosedAsync", Assert.Single(closed));
            Assert.Empty(closed);
            var tab = Property(window, "ActiveTab")!;
            var log = Assert.IsType<LogView>(Property(tab, "Log"));
            await log.InitialPageLoad;
            Assert.Equal(!viewDraftAsLog, log.EditsPagesByDefault);
            var recovery = Assert.IsType<SessionTab>(Property(tab, "Recovery"));
            Assert.NotEqual(path, storage.GetDraftPath(recovery));

            await CallAsync(window, "ShowHomeAsync");
            await FindOriginalAsync();
            var recent = Assert.Single(await storage.GetRecentFilesAsync());
            Assert.Equal(path, recent.Path);
            Assert.Equal(TextEncodingKind.Windows1251, recent.Encoding);
            Assert.Null(recent.LogOffset);
            await CallAsync(window, "SaveSessionAsync");
            var state = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            var persisted = Assert.Single(state.Tabs);
            Assert.Empty(state.ClosedTabs ?? []);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal(Encoding.UTF8.GetBytes(draftText), await File.ReadAllBytesAsync(storage.GetDraftPath(persisted)!));
        }
        finally { await CloseAsync(window); }

        async Task FindOriginalAsync()
        {
            var input = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), control =>
                Equals(control.PlaceholderText, "Текст внутри файлов"));
            input.Text = "на диске";
            Click(Assert.Single(HomeButtons(window), control => Equals(control.Content, "Найти в файлах")));
            Assert.Equal("Найдено файлов: 1", await WaitForContentSearchAsync(window));
            Assert.Single(HomeButtons(window), button => AutomationProperties.GetName(button) == "only-closed.log");
        }
    });

    [Fact]
    public Task NewHomeSearchStartsBeforeThePreviousSearchFinishesCancelling() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(path, "second");
        var storage = StorageService.OpenForTesting(profile);
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(label => Equals(label.Text, Path.GetFileName(path))));
            var input = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), control =>
                Equals(control.PlaceholderText, "Текст внутри файлов"));
            var find = Assert.Single(window.GetVisualDescendants().OfType<Button>(), control => Equals(control.Content, "Найти в файлах"));
            input.Text = "first";
            find.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            input.Text = "second";
            Assert.True(find.IsEnabled);
            find.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(label => label.Text == "Найдено файлов: 1"));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public async Task SearchHistoryKeepsFileScopeAndFlagsAcrossProfileReopen()
    {
        using var profile = new TempDirectory();
        var storage = StorageService.OpenForTesting(profile.Path);
        var a = new SearchHistoryEntry(Path.Combine(profile.Path, "a.txt"), "find", false, false, false);
        var b = new SearchHistoryEntry(Path.Combine(profile.Path, "b.txt"), "find", true, true, false);
        var global = new SearchHistoryEntry(null, "find", false, false, true);
        await storage.RecordSearchAsync(a, CancellationToken.None);
        await storage.RecordSearchAsync(b, CancellationToken.None);
        await storage.RecordSearchAsync(global, CancellationToken.None);
        await storage.RecordSearchAsync(a, CancellationToken.None);

        var reopened = StorageService.OpenForTesting(profile.Path);
        Assert.Equal(new[] { a, global, b }, await reopened.LoadSearchHistoryAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RecentFileErrorsUseTheLanguageAtDisplayTime()
    {
        using var profile = new TempDirectory();
        var storage = StorageService.OpenForTesting(profile.Path);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "recent-files.json"), """[{"path":""}]""");
        var original = Ui.Language;
        try
        {
            Ui.Initialize("ru");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => storage.GetRecentFilesAsync());
            Assert.Equal("В списке недавних файлов есть запись без пути.", error.Message);

            Ui.Initialize("en");
            const string reason = "The recent file list contains an entry without a path.";
            var read = MainWindow.FormatRecentReadError(error);
            var update = MainWindow.FormatRecentUpdateError(error);
            Assert.Equal("Could not read recent files. " + reason, read);
            Assert.Equal("Could not update recent files. " + reason, update);

            Ui.Initialize("ru");
            Assert.Equal("Не удалось прочитать список недавних файлов. " + error.Message, Ui.TranslateLabel(read));
            Assert.Equal("Не удалось обновить список недавних файлов. " + error.Message, Ui.TranslateLabel(update));
        }
        finally { Ui.Initialize(original); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public Task FileHistoryPreviewsTheCurrentTextOnHomeAndInTheFileMenu(bool closed, bool log, bool incompleteUtf8) => HeadlessTests.RunAsync(async profile =>
    {
        var name = log ? "preview.log" : "preview.txt";
        const string original = "Первый текст\nВторая строка";
        const string updated = "Текст на диске изменился";
        var encoding = incompleteUtf8 ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251;
        var storage = StorageService.OpenForTesting(profile);
        var path = Path.Combine(profile, name);
        var originalPreview = await WriteFixtureAsync(original);
        if (closed)
        {
            var tab = log ? new SessionTab(41, path, TextEncodingKind.Utf8, Log: new LogTabState(encoding))
                : new SessionTab(41, path, encoding);
            await storage.SaveSessionAsync(new([], [tab]));
        }
        else await storage.AddRecentAsync(new RecentFileEntry(path, encoding, ViewAsLog: log));

        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, name));
            var row = FindButton(window, name);
            await HoverPreviewAsync(row, originalPreview);
            window.MouseMove(new Point(2, 2));
            await HeadlessTests.WaitForAsync(() => !ToolTip.GetIsOpen(row));
            var updatedPreview = await WriteFixtureAsync(updated);
            await HoverPreviewAsync(row, updatedPreview);
            window.MouseMove(new Point(2, 2));
            await HeadlessTests.WaitForAsync(() => !ToolTip.GetIsOpen(row));

            var fileMenu = OpenTopMenu(window, "_Файл");
            var list = (MenuItem)Field(window, closed ? "_closedFilesMenu" : "_recentMenu")!;
            await OpenSubmenuAsync(list);
            var entry = Assert.Single(list.Items.OfType<MenuItem>(), item => item.Header is string title && title.StartsWith(name, StringComparison.Ordinal));
            await HoverPreviewAsync(entry, updatedPreview);
            Assert.True(list.IsSubMenuOpen);
            fileMenu.IsSubMenuOpen = false;
            await HeadlessTests.WaitForAsync(() => !ToolTip.GetIsOpen(entry));

            File.Delete(path);
            await HoverPreviewAsync(row, "Содержимое недоступно.");
            Assert.True((bool)Field(window, "_home")!);
        }
        finally { await CloseAsync(window); }

        async Task<string> WriteFixtureAsync(string text)
        {
            var bytes = DocumentFiles.Encode(text, encoding, LineEndingKind.Lf);
            await File.WriteAllBytesAsync(path, incompleteUtf8 ? [.. bytes, 0xD0] : bytes);
            if (!incompleteUtf8) return text;
            return log ? text + "\uFFFD" : "Содержимое недоступно.";
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryPreviewReadsOnlyThePrefixAndKeepsWholeUnicodeCharacters(bool strict)
    {
        var prefix = new string('x', 4095);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(prefix + "🌿" + new string('y', 10_000)));
        Assert.Equal(prefix + "…", await DocumentFiles.ReadPreviewAsync(stream, null, default, strict));
        Assert.Equal(4097, stream.Position);
    }

    [Fact]
    public async Task HistoryPreviewKeepsTextAfterNullsInLogsAndRejectsThemInPlainText()
    {
        using var stream = new MemoryStream("first line\0\0\nsecond line\n"u8.ToArray());
        Assert.Equal("first line\uFFFD\uFFFD\nsecond line\n",
            await DocumentFiles.ReadPreviewAsync(stream, null, default, strict: false));

        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentFiles.ReadPreviewAsync(stream, null, default));
    }

    [Fact]
    public Task RefreshingRelativeTimeKeepsTheExistingHistoryRow() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "recent.txt");
        var worked = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
        await StorageService.OpenForTesting(profile).SaveSessionAsync(new SessionState([],
            [new SessionTab(4, path, TextEncodingKind.Utf8, LineCount: 3, LastWorkedMs: worked)]));
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, "recent.txt"));
            var row = FindButton(window, "recent.txt");
            var details = row.GetVisualDescendants().OfType<TextBlock>().Single(label => label.Text == "3 строк · 5 мин назад");
            details.Text = "";
            ((Action)Field(window, "_refreshHomeTimes")!)();
            Assert.Same(row, FindButton(window, "recent.txt"));
            Assert.Equal("3 строк · 5 мин назад", details.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClosedUntitledDraftAppearsOnHomeAndRestoresAfterRestart() => HeadlessTests.RunAsync(async _ =>
    {
        const string caption = "Черновик";
        const string draft = caption + "\nнесохранённый текст";
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", draft);
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));

            await HeadlessTests.WaitForAsync(() =>
                window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Призрачные вкладки"));
            Assert.Contains(HomeButtons(window), button => AutomationProperties.GetName(button) == caption);

            await CloseAsync(window);
            window = await OpenWorkspaceAsync();

            await HeadlessTests.WaitForAsync(() => HasButton(window, caption));
            var closedDraft = FindButton(window, caption);
            await HoverPreviewAsync(closedDraft, draft);
            closedDraft.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await HeadlessTests.WaitForAsync(() => ActiveEditor(window) is { Text: draft });
            Assert.Empty((System.Collections.IEnumerable)Field(window, "_closedTabs")!);
        }
        finally
        {
            if (window.IsVisible)
            {
                await CloseAsync(window);
            }
        }
    });

    [Fact]
    public Task OldDraftStillPreviewsAfterItsCheckpointIsRotatedOut() => HeadlessTests.RunAsync(async profile =>
    {
        const string title = "Черновик из старого сеанса";
        const string text = "Первая строка\nВторая строка";
        const string checkpointName = "checkpoint-00000000000000000001";
        const string draftName = "draft-41.txt";
        var storage = StorageService.OpenForTesting(profile);
        var session = Path.Combine(storage.RootDirectory, "session");
        var checkpoint = Path.Combine(session, checkpointName);
        Directory.CreateDirectory(checkpoint);
        var oldDraft = Path.Combine(checkpoint, draftName);
        var bytes = Encoding.UTF8.GetBytes(text);
        await File.WriteAllBytesAsync(oldDraft, bytes);
        var saved = new SessionTab(41, null, TextEncodingKind.Utf8, DraftRef: $"{checkpointName}/{draftName}",
            DraftSha256: Convert.ToHexString(SHA256.HashData(bytes)))
        {
            CustomTitle = title,
            ClosedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        await File.WriteAllTextAsync(Path.Combine(checkpoint, "manifest.json"),
            JsonSerializer.Serialize(new SessionState([], [saved]), StorageJsonContext.Default.SessionState));
        await File.WriteAllTextAsync(Path.Combine(session, "latest.json"), checkpointName);

        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, title));
            var row = FindButton(window, title);
            await HoverPreviewAsync(row, text);
            window.MouseMove(new Point(2, 2));
            await HeadlessTests.WaitForAsync(() => !ToolTip.GetIsOpen(row));

            for (var i = 0; i < 3; i++)
            {
                window.Width++;
                await CallAsync(window, "SaveSessionAsync");
            }

            Assert.False(File.Exists(oldDraft));
            Assert.Same(row, FindButton(window, title));
            await HoverPreviewAsync(row, text);
            Click(row);
            await HeadlessTests.WaitForAsync(() => ActiveEditor(window) is { Text: text });
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ArchivedGhostStaysSearchableAndRestorableAcrossRestart() => HeadlessTests.RunAsync(async profile =>
    {
        const string title = "Старая заметка";
        const string text = title + "\nВторая строка";
        const string label = "📦 " + title + " · архив";
        var storage = StorageService.OpenForTesting(profile);
        var saved = await storage.SaveClosedDraftAsync(new SessionTab(41, null, TextEncodingKind.Utf8)
        {
            CustomTitle = title, ClosedAtMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds()
        }, text);
        await storage.SaveSessionAsync(new SessionState([], [saved]));
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, title));
            await CallAsync(window, "ArchiveClosedDraftsAsync");
            await HeadlessTests.WaitForAsync(() => HasButton(window, label));
            await HoverPreviewAsync(FindButton(window, label), text);
            Assert.Single(await storage.DraftArchive.GetEntriesAsync());
            Assert.False(HasButton(window, title));
            Assert.False(File.Exists(storage.GetDraftPath(saved)));
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Поиск по имени или пути");
            search.Text = "нет совпадений";
            await HeadlessTests.WaitForAsync(() => !HasButton(window, label));
            search.Text = "заметка";
            await HeadlessTests.WaitForAsync(() => HasButton(window, label));

            void Toggle() => ((MenuItem)Field(window, "_showArchivedDrafts")!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Toggle();
            await HeadlessTests.WaitForAsync(() => !HasButton(window, label));
            Assert.Single(await storage.DraftArchive.GetEntriesAsync());
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            Assert.False(((MenuItem)Field(window, "_showArchivedDrafts")!).IsChecked);
            Assert.False(HasButton(window, label));
            Toggle();
            await HeadlessTests.WaitForAsync(() => HasButton(window, label));
            var tools = OpenTopMenu(window, "_Инструменты");
            var history = tools.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "История и черновики"));
            await OpenSubmenuAsync(history);
            var menu = (MenuItem)Field(window, "_closedDraftsMenu")!;
            await OpenSubmenuAsync(menu);
            var archived = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Header is string title && title.StartsWith(label, StringComparison.Ordinal));
            await HoverPreviewAsync(archived, text);
            tools.IsSubMenuOpen = false;
            await HeadlessTests.WaitForAsync(() => !ToolTip.GetIsOpen(archived));
            var session = Assert.IsType<StorageService>(Property(window, "SessionStorage"));
            // Keep the entry visible until the submenu is open, even on a fast disk.
            var gate = (SemaphoreSlim)Property(Field(window, "_workspace")!, "SaveGate")!;
            await gate.WaitAsync();
            try
            {
                Click(FindButton(window, label));
                await HeadlessTests.WaitForAsync(() => Property(window, "ActiveTab") is { } tab
                    && Property(tab, "Editor") is TextEditor { Text: text });
                OpenTopMenu(window, "_Инструменты");
                await OpenSubmenuAsync(history);
                await OpenSubmenuAsync(menu);
                Assert.True(HasEntry());
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => session.ArchivedHistory.Count == 0);
            Assert.Empty(await storage.DraftArchive.GetEntriesAsync());
            await HeadlessTests.WaitForAsync(() => !HasEntry());
            Assert.True(menu.IsSubMenuOpen);
            tools.IsSubMenuOpen = false;
            OpenTopMenu(window, "_Инструменты");
            await OpenSubmenuAsync(history);
            await OpenSubmenuAsync(menu);
            Assert.False(HasEntry());

            bool HasEntry() => menu.Items.OfType<MenuItem>().Any(item =>
                item.Header is string title && title.StartsWith(label, StringComparison.Ordinal));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Fact]
    public Task ArchiveTitlesRespectTheLimitBeforeAndAfterRestart() => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "АБ🌿Гприватное-продолжение";
        const string title = "АБ🌿Г";
        const string label = "📦 " + title + " · архив";
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings(UntitledTabLimit: 4));
        var saved = await storage.SaveClosedDraftAsync(new SessionTab(51, null, TextEncodingKind.Utf8)
        {
            ClosedAtMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds()
        }, text);
        await storage.SaveSessionAsync(new SessionState([], [saved]));
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, title));
            await CallAsync(window, "ArchiveClosedDraftsAsync");
            await HeadlessTests.WaitForAsync(() => HasButton(window, label));
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            await HeadlessTests.WaitForAsync(() => HasButton(window, label));
            var menu = (MenuItem)Field(window, "_closedDraftsMenu")!;
            menu.IsSubMenuOpen = true;
            Assert.Contains(menu.Items.OfType<MenuItem>(), item => item.Header?.ToString()?.StartsWith(label) == true);
            Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), item => item.Header?.ToString()?.Contains("приватное") == true);
            menu.IsSubMenuOpen = false;
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Поиск по имени или пути");
            search.Text = "приватное";
            await HeadlessTests.WaitForAsync(() => !HasButton(window, label));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Fact]
    public Task MissingArchiveDisplayNameDoesNotBreakHistoryOrRestoringEitherEntry() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        const string text = "архивный текст без метаданных";
        var draft = await storage.SaveClosedDraftAsync(new SessionTab(61, null, TextEncodingKind.Utf8), text);
        var entry = await storage.DraftArchive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
        var second = await storage.SaveClosedDraftAsync(new SessionTab(62, null, TextEncodingKind.Utf8) { CustomTitle = "Соседний" }, "другой");
        var neighbor = await storage.DraftArchive.ArchiveAsync(second, storage.GetDraftPath(second)!);
        var index = new DraftArchiveIndex([entry with
        {
            DisplayName = null!,
            Tab = entry.Tab with { UntitledName = null, LastWorkedMs = long.MaxValue }
        }, neighbor]);
        await File.WriteAllBytesAsync(Path.Combine(storage.RootDirectory, "drafts-archive", "index.json"),
            JsonSerializer.SerializeToUtf8Bytes(index, StorageJsonContext.Default.DraftArchiveIndex));
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, "📦 Без имени · архив") && HasButton(window, "📦 Соседний · архив"));
            Click(FindButton(window, "📦 Без имени · архив"));
            await HeadlessTests.WaitForAsync(() => Property(window, "ActiveTab") is { } tab && Property(tab, "Editor") is TextEditor { Text: text });
            Assert.Contains(await storage.DraftArchive.GetEntriesAsync(), archived => archived.Id == neighbor.Id);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ArchivedTitleSuffixRemainsSearchableAfterRestart(bool hasSavedTitle) => HeadlessTests.RunAsync(async profile =>
    {
        var title = new string('а', 44) + "ноябрьская заметка";
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings(UntitledTabLimit: 70));
        var draft = await storage.SaveClosedDraftAsync(new SessionTab(52, null, TextEncodingKind.Utf8)
        {
            UntitledName = hasSavedTitle ? title : null, ClosedAtMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds()
        }, title + "\nтекст");
        await storage.SaveSessionAsync(new SessionState([], [draft]));
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => HasButton(window, title));
            await CallAsync(window, "ArchiveClosedDraftsAsync");
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Поиск по имени или пути");
            search.Text = "ноябрьская";
            await HeadlessTests.WaitForAsync(() => HasButton(window, $"📦 {title} · архив"));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Fact]
    public Task LargeArchiveDoesNotBuildMenuItemsUntilOpeningAndOlderEntriesStaySearchable() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { ArchivedDraftRetentionDays = 0 });
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = Enumerable.Range(1, 6000).Select(i => new DraftArchiveEntry(Guid.NewGuid().ToString("N"),
            new SessionTab(i, null, TextEncodingKind.Utf8) { CustomTitle = $"archive-{i:D4}" },
            stamp - i, 4, new string('0', 64), "unused prefix", stamp)).ToList();
        _ = storage.DraftArchive; // Creates the index directory.
        await File.WriteAllBytesAsync(Path.Combine(storage.RootDirectory, "drafts-archive", "index.json"),
            JsonSerializer.SerializeToUtf8Bytes(new DraftArchiveIndex(entries), StorageJsonContext.Default.DraftArchiveIndex));
        var window = await OpenWorkspaceAsync();
        try
        {
            var menu = (MenuItem)Field(window, "_closedDraftsMenu")!;
            var placeholder = Assert.Single(menu.Items);
            Assert.False(menu.IsSubMenuOpen);
            Invoke(window, "RefreshHistoryMenus");
            Assert.Same(placeholder, Assert.Single(menu.Items));
            menu.IsSubMenuOpen = true;
            Assert.Equal(17, menu.Items.Count);
            Assert.Contains("archive-0001", ((MenuItem)menu.Items[0]!).Header?.ToString());
            Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), item => item.Header?.ToString()?.Contains("archive-6000") == true);
            Assert.Equal("Вся история", ((MenuItem)menu.Items[^1]!).Header);
            menu.IsSubMenuOpen = false;
            Assert.Single(menu.Items);
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Поиск по имени или пути");
            search.Text = "archive-6000";
            await HeadlessTests.WaitForAsync(() => HasButton(window, "📦 archive-6000 · архив"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ArchivedRowDeletionRequiresConfirmationAndLeavesLiveDraftAlone() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var tab = await storage.SaveClosedDraftAsync(new SessionTab(7, null, TextEncodingKind.Utf8) { CustomTitle = "Архивный" }, "архив");
        await storage.DraftArchive.ArchiveAsync(tab, storage.GetDraftPath(tab)!);
        var live = await storage.SaveClosedDraftAsync(new SessionTab(8, null, TextEncodingKind.Utf8) { CustomTitle = "Свежий" }, "текст");
        await storage.SaveSessionAsync(new SessionState([], [live]));
        var window = await OpenWorkspaceAsync();
        try
        {
            const string remove = "Удалить из архива: 📦 Архивный · архив";
            foreach (var choice in new[] { "Отмена", "Удалить" })
            {
                await HeadlessTests.WaitForAsync(() => HasButton(window, remove));
                Click(FindButton(window, remove));
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
                var dialog = window.OwnedWindows.Single();
                Click(dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, choice)));
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 0);
                if (choice == "Отмена") Assert.Single(await storage.DraftArchive.GetEntriesAsync());
            }
            await HeadlessTests.WaitForAsync(() => !HasButton(window, remove));
            Assert.Empty(await storage.DraftArchive.GetEntriesAsync());
            Assert.True(HasButton(window, "Свежий"));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UnreadableDraftAtStartupDoesNotReplaceCheckpointOrPruneSibling(bool hasFallback) => HeadlessTests.RunAsync(async _ =>
    {
        var storage = StorageService.OpenDefault();
        if (hasFallback)
            await storage.SaveSessionAsync(new SessionState([new(101, null, TextEncodingKind.Utf8)]),
                new Dictionary<long, string> { [101] = "previous version" });
        var committed = await storage.SaveSessionAsync(
            new SessionState([new(101, null, TextEncodingKind.Utf8), new(102, null, TextEncodingKind.Utf8)]),
            new Dictionary<long, string> { [101] = "temporarily locked", [102] = "keep this note" });
        var latest = Path.Combine(storage.RootDirectory, "session", "latest.json");
        var pointer = await File.ReadAllTextAsync(latest);
        var retryStore = StorageService.OpenDefault();
        using (var locked = new FileStream(storage.GetDraftPath(committed.Tabs[0])!, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var window = await OpenWorkspaceAsync();
            try
            {
                if (hasFallback) Assert.Equal("previous version", ActiveEditor(window)?.Text);
                await CallAsync(window, "SaveSessionAsync");
                Assert.Contains("без изменений", window.FindControl<TextBlock>("StatusText")!.Text);
                await Assert.ThrowsAsync<InvalidDataException>(() => retryStore.SaveSessionAsync(new([])));
            }
            finally { await CloseAsync(window); }
            Assert.Equal(pointer, await File.ReadAllTextAsync(latest));
            Assert.Equal("keep this note", await storage.LoadDraftAsync(committed.Tabs[1]));
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => retryStore.SaveSessionAsync(new([])));
        Assert.Equal(pointer, await File.ReadAllTextAsync(latest));
        var recovered = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
        Assert.Equal("temporarily locked", await storage.LoadDraftAsync(recovered.Tabs[0]));
        Assert.Equal("keep this note", await storage.LoadDraftAsync(recovered.Tabs[1]));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DamagedLatestDraftLeavesItsHealthyNeighborAvailableAfterRestart(bool missing) => HeadlessTests.RunAsync(async _ =>
    {
        var storage = StorageService.OpenDefault();
        var a = new SessionTab(101, null, TextEncodingKind.Utf8);
        var b = new SessionTab(102, null, TextEncodingKind.Utf8);
        await storage.SaveSessionAsync(new([a]), new Dictionary<long, string> { [a.Id] = "old A" });
        var latest = await storage.SaveSessionAsync(new([a, b]), new Dictionary<long, string> { [a.Id] = "new A", [b.Id] = "note B" });
        var path = storage.GetDraftPath(latest.Tabs[0])!;
        if (missing) File.Delete(path);
        else await File.WriteAllTextAsync(path, "damaged");
        var pointerPath = Path.Combine(storage.RootDirectory, "session", "latest.json");
        var pointer = await File.ReadAllTextAsync(pointerPath);

        for (var launch = 0; launch < 2; launch++)
        {
            var window = await OpenWorkspaceAsync();
            try
            {
                Assert.Equal("old A", ActiveEditor(window)?.Text);
                var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
                var recovered = Assert.Single(history);
                Assert.Equal(b.Id, recovered.Id);
                await CallAsync(window, "RestoreClosedAsync", recovered);
                Assert.Equal("note B", ActiveEditor(window)?.Text);
                await CallAsync(window, "SaveSessionAsync");
            }
            finally { await CloseAsync(window); }
            Assert.Equal(pointer, await File.ReadAllTextAsync(pointerPath));
            Assert.Equal("note B", await storage.LoadDraftAsync(latest.Tabs[1]));
        }
    });

    [Fact]
    public Task LockedPreviousPointerDoesNotHideLatestHistoryOrPruneItsDraft() => HeadlessTests.RunAsync(async _ =>
    {
        var storage = StorageService.OpenDefault();
        var open = new SessionTab(101, null, TextEncodingKind.Utf8);
        var closed = new SessionTab(102, null, TextEncodingKind.Utf8) { ClosedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        var initial = await storage.SaveSessionAsync(new([open]), new Dictionary<long, string> { [open.Id] = "open note" });
        var latest = await storage.SaveSessionAsync(initial with { ClosedTabs = [closed] },
            new Dictionary<long, string> { [closed.Id] = "latest closed note" });
        var draft = storage.GetDraftPath(Assert.Single(latest.ClosedTabs!))!;
        var backup = Path.Combine(storage.RootDirectory, "session", "previous.json");

        var held = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.None);
        MainWindow? window = null;
        try
        {
            window = await OpenWorkspaceAsync();
            Assert.Equal("open note", ActiveEditor(window)?.Text);
            var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            Assert.Equal("latest closed note", await storage.LoadDraftAsync(Assert.Single(history)));
            held.Dispose();
            for (var i = 0; i < 2; i++)
            {
                var edit = $"open edit {i}";
                ActiveEditor(window)!.Text = edit;
                await CallAsync(window, "SaveSessionAsync");
                var saved = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
                Assert.Equal(edit, await storage.LoadDraftAsync(Assert.Single(saved.Tabs)));
            }
            await CloseAsync(window);
            Assert.True(File.Exists(draft));
            var recovered = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            Assert.Equal("latest closed note", await storage.LoadDraftAsync(Assert.Single(recovered.ClosedTabs!)));
        }
        finally
        {
            held.Dispose();
            if (window is { IsVisible: true }) await CloseAsync(window);
        }
    });

    [Fact]
    public Task ClosingBookmarksDoesNotEvictSavedDrafts() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var bookmarks = Enumerable.Range(1, 100).Select(id =>
            new SessionTab(id, Path.Combine(profile, $"bookmark-{id}.txt"), TextEncodingKind.Utf8)).ToList();
        var draft = new SessionTab(101, null, TextEncodingKind.Utf8);
        bookmarks.Add(draft);
        await storage.SaveSessionAsync(new SessionState([], bookmarks), new Dictionary<long, string> { [101] = "keep the old note" });
        var path = Path.Combine(profile, "another.txt");
        await File.WriteAllTextAsync(path, "plain text");

        var window = await OpenWorkspaceAsync();
        try
        {
            await window.ReceivePathsAsync([path], activate: false);
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "SaveSessionAsync");
        }
        finally { await CloseAsync(window); }

        var restored = (await storage.LoadSessionAsync())!.ClosedTabs!;
        Assert.Equal(100, restored.Count(tab => tab.DraftRef is null));
        Assert.DoesNotContain(restored, tab => tab.Id == 100);
        Assert.Equal("keep the old note", await storage.LoadDraftAsync(Assert.Single(restored, tab => tab.Id == draft.Id)));
    });

    [Theory]
    [InlineData("en-US", "1.5")]
    [InlineData("de-DE", "1,5")]
    public void HistoryAndArchiveSizesKeepRegionalDecimalsAcrossLanguageChanges(string region, string value)
    {
        var culture = CultureInfo.CurrentCulture;
        var language = Ui.Language;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(region);
            Ui.Initialize("en");
            var size = MainWindow.FormatHistorySize(1536);
            Assert.Equal(value + " KiB", size);
            Ui.Initialize("ru");
            Assert.Equal(value + " КиБ", Ui.TranslateLabel(size));
        }
        finally
        {
            Ui.Initialize(language);
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public Task OpenArchiveSizeFollowsLanguagePreviewAndCancel() => HeadlessTests.RunAsync(async _ =>
    {
        var storage = StorageService.OpenDefault();
        var tab = new SessionTab(25, null, TextEncodingKind.Utf8) { CustomTitle = "КиБ" };
        var draft = await storage.SaveClosedDraftAsync(tab, new string('x', 2048));
        var entry = await storage.DraftArchive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
        var closed = DateTimeOffset.FromUnixTimeMilliseconds(entry.ClosedAtMs).ToLocalTime();
        var window = await OpenWorkspaceAsync();
        try
        {
            var showing = CallAsync(window, "ShowDraftArchiveAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var archive = Assert.Single(window.OwnedWindows);
            archive.UpdateLayout();
            var labels = archive.GetVisualDescendants().OfType<TextBlock>().ToArray();
            var title = Assert.Single(labels, label => label.Text == "КиБ");
            var description = Assert.Single(labels, label => label.Text == $"2 КиБ · закрыт {closed:g}");

            Invoke(window, "ApplyLanguage", "en");
            Assert.Equal($"2 KiB · closed {closed:g}", description.Text);
            Assert.Equal("КиБ", title.Text);
            Invoke(window, "ApplyLanguage", "ru");
            Assert.Equal($"2 КиБ · закрыт {closed:g}", description.Text);
            archive.Close();
            await showing;
        }
        finally
        {
            Ui.Initialize("ru");
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task LateArchiveRestoreErrorUsesTheCurrentLanguage() => HeadlessTests.RunAsync(async _ =>
    {
        var original = Ui.Language;
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ApplyLanguage", "ru");
            var storage = (StorageService)Property(window, "SessionStorage")!;
            var draft = await storage.SaveClosedDraftAsync(new SessionTab(25, null, TextEncodingKind.Utf8), "archived note");
            var entry = await storage.DraftArchive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
            var damaged = entry with { Sha256 = new string('0', 64) };

            // Force verification onto a worker and keep the UI on this turn until the error is created.
            var gate = (SemaphoreSlim)typeof(DraftArchiveService).GetField("_gate",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage.DraftArchive)!;
            await gate.WaitAsync();
            Task restore;
            try { restore = CallAsync(window, "RestoreArchivedDraftAsync", storage, damaged); }
            finally { gate.Release(); }
            Assert.True(gate.Wait(TimeSpan.FromSeconds(2)));
            gate.Release();

            Assert.False(restore.IsCompleted);
            Invoke(window, "ApplyLanguage", "en");
            await restore;
            Assert.Equal("Could not restore the draft. Archive damaged or checksum mismatch. Other drafts are unaffected.",
                window.FindControl<TextBlock>("StatusText")!.Text);
        }
        finally
        {
            Ui.Initialize(original);
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ArchiveDialogRequiresConfirmationBeforeDeletingDraft() => HeadlessTests.RunAsync(async _ =>
    {
        var storage = StorageService.OpenDefault();
        var draft = await storage.SaveClosedDraftAsync(new SessionTab(25, null, TextEncodingKind.Utf8), "archived note");
        await storage.DraftArchive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
        var window = await OpenWorkspaceAsync();
        try
        {
            var showing = CallAsync(window, "ShowDraftArchiveAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var archive = Assert.Single(window.OwnedWindows);
            archive.UpdateLayout();
            var delete = archive.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Удалить"));

            foreach (var choice in new[] { "Отмена", "Удалить" })
            {
                Click(delete);
                var confirm = Assert.Single(archive.OwnedWindows);
                Assert.Single(await storage.DraftArchive.GetEntriesAsync());
                confirm.UpdateLayout();
                Click(confirm.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, choice)));
            }
            await HeadlessTests.WaitForAsync(() => !archive.GetVisualDescendants().OfType<Button>().Any(button => Equals(button.Content, "Удалить")));
            Assert.Empty(await storage.DraftArchive.GetEntriesAsync());
            archive.Close();
            await showing;
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task DuplicatingAnArchiveOnlyWorkspaceCopiesItsDraft() => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var source = await catalog.CreateAsync("Archived only");
        var store = StorageService.OpenWorkspace(profile, source.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var draft = await store.SaveClosedDraftAsync(new SessionTab(42, null, TextEncodingKind.Utf8), "only in the archive");
        var archived = await store.DraftArchive.ArchiveAsync(draft, store.GetDraftPath(draft)!);
        Assert.False(store.HasSessionCheckpoint);

        var window = await OpenWorkspaceAsync();
        try
        {
            var manage = CallAsync(window, "ShowWorkspacesAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var parent = Assert.Single(window.OwnedWindows);
            var duplicate = CallAsync(window, "DuplicateWorkspaceAsync", source, parent);
            var prompt = Assert.Single(window.OwnedWindows, item => !ReferenceEquals(item, parent));
            prompt.UpdateLayout();
            Click(prompt.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "OK")));
            await duplicate;
            await manage;

            var copy = Assert.Single((await catalog.LoadAsync()).Workspaces, entry => entry.Name == "Archived only (копия)");
            var destination = StorageService.OpenWorkspace(profile, copy.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var restored = Assert.Single(await destination.DraftArchive.GetEntriesAsync());
            Assert.Equal(archived.Id, restored.Id);
            Assert.Equal("only in the archive", await destination.LoadDraftAsync(await destination.DraftArchive.RestoreAsync(restored)));
            Assert.Single(await store.DraftArchive.GetEntriesAsync());
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task DuplicatingFromSecondWindowCopiesBothArchivesAndKeepsItsTabs() => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var source = await catalog.CreateAsync("Two archives");
        var primaryStore = StorageService.OpenWorkspace(profile, source.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var primaryOnly = await ArchiveAsync(primaryStore, 42, "primary archive");
        var shared = await ArchiveAsync(primaryStore, 43, "shared archive");
        var primary = await OpenWorkspaceAsync();
        MainWindow? second = null;
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", source.Id);
            Invoke(primary, "NewTab", "primary tab");
            await CallAsync(primary, "OpenWorkspaceWindowAsync", source.Id);
            second = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished")!);
            var secondStore = Assert.IsType<StorageService>(Property(second, "SessionStorage"));
            Assert.Empty(await secondStore.DraftArchive.GetEntriesAsync());
            var secondOnly = await ArchiveAsync(secondStore, 44, "second archive");
            await primaryStore.DraftArchive.CopyEntryToAsync(shared, secondStore.DraftArchive);
            ActiveEditor(second)!.Text = "second tab";

            var manage = CallAsync(second, "ShowWorkspacesAsync");
            await HeadlessTests.WaitForAsync(() => second.OwnedWindows.Count == 1);
            var parent = Assert.Single(second.OwnedWindows);
            var duplicate = CallAsync(second, "DuplicateWorkspaceAsync", source, parent);
            var prompt = Assert.Single(second.OwnedWindows, item => !ReferenceEquals(item, parent));
            prompt.UpdateLayout();
            Click(prompt.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "OK")));
            await duplicate;
            await manage;

            var copy = Assert.Single((await catalog.LoadAsync()).Workspaces, entry => entry.Name == "Two archives (копия)");
            foreach (var destination in new[] { StorageService.OpenWorkspace(profile, copy.Id, WorkspaceCatalogStore.PrimaryWindowId),
                         Assert.IsType<StorageService>(Property(second, "SessionStorage")) })
            {
                var checkpoint = Assert.IsType<SessionState>(await destination.LoadSessionAsync());
                Assert.Equal("second tab", await destination.LoadDraftAsync(Assert.Single(checkpoint.Tabs)));
                var archive = await destination.DraftArchive.GetEntriesAsync();
                Assert.Equal(3, archive.Count);
                foreach (var (entry, content) in new[] { (primaryOnly, "primary archive"), (shared, "shared archive"), (secondOnly, "second archive") })
                {
                    var copied = Assert.Single(archive, item => item.Id == entry.Id);
                    Assert.Equal(content, await destination.LoadDraftAsync(await destination.DraftArchive.RestoreAsync(copied)));
                }
            }
            Assert.Equal(2, (await primaryStore.DraftArchive.GetEntriesAsync()).Count);
            Assert.Equal(2, (await secondStore.DraftArchive.GetEntriesAsync()).Count);
        }
        finally
        {
            if (second is { IsVisible: true })
            {
                foreach (var dialog in second.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(second);
            }
            await CloseAsync(primary);
        }

        static async Task<DraftArchiveEntry> ArchiveAsync(StorageService storage, long id, string content)
        {
            var draft = await storage.SaveClosedDraftAsync(new SessionTab(id, null, TextEncodingKind.Utf8), content);
            return await storage.DraftArchive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
        }
    });

    [Fact]
    public Task DuplicatingInactiveWorkspaceRejectsBlockedFallbackAndCanRetry() => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var source = await catalog.CreateAsync("Blocked source");
        var storage = StorageService.OpenWorkspace(profile, source.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var a = new SessionTab(10, null, TextEncodingKind.Utf8);
        var b = new SessionTab(11, null, TextEncodingKind.Utf8);
        await storage.SaveSessionAsync(new([a]), new Dictionary<long, string> { [a.Id] = "old A" });
        var latest = await storage.SaveSessionAsync(new([a, b]), new Dictionary<long, string> { [a.Id] = "new A", [b.Id] = "note B" });

        var window = await OpenWorkspaceAsync();
        try
        {
            var manage = CallAsync(window, "ShowWorkspacesAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var parent = Assert.Single(window.OwnedWindows);

            using (new FileStream(storage.GetDraftPath(latest.Tabs[1])!, FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAsync<InvalidDataException>(DuplicateAsync);
            Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, Field(window, "_workspaceId"));
            Assert.DoesNotContain((await catalog.LoadAsync()).Workspaces, item => item.Name == "Blocked source (копия)");

            await DuplicateAsync();
            await manage;
            var copy = Assert.Single((await catalog.LoadAsync()).Workspaces, item => item.Name == "Blocked source (копия)");
            var destination = StorageService.OpenWorkspace(profile, copy.Id, WorkspaceCatalogStore.PrimaryWindowId);
            foreach (var store in new[] { storage, destination })
            {
                var checkpoint = Assert.IsType<SessionState>(await store.LoadSessionAsync());
                Assert.Equal(new[] { "new A", "note B" }, await Task.WhenAll(checkpoint.Tabs.Select(tab => store.LoadDraftAsync(tab))));
            }

            Task DuplicateAsync()
            {
                var duplicate = CallAsync(window, "DuplicateWorkspaceAsync", source, parent);
                var prompt = Assert.Single(window.OwnedWindows, item => !ReferenceEquals(item, parent));
                prompt.UpdateLayout();
                Click(prompt.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "OK")));
                return duplicate;
            }
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task HistoryCanCollapseAndRemoveEntriesWithoutDeletingAnOrdinaryFile() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var path = Path.Combine(profile, "recent.txt");
        await File.WriteAllBytesAsync(path, new byte[2048]);
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8));
        await storage.SaveSessionAsync(new SessionState([], [new SessionTab(11, path, TextEncodingKind.Utf8)]));
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<Expander>().Count() == 3);
            var headings = window.GetVisualDescendants().OfType<Expander>().ToArray();
            Assert.Equal(new[] { "Недавние файлы", "Закрытые файлы", "Призрачные вкладки" }, headings.Select(AutomationProperties.GetName));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "2 КиБ"));
            headings[0].IsExpanded = false;
            await CallAsync(window, "ShowHomeAsync");
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<Expander>().Count() == 3);
            var recent = window.GetVisualDescendants().OfType<Expander>().First();
            Assert.False(recent.IsExpanded);
            recent.IsExpanded = true;
            await HeadlessTests.WaitForAsync(() => HasButton(window, "Удалить из недавних: recent.txt"));
            Click(FindButton(window, "Удалить из недавних: recent.txt"));
            await HeadlessTests.WaitForAsync(() => !HasButton(window, "Удалить из недавних: recent.txt"));
            Assert.Empty(await storage.GetRecentFilesAsync());
            Click(FindButton(window, "Удалить из истории: recent.txt"));
            await HeadlessTests.WaitForAsync(() => !HasButton(window, "Удалить из истории: recent.txt"));
            Assert.Empty((await storage.LoadSessionAsync())!.ClosedTabs!);
            Assert.Equal(2048, new FileInfo(path).Length);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ConfirmedDraftDeletionReleasesItsFileAndSurvivesCheckpointRecovery() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var deleted = await storage.SaveClosedDraftAsync(new SessionTab(27, null, TextEncodingKind.Utf8) { UntitledName = "Удаляемый" }, new string('x', 4096));
        var kept = await storage.SaveClosedDraftAsync(new SessionTab(28, null, TextEncodingKind.Utf8) { UntitledName = "Соседний" }, "keep this draft");
        var saved = await storage.SaveSessionAsync(new SessionState([], [deleted, kept]));
        var file = storage.GetDraftPath(saved.ClosedTabs!.Single(item => item.Id == deleted.Id))!;
        var window = await OpenWorkspaceAsync();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "4 КиБ"));
            Click(FindButton(window, "Удалить сохранённый черновик: Удаляемый"));
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows);
            Click(dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Отмена")));
            Assert.True(File.Exists(file));
            var operations = (HashSet<long>)Property(Field(window, "_workspace")!, "ClosedTabOperations")!;
            await HeadlessTests.WaitForAsync(() => !operations.Contains(deleted.Id));

            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", "Несохранённый текст из последней сессии");
            await CallAsync(window, "ShowHomeAsync");
            await HeadlessTests.WaitForAsync(() => HasButton(window, "Удалить сохранённый черновик: Удаляемый"));
            Click(FindButton(window, "Удалить сохранённый черновик: Удаляемый"));
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
            dialog = Assert.Single(window.OwnedWindows);
            Click(dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Удалить")));
            await HeadlessTests.WaitForAsync(() => !HasButton(window, "Удалить сохранённый черновик: Удаляемый"));
            Assert.False(File.Exists(file));
            var checkpoints = Path.Combine(storage.RootDirectory, "session");
            var current = (await File.ReadAllTextAsync(Path.Combine(checkpoints, "latest.json"))).Trim();
            Assert.Single((await storage.LoadSessionAsync())!.Tabs);
            var manifest = Path.Combine(checkpoints, current, "manifest.json");
            var original = await File.ReadAllBytesAsync(manifest);
            try
            {
                await File.WriteAllTextAsync(manifest, "corrupt checkpoint");
                var backup = (await storage.LoadSessionAsync())!;
                Assert.Empty(backup.Tabs);
                var recovered = Assert.Single(backup.ClosedTabs!);
                Assert.Equal(kept.Id, recovered.Id);
                Assert.Equal("keep this draft", await storage.LoadDraftAsync(recovered));
            }
            finally { await File.WriteAllBytesAsync(manifest, original); }

            await CloseAsync(window);
            var reopened = (await storage.LoadSessionAsync())!;
            Assert.Equal("Несохранённый текст из последней сессии", await storage.LoadDraftAsync(Assert.Single(reopened.Tabs)));
            Assert.Equal(kept.Id, Assert.Single(reopened.ClosedTabs!).Id);
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    private static async Task<string?> WaitForContentSearchAsync(MainWindow window)
    {
        string? notice = null;
        await HeadlessTests.WaitForAsync(() => (notice = window.GetVisualDescendants().OfType<TextBlock>()
            .Select(label => label.Text).FirstOrDefault(text => text?.StartsWith("Найдено файлов:", StringComparison.Ordinal) == true)) is not null);
        // The notice can be set before the new Expander templates attach their rows to the visual tree.
        window.UpdateLayout();
        return notice;
    }

    private static IEnumerable<Button> HomeButtons(MainWindow window) =>
        window.GetVisualDescendants().OfType<Button>();

    private static Button FindButton(MainWindow window, string label) =>
        Assert.Single(HomeButtons(window), button => AutomationProperties.GetName(button) == label);

    private static bool HasButton(MainWindow window, string label) =>
        HomeButtons(window).Any(button => AutomationProperties.GetName(button) == label);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task HoverPreviewAsync(Control row, string text)
    {
        ToolTip.SetShowDelay(row, 0);
        await MovePointerToAsync(row);
        await HeadlessTests.WaitForAsync(() => ToolTip.GetIsOpen(row) && ToolTip.GetTip(row) is StackPanel preview
            && preview.Children.OfType<Border>().Single().Child is TextBlock body && body.Text == text);
    }

    private static MenuItem OpenTopMenu(MainWindow window, string header)
    {
        var menu = window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
        var (root, point) = PointerTarget(menu);
        root.MouseDown(point, MouseButton.Left);
        root.MouseUp(point, MouseButton.Left);
        return menu;
    }

    private static async Task OpenSubmenuAsync(MenuItem menu)
    {
        await MovePointerToAsync(menu);
        await HeadlessTests.WaitForAsync(() => menu.IsSubMenuOpen);
    }

    private static async Task MovePointerToAsync(Control row)
    {
        await HeadlessTests.WaitForAsync(() =>
        {
            if (TopLevel.GetTopLevel(row) is null || row.Bounds.Width == 0) return false;
            var (root, point) = PointerTarget(row);
            return root.InputHitTest(point) is Visual hit && (hit == row || row.IsVisualAncestorOf(hit));
        });
        var (root, center) = PointerTarget(row);
        root.MouseMove(center);
    }

    private static (TopLevel Root, Point Center) PointerTarget(Control row)
    {
        var root = TopLevel.GetTopLevel(row)!;
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        root.UpdateLayout();
        var center = new Point(row.Bounds.Width / 2, row.Bounds.Height / 2);
        return (root, row.TranslatePoint(center, root)!.Value);
    }

    private static TextEditor? ActiveEditor(MainWindow window) => Property(ActiveTab(window), "Editor") as TextEditor;

    private static async Task<MainWindow> OpenWorkspaceAsync()
    {
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible ||
            window.FindControl<TextBlock>("StatusText")?.Text?.StartsWith("Не удалось записать сессию.", StringComparison.Ordinal) == true);
        Assert.False(window.IsVisible, window.FindControl<TextBlock>("StatusText")?.Text);
    }

    private static object ActiveTab(MainWindow window) => Property(window, "ActiveTab")!;

    private static object? Field(MainWindow window, string name) =>
        typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);

    private static object? Invoke(MainWindow window, string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);

    private static Task CallAsync(MainWindow window, string name, params object?[] args) =>
        (Task)Invoke(window, name, args)!;

    private static object? Property(object target, string name) =>
        target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target);
}

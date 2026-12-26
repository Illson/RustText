using System.Collections;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WorkspaceTransferReviewTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MovedDraftSurvivesBothWindowCloseOrdersAndReopens(bool detachedFirst) => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "перенесённый черновик\nsecond line\n";
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var primary = await OpenAsync();
        MainWindow? detached = null;
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", target.Id);
            Invoke(primary, "NewTab", "primary anchor");
            Invoke(primary, "NewTab", "detached anchor");
            Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
            detached = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_restoreFinished"));
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Invoke(primary, "NewTab", text);
            var tab = ActiveTab(primary);
            var movedId = Read<Guid>(tab, "SearchDraftId");
            await CallAsync(primary, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Empty(Tabs(primary));
            Assert.Equal(text, await destination.LoadDraftAsync(await ReadMovedTabAsync()));

            var first = detachedFirst ? detached : primary;
            var last = detachedFirst ? primary : detached;
            await CloseAsync(first);
            await CallAsync(last, "SaveSessionAsync");
            Assert.Equal(text, await destination.LoadDraftAsync(await ReadMovedTabAsync()));
            await CloseAsync(last);
            var saved = await ReadMovedTabAsync();
            Assert.Equal(text, await destination.LoadDraftAsync(saved));

            var reopened = await OpenAsync();
            try
            {
                await CallAsync(reopened, "SwitchWorkspaceAsync", target.Id);
                if (saved.ClosedAtMs is not null)
                {
                    var history = (IEnumerable<SessionTab>)Field(reopened, "_closedTabs");
                    await CallAsync(reopened, "RestoreClosedAsync", Assert.Single(history, item => item.SearchDraftId == movedId));
                }
                var restored = Assert.Single(Tabs(reopened), item => Read<Guid>(item, "SearchDraftId") == movedId);
                Invoke(reopened, "Select", restored);
                await HeadlessTests.WaitForAsync(() => Read<TextEditor?>(restored, "Editor")?.Text == text);
                Assert.Equal(text, Read<TextEditor>(restored, "Editor").Text);
            }
            finally { await CloseAsync(reopened); }

            async Task<SessionTab> ReadMovedTabAsync()
            {
                var state = Assert.IsType<SessionState>(await destination.LoadSessionAsync());
                return Assert.Single(state.Tabs.Concat(state.ClosedTabs ?? []), item => item.SearchDraftId == movedId);
            }
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MovedDraftInCachedPrimaryViewSurvivesBothWindowCloseOrders(bool detachedFirst) => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "черновик 🌿\nsecond line\t\n";
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var primary = await OpenAsync();
        MainWindow? source = null;
        MainWindow? detached = null;
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", target.Id);
            Invoke(primary, "NewTab", "detached anchor");
            var anchor = ActiveTab(primary);
            await CallAsync(primary, "OpenWorkspaceWindowAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            source = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(source, "_restoreFinished"));
            Invoke(source, "NewTab", text);
            var draft = ActiveTab(source);
            var movedId = Read<Guid>(draft, "SearchDraftId");
            await CallAsync(source, "MoveTabToWorkspaceAsync", draft, target.Id);
            Assert.Empty(Tabs(source));
            Assert.Single(Tabs(primary), tab => Read<Guid>(tab, "SearchDraftId") == movedId);
            await CloseAsync(source);

            Invoke(primary, "OpenTabWindow", anchor, null);
            detached = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_restoreFinished"));
            var anchorId = Read<Guid>(anchor, "SearchDraftId");
            Assert.Equal(anchorId, Read<Guid>(Assert.Single(Tabs(detached)), "SearchDraftId"));
            await HeadlessTests.WaitForAsync(() => Tabs(primary).All(tab =>
                !Read<bool>(tab, "Loading") && !Read<bool>(tab, "CheckingSession")));
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, Field(primary, "_workspaceId"));
            Assert.DoesNotContain(Tabs(primary), tab => Read<Guid>(tab, "SearchDraftId") == movedId);
            Assert.Equal(target.Id, Field(detached, "_workspaceId"));
            Assert.Equal(anchorId, Read<Guid>(Assert.Single(Tabs(detached)), "SearchDraftId"));
            Assert.Null((await ReadDraftAsync()).ClosedAtMs);

            var first = detachedFirst ? detached : primary;
            var last = detachedFirst ? primary : detached;
            await CloseAsync(first);
            Assert.True(last.IsVisible);
            await CallAsync(last, "SaveSessionAsync");
            await ReadDraftAsync();
            // Change the remaining view, so this is a real checkpoint rather than a fingerprint hit.
            Invoke(last, "NewTab", "survivor checkpoint");
            await CallAsync(last, "SaveSessionAsync");
            Assert.Equal(!detachedFirst, (await ReadDraftAsync()).ClosedAtMs.HasValue);
            await CloseAsync(last);
            var saved = await ReadDraftAsync();

            var reopened = await OpenAsync();
            try
            {
                Assert.DoesNotContain(Tabs(reopened), tab => Read<Guid>(tab, "SearchDraftId") == movedId);
                await CallAsync(reopened, "SwitchWorkspaceAsync", target.Id);
                if (saved.ClosedAtMs is not null)
                {
                    Assert.DoesNotContain(Tabs(reopened), tab => Read<Guid>(tab, "SearchDraftId") == movedId);
                    var history = (IEnumerable<SessionTab>)Field(reopened, "_closedTabs");
                    await CallAsync(reopened, "RestoreClosedAsync", Assert.Single(history, item => item.SearchDraftId == movedId));
                    Assert.DoesNotContain(history, item => item.SearchDraftId == movedId);
                }
                var restored = Assert.Single(Tabs(reopened), tab => Read<Guid>(tab, "SearchDraftId") == movedId);
                Invoke(reopened, "Select", restored);
                await HeadlessTests.WaitForAsync(() => Read<TextEditor?>(restored, "Editor")?.Text == text);
                Assert.Equal(text, Read<TextEditor>(restored, "Editor").Text);
                await CallAsync(reopened, "SaveSessionAsync");
                Assert.Null((await ReadDraftAsync()).ClosedAtMs);
            }
            finally { await CloseAsync(reopened); }

            async Task<SessionTab> ReadDraftAsync()
            {
                var state = Assert.IsType<SessionState>(await destination.LoadSessionAsync());
                var savedTab = Assert.Single(state.Tabs.Concat(state.ClosedTabs ?? []), tab => tab.SearchDraftId == movedId);
                Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text), await File.ReadAllBytesAsync(destination.GetDraftPath(savedTab)!));
                return savedTab;
            }
        }
        finally
        {
            if (source is { IsVisible: true }) await CloseAsync(source);
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Fact]
    public Task MoveRejectsCleanTabWhoseLocalEditsCanStillBeUndone() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var path = Path.Combine(profile, "undoable.txt");
        await File.WriteAllTextAsync(path, "disk");
        var window = await OpenAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Insert(editor.Document.TextLength, " + local");
            await File.WriteAllTextAsync(path, "external");
            await HeadlessTests.WaitForAsync(() => editor.Text == "external");
            Assert.False(Read<bool>(tab, "Dirty"));
            Assert.True(editor.CanUndo);

            var warning = await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Contains("Ctrl+Z", warning.Message, StringComparison.Ordinal);
            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.True(editor.IsEnabled);
            Assert.True(editor.CanUndo);
            editor.Undo();
            Assert.Equal("disk + local", editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            Assert.Equal("external", await File.ReadAllTextAsync(path));
            Assert.False(StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId).HasSessionCheckpoint);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task MoveKeepsOpenLogOrPagedEditorWhenFileIsMissingOrReplaced(bool paged, bool replaced) => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "original line";
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var destination = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
        var path = Path.Combine(profile, "original.log");
        var rotated = path + ".1";
        await File.WriteAllTextAsync(path, text + "\n");
        var primary = await OpenAsync();
        try
        {
            await CallAsync(primary, "OpenSinglePathAsync", path, !paged, null, paged);
            var tab = ActiveTab(primary);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Assert.Equal(paged, log.EditsPagesByDefault);
            Invoke(primary, "SetTabAutoRefresh", tab, false);
            Assert.False(log.AutoRefresh);
            File.Move(path, rotated);
            if (replaced)
            {
                // Equal text and times do not make a new file the same file.
                await File.WriteAllTextAsync(path, text + "\n");
                File.SetCreationTimeUtc(path, File.GetCreationTimeUtc(rotated));
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(rotated));
            }

            await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(primary, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, Assert.Single(Tabs(primary)));
            Assert.Same(log, Read<LogView>(tab, "Log"));
            Assert.False(Read<bool>(tab, "Closing"));
            Assert.Equal(text, Assert.Single(((LogPage)Field(log, "_page")).Rows).Text);
            Assert.False(destination.HasSessionCheckpoint);

            if (replaced) File.Delete(path);
            File.Move(rotated, path);
            await CallAsync(primary, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Empty(Tabs(primary));
            var saved = Assert.Single((await destination.LoadSessionAsync())!.Tabs);
            Assert.Equal(path, saved.Path);
            Assert.Equal(paged, Assert.IsType<LogTabState>(saved.Log).EditPages);
        }
        finally { await CloseAsync(primary); }
    });

    [Fact]
    public Task MoveDoesNotPromiseCopyWhenDestinationClosesDuringCommit() => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "draft retained in source";
        var sourceWorkspace = await new WorkspaceCatalogStore(profile).CreateAsync("Source");
        var destination = await OpenAsync();
        MainWindow? source = null;
        try
        {
            Invoke(destination, "NewTab", "destination anchor");
            await CallAsync(destination, "SaveSessionAsync");
            await CallAsync(destination, "OpenWorkspaceWindowAsync", sourceWorkspace.Id);
            source = Assert.IsType<MainWindow>(Invoke(destination, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(source, "_restoreFinished"));
            Invoke(source, "NewTab", text);
            var tab = ActiveTab(source);
            var id = Read<Guid>(tab, "SearchDraftId");
            var editor = Read<TextEditor>(tab, "Editor");
            await CallAsync(source, "SaveSessionAsync");

            var destinationStorage = StorageService.OpenDefault();
            var checkpoints = Path.Combine(destinationStorage.RootDirectory, "session");
            var before = Directory.GetDirectories(checkpoints, "checkpoint-*").ToHashSet();
            var closing = new TaskCompletionSource<(bool WriteStarted, bool ClosePending)>(TaskCreationOptions.RunContinuationsAsynchronously);
            editor.PropertyChanged += (_, e) =>
            {
                if (e.Property != Control.IsEnabledProperty || e.NewValue is not false) return;
                Dispatcher.UIThread.Post(() =>
                {
                    var writeStarted = Directory.GetDirectories(checkpoints, "checkpoint-*").Any(path => !before.Contains(path));
                    destination.Close();
                    closing.TrySetResult((writeStarted, destination.IsVisible && (bool)Field(destination, "_closing")));
                }, DispatcherPriority.Send);
            };

            await CallAsync(source, "GuardAsync", (Func<Task>)(() =>
                CallAsync(source, "MoveTabToWorkspaceAsync", tab, WorkspaceCatalogStore.DefaultWorkspaceId)));
            Assert.True(closing.Task.IsCompletedSuccessfully);
            Assert.Equal((true, true), await closing.Task);
            await HeadlessTests.WaitForAsync(() => !destination.IsVisible);

            Assert.Same(tab, Assert.Single(Tabs(source)));
            Assert.Equal(text, editor.Text);
            Assert.True(editor.IsEnabled);
            var sourceStorage = Read<StorageService>(source, "SessionStorage");
            Assert.Equal(text, await sourceStorage.LoadDraftAsync(Assert.Single((await sourceStorage.LoadSessionAsync())!.Tabs)));
            var saved = Assert.IsType<SessionState>(await destinationStorage.LoadSessionAsync());
            Assert.DoesNotContain(saved.Tabs.Concat(saved.ClosedTabs ?? []), item => item.SearchDraftId == id);
            var warning = source.FindControl<TextBlock>("StatusText")!.Text;
            Assert.Contains("Исходная вкладка оставлена открытой", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("Копия сохранена", warning, StringComparison.Ordinal);
            Assert.Contains("Окно выбранного рабочего пространства закрывается", warning, StringComparison.Ordinal);
        }
        finally
        {
            if (source is { IsVisible: true }) await CloseAsync(source);
            if (destination.IsVisible) await CloseAsync(destination);
        }
    });

    private static async Task<MainWindow> OpenAsync(params string[] paths)
    {
        var window = new MainWindow(paths);
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible ||
            window.FindControl<TextBlock>("StatusText")?.Text?.StartsWith("Не удалось записать сессию.", StringComparison.Ordinal) == true);
        Assert.False(window.IsVisible, window.FindControl<TextBlock>("StatusText")?.Text);
    }

    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static object ActiveTab(MainWindow window) => Read<object>(window, "ActiveTab");
    private static IEnumerable<object> Tabs(MainWindow window) => ((IDictionary)Field(window, "_tabs")).Values.Cast<object>();
    private static object Field(object target, string name) => target.GetType().GetField(name, Instance)!.GetValue(target)!;
    private static T Read<T>(object target, string name) => (T)target.GetType().GetProperty(name, Instance)!.GetValue(target)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Instance)!.Invoke(target, args);
    private static Task CallAsync(object target, string name, params object?[] args) => (Task)Invoke(target, name, args)!;
}

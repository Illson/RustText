using System.Collections;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WorkspaceTransferReviewTests
{
    [Fact]
    public Task ReturningDetachedTabKeepsAnOlderClosedDraftWithTheSameId() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var closed = await storage.SaveClosedDraftAsync(new(2, null, TextEncodingKind.Utf8), "older");
        await storage.SaveSessionAsync(new([], [closed]));
        var primary = await OpenAsync();
        MainWindow? detached = null;
        try
        {
            Invoke(primary, "NewTab", "returning");
            var tab = ActiveTab(primary);
            Assert.Equal(closed.Id, Read<long>(tab, "Id"));
            Invoke(primary, "NewTab", "anchor");
            await CallAsync(primary, "OpenTabWindow", tab, null);
            detached = Assert.IsType<MainWindow>(primary.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_restoreFinished"));
            await CallAsync(primary, "MoveTabToWorkspaceAsync", ActiveTab(primary), WorkspaceCatalogStore.DefaultWorkspaceId);
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            Invoke(detached, "TransferTab", ActiveTab(detached), primary, Field(primary, "_active"), null);
            await HeadlessTests.WaitForAsync(() => !detached.IsVisible);
            await CallAsync(primary, "SaveSessionAsync");
            var state = (await storage.LoadSessionAsync())!;
            Assert.Equal("older", await storage.LoadDraftAsync(Assert.Single(state.ClosedTabs!, item => item.Id == closed.Id)));
            Assert.Contains("returning", await Task.WhenAll(state.Tabs.Select(item => storage.LoadDraftAsync(item))));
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
    public Task DetachingFromEmptyStartupKeepsBothMovesToDefault(bool detachedFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var primary = await OpenAsync();
        MainWindow? detached = null;
        var expected = new[] { "first draft", "detached draft", "last draft" };
        try
        {
            foreach (var text in expected) Invoke(primary, "NewTab", text);
            var tabs = Tabs(primary).ToArray();
            await CallAsync(primary, "MoveTabToWorkspaceAsync", tabs[0], WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.Equal(expected[0], await storage.LoadDraftAsync(Assert.Single((await storage.LoadSessionAsync())!.Tabs)));
            await CallAsync(primary, "OpenTabWindow", tabs[1], null);
            detached = Assert.IsType<MainWindow>(primary.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_restoreFinished"));
            await CallAsync(primary, "MoveTabToWorkspaceAsync", tabs[2], WorkspaceCatalogStore.DefaultWorkspaceId);
            Assert.Empty(Tabs(primary));
            Invoke(detached, "NewTab", "another checkpoint");
            await CallAsync(detached, "SaveSessionAsync");
            var catalog = await new WorkspaceCatalogStore(profile).LoadAsync();
            Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, catalog.WindowAssignments[(string)Field(detached, "_windowId")]);
            var independent = Read<StorageService>(detached, "SessionStorage");
            var snapshot = (await independent.LoadSessionAsync())!;
            Assert.Contains(expected[1], await Task.WhenAll(snapshot.Tabs.Select(tab => independent.LoadDraftAsync(tab))));
            await CloseAsync(detachedFirst ? detached : primary);
            await CloseAsync(detachedFirst ? primary : detached);
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }

        var reopened = await OpenAsync();
        try
        {
            await CallAsync(reopened, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            await CallAsync(reopened, "SaveSessionAsync");
            var state = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            var texts = new List<string?>();
            foreach (var tab in state.Tabs.Concat(state.ClosedTabs ?? [])) texts.Add(await storage.LoadDraftAsync(tab));
            foreach (var text in expected) Assert.Single(texts, candidate => candidate == text);
        }
        finally { await CloseAsync(reopened); }
    });

    [Fact]
    public Task UncommittedCloseCannotRestoreADuplicateFromSharedHistory() => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var primary = await OpenAsync();
        MainWindow? detached = null;
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", target.Id);
            Invoke(primary, "NewTab", "unique hidden draft");
            var hidden = ActiveTab(primary);
            Invoke(primary, "NewTab", "detached anchor");
            Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
            detached = Assert.IsType<MainWindow>(primary.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(detached, "_restoreFinished"));
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var storage = Read<StorageService>(detached, "SessionStorage");
            var cached = ((IDictionary)Field(primary, "_workspaceViews"))[target.Id]!;
            var views = Array.CreateInstance(cached.GetType(), 1);
            views.SetValue(cached, 0);
            // Stop between staging the shared history and rolling back a failed checkpoint.
            var archive = typeof(MainWindow).GetMethod("ArchiveClosingSharedViewsAsync", Instance)!;
            var rollback = Activator.CreateInstance(archive.GetParameters()[1].ParameterType)!;
            await CallAsync(primary, archive.Name, views, rollback);
            try
            {
                Assert.Single((IEnumerable<SessionTab>)Field(detached, "_closedTabs"));
                await CallAsync(detached, "RestoreLastClosedAsync");
            }
            finally { Invoke(primary, "RestoreClosingSessionHistory", rollback); }
            Assert.Single(Tabs(detached));
            Read<TextEditor>(hidden, "Editor").Document.Insert(0, "NEW ");
            await CallAsync(detached, "SaveSessionAsync");
            var saved = Assert.Single((await storage.LoadSessionAsync())!.Tabs, item => item.Id == Read<long>(hidden, "Id"));
            Assert.Equal("NEW unique hidden draft", await storage.LoadDraftAsync(saved));
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }

        var reopened = await OpenAsync();
        try
        {
            await CallAsync(reopened, "SwitchWorkspaceAsync", target.Id);
            var tab = Assert.Single(Tabs(reopened));
            await HeadlessTests.WaitForAsync(() => Read<TextEditor?>(tab, "Editor")?.Text == "NEW unique hidden draft");
        }
        finally { await CloseAsync(reopened); }
    });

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PausedTransferRejectsTruncationButAllowsAppend(bool paged) => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var path = Path.Combine(profile, "paused.log");
        var text = new string('a', 260) + "old paused data" + new string('b', 260);
        await File.WriteAllTextAsync(path, text + "\n");
        var window = await OpenAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", path, !paged, null, paged);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", tab, false);
            await File.WriteAllTextAsync(path, "new");
            await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.Equal(text, Assert.Single(((LogPage)Field(log, "_page")).Rows).Text);
            await File.WriteAllTextAsync(path, text.Replace("old", "new") + "\nappended\n");
            await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, Assert.Single(Tabs(window)));
            await File.WriteAllTextAsync(path, text + "\n");
            await File.AppendAllTextAsync(path, "appended\n");
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Empty(Tabs(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task TruncationDuringMoveKeepsPausedSourceOpenAndCheckpointed() => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var path = Path.Combine(profile, "late.log");
        await File.WriteAllTextAsync(path, "old paused data\n");
        var window = await OpenAsync();
        try
        {
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Invoke(window, "NewTab", "anchor");
            var targetTabs = Read<TabControl>(Field(window, "_active"), "Tabs");
            await CallAsync(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            await CallAsync(window, "OpenSinglePathAsync", path, true, null, false);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", tab, false);
            targetTabs.Items.CollectionChanged += (_, e) =>
            {
                if (e.NewItems is not null) File.WriteAllText(path, "new");
            };
            await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.Contains("old paused data", log.VisibleLogText.Text);
            Assert.Equal(path, Assert.Single((await StorageService.OpenDefault().LoadSessionAsync())!.Tabs).Path);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task PausedTransferChecksFilteredRowsOutsideTheSourcePage() => HeadlessTests.RunAsync(async profile =>
    {
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var path = Path.Combine(profile, "filtered.log");
        var padding = string.Concat(Enumerable.Repeat("Info padding\n", 200));
        var text = padding + "Error old\n" + padding;
        await File.WriteAllTextAsync(path, text);
        var window = await OpenAsync();
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", path, true, null, false);
            var tab = ActiveTab(window);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", tab, false);
            log.OpenInlineLevelFilter();
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text?.Contains("Error old") == true);
            await File.WriteAllTextAsync(path, text.Replace("old", "new") + "Info appended\n");
            await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            Assert.Same(tab, Assert.Single(Tabs(window)));
            Assert.Contains("Error old", log.VisibleLogText.Text);
            await File.WriteAllTextAsync(path, text.Replace("\nError old", " Error old") + "Info appended\n");
            await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id));
            await File.WriteAllTextAsync(path, text + "Info appended\n");
            await CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
            Assert.Empty(Tabs(window));
        }
        finally { await CloseAsync(window); }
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    [InlineData(true, true, true)]
    public Task RepeatedHandoffKeepsTheEditedPrimaryRevision(bool closeAgain, bool restart = false,
        bool editSource = false) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var primary = await OpenAsync();
        MainWindow? owner = null, child = null;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "owner");
            owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "old");
            var key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            child = await DetachAsync(owner);
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            await CloseAsync(child);
            var history = (List<SessionTab>)Field(primary, "_closedTabs");
            await CallAsync(primary, "RestoreClosedAsync", Assert.Single(history, tab => tab.SearchDraftId == key));
            var editor = Read<TextEditor>(ActiveTab(primary), "Editor");
            Assert.Equal("old", editor.Text);
            editor.Document.Text = "new";
            if (closeAgain) await CallAsync(primary, "CloseTabAsync", ActiveTab(primary));
            await CallAsync(primary, "SaveSessionAsync");
            if (restart)
            {
                // Recreate startup from the checkpoints before normal shutdown can reconcile them.
                if (editSource)
                {
                    var original = (List<SessionTab>)Field(owner, "_closedTabs");
                    await CallAsync(owner, "RestoreClosedAsync", Assert.Single(original, tab => tab.SearchDraftId == key));
                    Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = "independent";
                    await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
                    await CallAsync(owner, "SaveSessionAsync");
                }
                var snapshot = Path.Combine(profile, "snapshot");
                foreach (var path in Directory.GetFiles(profile, "*", SearchOption.AllDirectories))
                {
                    var copy = Path.Combine(snapshot, Path.GetRelativePath(profile, path));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(path, copy);
                }
                await CloseAsync(owner);
                await CloseAsync(primary);
                Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
                storage = StorageService.OpenDefault();
                primary = await OpenAsync();
                owner = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(owner, "_restoreFinished"));
                await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            }
            await CloseAsync(owner);
            await CloseAsync(primary);
            var state = (await storage.LoadSessionAsync())!;
            var revisions = new List<string?>();
            foreach (var saved in state.Tabs.Concat(state.ClosedTabs ?? []).Where(tab => tab.SearchDraftId == key))
                revisions.Add(await storage.LoadDraftAsync(saved));
            Assert.Equal(editSource ? new[] { "independent", "new" } : new[] { "new" }, revisions.Order());
        }
        finally
        {
            if (child is { IsVisible: true }) await CloseAsync(child);
            if (owner is { IsVisible: true }) await CloseAsync(owner);
            if (primary.IsVisible) await CloseAsync(primary);
            Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile);
        }
    });

    [Fact]
    public Task MatchingLocalIdAndContentDoNotMergeDifferentFiles() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var a = Path.Combine(profile, "a.txt");
        var b = Path.Combine(profile, "b.txt");
        await File.WriteAllTextAsync(a, "source A");
        await File.WriteAllTextAsync(b, "source B");
        var older = await storage.SaveClosedDraftAsync(new SessionTab(2, a, TextEncodingKind.Utf8)
            { SearchDraftId = Guid.NewGuid() }, "same edit");
        await storage.SaveSessionAsync(new([], [older]));
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var primary = await OpenAsync();
        MainWindow? detached = null;
        try
        {
            await CallAsync(primary, "OpenPathAsync", b, false, null);
            var tab = ActiveTab(primary);
            Assert.Equal(older.Id, Read<long>(tab, "Id"));
            Read<TextEditor>(tab, "Editor").Document.Text = "same edit";
            Invoke(primary, "NewTab", "stay");
            detached = await DetachAsync(primary, tab);
            await CloseAsync(detached);
            await CloseAsync(primary);
            var state = (await storage.LoadSessionAsync())!;
            foreach (var path in new[] { a, b })
                Assert.Equal("same edit", await storage.LoadDraftAsync(Assert.Single(state.ClosedTabs!, item => item.Path == path)));
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LastTabDetachedAgainKeepsItsCheckpointDiscoverable(bool switchOwner) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var other = await new WorkspaceCatalogStore(profile).CreateAsync("other");
        var primary = await OpenAsync();
        MainWindow? owner = null, child = null;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "old");
            owner = await DetachAsync(primary);
            if (switchOwner) Invoke(owner, "NewTab", "second");
            child = await DetachAsync(owner);
            if (switchOwner)
            {
                await CallAsync(owner, "SwitchWorkspaceAsync", other.Id);
                Assert.Equal(other.Id, Field(owner, "_workspaceId"));
                await CloseAsync(owner);
            }
            await HeadlessTests.WaitForAsync(() => !owner.IsVisible);
            Read<TextEditor>(ActiveTab(child), "Editor").Document.Text = "new";
            await CallAsync(child, "SaveSessionAsync");
            var catalog = new WorkspaceCatalogStore(profile);
            var id = (string)Field(owner, "_windowId");
            var workspace = (await catalog.LoadAsync()).WindowAssignments[id];
            Assert.Equal(WorkspaceCatalogStore.DefaultWorkspaceId, workspace);
            var store = StorageService.OpenWorkspace(profile, workspace, id);
            Assert.Equal("new", await store.LoadDraftAsync(Assert.Single((await store.LoadSessionAsync())!.Tabs)));
            await CloseAsync(child);
            Assert.DoesNotContain(id, (await catalog.LoadAsync()).WindowAssignments.Keys);
        }
        finally
        {
            if (child is { IsVisible: true }) await CloseAsync(child);
            if (owner is { IsVisible: true }) await CloseAsync(owner);
            await CloseAsync(primary);
        }
    });

    private static async Task<MainWindow> DetachAsync(MainWindow source, object? tab = null)
    {
        await CallAsync(source, "OpenTabWindow", tab ?? ActiveTab(source), null);
        var window = Assert.IsType<MainWindow>(source.FindOtherWindow());
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        return window;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public Task FileDetachedWhileRecentWriteIsPendingRetriesOnlyFailedWrites(bool fail, bool reopenAndForget = false) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var path = Path.Combine(profile, "retry.txt");
        await File.WriteAllTextAsync(path, "needle");
        var saved = new SessionTab(42, path, TextEncodingKind.Utf8, Stamp: await DocumentFiles.GetStampAsync(path));
        await storage.SaveSessionAsync(new([], [saved]));
        var primary = await OpenAsync();
        MainWindow? detached = null;
        try
        {
            Invoke(primary, "NewTab", "stay");
            var recent = Path.Combine(storage.RootDirectory, "recent-files.json");
            await File.WriteAllTextAsync(recent, "[]");
            var gate = (SemaphoreSlim)Field(Field(primary, "_storage"), "_recentGate");
            using (fail ? File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                var history = (List<SessionTab>)Field(primary, "_closedTabs");
                await gate.WaitAsync();
                Task restore;
                try
                {
                    restore = CallAsync(primary, "RestoreClosedAsync", Assert.Single(history));
                    await HeadlessTests.WaitForAsync(() => history.Count == 0);
                    Assert.False(restore.IsCompleted);
                    detached = await DetachAsync(primary);
                }
                finally { gate.Release(); }
                await restore;
            }
            if (reopenAndForget)
            {
                Assert.Empty(await storage.GetRecentFilesAsync());
                await CallAsync(primary, "OpenPathAsync", path, false, null);
            }
            if (!fail || reopenAndForget)
            {
                Assert.Equal(path, Assert.Single(await storage.GetRecentFilesAsync()).Path);
                await CallAsync(primary, "ShowHomeAsync");
                await CallAsync(primary, "ForgetRecentFileAsync", path);
            }
            Assert.Empty(await storage.GetRecentFilesAsync());
            await CallAsync(detached, "ShowHomeAsync");
            if (fail && !reopenAndForget) Assert.Equal(path, Assert.Single(await storage.GetRecentFilesAsync()).Path);
            else Assert.Empty(await storage.GetRecentFilesAsync());
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            await CloseAsync(primary);
        }
    });

    [Fact]
    public Task HomeInDetachedWindowOutlivesTheOriginalRecentWrite() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        var path = Path.Combine(profile, "moved.txt");
        await File.WriteAllTextAsync(path, "edited");
        var saved = new SessionTab(42, path, TextEncodingKind.Utf8, Stamp: await DocumentFiles.GetStampAsync(path));
        await storage.SaveSessionAsync(new([], [saved]));
        var primary = await OpenAsync();
        MainWindow? detached = null;
        try
        {
            var gate = (SemaphoreSlim)Field(Field(primary, "_storage"), "_recentGate");
            var closeGate = Read<SemaphoreSlim>(Field(primary, "_workspace"), "CloseGate");
            var history = (List<SessionTab>)Field(primary, "_closedTabs");
            Task restore, home;
            await gate.WaitAsync();
            try
            {
                restore = CallAsync(primary, "RestoreClosedAsync", Assert.Single(history));
                await HeadlessTests.WaitForAsync(() => history.Count == 0);
                Assert.False(restore.IsCompleted);
                await closeGate.WaitAsync();
                try
                {
                    detached = await DetachAsync(primary);
                    home = CallAsync(detached, "ShowHomeAsync");
                    Assert.False(home.IsCompleted);
                }
                finally { closeGate.Release(); }
                await HeadlessTests.WaitForAsync(() => !primary.IsVisible);
            }
            finally { gate.Release(); }
            try { await restore; }
            catch (OperationCanceledException) when (!primary.IsVisible) { }
            await home;
            Assert.Equal(path, Assert.Single(await storage.GetRecentFilesAsync()).Path);
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Theory]
    [InlineData(false, "confirm-old")]
    [InlineData(true, "confirm-old")]
    [InlineData(false, "cancel")]
    [InlineData(false, "confirm-current")]
    [InlineData(true, "restore-old")]
    public Task HistoryActionAppliesOnlyToDisplayedRevision(bool named, string command) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var workspace = named ? (await new WorkspaceCatalogStore(profile).CreateAsync("A")).Id : WorkspaceCatalogStore.DefaultWorkspaceId;
        var primary = await OpenAsync();
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "owner");
            var owner = await DetachAsync(primary);
            if (named)
            {
                await CallAsync(owner, "SwitchWorkspaceAsync", workspace);
                Invoke(owner, "NewTab", "anchor");
            }
            Invoke(owner, "NewTab", "OLD");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
            storage = Read<StorageService>(primary, "SessionStorage");
            var old = History(primary);
            Assert.Equal("OLD", await storage.LoadDraftAsync(old));
            await CallAsync(owner, "RestoreClosedAsync", History(owner));
            Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = "NEW";
            var child = await DetachAsync(owner);
            var before = command is "confirm-old" or "cancel";
            Task? pending = null;
            if (before) pending = await ShowConfirmationAsync(old, "OLD");
            await CloseAsync(child);
            var updated = History(primary);
            Assert.Equal(old.Id, updated.Id);
            Assert.Equal("NEW", await storage.LoadDraftAsync(updated));
            if (command == "restore-old")
            {
                await CallAsync(primary, "RestoreClosedAsync", old);
                Assert.DoesNotContain(Tabs(primary), tab => Read<Guid>(tab, "SearchDraftId") == key);
            }
            else
            {
                pending ??= await ShowConfirmationAsync(updated, "NEW");
                var button = command == "cancel" ? "Отмена" : "Удалить";
                Assert.Single(primary.OwnedWindows).GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, button))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await pending;
            }
        }
        finally
        {
            foreach (var dialog in primary.OwnedWindows.ToArray()) dialog.Close();
            while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
            await CloseAsync(primary);
        }
        primary = await OpenAsync();
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
            storage = Read<StorageService>(primary, "SessionStorage");
            if (command == "confirm-current") Assert.DoesNotContain((List<SessionTab>)Field(primary, "_closedTabs"), t => t.SearchDraftId == key);
            else Assert.Equal("NEW", await storage.LoadDraftAsync(History(primary)));
            Assert.DoesNotContain(await storage.DraftArchive.GetEntriesAsync(), e => e.Tab.SearchDraftId == key);
        }
        finally { await CloseAsync(primary); }

        SessionTab History(MainWindow window) => Assert.Single((List<SessionTab>)Field(window, "_closedTabs"), t => t.SearchDraftId == key);

        async Task<Task> ShowConfirmationAsync(SessionTab item, string title)
        {
            var deleting = CallAsync(primary, "ForgetClosedTabAsync", item);
            await HeadlessTests.WaitForAsync(() => primary.OwnedWindows.Count == 1);
            var dialog = Assert.Single(primary.OwnedWindows);
            dialog.UpdateLayout();
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains(title, StringComparison.Ordinal) == true);
            return deleting;
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task FailedArchiveAcknowledgementDoesNotReplayAcceptedDraft(bool closed, bool delete) =>
        HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1
        });
        var snapshot = Path.Combine(profile, "before-autosave");
        var primary = await OpenAsync();
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "original");
            key = Read<Guid>(ActiveTab(primary), "SearchDraftId");
            var owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "archive");
            var archived = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
            await ArchiveHistoryAsync(owner, archived, "archive");
            if (closed)
            {
                await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
                Invoke(owner, "NewTab", "");
            }
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var source = Read<StorageService>(owner, "SessionStorage");
            var target = Read<StorageService>(primary, "SessionStorage");
            using (File.Open(Path.Combine(source.RootDirectory, "drafts-archive", "index.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await FailCloseAsync(owner);
                ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
                Assert.Null(Assert.Single(await source.DraftArchive.GetEntriesAsync()).DeliveredTo);
                Assert.Equal(archived, Assert.Single(await target.DraftArchive.GetEntriesAsync()).Tab.SearchDraftId);
            }
            var accepted = Assert.Single((List<SessionTab>)Field(primary, "_closedTabs"), t => t.SearchDraftId == key);
            Assert.Equal("original", await target.LoadDraftAsync(accepted));
            if (delete) await DeleteHistoryAsync(primary, accepted);
            else
            {
                await CallAsync(primary, "RestoreClosedAsync", accepted);
                Read<TextEditor>(ActiveTab(primary), "Editor").Document.Text = "edited";
                await CallAsync(primary, "CloseTabAsync", ActiveTab(primary));
                await CallAsync(primary, "SaveSessionAsync");
            }
            CopyProfile(profile, snapshot);
        }
        finally { await CloseAfterFailureAsync(primary); }

        var restored = await RetryFromSnapshotAsync(profile, snapshot);
        var state = (await restored.LoadSessionAsync())!;
        var matching = state.Tabs.Concat(state.ClosedTabs ?? []).Where(t => t.SearchDraftId == key);
        var texts = await Task.WhenAll(matching.Select(t => restored.LoadDraftAsync(t)));
        Assert.Equal(delete ? Array.Empty<string>() : ["edited"], texts);
        Assert.DoesNotContain(await restored.DraftArchive.GetEntriesAsync(), e => e.Tab.SearchDraftId == key);
    });

    [Fact]
    public async Task AcknowledgementRetiresTheBatchFromBothReceiverCheckpoints()
    {
        using var folder = new TempDirectory();
        var storage = StorageService.OpenForTesting(folder.Path);
        var tab = new SessionTab(7, null, TextEncodingKind.Utf8) { SearchDraftId = Guid.NewGuid() };
        var delivery = new DraftDelivery(Guid.NewGuid(), Guid.Empty, new()
        {
            [3] = new(null, new DraftHandoff(0, null, tab.Id, tab.SearchDraftId))
        });
        var readers = new Dictionary<long, Func<TextReader>> { [tab.Id] = () => new StringReader("accepted") };
        var received = await storage.SaveSessionWithDraftReadersAsync(new SessionState([], [tab]), readers, delivery: delivery);
        // A save between acceptance and acknowledgement copies the pending batch into both manifests.
        var saved = await storage.SaveSessionAsync(received);
        Assert.Contains(delivery.Id, saved.PendingHandoffs!.Keys);
        await storage.ClearPendingHandoffAsync(delivery.Id, default);
        Assert.Null((await storage.LoadSessionAsync())!.PendingHandoffs);
        File.Delete(Path.Combine(storage.RootDirectory, "session", "latest.json"));
        var fallback = (await StorageService.OpenForTesting(folder.Path).LoadSessionAsync())!;
        Assert.Null(fallback.PendingHandoffs);
        Assert.Equal(received.AcceptedHandoffs, fallback.AcceptedHandoffs);
        Assert.Equal("accepted", await storage.LoadDraftAsync(Assert.Single(fallback.ClosedTabs!)));
    }

    [Fact]
    public async Task ChangedDraftStreamCannotCommitAReceiptForTheExpectedRevision()
    {
        using var folder = new TempDirectory();
        var storage = StorageService.OpenForTesting(folder.Path);
        var tab = new SessionTab(7, null, TextEncodingKind.Utf8) { SearchDraftId = Guid.NewGuid() };
        var expected = await storage.SaveClosedDraftAsync(tab, "expected");
        var delivery = new DraftDelivery(Guid.NewGuid(), Guid.Empty, new()
        {
            [3] = new(null, new DraftHandoff(0, null, tab.Id, tab.SearchDraftId, expected.DraftSha256))
        });
        var readers = new Dictionary<long, Func<TextReader>> { [tab.Id] = () => new StringReader("changed") };
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.SaveSessionWithDraftReadersAsync(
            new SessionState([], [tab]), readers, delivery: delivery));
        Assert.False(storage.HasSessionCheckpoint);
    }

    [Theory]
    [InlineData("delete", false)]
    [InlineData("edit", false)]
    [InlineData("none", true)]
    [InlineData("delete", true)]
    [InlineData("rollback", true)]
    [InlineData("rollback", false)]
    [InlineData("archive-source", false)]
    [InlineData("cleanup", true)]
    [InlineData("independent", false)]
    public Task FailedDraftAcknowledgementRetriesOnlyUnacceptedRevisions(string action, bool archiveOld) =>
        HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1
        });
        var snapshot = Path.Combine(profile, "before-autosave");
        var primary = await OpenAsync();
        Guid key, first;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "");
            var owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "old");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var source = Read<StorageService>(owner, "SessionStorage");
            var target = Read<StorageService>(primary, "SessionStorage");
            var old = History(primary, key);
            if (archiveOld) await ArchiveHistoryAsync(primary, key, "old");
            await EditAsync(owner, "new");
            // Include a first transfer without a predecessor in the same commit.
            Invoke(owner, "NewTab", "first");
            first = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
            ((DispatcherTimer)Field(primary, "_checkpoint")).Stop();
            await BlockDraftAcknowledgementAsync(owner, source, target);
            var persisted = (await source.LoadSessionAsync())!;
            var original = Assert.Single(persisted.ClosedTabs!, tab => tab.SearchDraftId == key);
            Assert.Equal("new", await source.LoadDraftAsync(original));
            Assert.Equal(old.DraftSha256, persisted.DestinationHandoffs![original.Id].SentSha256);
            Assert.Equal("new", await target.LoadDraftAsync(History(primary, key)));
            Assert.Equal("first", await target.LoadDraftAsync(History(primary, first)));
            if (archiveOld) Assert.Single(await target.DraftArchive.GetEntriesAsync(), e => e.Tab.SearchDraftId == key);
            if (action != "rollback")
            {
                await DeleteHistoryAsync(primary, History(primary, first));
                if (action is "delete" or "archive-source") await DeleteHistoryAsync(primary, History(primary, key));
                if (action is "edit" or "independent") await EditAsync(primary, "edited");
                if (action == "independent") await EditAsync(owner, "third");
                if (action == "archive-source") await ArchiveHistoryAsync(owner, key, "new");
            }
            CopyProfile(profile, snapshot, action == "rollback" ? Path.Combine(target.RootDirectory, "session", "latest.json") : null);
        }
        finally { await CloseAfterFailureAsync(primary); }

        var restored = await RetryWithInterruptionAsync(profile, snapshot, action);
        var state = (await restored.LoadSessionAsync())!;
        Assert.Null(state.PendingHandoffs);
        var tabs = state.Tabs.Concat(state.ClosedTabs ?? []).ToArray();
        var texts = await Task.WhenAll(tabs.Where(t => t.SearchDraftId == key).Select(t => restored.LoadDraftAsync(t)));
        string[] expected = action switch
        {
            "delete" or "archive-source" => [], "edit" => ["edited"], "independent" => ["edited", "third"], _ => ["new"]
        };
        Assert.Equal(expected, texts.Order());
        Assert.DoesNotContain(await restored.DraftArchive.GetEntriesAsync(), e => e.Tab.SearchDraftId == key || e.Tab.SearchDraftId == first);
        if (action == "rollback") Assert.Equal("first", await restored.LoadDraftAsync(Assert.Single(tabs, t => t.SearchDraftId == first)));
        else Assert.DoesNotContain(tabs, t => t.SearchDraftId == first);

        static SessionTab History(MainWindow window, Guid id) =>
            Assert.Single((List<SessionTab>)Field(window, "_closedTabs"), t => t.SearchDraftId == id);

        async Task EditAsync(MainWindow window, string text)
        {
            await CallAsync(window, "RestoreClosedAsync", History(window, key));
            Read<TextEditor>(ActiveTab(window), "Editor").Document.Text = text;
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "SaveSessionAsync");
        }
    });

    [Theory]
    [InlineData("delete", false, false)]
    [InlineData("delete", true, false)]
    [InlineData("edit", false, true)]
    [InlineData("edit", true, true)]
    [InlineData("keep", true, true)]
    [InlineData("rollback-target", true, true)]
    public Task SenderFallbackRespectsTheReceivingCheckpoint(string action, bool rollbackSender, bool replace) =>
        CheckSenderRecoveryAsync(action, rollbackSender, replace, archive: false, block: false);

    [Theory]
    [InlineData("replace", false, false)]
    [InlineData("replace", true, false)]
    [InlineData("independent", true, false)]
    [InlineData("delete", false, true)]
    [InlineData("delete", true, true)]
    [InlineData("edit", false, true)]
    [InlineData("edit", true, true)]
    [InlineData("replace", true, true)]
    [InlineData("rollback-target", true, false)]
    [InlineData("copy", true, false)]
    [InlineData("after-restart", true, true)]
    [InlineData("locked-zip", true, true)]
    public Task RestoredSenderKeepsTheTransferredRevision(string action, bool archive, bool block) =>
        CheckSenderRecoveryAsync(action, rollbackSender: false, replace: true, archive, block);

    private static Task CheckSenderRecoveryAsync(string action, bool rollbackSender, bool replace, bool archive, bool block) =>
        HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1
        });
        var snapshot = Path.Combine(profile, "handoff-retry");
        var workspace = WorkspaceCatalogStore.DefaultWorkspaceId;
        var sent = replace ? "new" : "old";
        var primary = await OpenAsync();
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "");
            var owner = await DetachAsync(primary);
            ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
            ((DispatcherTimer)Field(primary, "_checkpoint")).Stop();
            Invoke(owner, "NewTab", "old");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            if (replace)
            {
                await CallAsync(owner, "RestoreClosedAsync", Entry(owner));
                Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = sent;
                if (block) await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
                else await CloseAsync(await DetachAsync(owner));
            }
            await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
            var source = Read<StorageService>(owner, "SessionStorage");
            var target = Read<StorageService>(primary, "SessionStorage");
            if (block) await BlockDraftAcknowledgementAsync(owner, source, target);
            var committed = (await source.LoadSessionAsync())!;
            var original = Entry(owner);
            Assert.NotEqual(Guid.Empty, committed.OutgoingHandoff);
            Assert.Equal(!block, original.DraftSha256 == committed.DestinationHandoffs![original.Id].SentSha256);
            Assert.Equal(block, (await target.LoadSessionAsync())!.PendingHandoffs?.ContainsKey(committed.OutgoingHandoff) == true);
            Assert.Equal(sent, await target.LoadDraftAsync(Entry(primary)));
            if (action is "delete" or "copy" or "after-restart" or "locked-zip") await DeleteHistoryAsync(primary, Entry(primary));
            if (action is "edit" or "independent") await ReopenAsync(primary, "edited");
            if (action == "copy")
            {
                // Even a ZIP with identical local number, document and bytes can be an explicit import.
                var other = StorageService.OpenForTesting(Path.Combine(profile, "other"));
                var duplicate = await other.SaveClosedDraftAsync(original, sent);
                var copy = await other.DraftArchive.ArchiveAsync(duplicate, other.GetDraftPath(duplicate)!);
                await other.DraftArchive.CopyEntryToAsync(copy, source.DraftArchive);
                await ReopenAsync(owner, sent, viaArchive: true);
                Assert.Equal(2, History(owner).Count(t => t.SearchDraftId == key));
            }
            else if (action != "after-restart" && (block || archive || action == "replace"))
            {
                await ReopenAsync(owner, action is "delete" or "edit" ? sent : "third", archive);
                Assert.Equal(archive, original.Id != Entry(owner).Id);
            }
            static string Latest(StorageService storage) => Path.Combine(storage.RootDirectory, "session", "latest.json");
            CopyProfile(profile, snapshot, rollbackSender ? Latest(source) : action == "rollback-target" ? Latest(target) : null);
            if (rollbackSender)
            {
                var cold = StorageService.OpenWorkspace(snapshot, workspace, (string)Field(owner, "_windowId"));
                var fallback = (await cold.LoadSessionAsync())!;
                Assert.False(cold.LoadedLatestCheckpoint);
                Assert.False(cold.CheckpointReadBlocked);
                Assert.Equal(committed.OutgoingHandoff, fallback.OutgoingHandoff);
                Assert.Equal(sent, await cold.LoadDraftAsync(Assert.Single(fallback.ClosedTabs!, t => t.SearchDraftId == key)));
            }
            if (action == "rollback-target")
            {
                var cold = StorageService.OpenWorkspace(snapshot, workspace, WorkspaceCatalogStore.PrimaryWindowId);
                if (rollbackSender) File.Delete(Latest(cold));
                var fallback = (await cold.LoadSessionAsync())!;
                Assert.Equal("old", await cold.LoadDraftAsync(Assert.Single(fallback.ClosedTabs!, t => t.SearchDraftId == key)));
            }
        }
        finally { await CloseAfterFailureAsync(primary); }

        if (action == "after-restart")
        {
            Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
            try
            {
                primary = await OpenAsync();
                try
                {
                    var owner = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                    await HeadlessTests.WaitForAsync(() => (bool)Field(owner, "_restoreFinished"));
                    await ReopenAsync(owner, sent, viaArchive: true);
                    var next = Path.Combine(profile, "after-restore");
                    CopyProfile(snapshot, next);
                    snapshot = next;
                }
                finally { await CloseAfterFailureAsync(primary); }
            }
            finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }
        }
        var restored = await RetryFromSnapshotAsync(profile, snapshot);
        var state = (await restored.LoadSessionAsync())!;
        Assert.Null(state.PendingHandoffs);
        Assert.DoesNotContain(await restored.DraftArchive.GetEntriesAsync(), e => e.Tab.SearchDraftId == key);
        var tabs = state.Tabs.Concat(state.ClosedTabs ?? []).Where(t => t.SearchDraftId == key);
        var texts = await Task.WhenAll(tabs.Select(t => restored.LoadDraftAsync(t)));
        string[] expected = action switch
        {
            "delete" or "after-restart" => [], "edit" => ["edited"], "independent" => ["edited", "third"],
            "replace" or "locked-zip" => ["third"], "rollback-target" when archive => ["third"], _ => [sent]
        };
        Assert.Equal(expected, texts.Order());
        Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            primary = await OpenAsync();
            try
            {
                Assert.Null(primary.FindOtherWindow());
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                var reopened = new List<string>();
                while (History(primary).FirstOrDefault()?.SearchDraftId == key && reopened.Count <= expected.Length)
                {
                    await CallAsync(primary, "RestoreLastClosedAsync");
                    reopened.Add(Read<TextEditor>(ActiveTab(primary), "Editor").Text);
                }
                Assert.Equal(expected, reopened.Order());
            }
            finally { await CloseAsync(primary); }
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }

        static List<SessionTab> History(MainWindow window) => (List<SessionTab>)Field(window, "_closedTabs");
        SessionTab Entry(MainWindow window) => Assert.Single(History(window), t => t.SearchDraftId == key);

        async Task ReopenAsync(MainWindow window, string text, bool viaArchive = false)
        {
            if (viaArchive)
            {
                if (action != "copy") await ArchiveHistoryAsync(window, key, sent);
                var storage = Read<StorageService>(window, "SessionStorage");
                var entry = Assert.Single(await storage.DraftArchive.GetEntriesAsync());
                using var locked = action == "locked-zip"
                    ? File.OpenRead(Path.Combine(storage.RootDirectory, "drafts-archive", entry.Id + ".zip")) : null;
                await CallAsync(window, "RestoreArchivedDraftAsync", storage, entry);
                if (locked is null) Assert.Empty(await storage.DraftArchive.GetEntriesAsync());
                else Assert.Equal(entry.Id, Assert.Single(await storage.DraftArchive.GetEntriesAsync()).Id);
            }
            else await CallAsync(window, "RestoreClosedAsync", Entry(window));
            Assert.Equal(key, Read<Guid>(ActiveTab(window), "SearchDraftId"));
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Assert.Equal(sent, editor.Text);
            if (text != sent) editor.Document.Text = text;
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "SaveSessionAsync");
        }
    });

    [Theory]
    [InlineData("history")]
    [InlineData("restore")]
    [InlineData("twice")]
    [InlineData("edit")]
    [InlineData("import")]
    [InlineData("rearchive")]
    [InlineData("sender-zip")]
    [InlineData("retry")]
    public Task RestoredReceiverReplacesOnlyTheLocalPredecessor(string action) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1
        });
        var snapshot = Path.Combine(profile, "receiver-retry");
        var workspace = WorkspaceCatalogStore.DefaultWorkspaceId;
        var primary = await OpenAsync();
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "");
            var owner = await DetachAsync(primary);
            ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
            ((DispatcherTimer)Field(primary, "_checkpoint")).Stop();
            Invoke(owner, "NewTab", "OLD");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
            var source = Read<StorageService>(owner, "SessionStorage");
            var target = Read<StorageService>(primary, "SessionStorage");
            var original = Entry(primary);
            var receipt = (await source.LoadSessionAsync())!.DestinationHandoffs![Entry(owner).Id];
            Assert.Equal(original.Id, receipt.DestinationId);
            Assert.Equal(original.DraftSha256, receipt.SentSha256);
            for (var i = 0; i < (action == "twice" ? 2 : 1); i++)
            {
                if (action == "history") await CallAsync(primary, "RestoreClosedAsync", original);
                else
                {
                    if (action == "import")
                    {
                        await DeleteHistoryAsync(primary, original);
                        var other = StorageService.OpenForTesting(Path.Combine(profile, "other"));
                        var copy = await other.SaveClosedDraftAsync(original, "OLD");
                        var zip = await other.DraftArchive.ArchiveAsync(copy, other.GetDraftPath(copy)!);
                        await other.DraftArchive.CopyEntryToAsync(zip, target.DraftArchive);
                    }
                    else await ArchiveHistoryAsync(primary, key, "OLD");
                    var entry = Assert.Single(await target.DraftArchive.GetEntriesAsync());
                    await CallAsync(primary, "RestoreArchivedDraftAsync", target, entry);
                    Assert.Empty(await target.DraftArchive.GetEntriesAsync());
                }
                var editor = Read<TextEditor>(ActiveTab(primary), "Editor");
                Assert.Equal("OLD", editor.Text);
                if (action == "edit") editor.Document.Text = "PEER";
                await CallAsync(primary, "CloseTabAsync", ActiveTab(primary));
                await CallAsync(primary, "SaveSessionAsync");
                Assert.Equal(action != "history", Entry(primary).Id != original.Id);
            }
            if (action == "rearchive") await ArchiveHistoryAsync(primary, key, "OLD");
            await CallAsync(owner, "RestoreClosedAsync", Entry(owner));
            Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = "NEW";
            await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
            await CallAsync(owner, "SaveSessionAsync");
            if (action == "sender-zip") await ArchiveHistoryAsync(owner, key, "NEW");
            if (action == "retry")
            {
                using (File.Open(Path.Combine(target.RootDirectory, "session", "session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    await FailCloseAsync(owner);
                Assert.Equal("OLD", await target.LoadDraftAsync(Entry(primary)));
                Assert.Equal("NEW", await source.LoadDraftAsync(Entry(owner)));
            }
            CopyProfile(profile, snapshot);
        }
        finally { await CloseAfterFailureAsync(primary); }

        var cold = await RetryFromSnapshotAsync(profile, snapshot);
        var state = (await cold.LoadSessionAsync())!;
        Assert.DoesNotContain(state.Tabs, tab => tab.SearchDraftId == key);
        var stored = await Task.WhenAll(state.ClosedTabs!.Where(tab => tab.SearchDraftId == key).Select(tab => cold.LoadDraftAsync(tab)));
        var entries = await cold.DraftArchive.GetEntriesAsync();
        if (action == "sender-zip")
        {
            Assert.Equal("NEW", await cold.DraftArchive.ReadPreviewAsync(Assert.Single(entries), default));
            Assert.Empty(stored);
            return;
        }
        Assert.Empty(entries);
        string[] expected = action switch { "edit" => ["NEW", "PEER"], "import" => ["NEW", "OLD"], _ => ["NEW"] };
        Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            primary = await OpenAsync();
            try
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                var reopened = new List<string>();
                while (History(primary).FirstOrDefault()?.SearchDraftId == key && reopened.Count <= expected.Length)
                {
                    await CallAsync(primary, "RestoreLastClosedAsync");
                    reopened.Add(Read<TextEditor>(ActiveTab(primary), "Editor").Text);
                }
                Assert.Equal(stored, reopened);
                Assert.Equal(expected, reopened);
            }
            finally { await CloseAsync(primary); }
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }

        static List<SessionTab> History(MainWindow window) => (List<SessionTab>)Field(window, "_closedTabs");
        SessionTab Entry(MainWindow window) => Assert.Single(History(window), tab => tab.SearchDraftId == key);
    });

    [Theory]
    [InlineData("history", true)]
    [InlineData("archive", true)]
    [InlineData("archive", false)]
    [InlineData("restore", true)]
    [InlineData("restore", false)]
    [InlineData("edit", false)]
    [InlineData("retry", false)]
    public Task RolledBackReceiverTracksTheReplacedRevisionAcrossRenumbering(string action, bool sendZip) =>
        HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1
        });
        var snapshot = Path.Combine(profile, "renumber");
        var workspace = WorkspaceCatalogStore.DefaultWorkspaceId;
        var primary = await OpenAsync();
        Guid key;
        SessionTab old;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "");
            var owner = await DetachAsync(primary);
            ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
            ((DispatcherTimer)Field(primary, "_checkpoint")).Stop();
            Invoke(owner, "NewTab", "OLD");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
            var target = Read<StorageService>(primary, "SessionStorage");
            var source = Read<StorageService>(owner, "SessionStorage");
            var first = Entry(primary);
            await ArchiveHistoryAsync(primary, key, "OLD");
            await RestoreOldAsync(target);
            old = Entry(primary);
            Assert.NotEqual(first.Id, old.Id);
            Assert.Equal(first.Id, old.LocalArchiveOriginId);
            await CallAsync(owner, "RestoreClosedAsync", Entry(owner));
            Editor(owner).Document.Text = "MIDDLE";
            await CloseAsync(await DetachAsync(owner));
            Assert.Equal("MIDDLE", await target.LoadDraftAsync(Entry(primary)));
            var receipt = (await source.LoadSessionAsync())!.DestinationHandoffs![Entry(owner).Id];
            Assert.Equal(old.Id, receipt.DestinationId);
            Assert.Equal(old.DraftSha256, receipt.ReplacedSha256);
            await CallAsync(owner, "RestoreClosedAsync", Entry(owner));
            Editor(owner).Document.Text = "NEW";
            await CloseAndSaveAsync(owner);
            CopyProfile(profile, snapshot, Path.Combine(target.RootDirectory, "session", "latest.json"));
        }
        finally { await CloseAfterFailureAsync(primary); }

        Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            primary = await OpenAsync();
            try
            {
                var owner = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(owner, "_restoreFinished"));
                if (sendZip) await ArchiveHistoryAsync(owner, key, "NEW");
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                var target = Read<StorageService>(primary, "SessionStorage");
                Assert.Equal(old.Id, Entry(primary).Id);
                Assert.Equal("OLD", await target.LoadDraftAsync(Entry(primary)));
                Invoke(primary, "NewTab", "SENTINEL");
                await CloseAndSaveAsync(primary);
                if (action != "history") await ArchiveHistoryAsync(primary, key, "OLD");
                if (action is "restore" or "edit" or "retry")
                {
                    await RestoreOldAsync(target, edit: action == "edit");
                    Assert.NotEqual(old.Id, Entry(primary).Id);
                    Assert.Equal(old.LocalArchiveOriginId, Entry(primary).LocalArchiveOriginId);
                }
                if (action == "retry")
                {
                    using (File.Open(Path.Combine(target.RootDirectory, "session", "session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        await FailCloseAsync(owner);
                    Assert.Equal("OLD", await target.LoadDraftAsync(Entry(primary)));
                }
            }
            finally { await CloseAfterFailureAsync(primary); }

            var cold = StorageService.OpenDefault();
            var state = (await cold.LoadSessionAsync())!;
            Assert.DoesNotContain(state.Tabs, tab => tab.SearchDraftId == key);
            var stored = await Task.WhenAll(state.ClosedTabs!.Select(tab => cold.LoadDraftAsync(tab)));
            var entries = await cold.DraftArchive.GetEntriesAsync();
            if (sendZip) Assert.Equal("NEW", await cold.DraftArchive.ReadPreviewAsync(Assert.Single(entries), default));
            else Assert.Empty(entries);
            string[] expected = sendZip ? ["SENTINEL"] : action == "edit" ? ["NEW", "PEER", "SENTINEL"] : ["NEW", "SENTINEL"];
            Assert.Equal(expected, stored);
            primary = await OpenAsync();
            try
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                var history = (List<SessionTab>)Field(primary, "_closedTabs");
                foreach (var text in expected)
                {
                    var count = history.Count;
                    primary.KeyPress(Key.T, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.T, "t");
                    await HeadlessTests.WaitForAsync(() => history.Count < count && (int)Field(primary, "_closedTabRestoreOperations") == 0);
                    Assert.Equal(text, Editor(primary).Text);
                }
                Assert.Empty(history);
            }
            finally { await CloseAsync(primary); }
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }

        SessionTab Entry(MainWindow window) => Assert.Single((List<SessionTab>)Field(window, "_closedTabs"), t => t.SearchDraftId == key);
        static TextEditor Editor(MainWindow window) => Read<TextEditor>(ActiveTab(window), "Editor");
        static async Task CloseAndSaveAsync(MainWindow window)
        {
            await CallAsync(window, "CloseTabAsync", ActiveTab(window));
            await CallAsync(window, "SaveSessionAsync");
        }
        async Task RestoreOldAsync(StorageService target, bool edit = false)
        {
            await CallAsync(primary, "RestoreArchivedDraftAsync", target, Assert.Single(await target.DraftArchive.GetEntriesAsync()));
            Assert.Empty(await target.DraftArchive.GetEntriesAsync());
            Assert.Equal("OLD", Editor(primary).Text);
            if (edit) Editor(primary).Document.Text = "PEER";
            await CloseAndSaveAsync(primary);
        }
    });

    private static async Task BlockDraftAcknowledgementAsync(MainWindow owner, StorageService source, StorageService target)
    {
        // Stop between the source checkpoint and the receiving commit, at the predecessor lookup.
        var gate = (SemaphoreSlim)Field(target.DraftArchive, "_gate");
        await gate.WaitAsync();
        FileStream? block = null;
        try
        {
            try
            {
                owner.Close();
                await HeadlessTests.WaitForAsync(() => Field(gate, "m_asyncHead") is not null);
                block = File.Open(Path.Combine(source.RootDirectory, "session", "session.lock"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => !(bool)Field(owner, "_closing") || !owner.IsVisible);
            Assert.True(owner.IsVisible);
            ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
            Assert.StartsWith("Не удалось записать сессию.", owner.FindControl<TextBlock>("StatusText")!.Text);
        }
        finally { block?.Dispose(); }
    }

    [Theory]
    [InlineData(false, "index")]
    [InlineData(true, "index")]
    [InlineData(true, "old-zip")]
    public Task ArchivedPredecessorCleanupRetriesAfterCommit(bool fromArchive, string blocked) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var snapshot = Path.Combine(profile, "before-cleanup");
        Guid key;
        string copyId;
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1
        });
        var primary = await OpenAsync();
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "");
            var owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "old");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            var target = Read<StorageService>(primary, "SessionStorage");
            await ArchiveHistoryAsync(primary, key, "old");
            var old = Assert.Single(await target.DraftArchive.GetEntriesAsync());
            // An explicit workspace copy can carry the same tab number, document and bytes.
            var other = StorageService.OpenForTesting(Path.Combine(profile, "other"));
            var duplicate = await other.SaveClosedDraftAsync(old.Tab, "old");
            var copy = await other.DraftArchive.ArchiveAsync(duplicate, other.GetDraftPath(duplicate)!);
            copyId = copy.Id;
            await other.DraftArchive.CopyEntryToAsync(copy, target.DraftArchive);
            await CallAsync(owner, "RestoreClosedAsync", Assert.Single((List<SessionTab>)Field(owner, "_closedTabs"), t => t.SearchDraftId == key));
            Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = "new";
            await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
            if (fromArchive) await ArchiveHistoryAsync(owner, key, "new");

            var file = blocked == "index" ? "index.json" : old.Id + ".zip";
            using (File.Open(Path.Combine(target.RootDirectory, "drafts-archive", file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await FailCloseAsync(owner);
                ((DispatcherTimer)Field(owner, "_checkpoint")).Stop();
                var entries = await target.DraftArchive.GetEntriesAsync();
                Assert.Equal("old", await target.DraftArchive.ReadPreviewAsync(Assert.Single(entries, e => e.Id == old.Id), default));
                if (fromArchive) Assert.Equal(blocked == "old-zip", entries.Any(e => e.DisplayName == "new"));
                else
                {
                    var accepted = Assert.Single((await target.LoadSessionAsync())!.ClosedTabs!, t => t.SearchDraftId == key);
                    Assert.Equal("new", await target.LoadDraftAsync(accepted));
                    await DeleteHistoryAsync(primary, accepted);
                }
            }
            CopyProfile(profile, snapshot);
        }
        finally { await CloseAfterFailureAsync(primary); }
        var restored = await RetryFromSnapshotAsync(profile, snapshot);
        var state = (await restored.LoadSessionAsync())!;
        Assert.DoesNotContain(state.Tabs.Concat(state.ClosedTabs ?? []), t => t.SearchDraftId == key);
        var remaining = await restored.DraftArchive.GetEntriesAsync();
        Assert.Equal("old", await restored.DraftArchive.ReadPreviewAsync(Assert.Single(remaining, e => e.Id == copyId), default));
        var transferred = remaining.Where(e => e.Id != copyId);
        if (fromArchive) Assert.Equal("new", await restored.DraftArchive.ReadPreviewAsync(Assert.Single(transferred), default));
        else Assert.Empty(transferred);
    });

    private static async Task CloseAfterFailureAsync(MainWindow primary)
    {
        while (primary.FindOtherWindow() is { } window)
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
        await CloseAsync(primary);
    }

    private static Task<StorageService> RetryFromSnapshotAsync(string profile, string snapshot) =>
        RetryWithInterruptionAsync(profile, snapshot, null);

    private static async Task<StorageService> RetryWithInterruptionAsync(string profile, string snapshot, string? action)
    {
        Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            var primary = await OpenAsync();
            try
            {
                var owner = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(owner, "_restoreFinished"));
                if (action is "rollback" or "edit")
                {
                    // A distinct sender can advance the receiver's sequence, even on a rolled-back branch.
                    Invoke(primary, "NewTab", "stay");
                    Invoke(primary, "NewTab", "unrelated");
                    var key = Read<Guid>(ActiveTab(primary), "SearchDraftId");
                    await CallAsync(primary, "OpenTabWindow", ActiveTab(primary), null);
                    var other = Assert.Single(Read<List<MainWindow>>(Field(primary, "_workspace"), "Windows"),
                        window => window != primary && window != owner);
                    await HeadlessTests.WaitForAsync(() => (bool)Field(other, "_restoreFinished"));
                    await CloseAsync(other);
                    var target = StorageService.OpenDefault();
                    var sent = Assert.Single((await target.LoadSessionAsync())!.ClosedTabs!, tab => tab.SearchDraftId == key);
                    Assert.Equal("unrelated", await target.LoadDraftAsync(sent));
                }
                await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
                if (action == "cleanup")
                {
                    // Interrupt removal of the temporary receipt after the sender acknowledged it.
                    var target = StorageService.OpenDefault();
                    var session = Path.Combine(target.RootDirectory, "session");
                    var checkpoint = await File.ReadAllTextAsync(Path.Combine(session, "latest.json"));
                    using var block = File.Open(Path.Combine(session, checkpoint, "manifest.json"),
                        FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await FailCloseAsync(owner);
                    Assert.Single((await target.LoadSessionAsync())!.PendingHandoffs!);
                }
                owner.Close();
                await HeadlessTests.WaitForAsync(() => !owner.IsVisible);
                return StorageService.OpenDefault();
            }
            finally { await CloseAsync(primary); }
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }
    }

    private static async Task ArchiveHistoryAsync(MainWindow window, Guid key, string text)
    {
        var history = (List<SessionTab>)Field(window, "_closedTabs");
        var item = Assert.Single(history, t => t.SearchDraftId == key);
        history[history.IndexOf(item)] = item with { ClosedAtMs = DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds() };
        await CallAsync(window, "HandleIdleUnloadTimerTickAsync");
        Assert.DoesNotContain(history, tab => tab.SearchDraftId == key);
        var zip = Read<StorageService>(window, "SessionStorage").DraftArchive;
        Assert.Equal(text, await zip.ReadPreviewAsync(Assert.Single(await zip.GetEntriesAsync(), e => e.Tab.SearchDraftId == key), default));
    }

    private static async Task FailCloseAsync(MainWindow owner)
    {
        owner.Close();
        await HeadlessTests.WaitForAsync(() => !owner.IsVisible || owner.FindControl<TextBlock>("StatusText")?.Text?
            .StartsWith("Не удалось записать сессию.", StringComparison.Ordinal) == true);
        Assert.True(owner.IsVisible);
    }

    private static async Task DeleteHistoryAsync(MainWindow primary, SessionTab tab)
    {
        var deleting = CallAsync(primary, "ForgetClosedTabAsync", tab);
        await HeadlessTests.WaitForAsync(() => primary.OwnedWindows.Count == 1);
        var dialog = Assert.Single(primary.OwnedWindows);
        dialog.UpdateLayout();
        dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Удалить"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await deleting;
    }

    private static void CopyProfile(string profile, string snapshot, string? skip = null)
    {
        foreach (var file in Directory.GetFiles(profile, "*", SearchOption.AllDirectories))
        {
            if (file == skip) continue;
            var copy = Path.Combine(snapshot, Path.GetRelativePath(profile, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    [Theory]
    [InlineData(true, "zip")]
    [InlineData(false, "zip")]
    [InlineData(true, "session")]
    [InlineData(false, "session")]
    [InlineData(true, "session", "restore")]
    [InlineData(false, "session", "edit")]
    [InlineData(true, "session", "delete")]
    [InlineData(false, "session", "restart")]
    [InlineData(false, "receipt")]
    [InlineData(false, "receipt", "delete")]
    [InlineData(true, "receipt", "edit")]
    [InlineData(false, "receipt", "restart")]
    public Task ArchivedRevisionReplacesHistoryOnlyAfterVerifiedCopy(bool named, string blocked, string? action = null) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1, ShowArchivedDrafts = true
        });
        var space = named ? (await new WorkspaceCatalogStore(profile).CreateAsync("A")).Id : WorkspaceCatalogStore.DefaultWorkspaceId;
        var primary = await OpenAsync();
        var snapshot = Path.Combine(profile, "before-retry");
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            // Empty anchors exclude unrelated live transfers before the ZIP commit.
            Invoke(primary, "NewTab", "");
            var owner = await DetachAsync(primary);
            if (named) await CallAsync(owner, "SwitchWorkspaceAsync", space);
            Invoke(owner, "NewTab", "");
            Invoke(owner, "NewTab", "OLD");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            await CloseAsync(await DetachAsync(owner));
            await CallAsync(primary, "SwitchWorkspaceAsync", space);
            var target = Read<StorageService>(primary, "SessionStorage");
            var source = Read<StorageService>(owner, "SessionStorage");
            var history = (List<SessionTab>)Field(owner, "_closedTabs");
            await CallAsync(owner, "RestoreClosedAsync", Assert.Single(history, t => t.SearchDraftId == key));
            Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = "NEW";
            await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
            var index = history.FindIndex(t => t.SearchDraftId == key);
            history[index] = history[index] with { ClosedAtMs = DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds() };
            await CallAsync(owner, "HandleIdleUnloadTimerTickAsync");
            var entry = Assert.Single(await source.DraftArchive.GetEntriesAsync(), e => e.Tab.SearchDraftId == key);
            using (blocked switch
            {
                "zip" => File.Open(Path.Combine(source.RootDirectory, "drafts-archive", entry.Id + ".zip"), FileMode.Open, FileAccess.ReadWrite, FileShare.None),
                "session" => File.Open(Path.Combine(target.RootDirectory, "session", "session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None),
                "receipt" => File.Open(Path.Combine(source.RootDirectory, "drafts-archive", "index.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite),
                _ => throw new ArgumentOutOfRangeException(nameof(blocked))
            })
            {
                await FailCloseAsync(owner);
                Assert.Equal("OLD", await target.LoadDraftAsync(Assert.Single((await target.LoadSessionAsync())!.ClosedTabs!, t => t.SearchDraftId == key)));
                Assert.Equal(blocked != "zip", (await target.DraftArchive.GetEntriesAsync()).Any(e => e.Id == entry.Id));
                var original = Assert.Single(await source.DraftArchive.GetEntriesAsync(), e => e.Id == entry.Id);
                Assert.Equal(blocked == "session", original.DeliveredTo is not null);
            }
            if (action is not null)
            {
                var delivered = Assert.Single(await target.DraftArchive.GetEntriesAsync(), e => e.Id == entry.Id);
                if (action == "delete") await CallAsync(primary, "RemoveArchivedDraftAsync", target, delivered);
                else
                {
                    await CallAsync(primary, "RestoreArchivedDraftAsync", target, delivered);
                    var editor = Read<TextEditor>(ActiveTab(primary), "Editor");
                    Assert.Equal("NEW", editor.Text);
                    if (action != "restore") editor.Document.Text = "LATEST";
                    await CallAsync(primary, "SaveSessionAsync");
                }
                Assert.DoesNotContain(await target.DraftArchive.GetEntriesAsync(), e => e.Id == entry.Id);
                if (action == "restart") CopyProfile(profile, snapshot);
            }
            owner.Close();
            await HeadlessTests.WaitForAsync(() => !owner.IsVisible);
            Assert.DoesNotContain((List<SessionTab>)Field(primary, "_closedTabs"), t => t.SearchDraftId == key);
        }
        finally { await CloseAfterFailureAsync(primary); }
        if (action == "restart") Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            primary = await OpenAsync();
            try
            {
                if (action == "restart")
                {
                    var recovered = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                    await HeadlessTests.WaitForAsync(() => (bool)Field(recovered, "_restoreFinished"));
                    await CloseAsync(recovered);
                }
                await CallAsync(primary, "SwitchWorkspaceAsync", space);
                var target = Read<StorageService>(primary, "SessionStorage");
                Assert.DoesNotContain((List<SessionTab>)Field(primary, "_closedTabs"), t => t.SearchDraftId == key);
                var copies = (await target.DraftArchive.GetEntriesAsync()).Where(e => e.Tab.SearchDraftId == key);
                if (action is null)
                {
                    await CallAsync(primary, "RestoreArchivedDraftAsync", target, Assert.Single(copies));
                    Assert.Equal("NEW", Read<TextEditor>(ActiveTab(primary), "Editor").Text);
                }
                else
                {
                    var open = (await target.LoadSessionAsync())!.Tabs.Where(t => t.SearchDraftId == key);
                    if (action == "delete") Assert.Empty(open);
                    else Assert.Equal(action == "restore" ? "NEW" : "LATEST", await target.LoadDraftAsync(Assert.Single(open)));
                    Assert.Empty(copies);
                }
            }
            finally { await CloseAsync(primary); }
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }
    });

    [Theory]
    [InlineData("first", false, true)]
    [InlineData("first", true, false)]
    [InlineData("first", true, true)]
    [InlineData("replace", false, true)]
    [InlineData("replace", true, false)]
    [InlineData("replace", true, true)]
    [InlineData("edit-fallback", true, true)]
    [InlineData("edit-primary", true, true)]
    [InlineData("delete", false, true)]
    [InlineData("delete", true, false)]
    [InlineData("delete", true, true)]
    [InlineData("delete", false, true, true)]
    [InlineData("delete", true, true, true)]
    [InlineData("edit-primary", false, true, true)]
    [InlineData("edit-primary", true, true, true)]
    [InlineData("first", false, true, true)]
    [InlineData("first", true, true, true)]
    [InlineData("delete", true, true, true, true)]
    [InlineData("first", true, true, true, true)]
    [InlineData("retry", false, true)]
    [InlineData("retry-independent", false, true)]
    [InlineData("edit-source", false, true)]
    [InlineData("edit-source", false, true, true)]
    [InlineData("edit-source", false, false, true, true)]
    [InlineData("retry", false, true, true)]
    [InlineData("retry-independent", false, true, true)]
    [InlineData("replace", true, true, true)]
    [InlineData("replace", false, true, true)]
    [InlineData("edit-fallback", true, true, true)]
    [InlineData("replace", true, true, false, false, true)]
    [InlineData("replace", true, true, true, true, true)]
    [InlineData("replace", false, true, false, false, true)]
    [InlineData("replace", false, true, true, true, true)]
    [InlineData("edit-fallback", true, true, false, false, true)]
    [InlineData("edit-fallback", true, true, true, true, true)]
    [InlineData("replace", true, true, false, false, true, true)]
    [InlineData("replace", true, true, true, true, true, true)]
    [InlineData("edit-fallback", true, true, true, true, true, true)]
    public Task HandoffReceiptsSurviveOnlyCommittedRevisions(string action, bool loseLatest, bool saveOther,
        bool archive = false, bool archiveBeforeSnapshot = false, bool thirdRevision = false, bool archiveFallback = false) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Empty, ArchiveClosedDraftAfterMinutes = 1, ShowArchivedDrafts = true
        });
        var retry = action is "retry" or "retry-independent";
        var sourceEdited = retry || action is "edit-source" or "replace" or "edit-fallback";
        var sourceText = sourceEdited ? "second-revision" : "borrowed";
        var primary = await OpenAsync();
        MainWindow? owner = null, child = null;
        var snapshot = Path.Combine(profile, "handoff");
        var workspace = WorkspaceCatalogStore.DefaultWorkspaceId;
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "owner");
            owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "borrowed");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            child = await DetachAsync(owner);
            await CloseAsync(child);
            var session = Path.Combine(storage.RootDirectory, "session");
            Assert.False(File.Exists(Path.Combine(session, "previous.json")));
            var sent = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.SearchDraftId == key);
            Assert.Equal("borrowed", await storage.LoadDraftAsync(sent));
            if (action == "retry-independent")
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                await EditPrimaryAsync();
            }
            if (sourceEdited)
            {
                await CallAsync(owner, "RestoreClosedAsync", History(owner));
                Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = sourceText;
                if (action == "edit-source")
                {
                    await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
                    await CallAsync(owner, "SaveSessionAsync");
                }
                else child = await DetachAsync(owner);
                if (retry)
                {
                    using var locked = File.Open(Path.Combine(session, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    child.Close();
                    await HeadlessTests.WaitForAsync(() => child.FindControl<TextBlock>("StatusText")?.Text?
                        .StartsWith("Не удалось записать сессию.", StringComparison.Ordinal) == true);
                    Assert.True(child.IsVisible);
                }
                else if (action != "edit-source") await CloseAsync(child);
                var latest = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.SearchDraftId == key);
                var expected = action switch { "retry" or "edit-source" => "borrowed", "retry-independent" => "primary-edit", _ => "second-revision" };
                Assert.Equal(expected, await storage.LoadDraftAsync(latest));
                if (thirdRevision)
                {
                    await CallAsync(owner, "RestoreClosedAsync", History(owner));
                    sourceText = "third-revision";
                    Read<TextEditor>(ActiveTab(owner), "Editor").Document.Text = sourceText;
                    await CallAsync(owner, "CloseTabAsync", ActiveTab(owner));
                    await CallAsync(owner, "SaveSessionAsync");
                }
            }
            if (action == "edit-primary")
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                await EditPrimaryAsync();
                Invoke(primary, "NewTab", "later");
                await CallAsync(primary, "SaveSessionAsync");
            }
            if (action == "delete")
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                await DeleteHistoryAsync(primary, History(primary));
                Assert.DoesNotContain((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.SearchDraftId == key);
            }
            var source = StorageService.OpenWorkspace(profile, workspace, (string)Field(owner, "_windowId"));
            var saved = (await source.LoadSessionAsync())!;
            if (!retry && action != "edit-source" && !thirdRevision) Assert.True(saved.ClosedDraftMappingsConfirmed);
            var original = Assert.Single(saved.ClosedTabs!, tab => tab.SearchDraftId == key);
            if (thirdRevision)
            {
                Assert.Null(saved.DetachedDrafts![original.Id]);
                var second = saved.DestinationHandoffs![original.Id];
                Assert.Equal(sent.DraftSha256, second.ReplacedSha256);
                Assert.NotEqual(original.DraftSha256, second.SentSha256);
            }
            if (retry || action == "edit-source")
            {
                Assert.Null(saved.DetachedDrafts![original.Id]);
                var previous = saved.DestinationHandoffs![original.Id];
                Assert.Equal(sent.Id, previous.DestinationId);
                Assert.Equal(sent.DraftSha256, previous.SentSha256);
                Assert.NotEqual(original.DraftSha256, previous.SentSha256);
            }
            Assert.Equal(sourceText, await source.LoadDraftAsync(original));
            if (archiveBeforeSnapshot) await ArchiveHistoryAsync(owner, key, sourceText);
            CopyProfile(profile, snapshot, loseLatest ? Path.Combine(session, "latest.json") : null);
        }
        finally
        {
            if (child is { IsVisible: true })
            {
                // The previous error stays in the status bar while the retry is in flight.
                child.Close();
                await HeadlessTests.WaitForAsync(() => !child.IsVisible);
            }
            if (owner is { IsVisible: true }) await CloseAsync(owner);
            await CloseAsync(primary);
        }

        Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            storage = StorageService.OpenDefault();
            if (loseLatest)
            {
                var fallback = (await storage.LoadSessionAsync())?.ClosedTabs ?? [];
                if (action is "replace" or "edit-fallback" or "edit-primary")
                    Assert.Equal(action == "edit-primary" ? "primary-edit" : "borrowed",
                        await storage.LoadDraftAsync(Assert.Single(fallback, tab => tab.SearchDraftId == key)));
                else Assert.DoesNotContain(fallback, tab => tab.SearchDraftId == key);
            }
            primary = await OpenAsync();
            try
            {
                var restored = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(restored, "_restoreFinished"));
                if (archive && !archiveBeforeSnapshot) await ArchiveHistoryAsync(restored, key, sourceText);
                if (saveOther)
                {
                    await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                    if (action == "edit-fallback") await EditPrimaryAsync();
                    Invoke(primary, "NewTab", "unrelated");
                    await CallAsync(primary, "SaveSessionAsync");
                    if (archiveFallback) await ArchiveHistoryAsync(primary, key, action == "edit-fallback" ? "primary-edit" : "borrowed");
                }
            }
            finally
            {
                while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
                await CloseAsync(primary);
            }
            primary = await OpenAsync();
            try
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", workspace);
                var matching = ((List<SessionTab>)Field(primary, "_closedTabs")).Where(tab => tab.SearchDraftId == key);
                var texts = await Task.WhenAll(matching.Select(tab => storage.LoadDraftAsync(tab)));
                var copyArchive = archive && (thirdRevision || retry || action == "edit-source" || loseLatest && action is "first" or "replace" or "edit-fallback");
                string[] expected = action switch
                {
                    "delete" => [],
                    "edit-primary" => ["primary-edit"],
                    "edit-fallback" when archiveFallback => [],
                    "edit-fallback" or "retry-independent" when copyArchive => ["primary-edit"],
                    _ when copyArchive => [],
                    "edit-fallback" or "retry-independent" => ["primary-edit", sourceText],
                    "replace" or "retry" or "edit-source" => [sourceText],
                    _ => ["borrowed"]
                };
                Assert.Equal(expected, texts.Order());
                var archives = (await storage.DraftArchive.GetEntriesAsync()).Where(entry => entry.Tab.SearchDraftId == key);
                var archived = await Task.WhenAll(archives.Select(entry => storage.DraftArchive.ReadPreviewAsync(entry, default)));
                string[] expectedArchive = archiveFallback && action == "edit-fallback" ? ["primary-edit", sourceText]
                    : copyArchive ? [sourceText] : [];
                Assert.Equal(expectedArchive, archived.Order());
            }
            finally { await CloseAsync(primary); }
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }

        SessionTab History(MainWindow window) => Assert.Single((List<SessionTab>)Field(window, "_closedTabs"), t => t.SearchDraftId == key);

        async Task EditPrimaryAsync()
        {
            await CallAsync(primary, "RestoreClosedAsync", History(primary));
            Read<TextEditor>(ActiveTab(primary), "Editor").Document.Text = "primary-edit";
            await CallAsync(primary, "CloseTabAsync", ActiveTab(primary));
            await CallAsync(primary, "SaveSessionAsync");
        }
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public Task CrashRestoresDetachedDraft(bool loseLatest, bool closeOwnerFirst, bool intermediate = false) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        await storage.SaveSessionAsync(new SessionState([]));
        var third = await new WorkspaceCatalogStore(profile).CreateAsync("third");
        var other = await new WorkspaceCatalogStore(profile).CreateAsync("other");
        var primary = await OpenAsync();
        MainWindow? owner = null, child = null;
        var snapshot = Path.Combine(profile, "snapshot");
        Guid key;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "owner");
            owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "borrowed");
            key = Read<Guid>(ActiveTab(owner), "SearchDraftId");
            child = await DetachAsync(owner);
            if (loseLatest)
            {
                await CloseAsync(child);
                var sent = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.SearchDraftId == key);
                Assert.Equal("borrowed", await storage.LoadDraftAsync(sent));
                Assert.True(File.Exists(Path.Combine(storage.RootDirectory, "session", "previous.json")));
            }
            else
            {
                if (intermediate)
                {
                    await CallAsync(child, "SwitchWorkspaceAsync", third.Id);
                    Assert.Equal(third.Id, Field(child, "_workspaceId"));
                }
                await CallAsync(owner, "SwitchWorkspaceAsync", other.Id);
                Assert.Equal(other.Id, Field(owner, "_workspaceId"));
                if (intermediate)
                    await CallAsync(child, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
                Invoke(owner, "NewTab", "new workspace");
                await CallAsync(owner, "SaveSessionAsync");
                Read<TextEditor>(ActiveTab(child), "Editor").Document.Text = "updated";
                await CallAsync(child, "SaveSessionAsync");
            }
            var latest = Path.Combine(storage.RootDirectory, "session", "latest.json");
            foreach (var path in Directory.GetFiles(profile, "*", SearchOption.AllDirectories))
            {
                if (loseLatest && path == latest) continue;
                var copy = Path.Combine(snapshot, Path.GetRelativePath(profile, path));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(path, copy);
            }
        }
        finally
        {
            if (child is { IsVisible: true }) await CloseAsync(child);
            if (owner is { IsVisible: true }) await CloseAsync(owner);
            await CloseAsync(primary);
        }

        Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot);
        try
        {
            primary = await OpenAsync();
            try
            {
                var restored = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(restored, "_restoreFinished"));
                if (loseLatest && intermediate)
                {
                    await CallAsync(primary, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
                    Invoke(primary, "NewTab", "unrelated");
                    await CallAsync(primary, "SaveSessionAsync");
                }
                if (!loseLatest)
                {
                    var tab = Assert.Single(Tabs(restored), item => Read<Guid>(item, "SearchDraftId") == key);
                    Invoke(restored, "Select", tab);
                    await HeadlessTests.WaitForAsync(() => Read<TextEditor?>(tab, "Editor") is not null);
                    Assert.Equal("updated", Read<TextEditor>(tab, "Editor").Text);
                    var current = Assert.IsType<MainWindow>(restored.FindOtherWindow());
                    await HeadlessTests.WaitForAsync(() => (bool)Field(current, "_restoreFinished"));
                    Assert.Equal(other.Id, Field(current, "_workspaceId"));
                    Assert.Equal("new workspace", Read<TextEditor>(ActiveTab(current), "Editor").Text);
                    if (closeOwnerFirst) await CloseAsync(current);
                }
            }
            finally
            {
                while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
                await CloseAsync(primary);
            }
            storage = StorageService.OpenDefault();
            var saved = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!, tab => tab.SearchDraftId == key);
            Assert.Equal(loseLatest ? "borrowed" : "updated", await storage.LoadDraftAsync(saved));
        }
        finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ClosingBorrowerReassignsOwnerToRemainingWorkspace(bool assignedFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var other = await catalog.CreateAsync("other");
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var primary = await OpenAsync();
        MainWindow? owner = null, first = null, second = null;
        try
        {
            Invoke(primary, "NewTab", "stay");
            Invoke(primary, "NewTab", "owner");
            owner = await DetachAsync(primary);
            Invoke(owner, "NewTab", "first");
            first = await DetachAsync(owner);
            await CallAsync(owner, "SwitchWorkspaceAsync", other.Id);
            Invoke(owner, "NewTab", "other owner");
            Invoke(owner, "NewTab", "second");
            second = await DetachAsync(owner);
            var id = (string)Field(owner, "_windowId");
            await CloseAsync(owner);
            var selected = (await catalog.LoadAsync()).WindowAssignments[id];
            var closeSecond = (selected == other.Id) == assignedFirst;
            await CloseAsync(closeSecond ? second : first);
            var remaining = closeSecond ? first : second;
            Read<TextEditor>(ActiveTab(remaining), "Editor").Document.Text = "survivor";
            await CallAsync(remaining, "SaveSessionAsync");
            var assigned = (await catalog.LoadAsync()).WindowAssignments[id];
            Assert.Equal(Field(remaining, "_workspaceId"), assigned);
            var store = StorageService.OpenWorkspace(profile, assigned, id);
            Assert.Equal("survivor", await store.LoadDraftAsync(Assert.Single((await store.LoadSessionAsync())!.Tabs)));
        }
        finally
        {
            if (second is { IsVisible: true }) await CloseAsync(second);
            if (first is { IsVisible: true }) await CloseAsync(first);
            if (owner is { IsVisible: true }) await CloseAsync(owner);
            await CloseAsync(primary);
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

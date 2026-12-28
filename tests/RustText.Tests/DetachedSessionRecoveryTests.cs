using System.Collections;
using System.Reflection;
using Avalonia.Controls;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class DetachedSessionRecoveryTests
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public Task ClosingAnIndependentWindowKeepsItsNewDraftsInTheWorkspace() => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Independent workspace");
        var primary = await OpenWindowAsync();
        MainWindow? second = null;
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", workspace.Id);
            Invoke(primary, "NewTab", "existing note");
            await CallAsync(primary, "OpenWorkspaceWindowAsync", workspace.Id);
            second = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished"));
            Invoke(second, "NewTab", "closed in second window");
            await CallAsync(second, "CloseTabAsync", ActiveTab(second));
            Invoke(second, "NewTab", "open in second window");
            await CloseAsync(second);

            var storage = Assert.IsType<StorageService>(Property(primary, "SessionStorage"));
            var checkpoint = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            Assert.Equal("existing note", await storage.LoadDraftAsync(Assert.Single(checkpoint.Tabs)));
            var texts = await Task.WhenAll(checkpoint.ClosedTabs!.Select(tab => storage.LoadDraftAsync(tab)));
            Assert.Equal(new[] { "closed in second window", "open in second window" }, texts.Order());
            Assert.Single((await new WorkspaceCatalogStore(profile).LoadAsync()).WindowAssignments);
        }
        finally
        {
            if (second is { IsVisible: true }) await CloseAsync(second);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Fact]
    public Task LegacyDestinationReservationIsNotProofOfSuccessfulHandoff() => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var workspace = await catalog.CreateAsync("Legacy");
        var id = "window:" + Guid.NewGuid().ToString("N");
        await catalog.SetWindowWorkspaceAsync(id, workspace.Id);
        var source = StorageService.OpenWorkspace(profile, workspace.Id, id);
        var draft = await source.SaveClosedDraftAsync(new SessionTab(12, null, TextEncodingKind.Utf8)
            { SearchDraftId = Guid.NewGuid() }, "not yet copied");
        await source.SaveSessionAsync(new SessionState([], [draft], DetachedDrafts: new() { [12] = 15 }));
        var primary = await OpenWindowAsync();
        var second = Assert.IsType<MainWindow>(primary.FindOtherWindow());
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished"));
            await CloseAsync(second);
            var target = StorageService.OpenWorkspace(profile, workspace.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var state = Assert.IsType<SessionState>(await target.LoadSessionAsync());
            Assert.Equal("not yet copied", await target.LoadDraftAsync(Assert.Single(state.ClosedTabs!)));
        }
        finally
        {
            if (second.IsVisible) await CloseAsync(second);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Fact]
    public Task ClosingARestoredWindowRecoversOldDraftsFromItsActiveAndParkedWorkspaces() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var catalog = new WorkspaceCatalogStore(profile);
            var active = await catalog.CreateAsync("Active independent");
            var parked = await catalog.CreateAsync("Parked independent");
            var windowId = "window:" + Guid.NewGuid().ToString("N");
            await catalog.SetWindowWorkspaceAsync(windowId, active.Id);
            var activeSource = StorageService.OpenWorkspace(profile, active.Id, windowId);
            var parkedSource = StorageService.OpenWorkspace(profile, parked.Id, windowId);
            await activeSource.SaveSessionAsync(new SessionState([new(11, null, TextEncodingKind.Utf8)]),
                new Dictionary<long, string> { [11] = "unedited draft from older RustText" });
            var archived = await parkedSource.SaveClosedDraftAsync(new SessionTab(12, null, TextEncodingKind.Utf8), "parked archive");
            await parkedSource.DraftArchive.ArchiveAsync(archived, parkedSource.GetDraftPath(archived)!);

            var primary = await OpenWindowAsync();
            var second = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished"));
                // The close event must defer if startup validation has not released the session yet.
                var validating = typeof(MainWindow).GetField("_validatingStartupSession", Private)!;
                validating.SetValue(second, true);
                try
                {
                    second.Close();
                    Assert.True(second.IsVisible);
                    Assert.True((bool)Field(second, "_closeAfterStartupValidation"));
                }
                finally { validating.SetValue(second, false); }

                await CloseAsync(second);
                Assert.DoesNotContain(windowId, (await catalog.LoadAsync()).WindowAssignments.Keys);

                var activeTarget = StorageService.OpenWorkspace(profile, active.Id, WorkspaceCatalogStore.PrimaryWindowId);
                var checkpoint = Assert.IsType<SessionState>(await activeTarget.LoadSessionAsync());
                Assert.Equal("unedited draft from older RustText", await activeTarget.LoadDraftAsync(Assert.Single(checkpoint.ClosedTabs!)));
                var parkedTarget = StorageService.OpenWorkspace(profile, parked.Id, WorkspaceCatalogStore.PrimaryWindowId);
                var entry = Assert.Single(await parkedTarget.DraftArchive.GetEntriesAsync());
                Assert.Equal("parked archive", await parkedTarget.LoadDraftAsync(await parkedTarget.DraftArchive.RestoreAsync(entry)));
            }
            finally
            {
                if (second.IsVisible) await CloseAsync(second);
                await CloseAsync(primary);
            }
        });

    [Fact]
    public Task StoredDraftStaysInItsSourceWhenDraggingAcrossSessionStores() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var target = await new WorkspaceCatalogStore(profile).CreateAsync("Independent target");
            var primary = await OpenWindowAsync();
            MainWindow? destination = null;
            try
            {
                Invoke(primary, "NewTab", "keep source window open");
                var draftText = new string('x', 64 * 1024 + 1);
                Invoke(primary, "NewTab", draftText);
                var draft = ActiveTab(primary);
                await CallAsync(primary, "ToggleLogModeAsync", draft);
                await HeadlessTests.WaitForAsync(() => Property(draft, "Recovery") is SessionTab);
                var stored = Assert.IsType<SessionTab>(Property(draft, "Recovery"));
                var sourceStorage = Assert.IsType<StorageService>(Property(primary, "SessionStorage"));

                await CallAsync(primary, "OpenWorkspaceWindowAsync", target.Id);
                destination = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
                await HeadlessTests.WaitForAsync(() => (bool)Field(destination, "_restoreFinished"));
                Invoke(primary, "TransferTab", draft, destination, Field(destination, "_active"), null);

                Assert.Contains(draft, Tabs(primary));
                Assert.Empty(Tabs(destination));
                Assert.Equal(draftText, await sourceStorage.LoadDraftAsync(stored));
                Assert.Contains("Сохранить копию", primary.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally
            {
                if (destination is { IsVisible: true }) await CloseAsync(destination);
                if (primary.IsVisible) await CloseAsync(primary);
            }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AdditionalTransferredAndNewDraftsInDetachedWindowAreRecoverable(bool closeDetachedFirst) =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string first = "draft used to open detached window";
            const string second = "another draft transferred into detached window";
            const string newDraft = "draft created inside detached window";
            var (primary, source, detached, workspaceId) = await SetUpDetachedWorkspaceAsync(profile, first);
            MainWindow? restarted = null;
            try
            {
                Invoke(source, "NewTab", second);
                Invoke(source, "TransferTab", ActiveTab(source), detached, Field(detached, "_active"), null);
                Invoke(detached, "NewTab", newDraft);
                Assert.Equal(3, Tabs(detached).Count);

                await CloseAsync(closeDetachedFirst ? detached : source);
                await CloseAsync(closeDetachedFirst ? source : detached);
                await CloseAsync(primary);

                restarted = await OpenWindowAsync();
                Assert.Equal(workspaceId, Field(restarted, "_workspaceId"));
                Assert.Null(Invoke(restarted, "FindOtherWindow"));
                var contents = new List<string>();
                foreach (var entry in ClosedTabs(restarted))
                    contents.Add((await RestoreClosedTextAsync(restarted, entry)).Text);
                Assert.Equal(new[] { first, second, newDraft }.Order(), contents.Order());
            }
            finally
            {
                if (restarted is { IsVisible: true }) await CloseAsync(restarted);
                if (detached.IsVisible) await CloseAsync(detached);
                if (source.IsVisible) await CloseAsync(source);
                if (primary.IsVisible) await CloseAsync(primary);
            }
        });

    [Fact]
    public Task ArchivedDetachedDraftAppearsInPrimaryArchiveAfterRestart() =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string draftText = "tracked draft archived before windows close";
            var (primary, source, detached, workspaceId) = await SetUpDetachedWorkspaceAsync(profile, draftText);
            MainWindow? restarted = null;
            try
            {
                var trackedId = (long)Property(ActiveTab(detached), "Id")!;
                await CallAsync(detached, "CloseTabAsync", ActiveTab(detached));
                Invoke(source, "NewTab", "draft from the independent window");
                var otherId = (long)Property(ActiveTab(source), "Id")!;
                await CallAsync(source, "CloseTabAsync", ActiveTab(source));
                var privateHistory = (List<SessionTab>)Field(detached, "_closedTabs");
                var oldClosedAt = DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeMilliseconds();
                for (var i = 0; i < privateHistory.Count; i++)
                    privateHistory[i] = privateHistory[i] with { ClosedAtMs = oldClosedAt };
                await CallAsync(detached, "ArchiveClosedDraftsAsync");
                Assert.Empty(privateHistory);
                var privateStorage = Assert.IsType<StorageService>(Property(detached, "SessionStorage"));
                var entries = await privateStorage.DraftArchive.GetEntriesAsync();
                Assert.Contains(entries, entry => entry.Tab.Id == otherId);
                var original = Assert.Single(entries, entry => entry.Tab.Id == trackedId);

                await CloseAsync(detached);
                await CloseAsync(source);
                await CloseAsync(primary);

                restarted = await OpenWindowAsync();
                Assert.Equal(workspaceId, Field(restarted, "_workspaceId"));
                Assert.Empty(ClosedTabs(restarted));
                var storage = Assert.IsType<StorageService>(Property(restarted, "SessionStorage"));
                var recoveredEntries = await storage.DraftArchive.GetEntriesAsync();
                Assert.Equal(2, recoveredEntries.Count);
                Assert.Contains(recoveredEntries, entry => entry.Tab.Id == otherId);
                var recovered = Assert.Single(recoveredEntries, entry => entry.Tab.Id == trackedId);
                Assert.Equal(original.ClosedAtMs, recovered.ClosedAtMs);
                Assert.Equal(original.ArchivedAtMs, recovered.ArchivedAtMs);
                Assert.Equal(original.Sha256, recovered.Sha256);
                Assert.Equal(draftText, await storage.LoadDraftAsync(await storage.DraftArchive.RestoreAsync(recovered)));
            }
            finally
            {
                if (restarted is { IsVisible: true }) await CloseAsync(restarted);
                if (detached.IsVisible) await CloseAsync(detached);
                if (source.IsVisible) await CloseAsync(source);
                if (primary.IsVisible) await CloseAsync(primary);
            }
        });

    [Fact]
    public Task UpdateRestartKeepsAssignedIndependentDraftReachableWithoutPrimaryDuplicate() =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string draftText = "draft stays in assigned independent session";
            const string otherDraftText = "other independent draft remains available";
            const string latestEdit = " edited after updater restart";
            var (primary, source, detached, workspaceId) = await SetUpDetachedWorkspaceAsync(profile, draftText);
            MainWindow? restarted = null;
            MainWindow? restoredSource = null;
            try
            {
                Invoke(source, "NewTab", otherDraftText);
                var sourceWindowId = (string)Field(source, "_windowId");
                await primary.RestartForUpdateAsync(() => Task.CompletedTask);
                Assert.All(new[] { primary, source, detached }, window => Assert.False(window.IsVisible));

                restarted = await OpenWindowAsync();
                Assert.Equal(workspaceId, Field(restarted, "_workspaceId"));
                restoredSource = Assert.IsType<MainWindow>(Invoke(restarted, "FindOtherWindow"));
                await HeadlessTests.WaitForAsync(() => (bool)Field(restoredSource, "_restoreFinished"));
                Assert.Equal(2, WorkspaceWindows(restarted).Length);
                Assert.Empty(ClosedTabs(restarted));
                foreach (var item in Tabs(restoredSource).ToArray())
                    if (Property(item, "Deferred") is not null)
                        await CallAsync(restoredSource, "ActivateDeferredAsync", item);

                var restoredDraft = Assert.Single(Tabs(restoredSource), item =>
                    Property(item, "Editor") is TextEditor editor && editor.Text == draftText);
                Assert.Contains(Tabs(restoredSource), item =>
                    Property(item, "Editor") is TextEditor editor && editor.Text == otherDraftText);
                var editor = (TextEditor)Property(restoredDraft, "Editor")!;
                editor.Document.Insert(editor.Document.TextLength, latestEdit);

                await CloseAsync(restoredSource);
                restoredSource = null;
                var assignments = await new WorkspaceCatalogStore(profile).LoadAsync();
                Assert.DoesNotContain(sourceWindowId, assignments.WindowAssignments.Keys);

                var texts = new List<string>();
                foreach (var recovered in ClosedTabs(restarted))
                    texts.Add((await RestoreClosedTextAsync(restarted, recovered)).Text);
                Assert.Equal(new[] { draftText + latestEdit, otherDraftText }.Order(), texts.Order());
                Assert.DoesNotContain(WorkspaceWindows(restarted), window => !ReferenceEquals(window, restarted));
            }
            finally
            {
                if (restoredSource is { IsVisible: true }) await CloseAsync(restoredSource);
                if (restarted is { IsVisible: true }) await CloseAsync(restarted);
                if (detached.IsVisible) await CloseAsync(detached);
                if (source.IsVisible) await CloseAsync(source);
                if (primary.IsVisible) await CloseAsync(primary);
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task UpdateRestartRecoversOrphanedDetachedDraftAndRetriesWithoutLoss(
        bool failFirst, bool restoreFirstCopy) => HeadlessTests.RunAsync(async profile =>
    {
        const string draftText = "draft survives orphaned updater restart";
        const string retryEdit = " with an edit after failure";
        var (primary, source, detached, workspaceId) = await SetUpDetachedWorkspaceAsync(profile, draftText);
        MainWindow? restarted = null;
        try
        {
            await CloseAsync(source);
            var sourceWindowId = (string)Field(source, "_windowId");
            var assignmentsAfterSourceClose = await new WorkspaceCatalogStore(profile).LoadAsync();
            // The surviving alias still needs the source checkpoint until the updater commits.
            Assert.Equal(workspaceId, assignmentsAfterSourceClose.WindowAssignments[sourceWindowId]);

            if (failFirst)
            {
                Func<Task> failInstaller = () => Task.FromException(new IOException("Simulated updater start failure"));
                await Assert.ThrowsAsync<IOException>(() => primary.RestartForUpdateAsync(failInstaller));
                Assert.True(primary.IsVisible && primary.IsEnabled);
                Assert.True(detached.IsVisible && detached.IsEnabled);
                Assert.Equal(draftText, ((TextEditor)Property(ActiveTab(detached), "Editor")!).Text);

                var firstCopy = Assert.Single(ClosedTabs(primary));
                if (restoreFirstCopy)
                    Assert.Equal(draftText, (await RestoreClosedTextAsync(primary, firstCopy)).Text);
                var editor = (TextEditor)Property(ActiveTab(detached), "Editor")!;
                editor.Document.Insert(editor.Document.TextLength, retryEdit);
            }

            bool helperRan = false;
            Func<Task> startInstaller = () =>
            {
                helperRan = true;
                return Task.CompletedTask;
            };
            await primary.RestartForUpdateAsync(startInstaller);
            Assert.True(helperRan);
            Assert.False(primary.IsVisible);
            Assert.False(detached.IsVisible);

            restarted = await OpenWindowAsync();
            Assert.Equal(workspaceId, Field(restarted, "_workspaceId"));
            Assert.Null(Invoke(restarted, "FindOtherWindow"));
            Assert.Single(WorkspaceWindows(restarted));

            var expected = failFirst ? draftText + retryEdit : draftText;
            var recovered = Assert.Single(ClosedTabs(restarted));
            Assert.Equal(expected, (await RestoreClosedTextAsync(restarted, recovered)).Text);
            if (restoreFirstCopy)
                Assert.Contains(Tabs(restarted), tab =>
                    Property(tab, "Editor") is TextEditor editor && editor.Text == draftText);
            var assignments = await new WorkspaceCatalogStore(profile).LoadAsync();
            Assert.DoesNotContain(assignments.WindowAssignments.Keys, id => id != WorkspaceCatalogStore.PrimaryWindowId);
        }
        finally
        {
            if (restarted is { IsVisible: true }) await CloseAsync(restarted);
            if (detached.IsVisible) await CloseAsync(detached);
            if (source.IsVisible) await CloseAsync(source);
            if (primary.IsVisible) await CloseAsync(primary);
        }
    });

    [Fact]
    public Task UpdateRestartRefusesUnavailableCachedSessionWithoutClosingWindows() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var catalog = new WorkspaceCatalogStore(profile);
            var cachedWorkspace = await catalog.CreateAsync("Unavailable cached workspace");
            var activeWorkspace = await catalog.CreateAsync("Active workspace");
            var window = await OpenWindowAsync();
            var unavailable = Assert.IsType<HashSet<string>>(Property(Field(window, "_workspace"), "UnavailableSessions"));
            string? unavailableKey = null;
            try
            {
                await CallAsync(window, "SwitchWorkspaceAsync", cachedWorkspace.Id);
                Invoke(window, "NewTab", "draft in cached workspace");
                await CallAsync(window, "SaveSessionAsync");
                await CallAsync(window, "SwitchWorkspaceAsync", activeWorkspace.Id);

                var views = (IDictionary)Field(window, "_workspaceViews");
                var cachedView = views[cachedWorkspace.Id]!;
                var cachedStorage = Assert.IsType<StorageService>(Property(cachedView, "Storage"));
                unavailableKey = Path.GetFullPath(cachedStorage.RootDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
                Assert.True(unavailable.Add(unavailableKey));

                var helperRan = false;
                Func<Task> helper = () =>
                {
                    helperRan = true;
                    return Task.CompletedTask;
                };
                await Assert.ThrowsAsync<IOException>(() => window.RestartForUpdateAsync(helper));

                Assert.False(helperRan);
                Assert.True(window.IsVisible && window.IsEnabled);
                Assert.Equal(activeWorkspace.Id, Field(window, "_workspaceId"));
                var cachedTabs = ((IDictionary)Property(cachedView, "Tabs")!).Values.Cast<object>().ToArray();
                Assert.Single(cachedTabs);
                var checkpoint = Assert.IsType<SessionState>(await cachedStorage.LoadSessionAsync());
                Assert.Equal("draft in cached workspace", await cachedStorage.LoadDraftAsync(Assert.Single(checkpoint.Tabs)));
            }
            finally
            {
                if (unavailableKey is not null) unavailable.Remove(unavailableKey);
                if (window.IsVisible) await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task DetachedDraftFromIndependentWorkspaceWindowMergesIntoPrimarySession(
        bool closeDetachedFirst, bool keepPrimaryWorkspaceLive) => HeadlessTests.RunAsync(async profile =>
    {
        const string canonicalText = "canonical active tab remains";
        const string canonicalEditedText = "canonical active tab remains · unsaved primary edit";
        const string canonicalDraftText = "canonical closed draft remains";
        const string detachedDraftText = "detached secondary draft remains";

        var catalog = new WorkspaceCatalogStore(profile);
        var namedWorkspace = await catalog.CreateAsync("Исходное пространство");
        var otherWorkspace = await catalog.CreateAsync("Проверка без активного первичного окна");
        var primary = await OpenWindowAsync();
        MainWindow? source = null;
        MainWindow? detached = null;
        MainWindow? restarted = null;
        try
        {
            await CallAsync(primary, "SwitchWorkspaceAsync", namedWorkspace.Id);
            Invoke(primary, "NewTab", canonicalText);
            var canonicalTabId = Property(ActiveTab(primary), "Id");
            Invoke(primary, "NewTab", canonicalDraftText);
            var canonicalDraftId = Property(ActiveTab(primary), "Id");
            await CallAsync(primary, "CloseTabAsync", ActiveTab(primary));
            await CallAsync(primary, "SaveSessionAsync");

            await CallAsync(primary, "OpenWorkspaceWindowAsync", namedWorkspace.Id);
            source = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
            await HeadlessTests.WaitForAsync(() => (bool)Field(source, "_restoreFinished"));
            Assert.NotSame(Property(primary, "SessionStorage"), Property(source, "SessionStorage"));

            Invoke(source, "NewTab", detachedDraftText);
            var detachedTabId = Property(ActiveTab(source), "Id");
            Invoke(source, "OpenTabWindow", ActiveTab(source), null);
            detached = Assert.IsType<MainWindow>(Invoke(source, "FindOtherWindow"));
            Assert.Same(Property(source, "SessionStorage"), Property(detached, "SessionStorage"));

            var canonicalTab = Assert.Single(Tabs(primary), tab => Equals(Property(tab, "Id"), canonicalTabId));
            var canonicalEditor = (TextEditor)Property(canonicalTab, "Editor")!;
            canonicalEditor.Document.Insert(canonicalEditor.Document.TextLength, " · unsaved primary edit");
            Assert.True((bool)Property(canonicalTab, "Dirty")!);

            if (!keepPrimaryWorkspaceLive)
            {
                await CloseAsync(primary);
                primary = null!;
            }
            else
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", otherWorkspace.Id);
                await CallAsync(primary, "SwitchWorkspaceAsync", namedWorkspace.Id);
                Assert.Same(Property(source, "SessionStorage"), Property(detached, "SessionStorage"));
            }

            if (closeDetachedFirst)
            {
                await CloseAsync(detached);
                detached = null;
                await CloseAsync(source);
                source = null;
            }
            else
            {
                await CloseAsync(source);
                source = null;
                await CloseAsync(detached);
                detached = null;
            }

            if (primary is { IsVisible: true })
            {
                await CloseAsync(primary);
                primary = null!;
            }
            restarted = await OpenWindowAsync();
            Assert.Null(Invoke(restarted, "FindOtherWindow"));
            Assert.Single(WorkspaceWindows(restarted));

            if (!keepPrimaryWorkspaceLive)
                await CallAsync(restarted, "SwitchWorkspaceAsync", namedWorkspace.Id);

            var activeTabs = Tabs(restarted);
            var restoredCanonicalTab = Assert.Single(activeTabs, tab => Equals(Property(tab, "Id"), canonicalTabId));
            Assert.Equal(canonicalEditedText, ((TextEditor)Property(restoredCanonicalTab, "Editor")!).Text);

            var closed = ClosedTabs(restarted);
            var retainedCanonicalDraft = Assert.Single(closed, tab => Equals(Property(tab, "Id"), canonicalDraftId));
            Assert.Equal(canonicalDraftText, (await RestoreClosedTextAsync(restarted, retainedCanonicalDraft)).Text);
            foreach (var closedTab in ClosedTabs(restarted).ToArray())
                await RestoreClosedTextAsync(restarted, closedTab);

            var restoredTexts = Tabs(restarted)
                .Select(tab => ((TextEditor)Property(tab, "Editor")!).Text)
                .ToArray();
            Assert.Single(restoredTexts, text => text == canonicalDraftText);
            Assert.Single(restoredTexts, text => text == detachedDraftText);
            var restoredDetached = Assert.Single(Tabs(restarted), tab =>
                ((TextEditor)Property(tab, "Editor")!).Text == detachedDraftText);
            Assert.NotEqual(detachedTabId, Property(restoredDetached, "Id"));

            var restoredCatalog = await new WorkspaceCatalogStore(profile).LoadAsync();
            Assert.Equal(namedWorkspace.Id, restoredCatalog.WindowAssignments[WorkspaceCatalogStore.PrimaryWindowId]);
            Assert.DoesNotContain(restoredCatalog.WindowAssignments.Keys, id => id != WorkspaceCatalogStore.PrimaryWindowId);
            Assert.Single(WorkspaceWindows(restarted));
        }
        finally
        {
            if (detached is { IsVisible: true }) await CloseAsync(detached);
            if (source is { IsVisible: true }) await CloseAsync(source);
            if (primary is { IsVisible: true }) await CloseAsync(primary);
            if (restarted is { IsVisible: true }) await CloseAsync(restarted);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DetachedPrimaryWorkspaceDraftSurvivesAtoBtoAAndEitherCloseOrder(bool closeDetachedFirst) =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string anchorText = "primary anchor draft";
            const string detachedText = "primary detached draft";
            var catalog = new WorkspaceCatalogStore(profile);
            var namedWorkspace = await catalog.CreateAsync("Первичное пространство");
            var otherWorkspace = await catalog.CreateAsync("Соседнее пространство");
            var primary = await OpenWindowAsync();
            MainWindow? detached = null;
            MainWindow? restarted = null;
            try
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", namedWorkspace.Id);
                Invoke(primary, "NewTab", anchorText);
                var anchorId = Property(ActiveTab(primary), "Id");
                Invoke(primary, "NewTab", detachedText);
                var detachedId = Property(ActiveTab(primary), "Id");
                Invoke(primary, "OpenTabWindow", ActiveTab(primary), null);
                detached = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));

                var sharedStorage = Property(primary, "SessionStorage");
                Assert.Same(sharedStorage, Property(detached, "SessionStorage"));
                await CallAsync(primary, "SwitchWorkspaceAsync", otherWorkspace.Id);
                await CallAsync(primary, "SwitchWorkspaceAsync", namedWorkspace.Id);
                Assert.Same(sharedStorage, Property(primary, "SessionStorage"));
                Assert.Same(sharedStorage, Property(detached, "SessionStorage"));

                if (closeDetachedFirst)
                {
                    await CloseAsync(detached);
                    detached = null;
                    await CloseAsync(primary);
                    primary = null!;
                }
                else
                {
                    await CloseAsync(primary);
                    primary = null!;
                    await CloseAsync(detached);
                    detached = null;
                }

                restarted = await OpenWindowAsync();
                Assert.Null(Invoke(restarted, "FindOtherWindow"));
                Assert.Single(WorkspaceWindows(restarted));
                var closed = ClosedTabs(restarted);
                var expectedClosedId = closeDetachedFirst ? detachedId : anchorId;
                Assert.Contains(closed, tab => Equals(Property(tab, "Id"), expectedClosedId));
                foreach (var closedTab in ClosedTabs(restarted).ToArray())
                    await RestoreClosedTextAsync(restarted, closedTab);
                var texts = Tabs(restarted).Select(tab => ((TextEditor)Property(tab, "Editor")!).Text).ToArray();
                Assert.Contains(anchorText, texts);
                Assert.Contains(detachedText, texts);
            }
            finally
            {
                if (detached is { IsVisible: true }) await CloseAsync(detached);
                if (primary is { IsVisible: true }) await CloseAsync(primary);
                if (restarted is { IsVisible: true }) await CloseAsync(restarted);
            }
        });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task SnapshotRestoresPrimaryAndBorrowerAfterPrimarySwitch(bool useDefault, bool viaThird, bool closePrimaryFirst) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var catalog = new WorkspaceCatalogStore(profile);
            var sourceId = useDefault ? WorkspaceCatalogStore.DefaultWorkspaceId : (await catalog.CreateAsync("A")).Id;
            var b = await catalog.CreateAsync("B");
            var c = await catalog.CreateAsync("C");
            using var snapshot = new TempDirectory();
            Guid draftId;
            var primary = await OpenWindowAsync();
            try
            {
                if (!useDefault) await CallAsync(primary, "SwitchWorkspaceAsync", sourceId);
                Assert.Equal(sourceId, Field(primary, "_workspaceId"));
                Invoke(primary, "NewTab", "owner");
                Invoke(primary, "NewTab", "borrowed");
                draftId = Assert.IsType<Guid>(Property(ActiveTab(primary), "SearchDraftId"));
                await CallAsync(primary, "OpenTabWindow", ActiveTab(primary), null);
                var borrower = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(borrower, "_restoreFinished"));
                Assert.Same(Property(primary, "SessionStorage"), Property(borrower, "SessionStorage"));
                if (viaThird)
                {
                    await CallAsync(borrower, "SwitchWorkspaceAsync", c.Id);
                    Assert.Equal(c.Id, Field(borrower, "_workspaceId"));
                }
                await CallAsync(primary, "SwitchWorkspaceAsync", b.Id);
                if (viaThird) await CallAsync(borrower, "SwitchWorkspaceAsync", sourceId);
                Invoke(primary, "NewTab", "new workspace");
                Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(borrower), "Editor")).Document.Text = "updated";
                await CallAsync(primary, "SaveSessionAsync");
                await CallAsync(borrower, "SaveSessionAsync");

                // Normal shutdown rewrites both the catalog and the shared checkpoint.
                foreach (var path in Directory.GetFiles(profile, "*", SearchOption.AllDirectories))
                {
                    var copy = Path.Combine(snapshot.Path, Path.GetRelativePath(profile, path));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(path, copy);
                }
            }
            finally
            {
                while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
                await CloseAsync(primary);
            }

            Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", snapshot.Path);
            try
            {
                var storage = StorageService.OpenWorkspace(snapshot.Path, sourceId, WorkspaceCatalogStore.PrimaryWindowId);
                var checkpoint = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
                Assert.Equal("updated", await storage.LoadDraftAsync(Assert.Single(checkpoint.Tabs, tab => tab.SearchDraftId == draftId)));
                var assignments = await new WorkspaceCatalogStore(snapshot.Path).LoadAsync();
                Assert.Equal(b.Id, Assert.Single(assignments.WindowAssignments).Value);
                Assert.Equal(sourceId, Assert.Single(assignments.BorrowedWorkspaces![WorkspaceCatalogStore.PrimaryWindowId]));
                primary = await OpenWindowAsync();
                try
                {
                    Assert.Equal(b.Id, Field(primary, "_workspaceId"));
                    Assert.Equal("new workspace", Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(primary), "Editor")).Text);
                    var borrower = Assert.IsType<MainWindow>(primary.FindOtherWindow());
                    await HeadlessTests.WaitForAsync(() => (bool)Field(borrower, "_restoreFinished"));
                    Assert.Equal(2, WorkspaceWindows(primary).Length);
                    Assert.Equal(sourceId, Field(borrower, "_workspaceId"));
                    var restored = Assert.Single(Tabs(primary).Concat(Tabs(borrower)),
                        tab => Equals(Property(tab, "SearchDraftId"), draftId));
                    var texts = new List<string>();
                    foreach (var tab in Tabs(borrower))
                    {
                        Invoke(borrower, "Select", tab);
                        await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor);
                        texts.Add(((TextEditor)Property(tab, "Editor")!).Text);
                    }
                    Assert.Equal(new[] { "owner", "updated" }, texts.Order());
                    Assert.Equal("updated", Assert.IsAssignableFrom<TextEditor>(Property(restored, "Editor")).Text);
                    if (closePrimaryFirst) await CloseAsync(primary);
                    await CloseAsync(borrower);
                }
                finally
                {
                    while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
                    if (primary.IsVisible) await CloseAsync(primary);
                }

                var saved = await new WorkspaceCatalogStore(snapshot.Path).LoadAsync();
                Assert.Equal(closePrimaryFirst ? sourceId : b.Id, Assert.Single(saved.WindowAssignments).Value);
                Assert.Empty(saved.BorrowedWorkspaces ?? []);
                var state = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
                Assert.Single(state.Tabs.Concat(state.ClosedTabs ?? []), tab => tab.SearchDraftId == draftId);
                var drafts = await Task.WhenAll((closePrimaryFirst ? state.Tabs : state.ClosedTabs!).Select(tab => storage.LoadDraftAsync(tab)));
                Assert.Equal(new[] { "owner", "updated" }, drafts.Order());
                Assert.Empty(closePrimaryFirst ? state.ClosedTabs ?? [] : state.Tabs);
                var other = StorageService.OpenWorkspace(snapshot.Path, b.Id, WorkspaceCatalogStore.PrimaryWindowId);
                Assert.Equal("new workspace", await other.LoadDraftAsync(Assert.Single((await other.LoadSessionAsync())!.Tabs)));
            }
            finally { Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SpecificStartupMountsBorrowedPrimaryCheckpointOnlyOnce(bool useDefault) => HeadlessTests.RunAsync(async profile =>
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var sourceId = useDefault ? WorkspaceCatalogStore.DefaultWorkspaceId : (await catalog.CreateAsync("A")).Id;
        var b = await catalog.CreateAsync("B");
        await catalog.SetWindowWorkspaceAsync(WorkspaceCatalogStore.PrimaryWindowId, b.Id, borrowedWorkspaces: [sourceId]);
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings
        {
            WorkspaceStartupMode = WorkspaceStartupMode.Specific, StartupWorkspaceId = sourceId
        });
        var storage = StorageService.OpenWorkspace(profile, sourceId, WorkspaceCatalogStore.PrimaryWindowId);
        await storage.SaveSessionAsync(new SessionState([new(1, null, TextEncodingKind.Utf8)]),
            new Dictionary<long, string> { [1] = "updated" });
        var primary = await OpenWindowAsync();
        try
        {
            Assert.Single(WorkspaceWindows(primary));
            Assert.Single(Tabs(primary));
            Assert.Equal(sourceId, Field(primary, "_workspaceId"));
            Assert.Equal("updated", Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(primary), "Editor")).Text);
        }
        finally
        {
            while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
            await CloseAsync(primary);
        }
        var saved = await catalog.LoadAsync();
        Assert.Equal(b.Id, saved.WindowAssignments[WorkspaceCatalogStore.PrimaryWindowId]);
        Assert.Empty(saved.BorrowedWorkspaces ?? []);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EmptyStartupDoesNotRemountBorrowedDefault(bool borrowerReturnsFirst) => HeadlessTests.RunAsync(async profile =>
    {
        const string owner = WorkspaceCatalogStore.PrimaryWindowId;
        const string source = WorkspaceCatalogStore.DefaultWorkspaceId;
        var catalog = new WorkspaceCatalogStore(profile);
        var b = await catalog.CreateAsync("B");
        var c = await catalog.CreateAsync("C");
        await catalog.SetWindowWorkspaceAsync(owner, b.Id, borrowedWorkspaces: [source]);
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { WorkspaceStartupMode = WorkspaceStartupMode.Empty });
        var draftId = Guid.NewGuid();
        await storage.SaveSessionAsync(new SessionState([new(1, null, TextEncodingKind.Utf8) { SearchDraftId = draftId }]),
            new Dictionary<long, string> { [1] = "borrowed default" });
        var primary = await OpenWindowAsync();
        try
        {
            Assert.Empty(Tabs(primary));
            var borrower = Assert.IsType<MainWindow>(primary.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(borrower, "_restoreFinished"));
            Assert.Equal("borrowed default", Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(borrower), "Editor")).Text);
            await CallAsync(borrower, "SwitchWorkspaceAsync", c.Id);
            Assert.Equal(c.Id, Field(borrower, "_workspaceId"));
            if (borrowerReturnsFirst) await CallAsync(borrower, "SwitchWorkspaceAsync", source);
            var saved = await catalog.LoadAsync();
            await CallAsync(primary, "SwitchWorkspaceAsync", source);
            if (!borrowerReturnsFirst) await CallAsync(borrower, "SwitchWorkspaceAsync", source);
            Assert.Equal(source, Field(borrower, "_workspaceId"));
            Assert.Equal(source, Field(primary, "_workspaceId"));
            Assert.False((bool)Field(primary, "_startEmpty"));
            Assert.Single(Tabs(primary).Concat(Tabs(borrower)), tab => Equals(Property(tab, "SearchDraftId"), draftId));
            Assert.Equal(b.Id, saved.WindowAssignments[owner]);
            Assert.Equal(source, Assert.Single(saved.BorrowedWorkspaces![owner]));
        }
        finally
        {
            while (primary.FindOtherWindow() is { } window) await CloseAsync(window);
            await CloseAsync(primary);
        }
    });

    [Fact]
    public Task FailedPrimaryRestoreKeepsBothPrimaryDraftsAndSecondWindowAssignment() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var catalog = new WorkspaceCatalogStore(profile);
            var workspace = await catalog.CreateAsync("Primary restore retry");
            const string secondId = "window:00000000000000000000000000000001";
            await catalog.SetWindowWorkspaceAsync(WorkspaceCatalogStore.PrimaryWindowId, workspace.Id);
            await catalog.SetWindowWorkspaceAsync(secondId, workspace.Id);
            var primaryStore = StorageService.OpenWorkspace(profile, workspace.Id, WorkspaceCatalogStore.PrimaryWindowId);
            var primarySnapshot = await primaryStore.SaveSessionAsync(
                new SessionState([new(10, null, TextEncodingKind.Utf8), new(11, null, TextEncodingKind.Utf8)]),
                new Dictionary<long, string> { [10] = "primary A", [11] = "primary B" });
            var secondStore = StorageService.OpenWorkspace(profile, workspace.Id, secondId);
            await secondStore.SaveSessionAsync(new SessionState([new(12, null, TextEncodingKind.Utf8)]),
                new Dictionary<long, string> { [12] = "second window" });
            var latest = Path.Combine(primaryStore.RootDirectory, "session", "latest.json");
            var pointer = await File.ReadAllTextAsync(latest);

            MainWindow? primary = null;
            MainWindow? second = null;
            MainWindow? restarted = null;
            try
            {
                using (new FileStream(primaryStore.GetDraftPath(primarySnapshot.Tabs[0])!, FileMode.Open, FileAccess.Read, FileShare.None))
                    primary = await OpenWindowAsync();
                Assert.Empty(Tabs(primary));
                Assert.Contains("без изменений", primary.FindControl<TextBlock>("StatusText")!.Text);
                second = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
                await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished"));

                second.Close();
                await HeadlessTests.WaitForAsync(() => !second.IsVisible ||
                    second.FindControl<TextBlock>("StatusText")?.Text?.StartsWith("Не удалось записать сессию.", StringComparison.Ordinal) == true);
                Assert.Equal(pointer, await File.ReadAllTextAsync(latest));
                Assert.True(second.IsVisible);
                Assert.Equal(workspace.Id, (await catalog.LoadAsync()).WindowAssignments[secondId]);

                await CloseAsync(primary);
                await CloseAsync(second);
                restarted = await OpenWindowAsync();
                Assert.Null(Invoke(restarted, "FindOtherWindow"));
                Assert.Equal(2, Tabs(restarted).Count);
                var checkpoint = Assert.IsType<SessionState>(await primaryStore.LoadSessionAsync());
                Assert.Equal(new[] { "primary A", "primary B" }, await Task.WhenAll(checkpoint.Tabs.Select(tab => primaryStore.LoadDraftAsync(tab))));
                Assert.Equal("second window", (await RestoreClosedTextAsync(restarted, Assert.Single(ClosedTabs(restarted)))).Text);
            }
            finally
            {
                if (primary is { IsVisible: true }) await CloseAsync(primary);
                if (second is { IsVisible: true }) await CloseAsync(second);
                if (restarted is { IsVisible: true }) await CloseAsync(restarted);
            }
        });

    [Fact]
    public Task UnreadablePrimaryCheckpointKeepsDetachedDraftOpenForCloseRetry() =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string canonicalText = "canonical session stays recoverable";
            const string detachedText = "detached text survives a failed merge";
            var catalog = new WorkspaceCatalogStore(profile);
            var namedWorkspace = await catalog.CreateAsync("Рабочее пространство для повтора");
            var primary = await OpenWindowAsync();
            MainWindow? source = null;
            MainWindow? detached = null;
            MainWindow? restarted = null;
            try
            {
                await CallAsync(primary, "SwitchWorkspaceAsync", namedWorkspace.Id);
                Invoke(primary, "NewTab", canonicalText);
                await CallAsync(primary, "SaveSessionAsync");
                var primaryStorage = Property(primary, "SessionStorage")!;

                await CallAsync(primary, "OpenWorkspaceWindowAsync", namedWorkspace.Id);
                source = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
                await HeadlessTests.WaitForAsync(() => (bool)Field(source, "_restoreFinished"));
                Invoke(source, "NewTab", detachedText);
                var detachedTabId = Property(ActiveTab(source), "Id");
                Invoke(source, "OpenTabWindow", ActiveTab(source), null);
                detached = Assert.IsType<MainWindow>(Invoke(source, "FindOtherWindow"));

                await CloseAsync(primary);
                primary = null!;
                await CloseAsync(source);
                source = null;

                var sessionDirectory = Path.Combine((string)Property(primaryStorage, "RootDirectory")!, "session");
                var latestPath = Path.Combine(sessionDirectory, "latest.json");
                var previousPath = Path.Combine(sessionDirectory, "previous.json");
                Assert.True(File.Exists(latestPath));
                Assert.True(File.Exists(previousPath));
                var latestBytes = await File.ReadAllBytesAsync(latestPath);
                var previousBytes = await File.ReadAllBytesAsync(previousPath);
                try
                {
                    await File.WriteAllTextAsync(latestPath, "unreadable-latest-checkpoint");
                    await File.WriteAllTextAsync(previousPath, "unreadable-previous-checkpoint");

                    detached.Close();
                    await HeadlessTests.WaitForAsync(() =>
                        detached.FindControl<TextBlock>("StatusText")?.Text?.StartsWith(
                            "Не удалось записать сессию.", StringComparison.Ordinal) == true);

                    Assert.True(detached.IsVisible);
                    Assert.Equal(detachedText, ((TextEditor)Property(ActiveTab(detached), "Editor")!).Text);
                    Assert.Contains("восстанов", detached.FindControl<TextBlock>("StatusText")!.Text!, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    await File.WriteAllBytesAsync(latestPath, latestBytes);
                    await File.WriteAllBytesAsync(previousPath, previousBytes);
                }

                detached.FindControl<TextBlock>("StatusText")!.Text = string.Empty;
                await CloseAsync(detached);
                detached = null;
                restarted = await OpenWindowAsync();
                Assert.Null(Invoke(restarted, "FindOtherWindow"));
                Assert.Single(WorkspaceWindows(restarted));
                Assert.Equal(namedWorkspace.Id, Field(restarted, "_workspaceId"));
                Assert.Equal(canonicalText, ((TextEditor)Property(ActiveTab(restarted), "Editor")!).Text);

                var recovered = Assert.Single(ClosedTabs(restarted), tab =>
                    !Equals(Property(tab, "Id"), detachedTabId));
                Assert.Equal(detachedText, (await RestoreClosedTextAsync(restarted, recovered)).Text);
                var assignments = await new WorkspaceCatalogStore(profile).LoadAsync();
                Assert.DoesNotContain(assignments.WindowAssignments.Keys, id => id != WorkspaceCatalogStore.PrimaryWindowId);
            }
            finally
            {
                if (detached is { IsVisible: true }) await CloseAsync(detached);
                if (source is { IsVisible: true }) await CloseAsync(source);
                if (primary is { IsVisible: true }) await CloseAsync(primary);
                if (restarted is { IsVisible: true }) await CloseAsync(restarted);
            }
        });

    private static async Task<MainWindow> OpenWindowAsync()
    {
        var window = new MainWindow([]);
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        return window;
    }

    private static async Task<(MainWindow Primary, MainWindow Source, MainWindow Detached, string WorkspaceId)>
        SetUpDetachedWorkspaceAsync(string profile, string draftText)
    {
        var catalog = new WorkspaceCatalogStore(profile);
        var named = await catalog.CreateAsync("Workspace with independent window");
        var primary = await OpenWindowAsync();
        await CallAsync(primary, "SwitchWorkspaceAsync", named.Id);
        Invoke(primary, "NewTab", "primary workspace anchor");
        await CallAsync(primary, "OpenWorkspaceWindowAsync", named.Id);
        var source = Assert.IsType<MainWindow>(Invoke(primary, "FindOtherWindow"));
        await HeadlessTests.WaitForAsync(() => (bool)Field(source, "_restoreFinished"));
        Invoke(source, "NewTab", draftText);
        Invoke(source, "OpenTabWindow", ActiveTab(source), null);
        var detached = Assert.IsType<MainWindow>(Invoke(source, "FindOtherWindow"));
        return (primary, source, detached, named.Id);
    }

    private static async Task<(object? Id, string Text)> RestoreClosedTextAsync(MainWindow window, object closedTab)
    {
        var id = Property(closedTab, "Id");
        await CallAsync(window, "RestoreClosedAsync", closedTab);
        var tab = Assert.Single(Tabs(window), candidate => Equals(Property(candidate, "Id"), id));
        return (id, ((TextEditor)Property(tab, "Editor")!).Text);
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.FindControl<TextBlock>("StatusText")!.Text = string.Empty;
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        Assert.False(window.IsVisible, window.FindControl<TextBlock>("StatusText")?.Text);
    }

    private static async Task CallAsync(MainWindow window, string name, params object?[] arguments)
    {
        var task = (Task)Invoke(window, name, arguments)!;
        await task;
    }

    private static object? Invoke(MainWindow window, string name, params object?[] arguments) =>
        typeof(MainWindow).GetMethod(name, AnyInstance)!.Invoke(window, arguments);

    private static object ActiveTab(MainWindow window) => Property(window, "ActiveTab")!;

    private static object Field(object target, string name) =>
        target.GetType().GetField(name, Private)!.GetValue(target)!;

    private static object? Property(object target, string name) =>
        target.GetType().GetProperty(name, AnyInstance)!.GetValue(target);

    private static object[] WorkspaceWindows(MainWindow window)
    {
        var workspace = Field(window, "_workspace");
        var windows = workspace.GetType().GetProperty("Windows", BindingFlags.Instance | BindingFlags.Public)!.GetValue(workspace);
        return ((IEnumerable)windows!).Cast<object>().ToArray();
    }

    private static List<object> Tabs(MainWindow window) =>
        ((IDictionary)Field(window, "_tabs")).Values.Cast<object>().ToList();

    private static List<object> ClosedTabs(MainWindow window) =>
        ((IEnumerable)Field(window, "_closedTabs")).Cast<object>().ToList();
}

using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class DocumentSessionTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object Property(object owner, string name) =>
        owner.GetType().GetProperty(name, Hidden | BindingFlags.Public)!.GetValue(owner)!;
    private static TextEditor Editor(object tab) => (TextEditor)Property(tab, "Editor");
    private static Task Call(MainWindow window, string name, params object[] args) =>
        (Task)typeof(MainWindow).GetMethod(name, Hidden)!.Invoke(window, args)!;
    private static bool Flag(MainWindow window, string name) =>
        (bool)typeof(MainWindow).GetField(name, Hidden)!.GetValue(window)!;
    private static async Task CloseAsync(MainWindow window)
    {
        if (Flag(window, "_closed")) return;
        window.Close();
        await HeadlessTests.WaitForAsync(() => Flag(window, "_closed"));
    }

    private static async Task CheckBytesAsync(string path, string expected) =>
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));

    private const string Original = "one\r\ntwo\nthree\r";
    private static Task WithViews(Func<MainWindow, MainWindow, string, object, object, Task> check) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Peer");
            var path = Path.Combine(profile, "shared.txt");
            await File.WriteAllTextAsync(path, Original);
            var first = new MainWindow();
            MainWindow? second = null;
            first.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => Flag(first, "_restoreFinished"));
                await first.ReceivePathsAsync([path], activate: false);
                await Call(first, "OpenWorkspaceWindowAsync", workspace.Id);
                second = Assert.IsType<MainWindow>(typeof(MainWindow).GetMethod("FindOtherWindow", Hidden)!.Invoke(first, null));
                await HeadlessTests.WaitForAsync(() => Flag(second, "_restoreFinished"));
                await second.ReceivePathsAsync([path], activate: false);
                var one = Property(first, "ActiveTab");
                var two = Property(second, "ActiveTab");
                foreach (var (window, tab) in new[] { (first, one), (second, two) })
                    typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(window, [tab, false]);
                Assert.Same(Editor(one).Document, Editor(two).Document);
                await check(first, second, path, one, two);
            }
            finally
            {
                if (second is not null) await CloseAsync(second);
                await CloseAsync(first);
            }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PendingWriteKeepsLaterEditAcrossCloseOrders(bool writerFirst) =>
        WithViews(async (first, second, path, one, two) =>
        {
            await Call(first, "CreateWorkspaceFromCurrentAsync", "Visible");
            var visible = Property(first, "ActiveTab");
            var document = Editor(visible).Document;
            Assert.NotSame(one, visible);
            Assert.Same(document, Editor(one).Document);
            document.Insert(0, "A");
            var workspace = typeof(MainWindow).GetField("_workspace", Hidden)!.GetValue(first)!;
            // CaptureVersionAsync reads settings after snapshot capture and before publication.
            var gate = (SemaphoreSlim)Property(workspace, "SettingsGate");
            await gate.WaitAsync();
            var saving = Call(first, "SaveAsync", false);
            bool allBusy;
            object[] views = [one, visible, two];
            try
            {
                Assert.False(saving.IsCompleted);
                Editor(two).Document.Insert(document.TextLength, "B\n");
                second.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
                Assert.True(Call(second, "SaveAsync", false).IsCompletedSuccessfully);
                Assert.True(Call(second, "SaveEditorAsync", two, Editor(two), false).IsCompletedSuccessfully);
                await CheckBytesAsync(path, Original);
                allBusy = views.All(tab => (bool)Property(tab, "Saving"));
            }
            finally
            {
                gate.Release();
                await saving;
            }
            await CheckBytesAsync(path, "A" + Original);
            Assert.All(views, tab =>
            {
                Assert.False((bool)Property(tab, "Saving"));
                Assert.True((bool)Property(tab, "Dirty"));
                Assert.Equal("Aone\ntwo\nthree\nB\n", Editor(tab).Text);
            });
            Editor(two).Undo();
            Assert.All(views, tab => Assert.False((bool)Property(tab, "Dirty")));
            Editor(visible).Redo();
            Assert.All(views, tab => Assert.True((bool)Property(tab, "Dirty")));
            var workspaceIds = new[] { first, second }.Select(window =>
                (string)typeof(MainWindow).GetField("_workspaceId", Hidden)!.GetValue(window)!).ToArray();
            await CloseAsync(writerFirst ? first : second);
            await CloseAsync(writerFirst ? second : first);
            var profile = Path.GetDirectoryName(path)!;
            // The detached peer delivers its draft to the primary workspace's closed history.
            foreach (var (storage, detached) in new[]
            {
                (StorageService.OpenForTesting(profile), false),
                (StorageService.OpenWorkspace(profile, workspaceIds[0], WorkspaceCatalogStore.PrimaryWindowId), false),
                (StorageService.OpenWorkspace(profile, workspaceIds[1], WorkspaceCatalogStore.PrimaryWindowId), true)
            })
            {
                var session = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
                var restored = Assert.Single(detached ? session.ClosedTabs! : session.Tabs, tab => tab.Path == path);
                Assert.Equal("Aone\ntwo\nthree\nB\n", await storage.LoadDraftAsync(restored, fullEditor: true));
                Assert.Equal(await DocumentFiles.GetStampAsync(path), restored.Stamp);
                Assert.Equal(LineEndingKind.Mixed, restored.LineEnding);
            }
            Assert.True(allBusy, "All views including the hidden one must observe the document write.");
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SaveAsForksAtCapturedMixedFormatOnlyAfterPublication(bool conflict) =>
        WithViews(async (first, second, path, one, two) =>
        {
            var target = path + ".copy";
            await File.WriteAllTextAsync(target, "previous");
            var picker = DispatchProxy.Create<IStorageProvider, EditorRefreshTests.PendingPicker>();
            var selected = await first.StorageProvider.TryGetFileFromPathAsync(target);
            Assert.NotNull(selected);
            ((EditorRefreshTests.PendingPicker)(object)picker).Chosen.SetResult(selected);
            typeof(TopLevel).GetField("_storageProvider", Hidden)!.SetValue(first, picker);
            Editor(one).Document.Insert(0, "A");
            var session = Assert.IsType<DocumentSession>(Property(one, "Session"));
            Assert.Same(session, Property(two, "Session"));
            var workspace = typeof(MainWindow).GetField("_workspace", Hidden)!.GetValue(first)!;
            var gate = (SemaphoreSlim)Property(workspace, "SettingsGate");
            await gate.WaitAsync();
            var saving = Call(first, "SaveAsync", true);
            try
            {
                await HeadlessTests.WaitForAsync(() => session.CurrentWrite?.Captured is not null);
                Assert.False(saving.IsCompleted);
                Assert.True((bool)Property(two, "Saving"));
                Assert.True(Call(second, "SaveAsync", true).IsCompletedSuccessfully);
                Editor(two).Document.Remove(4, 1);
                if (conflict) await File.WriteAllTextAsync(target, "external");
            }
            finally { gate.Release(); }
            if (conflict) await Assert.ThrowsAnyAsync<IOException>(() => saving);
            else await saving;
            await CheckBytesAsync(path, Original);
            await CheckBytesAsync(target, conflict ? "external" : "A" + Original);
            Assert.Equal(conflict ? path : target, Property(one, "Path"));
            Assert.Equal(path, Property(two, "Path"));
            Assert.Equal(conflict, ReferenceEquals(Property(one, "Session"), session));
            Assert.Same(session, Property(two, "Session"));
            Assert.All(new[] { one, two }, tab =>
            {
                Assert.False((bool)Property(tab, "Saving"));
                Assert.True((bool)Property(tab, "Dirty"));
                Assert.Equal("Aonetwo\nthree\n", Editor(tab).Text);
            });
            Editor(one).Undo();
            Assert.Equal("Aone\ntwo\nthree\n", Editor(one).Text);
            Assert.Equal(conflict, (bool)Property(one, "Dirty"));
            Assert.True((bool)Property(two, "Dirty"));
            Editor(one).Redo();
            Assert.True((bool)Property(one, "Dirty"));
            await Call(first, "SaveAsync", false);
            await CheckBytesAsync(conflict ? path : target, "Aonetwo\nthree\r");
            Assert.Equal(!conflict, (bool)Property(two, "Dirty"));
        });

    [Fact]
    public Task RestoringOlderDraftOfSamePathKeepsSeparateUndoAndWrite() =>
        WithViews(async (first, second, path, one, two) =>
        {
            Editor(two).Document.Insert(0, "older");
            typeof(MainWindow).GetMethod("NewTab", Hidden)!.Invoke(second, [""]);
            two.GetType().GetProperty("LastWorked")!.SetValue(two, DateTimeOffset.Now.AddMinutes(-10));
            await Call(second, "UnloadIdleEditorsAsync");
            Assert.Null(Property(two, "Session"));
            Assert.NotNull(Assert.IsType<SessionTab>(Property(two, "Deferred")).DraftRef);
            Editor(one).Document.Replace(0, 5, "newer");
            await Call(second, "OpenDeferredTabAsync", two);
            Assert.Same(Property(one, "Session"), Property(two, "Session"));
            var tabs = (System.Collections.IEnumerable)typeof(MainWindow).GetMethod("LoadedWorkspaceTabs", Hidden)!
                .Invoke(second, null)!;
            var draft = Assert.Single(tabs.Cast<object>(), tab => Property(tab, "Path") is null
                && Property(tab, "Editor") is TextEditor editor && editor.Text == "olderone\ntwo\nthree\n");
            Assert.NotSame(Property(one, "Session"), Property(draft, "Session"));
            await Call(first, "SaveAsync", false);
            Assert.False((bool)Property(two, "Dirty"));
            Assert.True((bool)Property(draft, "Dirty"));
            Editor(draft).Document.Insert(0, "!");
            Editor(draft).Undo();
            Assert.Equal("olderone\ntwo\nthree\n", Editor(draft).Text);
            Assert.Equal("newerone\ntwo\nthree\n", Editor(two).Text);
            await CheckBytesAsync(path, "newer" + Original);
        });

    [Fact]
    public Task PickerCancellationConflictAndDeniedWriteKeepViewsUntilSuccessfulFork() =>
        WithViews(async (first, second, path, one, two) =>
        {
            Editor(one).Document.Insert(0, "A");
            Editor(one).Select(1, 2);
            Editor(two).Select(5, 3);
            var target = path + ".copy";
            await File.WriteAllTextAsync(target, "previous");
            var provider = first.StorageProvider;
            Task Pick(IStorageFile? file)
            {
                var picker = DispatchProxy.Create<IStorageProvider, EditorRefreshTests.PendingPicker>();
                ((EditorRefreshTests.PendingPicker)(object)picker).Chosen.SetResult(file);
                typeof(TopLevel).GetField("_storageProvider", Hidden)!.SetValue(first, picker);
                return Call(first, "SaveAsync", true);
            }
            void CheckShared()
            {
                Assert.Same(Editor(one).Document, Editor(two).Document);
                Assert.All(new[] { one, two }, tab =>
                {
                    Assert.Equal(path, Property(tab, "Path"));
                    Assert.False((bool)Property(tab, "Saving"));
                    Assert.True((bool)Property(tab, "Dirty"));
                });
            }
            await Pick(null);
            CheckShared();
            await File.WriteAllTextAsync(path, "external");
            await Assert.ThrowsAnyAsync<IOException>(() => Call(second, "SaveAsync", false));
            CheckShared();
            using (DocumentFiles.AcquireSaveLock(target))
            {
                var file = await provider.TryGetFileFromPathAsync(target);
                await Assert.ThrowsAnyAsync<IOException>(() => Pick(file));
            }
            CheckShared();
            await CheckBytesAsync(target, "previous");
            await Pick(await provider.TryGetFileFromPathAsync(target));
            await CheckBytesAsync(path, "external");
            await CheckBytesAsync(target, "A" + Original);
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Assert.Equal(target, Property(one, "Path"));
            Assert.Equal(path, Property(two, "Path"));
            Assert.False((bool)Property(one, "Dirty"));
            Assert.True((bool)Property(two, "Dirty"));
            Assert.Equal("on", Editor(one).SelectedText);
            Assert.Equal("two", Editor(two).SelectedText);
            Editor(two).Undo();
            Assert.False((bool)Property(two, "Dirty"));
            Assert.Equal("Aone\ntwo\nthree\n", Editor(one).Text);
            Editor(two).Redo();
            Assert.True((bool)Property(two, "Dirty"));
        });
}

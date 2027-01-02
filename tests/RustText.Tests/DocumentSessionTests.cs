using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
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
    private static Task WithViews(Func<MainWindow, MainWindow, string, object, object, Task> check,
        Func<MainWindow>? createWriter = null, bool createDraft = true) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Peer");
            var path = Path.Combine(profile, "shared.txt");
            await File.WriteAllTextAsync(path, Original);
            if (!createDraft)
                await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
            var first = createWriter?.Invoke() ?? new MainWindow();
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

    private static Task<Exception?> SaveDuringCloseAsync(MainWindow writer, MainWindow peer, object tab,
        bool saveAs, bool cancelFirst) =>
        Record.ExceptionAsync(() => DuringCloseAsync(peer, tab, cancelFirst, () => Call(writer, "SaveAsync", saveAs)));

    private static async Task DuringCloseAsync(MainWindow peer, object tab, bool cancelFirst, Func<Task> operation)
    {
        var close = (Task<bool>)Call(peer, "TryCloseTabAsync", tab);
        var dialog = Assert.Single(peer.OwnedWindows);
        async Task CancelAsync()
        {
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.False(await close);
            Assert.True(Editor(tab).IsEnabled);
        }
        try
        {
            Assert.False(close.IsCompleted);
            Assert.False(Editor(tab).IsEnabled);
            if (cancelFirst) await CancelAsync();
            await operation();
            Assert.Equal(cancelFirst, close.IsCompleted);
        }
        finally
        {
            if (dialog.IsVisible) await CancelAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancelledPeerCloseKeepsSharedSaveStamp(bool cancelBeforeSave) =>
        WithViews(async (first, second, path, one, two) =>
        {
            var editor = Editor(two);
            var oldStamp = Property(two, "Stamp");
            Editor(one).Document.Insert(0, "A");
            Assert.True((bool)Property(two, "Dirty"));
            Assert.Null(await SaveDuringCloseAsync(first, second, two, saveAs: false, cancelBeforeSave));
            await CheckBytesAsync(path, "A" + Original);
            var stamp = await DocumentFiles.GetStampAsync(path);
            Assert.Equal(stamp, Property(one, "Stamp"));
            Assert.NotEqual(oldStamp, stamp);
            Assert.Same(two, Property(second, "ActiveTab"));
            var peerStamp = Property(two, "Stamp");
            var peerDirty = (bool)Property(two, "Dirty");

            second.Activate();
            await HeadlessTests.WaitForAsync(() => second.IsActive);
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            second.KeyTextInput("B");
            Assert.Equal("BAone\ntwo\nthree\n", Editor(one).Text);
            Assert.True((bool)Property(two, "Dirty"));
            second.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, null);
            second.KeyRelease(Key.S, RawInputModifiers.Control, PhysicalKey.S, null);
            await HeadlessTests.WaitForAsync(() => !(bool)Property(two, "Saving"));
            var status = second.FindControl<TextBlock>("StatusText")!.Text;
            var dirtyAfterSave = (bool)Property(two, "Dirty");
            var bytes = await File.ReadAllBytesAsync(path);
            editor.Undo();
            Assert.Equal("Aone\ntwo\nthree\n", editor.Text);
            Assert.Multiple(
                () => Assert.False(peerDirty),
                () => Assert.Equal(stamp, peerStamp),
                () => Assert.False(dirtyAfterSave, status),
                () => Assert.Equal(System.Text.Encoding.UTF8.GetBytes("BA" + Original), bytes),
                () => Assert.True((bool)Property(two, "Dirty")));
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
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task SaveAsPreservesViewsAwaitingCloseConfirmation(bool closingTarget, bool cancelFirst) =>
        WithViews(async (first, second, path, one, two) =>
        {
            var (target, _, _) = await PrepareSaveAsAsync(first, path, one, two);
            var closing = two;
            if (closingTarget)
            {
                await second.ReceivePathsAsync([target], activate: false);
                closing = Property(second, "ActiveTab");
                Assert.Equal(target, Property(closing, "Path"));
                Editor(closing).Document.Insert(0, "B");
            }
            var error = await SaveDuringCloseAsync(first, second, closing, saveAs: true, cancelFirst);
            await CheckBytesAsync(path, Original);
            if (closingTarget)
            {
                await CheckBytesAsync(target, "previous");
                Assert.IsAssignableFrom<IOException>(error);
                Assert.Equal("Bprevious", Editor(closing).Text);
                Assert.True((bool)Property(closing, "Dirty"));
                Assert.Equal(path, Property(one, "Path"));
                Assert.Same(Editor(one).Document, Editor(two).Document);
                Assert.True((bool)Property(one, "Dirty"));
                return;
            }

            Assert.Null(error);
            await CheckBytesAsync(target, "A" + Original);
            Assert.Equal(target, Property(one, "Path"));
            Assert.Equal(path, Property(two, "Path"));
            Assert.False((bool)Property(one, "Dirty"));
            Assert.True((bool)Property(two, "Dirty"));
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Editor(two).Undo();
            Assert.Equal("one\ntwo\nthree\n", Editor(two).Text);
            Assert.False((bool)Property(two, "Dirty"));
            Assert.Equal("Aone\ntwo\nthree\n", Editor(one).Text);
            Editor(two).Redo();
            await Call(second, "SaveAsync", false);
            await CheckBytesAsync(path, "A" + Original);
            await CheckBytesAsync(target, "A" + Original);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task SaveAsChecksDestinationAtWriteBoundary(bool openTarget, bool protectedWrite)
    {
        var calls = 0;
        return WithViews(async (first, second, path, one, two) =>
        {
            var folder = Directory.CreateDirectory(path + ".copies").FullName;
            var (target, session, gate) = await PrepareSaveAsAsync(first, path, one, two, Path.Combine(folder, "copy.txt"));
            using var denied = protectedWrite ? new DeniedFolderWrite(folder) : null;
            if (!protectedWrite) await gate.WaitAsync();
            var saving = Call(first, "SaveAsync", true);
            try
            {
                await HeadlessTests.WaitForAsync(() => protectedWrite
                    ? first.OwnedWindows.Count == 1 : session.CurrentWrite?.Captured is not null);
                if (openTarget)
                {
                    await second.ReceivePathsAsync([target], activate: false);
                    var existing = Property(second, "ActiveTab");
                    Assert.Equal(target, Property(existing, "Path"));
                    Editor(existing).Document.Insert(0, "B");
                }
                Assert.False(saving.IsCompleted);
            }
            finally
            {
                if (denied is null) gate.Release();
                else
                {
                    denied.Restore();
                    Assert.Single(first.OwnedWindows).Close(true);
                }
            }
            var error = await Record.ExceptionAsync(() => saving);
            await CheckBytesAsync(path, Original);
            await CheckBytesAsync(target, openTarget ? "previous" : "A" + Original);
            Assert.Equal(protectedWrite && !openTarget ? 1 : 0, calls);
            if (openTarget)
            {
                Assert.IsAssignableFrom<IOException>(error);
                Assert.Equal("Bprevious", Editor(Property(second, "ActiveTab")).Text);
            }
            else Assert.Null(error);
            Assert.Equal(openTarget, ReferenceEquals(Editor(one).Document, Editor(two).Document));
            Assert.Equal(openTarget, (bool)Property(one, "Dirty"));
            Assert.False((bool)Property(two, "Saving"));
        }, () => new MainWindow
        {
            CanRequestUac = () => true,
            SaveWithUac = async (request, token) =>
            {
                calls++;
                return await DocumentFiles.SaveBytesAsync(request.Path, request.Payload, request.Expected, token);
            }
        });
    }

    [Theory]
    [InlineData("draft", false)]
    [InlineData("draft", true)]
    [InlineData("undo", false)]
    [InlineData("undo", true)]
    [InlineData("paged", false)]
    [InlineData("paged", true)]
    public Task ExternalRefreshProtectsAttachedPeerDuringClose(string mode, bool cancelFirst) =>
        WithViews(async (first, second, path, one, two) =>
        {
            var disk = mode == "paged" ? new string('x', 65_537) : "external";
            const string local = "Aone\ntwo\nthree\n";
            var shared = Editor(one).Document;
            var stamp = Property(two, "Stamp");
            shared.Insert(0, "A");
            await DuringCloseAsync(second, two, cancelFirst, async () =>
            {
                await File.WriteAllTextAsync(path, disk);
                typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, true]);
                await HeadlessTests.WaitForAsync(() => !(bool)Property(one, "Dirty"));
            });
            if (mode == "paged")
            {
                await Assert.IsType<LogView>(Property(one, "Log")).InitialPageLoad;
                Assert.Equal(cancelFirst, Property(two, "Log") is LogView);
            }
            else
            {
                Assert.Equal(disk, Editor(one).Text);
                if (cancelFirst) Assert.Same(Editor(one).Document, Editor(two).Document);
            }

            if (mode == "undo")
            {
                if (!cancelFirst) Assert.Equal(local, Editor(two).Text);
                Editor(one).Undo();
                Assert.Equal(local, Editor(one).Text);
                Editor(one).Redo();
                Assert.Equal(disk, Editor(one).Text);
            }
            else
            {
                var tabs = (System.Collections.IDictionary)typeof(MainWindow).GetField("_tabs", Hidden)!.GetValue(first)!;
                var draft = Assert.Single(tabs.Values.Cast<object>(), t => Property(t, "Path") is null);
                Assert.Equal(local, Editor(draft).Text);
                typeof(MainWindow).GetMethod("Select", Hidden)!.Invoke(first, [draft]);
                var target = path + ".copy";
                await SetSaveTargetAsync(first, target);
                await Call(first, "SaveAsync", true);
                await CheckBytesAsync(target, "A" + Original);
                Assert.False((bool)Property(draft, "Dirty"));
                var peerDirty = (bool)Property(two, "Dirty");
                Editor(draft).Document.Insert(0, "Y");
                if (cancelFirst) Assert.False(peerDirty);
                else Assert.Multiple(
                    () => Assert.True(peerDirty),
                    () => Assert.NotSame(shared, Editor(draft).Document),
                    () => Assert.Equal(local, Editor(two).Text));
                Editor(draft).Undo();
                Assert.Equal(local, Editor(draft).Text);
            }
            await CheckBytesAsync(path, disk);
            if (cancelFirst) return;
            Assert.Same(shared, Editor(two).Document);
            if (mode != "paged") Assert.NotSame(shared, Editor(one).Document);
            Assert.Equal(stamp, Property(two, "Stamp"));
            Assert.True((bool)Property(two, "Dirty"));
            Assert.Equal(local, Editor(two).Text);
            Editor(two).Undo();
            Assert.Equal(local[1..], Editor(two).Text);
        }, createDraft: mode != "undo");

    private static async Task SetSaveTargetAsync(MainWindow first, string target)
    {
        await File.WriteAllTextAsync(target, "previous");
        var picker = DispatchProxy.Create<IStorageProvider, EditorRefreshTests.PendingPicker>();
        var selected = await first.StorageProvider.TryGetFileFromPathAsync(target);
        Assert.NotNull(selected);
        ((EditorRefreshTests.PendingPicker)(object)picker).Chosen.SetResult(selected);
        typeof(TopLevel).GetField("_storageProvider", Hidden)!.SetValue(first, picker);
    }

    private static async Task<(string Target, DocumentSession Session, SemaphoreSlim Gate)> PrepareSaveAsAsync(
        MainWindow first, string path, object one, object two, string? target = null)
    {
        target ??= path + ".copy";
        await SetSaveTargetAsync(first, target);
        Editor(one).Document.Insert(0, "A");
        var session = Assert.IsType<DocumentSession>(Property(one, "Session"));
        Assert.Same(session, Property(two, "Session"));
        var workspace = typeof(MainWindow).GetField("_workspace", Hidden)!.GetValue(first)!;
        var gate = (SemaphoreSlim)Property(workspace, "SettingsGate");
        return (target, session, gate);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("undo")]
    [InlineData("edit")]
    [InlineData("format")]
    public Task SaveAsForkKeepsOnlyOutstandingChanges(string action) =>
        WithViews(async (first, _, path, one, two) =>
        {
            var (target, session, gate) = await PrepareSaveAsAsync(first, path, one, two);
            var peer = Editor(two);
            const string original = "one\ntwo\nthree\n";
            var saved = "A" + original;
            await gate.WaitAsync();
            var saving = Call(first, "SaveAsync", true);
            try
            {
                await HeadlessTests.WaitForAsync(() => session.CurrentWrite?.Captured is not null);
                var snapshot = session.CurrentWrite!.Captured!;
                if (action is "edit" or "undo")
                {
                    peer.Document.Insert(1, "B");
                    Assert.Equal("AB" + original, peer.Text);
                    if (action == "undo") peer.Undo();
                }
                if (action == "format")
                    session.History.Replace(0, 0, "", new(snapshot.Format.Encoding, LineEndingKind.Lf));
                if (action == "undo") Assert.NotSame(snapshot.Version, peer.Document.Version);
                if (action == "idle") Assert.Same(snapshot.Version, peer.Document.Version);
                Assert.False(saving.IsCompleted);
            }
            finally
            {
                gate.Release();
                await saving;
            }

            await CheckBytesAsync(path, Original);
            await CheckBytesAsync(target, "A" + Original);
            var copy = Editor(one);
            Assert.NotSame(peer.Document, copy.Document);
            var changed = action is "edit" or "format";
            var live = action == "edit" ? "AB" + original : saved;
            Assert.Equal(live, copy.Text);
            Assert.Equal(changed, (bool)Property(one, "Dirty"));
            Assert.False(copy.CanRedo);
            var couldUndo = copy.CanUndo;
            copy.Undo();
            Assert.Equal(saved, copy.Text);
            Assert.False(copy.CanUndo);
            Assert.False((bool)Property(one, "Dirty"));
            Assert.Equal(changed, couldUndo);
            Assert.Equal(changed, copy.CanRedo);
            copy.Redo();
            Assert.Equal(live, copy.Text);
            Assert.Equal(changed, (bool)Property(one, "Dirty"));

            Assert.Equal(live, peer.Text);
            Assert.True((bool)Property(two, "Dirty"));
            Assert.True(peer.CanUndo);
            Assert.Equal(action == "undo", peer.CanRedo);
            peer.Undo();
            Assert.Equal(changed ? saved : original, peer.Text);
            Assert.Equal(changed, (bool)Property(two, "Dirty"));
            Assert.True(peer.CanRedo);
            peer.Redo();
            Assert.Equal(live, peer.Text);
            Assert.True((bool)Property(two, "Dirty"));
            Assert.Equal(changed, (bool)Property(one, "Dirty"));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SaveAsForksAtCapturedMixedFormatOnlyAfterPublication(bool conflict) =>
        WithViews(async (first, second, path, one, two) =>
        {
            var (target, session, gate) = await PrepareSaveAsAsync(first, path, one, two);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public Task BlockedPeerCloseKeepsInputAndSaveTogetherDuringSaveAs(bool beforeFocus, bool typeBeforeFocus = false) =>
        WithViews(async (first, second, path, one, two) =>
        {
            var peer = path + ".other.txt";
            await File.WriteAllTextAsync(peer, "other");
            await second.ReceivePathsAsync([peer], activate: true);
            var other = Property(second, "ActiveTab");
            var group = Property(other, "Group");
            typeof(MainWindow).GetMethod("SplitGroup", Hidden)!.Invoke(second, [group, Orientation.Horizontal]);
            await HeadlessTests.WaitForAsync(() => second.IsActive);
            await Dispatcher.UIThread.InvokeAsync(second.UpdateLayout, DispatcherPriority.Background);
            Assert.NotSame(group, Property(other, "Group"));
            Assert.True(Editor(other).TextArea.Focus());
            var (target, session, gate) = await PrepareSaveAsAsync(first, path, one, two);
            await gate.WaitAsync();
            var saving = Call(first, "SaveAsync", true);
            try
            {
                await HeadlessTests.WaitForAsync(() => session.CurrentWrite?.Captured is not null);
                Assert.False(saving.IsCompleted);
                Assert.True((bool)Property(two, "Saving"));
                Editor(two).Select(0, 0);
                Editor(other).Select(0, 0);
                Assert.Same(other, Property(second, "ActiveTab"));
                Assert.True(Editor(other).TextArea.IsFocused);
                second.Close();
                Assert.True(second.IsVisible);
                Assert.Same(two, Property(second, "ActiveTab"));
                if (!beforeFocus) await Dispatcher.UIThread.InvokeAsync(second.UpdateLayout, DispatcherPriority.Background);
                Assert.Equal(beforeFocus, Editor(other).TextArea.IsFocused);
                Assert.Equal(!beforeFocus, Editor(two).TextArea.IsFocused);
                // Headless KeyPress drains Loaded first. Route the first shortcut synchronously to the current editor.
                var shortcut = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = KeyModifiers.Control
                };
                var input = beforeFocus ? other : two;
                Editor(input).TextArea.RaiseEvent(shortcut);
                Assert.True(shortcut.Handled);
                Assert.False(saving.IsCompleted);
                Assert.False((bool)Property(other, "Saving"));
                if (typeBeforeFocus)
                {
                    Assert.True(Editor(other).TextArea.IsFocused);
                    Editor(other).TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "P" });
                    Assert.Equal("Pother", Editor(other).Text);
                }
            }
            finally { gate.Release(); }
            await saving;
            await Dispatcher.UIThread.InvokeAsync(second.UpdateLayout, DispatcherPriority.Background);
            await CheckBytesAsync(target, "A" + Original);
            await CheckBytesAsync(path, Original);
            await CheckBytesAsync(peer, "other");
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            var recipient = typeBeforeFocus ? other : two;
            var focused = second.FocusManager!.GetFocusedElement();
            second.KeyTextInput("Z");
            var peerText = Editor(other).Text;
            var sharedText = Editor(two).Text;
            var activeAtInput = Property(second, "ActiveTab");
            Save();
            await HeadlessTests.WaitForAsync(() => !(bool)Property(two, "Saving") && !(bool)Property(other, "Saving")
                && (!(bool)Property(other, "Dirty") || !(bool)Property(two, "Dirty")));
            await CheckBytesAsync(target, "A" + Original);
            await CheckBytesAsync(path, typeBeforeFocus ? Original : "ZA" + Original);
            await CheckBytesAsync(peer, typeBeforeFocus ? "PZother" : "other");
            Assert.Equal(typeBeforeFocus ? "PZother" : "other", peerText);
            Assert.Equal(typeBeforeFocus ? "Aone\ntwo\nthree\n" : "ZAone\ntwo\nthree\n", sharedText);
            Assert.Same(Editor(recipient).TextArea, focused);
            Assert.Same(recipient, activeAtInput);
            Assert.False((bool)Property(recipient, "Dirty"));
            Assert.Equal(typeBeforeFocus, (bool)Property(two, "Dirty"));

            void Save()
            {
                second.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, null);
                second.KeyRelease(Key.S, RawInputModifiers.Control, PhysicalKey.S, null);
            }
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

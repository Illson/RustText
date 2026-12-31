using System.Collections;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProtectedSaveDoesNotClaimDifferentBytesWithTheSameStampMetadata(bool replace)
        => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(profile, "protected"));
        var path = Path.Combine(folder.FullName, "document.txt");
        await File.WriteAllTextAsync(path, "old");
        using var denied = new DeniedFolderWrite(folder.FullName);
        var called = false;
        var window = new MainWindow([path])
        {
            CanRequestUac = () => true,
            SaveWithUac = async (request, token) =>
            {
                called = true;
                denied.Restore();
                var stamp = await DocumentFiles.SaveBytesAsync(path, request.Payload, request.Expected, token);
                if (replace)
                {
                    await File.WriteAllTextAsync(path, "new", token);
                    File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
                }
                return stamp;
            }
        };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
            var tab = Tab(window);
            Read<TextEditor>(tab, "Editor").Document.Text = "one";
            await ConfirmSaveAsAdministratorAsync(window);
            Assert.True(called);
            var committed = Read<FileStamp>(tab, "Stamp");
            var now = await FileStamp.CaptureAsync(path);
            Assert.Equal(committed.Length, now.Length);
            Assert.Equal(committed.LastWriteUtc, now.LastWriteUtc);
            Assert.Equal(replace, committed.Sha256 != now.Sha256);
            Assert.Equal(replace ? "new" : "one", await File.ReadAllTextAsync(path));
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(path, recent.Path);
            Assert.Equal(replace, recent.SavedRevision is null);
        }
        finally
        {
            denied.Restore();
            await CloseAsync(window);
        }
    });

    private static async Task ConfirmSaveAsAdministratorAsync(MainWindow window)
    {
        var save = CallAsync(window, "SaveAsync", false);
        await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
        var confirm = Assert.Single(Assert.Single(window.OwnedWindows).GetVisualDescendants().OfType<Button>(),
            b => Equals(b.Content, "Сохранить от имени администратора"));
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await save;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public Task UnverifiedSaveAfterMovingLog(bool closeFirst, bool auto, bool locked = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(profile, "protected"));
        var path = Path.Combine(folder.FullName, "moved.txt");
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        await File.WriteAllTextAsync(path, "замена");
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var original = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        TextEncodingKind? choice = auto ? null : TextEncodingKind.Utf8;
        const string saved = "сохранено123";
        FileStream? blocked = null;
        DeniedFolderWrite? denied = null;
        var receiver = await StartAsync();
        MainWindow? writer = null;
        try
        {
            Invoke(receiver, "NewTab", "stay");
            Invoke(receiver, "NewTab", "other");
            await CallAsync(receiver, "OpenTabWindow", Tab(receiver), null);
            writer = Assert.IsType<MainWindow>(receiver.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(writer, "_restoreFinished")!);
            await CallAsync(receiver, "SwitchWorkspaceAsync", target.Id);
            Invoke(receiver, "NewTab", "receiver");
            await CallAsync(writer, "OpenPathAsync", path, true, choice);
            await Read<LogView>(Tab(writer), "Log").InitialPageLoad;
            await CallAsync(writer, "MoveTabToWorkspaceAsync", Tab(writer), target.Id);
            var tabs = (IDictionary)Field(receiver, "_tabs")!;
            var moved = Assert.Single(tabs.Values.Cast<object>(), t => Read<string?>(t, "Path") == path);
            var pending = Read<SessionTab>(moved, "Deferred");
            Assert.Equal(original.Identity.Id, pending.Log?.Identity?.Id);
            Assert.Equal(original.Digest, pending.Log?.Fingerprint?.Digest);
            if (closeFirst) await CallAsync(receiver, "CloseTabAsync", moved);

            File.Move(path, path + ".old");
            File.Copy(path + ".old", path);
            await CallAsync(writer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var editor = Tab(writer);
            Invoke(writer, "SetTabAutoRefresh", editor, false);
            Read<TextEditor>(editor, "Editor").Document.Text = saved;
            denied = new DeniedFolderWrite(folder.FullName);
            Func<ElevatedDocumentSave.Request, CancellationToken, Task<FileStamp?>> save = async (request, token) =>
            {
                denied.Restore();
                Assert.Equal(Revision.Legacy.GetBytes(saved), request.Payload);
                var stamp = await DocumentFiles.SaveBytesAsync(path, request.Payload, request.Expected, token);
                blocked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return stamp;
            };
            typeof(MainWindow).GetProperty(nameof(MainWindow.SaveWithUac), Private)!.SetValue(writer, save);
            typeof(MainWindow).GetProperty(nameof(MainWindow.CanRequestUac), Private)!.SetValue(writer, (Func<bool>)(() => true));
            await ConfirmSaveAsAdministratorAsync(writer);
            Assert.False(Read<bool>(editor, "Dirty"));
            Assert.NotNull(blocked);
            blocked.Dispose();
            Assert.Equal(Revision.Legacy.GetBytes(saved), await File.ReadAllBytesAsync(path));
            var written = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(TextEncodingKind.Windows1251, written.Encoding);
            Assert.Null(written.SavedRevision);
            File.Move(path + ".old", path, overwrite: true);
            if (!closeFirst)
            {
                await HeadlessTests.WaitForAsync(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > written.LastWorkedMs);
                Assert.NotNull(Read<object?>(moved, "Deferred"));
                await CallAsync(receiver, "CloseTabAsync", moved);
            }
            var closed = Assert.Single((List<SessionTab>)Field(receiver, "_closedTabs")!, item => item.Path == path);
            Assert.Equal(closeFirst, closed.ClosedAtMs < written.LastWorkedMs);
            Assert.Equal(choice, closed.Log?.Encoding);
            Assert.Null(closed.OriginalLogRead);
            var passive = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
            await CallAsync(writer, "ShowHomeAsync");
            using var historyLock = locked ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            await CallAsync(receiver, "RestoreClosedAsync", closed);
            var log = Read<LogView>(Tab(receiver), "Log");
            await log.InitialPageLoad;
            Assert.Equal("замена", log.VisibleLogText.Text);
            Assert.Equal(1, await HistoryHitsAsync(writer, "замена"));
            await CallAsync(writer, "CloseTabAsync", editor);
            if (locked)
            {
                var held = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
                Assert.Equal(TextEncodingKind.Windows1251, held.Encoding);
                historyLock!.Dispose();
            }
            await CallAsync(writer, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(writer, "замена"));
            var last = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(TextEncodingKind.Windows1251, passive.Encoding);
            Assert.Equal(choice, last.Encoding);
            Assert.Equal(original.Identity.Id, last.Log?.Identity?.Id);
            Assert.Equal(original.Digest, last.Log?.Fingerprint?.Digest);
            Assert.Equal("замена"u8.ToArray(), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            blocked?.Dispose();
            denied?.Dispose();
            if (writer is { IsVisible: true }) await CloseAsync(writer);
            if (receiver.IsVisible) await CloseAsync(receiver);
        }
    });

    [Theory]
    [InlineData(false, "absent")]
    [InlineData(true, "absent")]
    [InlineData(false, "stale")]
    [InlineData(true, "stale")]
    [InlineData(false, "matching")]
    [InlineData(true, "matching")]
    public Task UnverifiedOlderRecentOnLogRestore(bool reuse, string evidence) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var neighbor = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(neighbor, "other");
        await File.WriteAllTextAsync(path, "замена");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var storage = StorageService.OpenDefault();
        const TextEncodingKind legacy = TextEncodingKind.Windows1251;
        await storage.AddRecentAsync(new RecentFileEntry(path, legacy) { SavedRevision = evidence == "absent" ? null : proof });
        var recorded = Assert.Single(await storage.GetRecentFilesAsync());
        if (evidence == "stale")
        {
            File.Move(path, path + ".old");
            File.Copy(path + ".old", path);
        }
        var disk = await FileStamp.CaptureAsync(path);
        var current = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, disk));
        Assert.Equal(evidence != "stale", current.Identity.Id.SequenceEqual(proof.Identity.Id));
        var state = new LogTabState(TextEncodingKind.Utf8, AutoRefresh: false, Identity: current.Identity,
            Size: current.Size, Fingerprint: new(null, current.Digest));
        await HeadlessTests.WaitForAsync(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > recorded.LastWorkedMs);
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, Log: state)
            { ClosedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AutoRefresh = false, AutoDetectEncoding = false };
        await storage.SaveSessionAsync(new SessionState(reuse
            ? [new SessionTab(116, neighbor, TextEncodingKind.Utf8), closed with { Id = 118, ClosedAtMs = null }]
            : [], [closed]));
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(peer, "ShowHomeAsync");
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var existing = tabs.Values.Cast<object>().SingleOrDefault(t => Read<string?>(t, "Path") == path);
            Assert.Equal(reuse, existing is not null);
            if (reuse) Assert.NotNull(Read<object?>(existing!, "Deferred"));
            await CallAsync(window, "RestoreLastClosedAsync");
            if (reuse) Assert.Same(existing, Tab(window));
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal("замена", log.VisibleLogText.Text);
            Assert.Equal(TextEncodingKind.Utf8, log.CaptureState().Encoding);
            Assert.Null(log.OriginalLogRead);
            var matching = evidence == "matching";
            var query = matching ? Revision.Legacy.GetString("замена"u8) : "замена";
            Assert.Equal(1, await HistoryHitsAsync(peer, query));
            await CallAsync(peer, "ShowHomeAsync");
            var entry = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(matching ? legacy : TextEncodingKind.Utf8, entry.Encoding);
            Assert.Equal(current.Identity.Id, (entry.SavedRevision?.Identity ?? entry.Log?.Identity)?.Id);
            Assert.Equal(current.Digest, entry.SavedRevision?.Digest ?? entry.Log?.Fingerprint?.Digest);
            Assert.Equal(disk, await FileStamp.CaptureAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("return", false)]
    [InlineData("return-after", false)]
    [InlineData("return-locked", false)]
    [InlineData("return-closed", false)]
    [InlineData("copy", false)]
    [InlineData("before", false)]
    [InlineData("after", false)]
    [InlineData("keep", false)]
    [InlineData("before", true)]
    [InlineData("after", true)]
    [InlineData("keep", true)]
    public Task ClosedLogMatchesProtectedSaveAndReplacement(string replace, bool offsetOnly)
        => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(profile, "protected"));
        var path = Path.Combine(folder.FullName, "moved.txt");
        var restoreOriginal = replace.StartsWith("return", StringComparison.Ordinal) || replace == "copy";
        var beforeVerification = replace is not ("after" or "return-after" or "keep");
        await File.WriteAllTextAsync(path, restoreOriginal ? "замена" : "original");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var previous = new LogTabState(TextEncodingKind.Utf8, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new LogFingerprint(null, proof.Digest));
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, Log: offsetOnly ? null : previous);
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        if (restoreOriginal)
        {
            File.Move(path, path + ".old");
            File.Copy(path + ".old", path);
        }
        using var denied = new DeniedFolderWrite(folder.FullName);
        const string saved = "сохранено123";
        var window = new MainWindow([])
        {
            CanRequestUac = () => true,
            SaveWithUac = async (request, token) =>
            {
                denied.Restore();
                Assert.Equal(Revision.Legacy.GetBytes(saved), request.Payload);
                var stamp = await DocumentFiles.SaveBytesAsync(path, request.Payload, request.Expected, token);
                if (beforeVerification) await ReplaceAsync(stamp);
                return stamp;
            }
        };
        MainWindow? peer = null;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var writer = Tab(window);
            Invoke(window, "SetTabAutoRefresh", writer, false);
            Read<TextEditor>(writer, "Editor").Document.Text = saved;
            using var historyLock = replace == "return-locked"
                ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                : null;
            await ConfirmSaveAsAdministratorAsync(window);
            Assert.False(Read<bool>(writer, "Dirty"));
            var written = Read<FileStamp>(writer, "Stamp");
            var committed = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(beforeVerification, committed.SavedRevision is null);
            if (replace is "after" or "return-after") await ReplaceAsync(written);
            await CallAsync(peer, "ShowHomeAsync");
            if (replace == "return-closed")
            {
                await CallAsync(window, "CloseTabAsync", writer);
                await CallAsync(window, "SaveSessionAsync");
                var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
                await CallAsync(window, "RestoreClosedAsync", Assert.Single(history, item => item.Id == closed.Id));
            }
            else await CallAsync(window, "RestoreLastClosedAsync");
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.True(log.VisibleLogText.IsEffectivelyVisible);
            var expected = replace == "keep" ? saved : "замена";
            var first = log.VisibleLogText.Text;
            var hits = await HistoryHitsAsync(peer, expected);
            Assert.Equal(expected, first);
            Assert.Equal(1, hits);
            Assert.Equal(replace == "keep" ? Revision.Legacy.GetBytes(saved) : "замена"u8.ToArray(),
                await File.ReadAllBytesAsync(path));
            if (replace != "return-closed") await CallAsync(window, "CloseTabAsync", writer);
            if (historyLock is not null || replace == "return-closed")
            {
                var pending = Read<IDictionary>(Field(window, "_workspace")!, "PendingSaves");
                Assert.True(pending.Contains(path));
                historyLock?.Dispose();
                await CallAsync(peer, "ShowHomeAsync");
                Assert.False(pending.Contains(path));
                Assert.Equal(1, await HistoryHitsAsync(peer, expected));
            }
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            if (replace == "keep") Assert.Equal(TextEncodingKind.Windows1251, recent.Encoding);
            else Assert.NotEqual(TextEncodingKind.Windows1251, recent.Encoding);
            await CallAsync(window, "RestoreLastClosedAsync");
            Assert.Equal(expected, Read<TextEditor>(Tab(window), "Editor").Text);
        }
        finally
        {
            denied.Restore();
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }

        async Task ReplaceAsync(FileStamp stamp)
        {
            if (restoreOriginal && replace != "copy") File.Move(path + ".old", path, overwrite: true);
            else if (replace == "copy") File.Copy(path + ".old", path, overwrite: true);
            else await File.WriteAllTextAsync(path, "замена");
            File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
            var now = await FileStamp.CaptureAsync(path);
            Assert.Equal(stamp.Length, now.Length);
            Assert.Equal(stamp.LastWriteUtc, now.LastWriteUtc);
            Assert.NotEqual(stamp.Sha256, now.Sha256);
            if (restoreOriginal)
            {
                var actual = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, now));
                Assert.Equal(proof.Digest, actual.Digest);
                Assert.Equal(replace != "copy", actual.Identity.Id.SequenceEqual(proof.Identity.Id));
            }
        }
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public Task RepairingRecentKeepsOtherBookmarksForTheSameFile(bool verified, bool append, bool offsetOnly)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "views.log");
        const string prefix = "skip\nline\n";
        await File.WriteAllTextAsync(path, prefix + "замена");
        var before = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var first = new LogTabState(TextEncodingKind.Windows1251, Identity: before.Identity, Size: before.Size,
            Fingerprint: new LogFingerprint(null, before.Digest));
        if (append) await File.AppendAllTextAsync(path, "++");
        var bytes = await File.ReadAllBytesAsync(path);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var second = new LogTabState(TextEncodingKind.Utf8, Offset: prefix.Length, HiddenOffset: 5,
            Identity: proof.Identity, Size: proof.Size, Fingerprint: new LogFingerprint(null, proof.Digest));
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [
            new SessionTab(117, path, TextEncodingKind.Windows1251, LogOffset: 0, Log: offsetOnly ? null : first),
            new SessionTab(118, path, TextEncodingKind.Utf8, LogOffset: second.Offset, Log: second)]));
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8) { SavedRevision = verified ? proof : null });
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "RestoreLastClosedAsync");
            var opened = Read<LogView>(Tab(window), "Log");
            await opened.InitialPageLoad;
            Assert.EndsWith(Revision.Legacy.GetString(bytes.AsSpan(prefix.Length)), opened.VisibleLogText.Text);
            await CallAsync(window, "SaveSessionAsync");
            var fresh = StorageService.OpenDefault();
            var saved = Assert.Single((await fresh.LoadSessionAsync())!.ClosedTabs!, item => item.Id == 118);
            Assert.Equal(TextEncodingKind.Utf8, saved.Log?.Encoding);
            Assert.Equal(second.Offset, saved.LogOffset);
            Assert.Equal(second.Offset, saved.Log?.Offset);
            Assert.Equal(second.HiddenOffset, saved.Log?.HiddenOffset);
            Assert.Null(saved.OriginalLogRead);
            await CallAsync(window, "RestoreLastClosedAsync");
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            Assert.Equal(second.Offset, restored.CurrentOffset);
            Assert.Equal(append ? "замена++" : "замена", restored.VisibleLogText.Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateEditorPrefixHonorsNewerSave(bool save) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "previous.txt");
        var text = "замена\n" + string.Concat(Enumerable.Repeat("sample line\n", 20000));
        await File.WriteAllTextAsync(path, text);
        var stamp = await FileStamp.CaptureAsync(path);
        await StorageService.OpenDefault().SaveSessionAsync(new SessionState([], [new SessionTab(117, path,
            TextEncodingKind.Utf8, Stamp: stamp) { AutoDetectEncoding = false }]));
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, TextEncodingKind.Windows1251);
            var owner = Tab(window);
            var log = Read<LogView>(owner, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", owner, false);
            var bookmark = log.CaptureState();
            Assert.NotNull(bookmark.Identity);
            Assert.NotNull(bookmark.Fingerprint);
            Invoke(window, "QueueRecentRevision", owner, new RecentFileEntry(path, TextEncodingKind.Windows1251,
                true, Log: bookmark), false);

            // Hold the answer for the old handle until a peer publishes different bytes at the same path.
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ui = SynchronizationContext.Current!;
            var held = new HeldRead(ui, release.Task);
            Task reopen;
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            try
            {
                held.Install();
                try { reopen = CallAsync(window, "RestoreLastClosedAsync"); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => held.Queued);
                Assert.False(reopen.IsCompleted);
                var reader = Tab(window);
                Assert.NotSame(owner, reader);
                Assert.True(Read<bool>(reader, "Loading"));
                Assert.NotNull(Read<SessionTab>(reader, "Deferred").Stamp);
                if (save)
                {
                    text = "сохранено";
                    bytes = Revision.Legacy.GetBytes(text);
                    var written = await DocumentFiles.SaveBytesAsync(path, bytes, stamp, default);
                    var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, written));
                    Invoke(window, "QueueDiskRevision", owner, new RecentFileEntry(path, TextEncodingKind.Windows1251)
                        { SavedRevision = proof });
                    Assert.NotNull(Read<object?>(reader, "NewerDisk"));
                }
            }
            finally { release.TrySetResult(); }
            await reopen;
            Assert.Equal(text, Read<TextEditor>(Tab(window), "Editor").Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("bookmark")]
    [InlineData("offset")]
    [InlineData("writer")]
    [InlineData("append")]
    [InlineData("reader-append")]
    [InlineData("append", true)]
    [InlineData("reader-append", true)]
    public Task CheckingLogDoesNotChangeTheEditorReadingTheSameBytes(string mode, bool restart = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "views.txt");
        await File.WriteAllTextAsync(path, "проверка");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var log = new LogTabState(TextEncodingKind.Windows1251, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new LogFingerprint(null, proof.Digest));
        var storage = StorageService.OpenDefault();
        var write = mode is "writer" or "append";
        if (!write)
            await storage.SaveSessionAsync(new SessionState([], [new SessionTab(117, path, TextEncodingKind.Windows1251,
                LogOffset: 0, Log: mode == "offset" ? null : log)]));
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            var reader = Tab(window);
            Assert.Equal("проверка", Read<TextEditor>(reader, "Editor").Text);
            if (write)
            {
                Read<TextEditor>(reader, "Editor").Document.Text = "проверка!";
                await CallAsync(window, "SaveAsync", false);
                Invoke(window, "SetTabAutoRefresh", reader, false);
                Assert.NotNull(Assert.Single(await storage.GetRecentFilesAsync()).SavedRevision);
                if (mode == "append") await File.AppendAllTextAsync(path, "+");
                await CallAsync(window, "OpenPathAsync", path, true, TextEncodingKind.Windows1251);
                await Read<LogView>(Tab(window), "Log").InitialPageLoad;
                await CallAsync(window, "CloseTabAsync", Tab(window));
                await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8));
                await CallAsync(window, "ShowHomeAsync");
            }
            else if (mode == "reader-append")
            {
                Invoke(window, "SetTabAutoRefresh", reader, false);
                await File.AppendAllTextAsync(path, "+");
            }
            var expected = mode switch
            {
                "append" => "проверка!+",
                "reader-append" => "проверка+",
                "writer" => "проверка!",
                _ => "проверка"
            };
            var bytes = System.Text.Encoding.UTF8.GetBytes(expected);
            await CallAsync(window, "RestoreLastClosedAsync");
            var opened = Read<LogView>(Tab(window), "Log");
            await opened.InitialPageLoad;
            Assert.Equal(Revision.Legacy.GetString(bytes), opened.VisibleLogText.Text);
            await CallAsync(window, "SaveSessionAsync");
            var state = await StorageService.OpenDefault().LoadSessionAsync();
            var saved = Assert.Single(state!.Tabs, item => item.Path == path && item.Log is null);
            Assert.Equal(TextEncodingKind.Utf8, saved.DiskEncoding ?? saved.Encoding);
            Assert.False(saved.AutoDetectEncoding);
            await CallAsync(window, "CloseTabAsync", reader);
            if (restart)
            {
                await CallAsync(window, "SaveSessionAsync");
                await CloseAsync(window);
                window = await StartAsync();
            }
            await CallAsync(window, "RestoreLastClosedAsync");
            Assert.Equal(expected, Read<TextEditor>(Tab(window), "Editor").Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task VerifiedBookmarkSurvivesUnverifiedHistory(bool append, bool auto) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var chosen = new LogReadPreference(auto ? null : TextEncodingKind.Utf8);
        var storage = StorageService.OpenDefault();
        const TextEncodingKind legacy = TextEncodingKind.Windows1251;
        await File.WriteAllTextAsync(path, "начало", Revision.Legacy);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var previous = new LogTabState(legacy, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new LogFingerprint(null, proof.Digest));
        var closed = new SessionTab(117, path, legacy, Log: previous) { OriginalLogRead = chosen };
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8));
        if (append) await File.AppendAllTextAsync(path, "дописано", Revision.Legacy);
        var expected = append ? "началодописано" : "начало";
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(peer, "ShowHomeAsync");
            await CallAsync(window, "RestoreLastClosedAsync");
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal(expected, log.VisibleLogText.Text);
            Assert.Equal(chosen, log.OriginalLogRead);
            Assert.Equal(1, await HistoryHitsAsync(peer, expected));
            await CallAsync(window, "CloseTabAsync", Tab(window));
            await CallAsync(window, "SaveSessionAsync");
            var fresh = StorageService.OpenDefault();
            var final = Assert.Single((await fresh.LoadSessionAsync())!.ClosedTabs!, item => item.Path == path);
            Assert.Equal(chosen, final.OriginalLogRead);
            Assert.Equal(legacy, Assert.Single(await fresh.GetRecentFilesAsync()).Encoding);
            Assert.Equal(Revision.Legacy.GetBytes(expected), await File.ReadAllBytesAsync(path));
            await File.WriteAllTextAsync(path, "замена");
            await CallAsync(window, "RestoreLastClosedAsync");
            log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal("замена", log.VisibleLogText.Text);
            Assert.Null(log.OriginalLogRead);
            Assert.Equal("замена"u8.ToArray(), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("rewrite", false, false, false)]
    [InlineData("rewrite", true, false, false)]
    [InlineData("rewrite", false, true, false)]
    [InlineData("rewrite", true, true, false)]
    [InlineData("append", true, true, true)]
    [InlineData("rotate", false, false, false)]
    [InlineData("stream", true, false, true)]
    [InlineData("unverified", false, false, false)]
    public Task ClosedLogOnlyBorrowsTheWrittenRevision(string change, bool blockPath, bool restart, bool auto)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        await StorageService.OpenDefault().SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        await File.WriteAllTextAsync(path, "начало");
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Invoke(window, "NewTab", "receiver");
            TextEncodingKind? original = auto ? null : TextEncodingKind.Utf8;
            await CallAsync(peer, "OpenPathAsync", path, true, original);
            await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
            await CallAsync(peer, "MoveTabToWorkspaceAsync", Tab(peer), target.Id);
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var moved = Assert.Single(tabs.Values.Cast<object>(), t => Read<string?>(t, "Path") == path);
            Assert.NotNull(Read<object?>(moved, "Deferred"));
            await CallAsync(window, "CloseTabAsync", moved);
            var first = await ClosedAsync();
            Assert.Equal(original, first.Log?.Encoding);
            Assert.NotNull(first.Log!.Identity);
            Assert.NotNull(first.Log.Fingerprint);
            await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var writer = Tab(peer);
            Invoke(peer, "SetTabAutoRefresh", writer, false);

            if (change == "unverified")
            {
                // No file ID or digest: an unverified notification is not a user choice.
                Invoke(peer, "QueueDiskRevision", writer, new RecentFileEntry(path, TextEncodingKind.Windows1251));
                var unchanged = await ClosedAsync();
                Assert.Equal(first.Log.Encoding, unchanged.Log?.Encoding);
                Assert.Equal(first.Log.Identity.Id, unchanged.Log?.Identity?.Id);
                Assert.Equal(first.Log.Fingerprint.Digest, unchanged.Log?.Fingerprint?.Digest);
                Assert.Null(unchanged.OriginalLogRead);
                return;
            }

            var saved = change switch
            {
                "stream" => "сохранено" + new string('x', 64 * 1024),
                "rotate" => Revision.Legacy.GetString("другой"u8), // Same byte count as the replacement.
                _ => "сохранено"
            };
            var doc = Read<TextEditor>(writer, "Editor").Document;
            doc.Text = saved;
            var written = change == "rotate" ? path + ".old" : path;
            var undo = doc.UndoStack;
            Assert.False(undo.IsOriginalFile);
            FileStream? blocked = null;
            var marked = false;

            void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs ev)
            {
                if (ev.PropertyName != "IsOriginalFile" || !undo.IsOriginalFile) return;
                // The save has committed. Intervene before the window updates history.
                marked = true;
                if (blockPath) blocked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                if (change == "rotate")
                {
                    File.Move(path, written);
                    File.WriteAllText(path, "замена");
                    File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(written));
                }
            }

            undo.PropertyChanged += Changed;
            try
            {
                await CallAsync(peer, "SaveAsync", false);
                Assert.True(marked);
                Assert.Equal(blockPath, blocked is not null);
                Assert.False(Read<bool>(writer, "Dirty"));
            }
            finally
            {
                undo.PropertyChanged -= Changed;
                blocked?.Dispose();
            }

            Assert.Equal(Revision.Legacy.GetBytes(saved), await File.ReadAllBytesAsync(written));
            var stamp = await FileStamp.CaptureAsync(written);
            var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(written, stamp));
            var updated = await ClosedAsync();
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            if (restart)
            {
                await CloseAsync(peer);
                await CloseAsync(window);
                window = await StartAsync();
            }
            else await CallAsync(peer, "ShowHomeAsync");

            if (change == "rotate")
            {
                var replacement = await FileStamp.CaptureAsync(path);
                Assert.Equal(stamp.Length, replacement.Length);
                Assert.Equal(stamp.LastWriteUtc, replacement.LastWriteUtc);
                Assert.NotEqual(stamp.Sha256, replacement.Sha256);
            }
            else if (change == "append") await File.AppendAllTextAsync(path, "дописано", Revision.Legacy);
            else await File.WriteAllTextAsync(path, "замена");
            await CallAsync(window, "RestoreLastClosedAsync");
            Assert.Equal(path, Read<string>(Tab(window), "Path"));
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.True(log.VisibleLogText.IsEffectivelyVisible);
            var text = log.VisibleLogText.Text;
            var expected = change == "append" ? saved + "дописано" : "замена";
            var hits = restart ? (int?)null : await HistoryHitsAsync(peer, expected);
            Assert.Equal(expected, text);
            if (!restart) Assert.Equal(1, hits);
            Assert.Equal(change == "append" ? Revision.Legacy.GetBytes(expected) : "замена"u8.ToArray(),
                await File.ReadAllBytesAsync(path));
            Assert.Equal(original, Assert.IsType<LogReadPreference>(updated.OriginalLogRead).Encoding);
            Assert.Equal(TextEncodingKind.Windows1251, updated.Log?.Encoding);
            Assert.Equal(proof.Identity.Volume, updated.Log?.Identity?.Volume);
            Assert.Equal(proof.Identity.Id, updated.Log?.Identity?.Id);
            Assert.Equal(proof.Digest, updated.Log?.Fingerprint?.Digest);
            Assert.Equal(proof.Identity.Volume, recent.SavedRevision?.Identity.Volume);
            Assert.Equal(proof.Identity.Id, recent.SavedRevision?.Identity.Id);
            Assert.Equal(proof.Digest, recent.SavedRevision?.Digest);

            async Task<SessionTab> ClosedAsync()
            {
                await CallAsync(window, "SaveSessionAsync");
                var store = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
                return Assert.Single((await store.LoadSessionAsync())!.ClosedTabs!, tab => tab.Path == path);
            }
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });
}

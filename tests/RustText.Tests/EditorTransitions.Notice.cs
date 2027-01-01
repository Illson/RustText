using System.Collections;
using System.Text;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("closed", false, false)]
    [InlineData("closed", false, true)]
    [InlineData("closed", true, false)]
    [InlineData("closed", true, true)]
    [InlineData("forgotten", false, false)]
    [InlineData("forgotten", false, true)]
    [InlineData("forgotten", true, false)]
    [InlineData("forgotten", true, true)]
    [InlineData("existing", false, false)]
    [InlineData("existing", false, true)]
    [InlineData("existing", true, false)]
    [InlineData("existing", true, true)]
    [InlineData("existing-locked", false, false)]
    [InlineData("existing-locked", false, true)]
    [InlineData("existing-locked", true, false)]
    [InlineData("existing-locked", true, true)]
    [InlineData("deferred", false, false)]
    [InlineData("deferred", false, true)]
    [InlineData("deferred", true, false)]
    [InlineData("deferred", true, true)]
    [InlineData("session", false, false)]
    [InlineData("session", false, true)]
    [InlineData("session", true, false)]
    [InlineData("session", true, true)]
    public Task EditorHistoryAfterSavedNotice(string stage, bool log, bool keep) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var edge = new string('a', 256);
        var first = edge + "замена" + edge;
        var second = edge + "сохранено123" + edge;
        await File.WriteAllTextAsync(path, first);
        var original = await FileStamp.CaptureAsync(path);
        var storage = StorageService.OpenDefault();
        var existing = stage is "existing" or "existing-locked";
        var forgotten = stage == "forgotten" || existing;
        var alreadyClosed = stage == "closed" || forgotten;
        var reader = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: original) { AutoDetectEncoding = log };
        await storage.SaveSessionAsync(new SessionState([], alreadyClosed ? [reader] : []));
        await File.WriteAllTextAsync(path, second, Revision.Legacy);
        File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
        var written = await FileStamp.CaptureAsync(path);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, written));
        const TextEncodingKind legacy = TextEncodingKind.Windows1251;
        var bookmark = new LogTabState(legacy, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new(null, proof.Digest));
        var entry = log ? new RecentFileEntry(path, legacy, true, Log: bookmark)
            : new RecentFileEntry(path, legacy) { SavedRevision = proof };
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, true, legacy);
            var writer = Tab(window);
            await Read<LogView>(writer, "Log").InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", writer, false);
            var pending = alreadyClosed ? null : Invoke(window, "AddTab", reader.Id, null, false);
            if (pending is not null) Invoke(window, "SetDeferred", pending, reader);
            Invoke(window, "QueueDiskRevision", writer, entry);
            await CallAsync(window, "ShowHomeAsync");
            if (forgotten) await CallAsync(window, "ForgetRecentFileAsync", path);
            if (existing)
            {
                var other = Invoke(window, "AddTab", null, null, false)!;
                Invoke(window, "SetDeferred", other, reader with { Id = Read<long>(other, "Id") });
            }
            if (!keep)
            {
                await File.WriteAllTextAsync(path, first);
                File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
                var returned = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
                Assert.Equal(proof.Identity.Id, returned.Identity.Id);
                Assert.Equal(proof.Digest, returned.Digest);
                Assert.NotEqual(original.Sha256, written.Sha256);
            }
            if (stage == "deferred") await CallAsync(window, "CloseTabAsync", pending!);
            await CallAsync(window, "SaveSessionAsync");
            await CloseAsync(window);
            var fresh = StorageService.OpenDefault();
            var state = (await fresh.LoadSessionAsync())!;
            var saved = Assert.Single(stage == "session" ? state.Tabs : state.ClosedTabs!, tab => tab.Id == reader.Id);
            Assert.Equal(original, saved.Stamp);
            window = await StartAsync();
            Assert.Equal(!forgotten, (await fresh.GetRecentFilesAsync()).Any(item => item.Path == path));
            var owner = existing ? Assert.Single(((IDictionary)Field(window, "_tabs")!).Values.Cast<object>(),
                tab => Read<SessionTab?>(tab, "Deferred") is { Log: null, LogOffset: null } deferred && deferred.Path == path) : null;
            using var locked = stage == "existing-locked" ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            if (stage == "session")
            {
                var tab = ((IDictionary)Field(window, "_tabs")!)[reader.Id]!;
                Invoke(window, "Select", tab);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Loading"));
            }
            else await CallAsync(window, "RestoreClosedAsync", saved);
            if (owner is not null) Assert.Same(owner, Tab(window));
            var editor = Read<TextEditor>(Tab(window), "Editor");
            Assert.True(editor.IsEffectivelyVisible);
            var encoding = Read<TextEncodingKind>(Tab(window), "Encoding");
            var auto = Read<bool>(Tab(window), "AutoDetectEncoding");
            await CallAsync(window, "ShowHomeAsync");
            var hits = await HistoryHitsAsync(window, keep ? "сохранено" : "замена");
            if (locked is not null)
            {
                Assert.DoesNotContain(await fresh.GetRecentFilesAsync(), item => item.Path == path);
                locked.Dispose();
                await CallAsync(window, "ShowHomeAsync");
            }
            var actual = await FileStamp.CaptureAsync(path);
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            Assert.Multiple(
                () => Assert.Equal(1, hits),
                () => Assert.Equal(keep ? legacy : log ? (TextEncodingKind?)null : TextEncodingKind.Utf8, recent.Encoding),
                () => Assert.Equal(keep ? second : first, editor.Text),
                () => Assert.Equal(keep ? legacy : TextEncodingKind.Utf8, encoding),
                () => Assert.Equal(!keep && log, auto),
                () => Assert.Equal(keep ? written : original, actual));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Theory]
    [InlineData("read")]
    [InlineData("rename")]
    [InlineData("append")]
    [InlineData("cancel")]
    [InlineData("missing")]
    [InlineData("forget")]
    [InlineData("peer")]
    [InlineData("locked")]
    [InlineData("independent")]
    [InlineData("reader-rotate")]
    [InlineData("reader-rewrite")]
    public Task EditorHistoryWhileRestoringNotice(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        const string text = "замена";
        var edge = new string('a', 256);
        var original = edge + text + edge;
        await File.WriteAllTextAsync(path, original);
        var stamp = await FileStamp.CaptureAsync(path);
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [new SessionTab(117, path, TextEncodingKind.Utf8,
            Stamp: stamp) { AutoDetectEncoding = false }]));
        const TextEncodingKind legacy = TextEncodingKind.Windows1251;
        if (action != "independent") await File.WriteAllTextAsync(path, edge + "сохранено123" + edge, Revision.Legacy);
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "OpenPathAsync", path, true, legacy);
            var writer = Tab(window);
            var log = Read<LogView>(writer, "Log");
            await log.InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", writer, false);
            if (action != "independent")
            {
                if (action is not ("reader-rotate" or "reader-rewrite"))
                    Invoke(window, "QueueDiskRevision", writer, new RecentFileEntry(path, legacy, true, Log: log.CaptureState()));
                await CallAsync(peer, "ShowHomeAsync");
                if (action == "reader-rotate") File.Move(path, path + ".previous");
                if (action is "reader-rotate" or "reader-rewrite") original = "b" + original[1..];
                await File.WriteAllTextAsync(path, original);
                File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
                if (action is "reader-rotate" or "reader-rewrite") stamp = await FileStamp.CaptureAsync(path);
            }
            Assert.Equal(legacy, (await RecentAsync()).Encoding);
            if (action is "reader-rotate" or "reader-rewrite")
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                Assert.Equal(original, Read<TextEditor>(Tab(window), "Editor").Text);
                await CallAsync(peer, "ShowHomeAsync");
                Assert.Equal(1, await HistoryHitsAsync(peer, text));
                await CallAsync(window, "CloseTabAsync", writer);
                Assert.Equal(TextEncodingKind.Utf8, (await RecentAsync()).Encoding);
                Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
                return;
            }
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ui = SynchronizationContext.Current!;
            var held = new HeldRead(ui, release.Task);
            Task reopen;
            try
            {
                held.Install();
                try { reopen = CallAsync(window, "RestoreLastClosedAsync"); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => held.Queued);
                Assert.False(reopen.IsCompleted);
                var reader = Tab(window);
                Assert.True(Read<bool>(reader, "Loading"));
                if (action == "cancel") Read<CancellationTokenSource>(reader, "LoadCancellation").Cancel();
                if (action == "rename")
                {
                    File.Move(path, path + ".previous");
                    await File.WriteAllTextAsync(path, original);
                    File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
                }
                if (action == "append")
                {
                    original += "!";
                    await File.AppendAllTextAsync(path, "!");
                    stamp = await FileStamp.CaptureAsync(path);
                }
                if (action == "missing") File.Move(path, path + ".paused");
                if (action == "forget") await CallAsync(peer, "ForgetRecentFileAsync", path);
                if (action == "peer")
                {
                    await CallAsync(peer, "OpenPathAsync", path, true, legacy);
                    await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
                    Assert.NotNull(Read<object?>(reader, "NewerDisk"));
                }
            }
            finally { release.TrySetResult(); }
            if (action is "cancel" or "missing")
            {
                if (action == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reopen);
                else
                {
                    await Assert.ThrowsAsync<FileNotFoundException>(() => reopen);
                    File.Move(path + ".paused", path);
                }
                await CallAsync(peer, "ShowHomeAsync");
                Assert.Equal(legacy, (await RecentAsync()).Encoding);
                reopen = CallAsync(window, "RestoreLastClosedAsync");
            }
            var independent = action is "independent" or "peer";
            using (action == "locked" ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                await reopen;
                Assert.Equal(original, Read<TextEditor>(Tab(window), "Editor").Text);
                await CallAsync(peer, "ShowHomeAsync");
                if (action == "forget")
                {
                    Assert.DoesNotContain(await storage.GetRecentFilesAsync(), item => item.Path == path);
                    return;
                }
                var query = independent ? Revision.Legacy.GetString("замена"u8) : text;
                Assert.Equal(1, await HistoryHitsAsync(peer, query));
                if (action == "locked") Assert.Equal(legacy, (await RecentAsync()).Encoding);
                await CallAsync(window, "CloseTabAsync", writer);
                if (action == "peer") await CallAsync(window, "CloseTabAsync", Tab(window));
            }
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(independent ? legacy : TextEncodingKind.Utf8, (await RecentAsync()).Encoding);
            Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }

        async Task<RecentFileEntry> RecentAsync() =>
            Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
    });

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    public Task EditorHistoryAfterAReaderChoosesDuringReuse(bool replace, bool during, bool manual) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        const string text = "замена";
        await File.WriteAllTextAsync(path, replace ? "оригин" : text);
        var stamp = await FileStamp.CaptureAsync(path);
        var saved = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: stamp) { AutoDetectEncoding = false };
        await StorageService.OpenDefault().SaveSessionAsync(new SessionState([], [saved]));
        var window = await StartAsync();
        MainWindow? peer = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            var owner = Tab(window);
            Invoke(window, "SetTabAutoRefresh", owner, false);
            if (replace) await File.WriteAllTextAsync(path, text);
            var disk = await FileStamp.CaptureAsync(path);
            var explicitAfter = manual && !during;
            if (explicitAfter) await ChooseLogAsync();
            var ui = SynchronizationContext.Current!;
            var held = new HeldRead(ui, release.Task);
            held.Install();
            Task reopen;
            try
            {
                reopen = manual ? CallAsync(window, "ReloadAsync", owner, TextEncodingKind.Utf8)
                    : CallAsync(window, "RestoreLastClosedAsync");
            }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => held.Queued || reopen.IsCompleted);
            Assert.False(reopen.IsCompleted);
            if (during) await ChooseLogAsync();
            release.TrySetResult();
            await reopen;
            Assert.Same(owner, Tab(window));
            Assert.Equal(text, Read<TextEditor>(owner, "Editor").Text);
            if (!during && !manual) await ChooseLogAsync();
            var query = Revision.Legacy.GetString("замена"u8);
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(peer, query));
            await CallAsync(window, "CloseTabAsync", owner);
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(disk, await FileStamp.CaptureAsync(path));
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            var hits = await HistoryHitsAsync(peer, explicitAfter ? text : query);
            Assert.Multiple(() => Assert.Equal(1, hits),
                () => Assert.Equal(explicitAfter ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251, recent.Encoding),
                () => Assert.Equal(!explicitAfter, recent.ViewAsLog));

            async Task ChooseLogAsync()
            {
                await CallAsync(peer, "OpenPathAsync", path, true, TextEncodingKind.Windows1251);
                await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
                Assert.NotNull(Read<object?>(owner, "NewerDisk"));
            }
        }
        finally
        {
            release.TrySetResult();
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("loading", false)]
    [InlineData("loading", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    [InlineData("forget", false)]
    [InlineData("forget", true)]
    [InlineData("edit", false)]
    [InlineData("edit", true)]
    [InlineData("edit-recent", false)]
    [InlineData("edit-recent", true)]
    [InlineData("edit-rotate", false)]
    [InlineData("edit-append", false)]
    [InlineData("edit-undo", false)]
    [InlineData("edit-forget", false)]
    [InlineData("edit-peer", false)]
    [InlineData("loaded", false)]
    [InlineData("loaded", true)]
    public Task EditorHistoryWhenActivationMeetsRestore(string action, bool keep) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var other = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(other, "stay");
        var interruptEdit = action is "edit-undo" or "edit-forget" or "edit-peer";
        var edge = interruptEdit ? new string('a', 256) : "";
        var first = edge + "замена" + edge;
        var second = edge + "сохранено123" + edge;
        const TextEncodingKind legacy = TextEncodingKind.Windows1251;
        await File.WriteAllTextAsync(path, first);
        var original = await FileStamp.CaptureAsync(path);
        var saved = new SessionTab(117, path, legacy, Stamp: original)
        {
            AutoDetectEncoding = false, DiskEncoding = legacy, OriginalLogRead = new(TextEncodingKind.Utf8), AutoRefresh = false
        };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([new SessionTab(116, other, TextEncodingKind.Utf8), saved],
            [saved with { Id = 118, ClosedAtMs = 2 }]));
        var edit = action.StartsWith("edit", StringComparison.Ordinal);
        if (keep || edit || action == "loaded") await File.WriteAllTextAsync(path, second, Revision.Legacy);
        if (interruptEdit || action is "edit-recent" or "edit-rotate" or "edit-append")
        {
            var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
            await storage.AddRecentAsync(new RecentFileEntry(path, legacy) { SavedRevision = proof });
        }
        if (action == "forget") await storage.AddRecentAsync(new RecentFileEntry(path, legacy));
        var window = await StartAsync();
        MainWindow? peer = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var tab = ((IDictionary)Field(window, "_tabs")!)[saved.Id]!;
            Assert.NotNull(Read<SessionTab?>(tab, "Deferred"));
            if (action == "edit-peer")
            {
                Invoke(window, "NewTab", "other");
                await CallAsync(window, "OpenTabWindow", Tab(window), null);
                peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            }
            TextEditor? edited = null;
            if (edit || action == "loaded")
            {
                await CallAsync(window, "OpenDeferredTabAsync", tab);
                var before = Read<TextEditor>(tab, "Editor");
                Assert.Equal(second, before.Text);
                if (edit)
                {
                    edited = before;
                    before.Document.Insert(0, "KEEP");
                    Assert.True(Read<bool>(tab, "Dirty"));
                }
                if (action == "edit-rotate") File.Move(path, path + ".previous");
                if (!keep) await File.WriteAllTextAsync(path, first);
                if (action == "edit-append") await File.AppendAllTextAsync(path, "!");
            }
            // The very same command can start a read, join one or leave a dirty
            // document untouched. Hold the continuation, not a timer or disk IO.
            if (interruptEdit || !edit && action != "loaded")
            {
                var ui = SynchronizationContext.Current!;
                var held = new HeldRead(ui, release.Task);
                held.Install();
                Task restore;
                try
                {
                    if (action == "loading") Invoke(window, "Select", tab);
                    restore = CallAsync(window, "RestoreLastClosedAsync");
                }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => held.Queued || restore.IsCompleted);
                Assert.False(restore.IsCompleted);
                Assert.Equal(!edit, Read<bool>(tab, "Loading"));
                if (action == "edit-undo") edited!.Undo();
                if (peer is not null)
                {
                    await CallAsync(peer, "OpenPathAsync", path, true, legacy);
                    await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
                    Assert.NotNull(Read<object?>(tab, "NewerDisk"));
                }
                if (action == "cancel") Read<CancellationTokenSource>(tab, "LoadCancellation").Cancel();
                if (action is "forget" or "edit-forget") await CallAsync(window, "ForgetRecentFileAsync", path);
                release.TrySetResult();
                await restore;
                if (action == "cancel")
                {
                    Assert.NotNull(Read<SessionTab?>(tab, "Deferred"));
                    Assert.DoesNotContain(await storage.GetRecentFilesAsync(), item => item.Path == path);
                    await CallAsync(window, "RestoreLastClosedAsync");
                }
            }
            else await CallAsync(window, "RestoreLastClosedAsync");
            Assert.Same(tab, Tab(window));
            var current = Read<TextEditor>(tab, "Editor");
            var expected = keep ? second : action == "edit-append" ? first + "!" : first;
            var dirty = edit && action != "edit-undo";
            Assert.Equal(!edit ? expected : dirty ? "KEEP" + second : second, current.Text);
            Assert.Equal(dirty, Read<bool>(tab, "Dirty"));
            await CallAsync(window, "ShowHomeAsync");
            if (action is "forget" or "edit-forget")
            {
                Assert.DoesNotContain(await storage.GetRecentFilesAsync(), item => item.Path == path);
                return;
            }
            var query = keep ? "сохранено" : "замена";
            if (peer is not null) query = Revision.Legacy.GetString(Encoding.UTF8.GetBytes(query));
            var hits = await HistoryHitsAsync(window, query);
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            if (edited is not null)
            {
                Assert.Same(edited, current);
                Assert.Equal(0, await HistoryHitsAsync(window, "KEEP"));
                if (dirty) edited.Undo();
                Assert.Equal(second, edited.Text);
            }
            await CallAsync(window, "CloseTabAsync", tab);
            await CallAsync(window, "ShowHomeAsync");
            var again = await HistoryHitsAsync(window, query);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Multiple(
                () => Assert.Equal(1, hits),
                () => Assert.Equal(keep || peer is not null ? legacy : TextEncodingKind.Utf8, recent.Encoding),
                () => Assert.Equal(1, again),
                () => Assert.Equal(keep ? Revision.Legacy.GetBytes(second) : Encoding.UTF8.GetBytes(expected), bytes));
        }
        finally
        {
            release.TrySetResult();
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });
}

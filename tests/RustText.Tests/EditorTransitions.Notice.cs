using System.Collections;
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
        var alreadyClosed = stage is "closed" or "forgotten";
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
            if (stage == "forgotten") await CallAsync(window, "ForgetRecentFileAsync", path);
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
            Assert.Equal(stage != "forgotten", (await fresh.GetRecentFilesAsync()).Any(item => item.Path == path));
            if (stage == "session")
            {
                var tab = ((IDictionary)Field(window, "_tabs")!)[reader.Id]!;
                Invoke(window, "Select", tab);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Loading"));
            }
            else await CallAsync(window, "RestoreClosedAsync", saved);
            var editor = Read<TextEditor>(Tab(window), "Editor");
            Assert.True(editor.IsEffectivelyVisible);
            var encoding = Read<TextEncodingKind>(Tab(window), "Encoding");
            var auto = Read<bool>(Tab(window), "AutoDetectEncoding");
            await CallAsync(window, "ShowHomeAsync");
            var hits = await HistoryHitsAsync(window, keep ? "сохранено" : "замена");
            var actual = await FileStamp.CaptureAsync(path);
            Assert.Multiple(
                () => Assert.Equal(1, hits),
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
}

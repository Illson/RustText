using System.Collections;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public Task RestoredDiskAfterWriterCloses(bool recent, bool auto, bool closeBeforeRetry)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        await File.WriteAllTextAsync(path, "начало");
        var storage = StorageService.OpenDefault();
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            TextEncodingKind? original = auto ? null : TextEncodingKind.Utf8;
            await CallAsync(window, "OpenPathAsync", path, true, original);
            await Read<LogView>(Tab(window), "Log").InitialPageLoad;
            await CallAsync(window, "CloseTabAsync", Tab(window));
            await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var writer = Tab(peer);
            Invoke(peer, "SetTabAutoRefresh", writer, false);
            var editor = Read<TextEditor>(writer, "Editor");
            editor.Document.Text = "сохранено";
            await CallAsync(peer, "SaveAsync", false);
            Assert.False(Read<bool>(writer, "Dirty"));
            Assert.Equal(Revision.Legacy.GetBytes("сохранено"), await File.ReadAllBytesAsync(path));
            if (!recent) await CallAsync(window, "ForgetRecentFileAsync", path);
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(recent, (await storage.GetRecentFilesAsync()).Any(entry => entry.Path == path));
            File.Move(path, path + ".old");
            await File.WriteAllTextAsync(path, "замена");
            var stamp = await FileStamp.CaptureAsync(path);
            var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
            using (closeBeforeRetry ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                var log = Read<LogView>(Tab(window), "Log");
                await log.InitialPageLoad;
                Assert.Equal("замена", log.VisibleLogText.Text);
                Assert.Equal(1, await HistoryHitsAsync(peer, "замена"));
                Assert.Equal("сохранено", editor.Text);
                if (closeBeforeRetry) await CallAsync(peer, "CloseTabAsync", writer);
            }
            await CallAsync(peer, "ShowHomeAsync");
            if (!closeBeforeRetry)
            {
                var confirmed = Assert.Single(await storage.GetRecentFilesAsync(), entry => entry.Path == path);
                Assert.Equal(original, confirmed.Encoding);
                await CallAsync(peer, "CloseTabAsync", writer);
                await CallAsync(peer, "ShowHomeAsync");
            }
            var hits = await HistoryHitsAsync(peer, "замена");
            var entry = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
            Assert.Multiple(
                () => Assert.Equal(1, hits),
                () => Assert.Equal(original, entry.Encoding),
                () => Assert.Equal(proof.Identity.Id, entry.Log?.Identity?.Id),
                () => Assert.Equal(proof.Digest, entry.Log?.Fingerprint?.Digest));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, false, true, true)]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, true, false, false, false, true)]
    [InlineData(false, true, false, false, false, true)]
    [InlineData(false, true, true, true, false, true)]
    [InlineData(false, true, false, false, true, true)]
    public Task RestoredDiskWhileEditingPage(bool recent, bool edit, bool auto, bool locked,
        bool append = false, bool ordinary = false)
        => CheckRestoredDiskAsync(recent, edit, auto, locked, append, ordinary, readFirst: false, restore: true);

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(true, false, true, true, true)]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, true, false, true)]
    public Task RestoredDiskWhenPeerReadsFirst(bool ordinary, bool restore, bool auto,
        bool recent = false, bool locked = false)
        => CheckRestoredDiskAsync(recent, true, auto, locked, false, ordinary, readFirst: true, restore);

    [Theory]
    [InlineData(true, true, "rotate")]
    [InlineData(true, false, "rotate")]
    [InlineData(false, true, "rotate")]
    [InlineData(false, false, "rotate")]
    [InlineData(true, true, "rewrite")]
    [InlineData(true, false, "rewrite")]
    [InlineData(true, true, "same")]
    [InlineData(true, false, "same")]
    [InlineData(false, true, "same")]
    [InlineData(false, false, "same")]
    [InlineData(true, true, "rotate", true)]
    [InlineData(true, false, "rotate", true)]
    [InlineData(false, true, "rotate", true)]
    [InlineData(false, false, "rotate", true)]
    public Task RestoredDiskAfterClosingAnOlderReader(bool oldLog, bool newLog, string change, bool fromClosed = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var bytes = "замена"u8.ToArray();
        var same = change == "same";
        // A closed editor must first read valid UTF-8. Both versions have equal length.
        var originalBytes = same ? bytes : fromClosed ? "оригин"u8.ToArray() : Revision.Legacy.GetBytes("сохранено123");
        await File.WriteAllBytesAsync(path, originalBytes);
        var before = await FileStamp.CaptureAsync(path);
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            if (fromClosed)
            {
                await CallAsync(peer, "OpenPathAsync", path, newLog, TextEncodingKind.Utf8);
                if (newLog) await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
                await CallAsync(peer, "CloseTabAsync", Tab(peer));
            }
            await CallAsync(window, "OpenPathAsync", path, oldLog, TextEncodingKind.Windows1251);
            var old = Tab(window);
            if (oldLog) await Read<LogView>(old, "Log").InitialPageLoad;
            Invoke(window, "SetTabAutoRefresh", old, false);
            Assert.Equal(before, await FileStamp.CaptureAsync(path));
            await CallAsync(window, "ForgetRecentFileAsync", path);
            if (!same)
            {
                if (change == "rotate") File.Move(path, path + ".old");
                await File.WriteAllBytesAsync(path, bytes);
                File.SetLastWriteTimeUtc(path, before.LastWriteUtc);
            }
            var now = await FileStamp.CaptureAsync(path);
            Assert.Equal(before.Length, now.Length);
            Assert.Equal(before.LastWriteUtc, now.LastWriteUtc);
            Assert.Equal(same, before.Sha256 == now.Sha256);
            if (fromClosed) await CallAsync(peer, "RestoreLastClosedAsync");
            else await CallAsync(peer, "OpenPathAsync", path, newLog, TextEncodingKind.Utf8);
            var opened = Tab(peer);
            if (newLog) await Read<LogView>(opened, "Log").InitialPageLoad;
            string? Visible(object tab, bool log) => log ? Read<LogView>(tab, "Log").VisibleLogText.Text
                : Read<TextEditor>(tab, "Editor").Text;
            Assert.Equal("замена", Visible(opened, newLog));
            Assert.Equal(Revision.Legacy.GetString(originalBytes), Visible(old, oldLog));
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(peer, "замена"));
            await CallAsync(window, "CloseTabAsync", old);
            await CallAsync(peer, "ShowHomeAsync");
            var after = await HistoryHitsAsync(peer, "замена");
            var last = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            if (same)
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                if (oldLog) await Read<LogView>(Tab(window), "Log").InitialPageLoad;
                Assert.Equal(Revision.Legacy.GetString(bytes), Visible(Tab(window), oldLog));
            }
            Assert.Equal(now, await FileStamp.CaptureAsync(path));
            Assert.Multiple(
                () => Assert.Equal(1, after),
                () => Assert.Equal(TextEncodingKind.Utf8, last.Encoding),
                () => Assert.Equal(newLog, last.ViewAsLog));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public Task RestoredDiskAfterClosingAnUnloadedPeer(bool oldLog, bool newLog, bool replace)
        => CheckUnloadedReaderAsync(oldLog, newLog, replace ? "rotate" : "same", restart: false);

    [Theory]
    [InlineData(true, false, "rotate")]
    [InlineData(true, true, "rotate")]
    [InlineData(true, true, "same")]
    [InlineData(true, false, "rewrite")]
    [InlineData(true, false, "same")]
    [InlineData(true, false, "append")]
    [InlineData(false, false, "rotate")]
    [InlineData(false, true, "rotate")]
    [InlineData(false, false, "same")]
    [InlineData(false, false, "rewrite")]
    [InlineData(false, false, "append")]
    [InlineData(true, false, "rotate", "matching")]
    [InlineData(true, true, "rotate", "matching")]
    [InlineData(false, true, "same", "matching")]
    [InlineData(false, false, "same", "matching")]
    [InlineData(true, false, "rotate", "auto")]
    [InlineData(true, false, "rotate", "locked")]
    [InlineData(false, false, "same", "locked")]
    public Task RestoredDiskAfterRestartBeforePassiveClose(bool oldLog, bool newLog, string change, string option = "")
        => CheckUnloadedReaderAsync(oldLog, newLog, change, restart: true, option);

    [Theory]
    [InlineData("rotate", "log")]
    [InlineData("rewrite", "log")]
    [InlineData("append", "log")]
    [InlineData("same", "log")]
    [InlineData("rotate", "save")]
    [InlineData("rewrite", "save")]
    [InlineData("append", "save")]
    [InlineData("same", "save")]
    [InlineData("rotate", "log", false)]
    [InlineData("rewrite", "save", false)]
    [InlineData("rotate", "log-auto")]
    [InlineData("rewrite", "log-auto")]
    [InlineData("rotate", "log-locked")]
    [InlineData("rotate", "save-locked")]
    [InlineData("rotate", "log-restored")]
    [InlineData("rewrite", "save-restored")]
    [InlineData("append", "log-restored")]
    [InlineData("same", "save-restored")]
    [InlineData("rotate", "save-close")]
    [InlineData("rewrite", "log-close")]
    [InlineData("append", "log-match")]
    [InlineData("same", "save-match")]
    [InlineData("rotate", "log-match")]
    [InlineData("rewrite", "save-match")]
    public Task RestoredDiskWhenAnEditorFollowsEarlierEvidence(string change, string option, bool restart = true)
        => CheckUnloadedReaderAsync(true, false, change, restart, option);

    [Theory]
    [InlineData("rotate", "log")]
    [InlineData("rewrite", "log")]
    [InlineData("same", "log")]
    [InlineData("append", "log")]
    [InlineData("rotate", "save")]
    [InlineData("rewrite", "save")]
    [InlineData("same", "save")]
    [InlineData("append", "save")]
    [InlineData("rotate", "log-auto")]
    [InlineData("rewrite", "save-auto")]
    [InlineData("rotate", "log", false)]
    [InlineData("rewrite", "save", false)]
    public Task RestoredDiskWhenRestoredEditorStaysOpen(string change, string option, bool restart = true)
        => CheckUnloadedReaderAsync(true, false, change, restart, option, RestoredEditor.KeepOpen);

    [Theory]
    [InlineData("rotate", "log")]
    [InlineData("rewrite", "save")]
    [InlineData("same", "log")]
    [InlineData("append", "save")]
    [InlineData("rotate", "log-auto")]
    [InlineData("rewrite", "save-auto")]
    public Task RestoredDiskWhenAnExistingEditorStaysOpen(string change, string option)
        => CheckUnloadedReaderAsync(true, false, change, true, option, RestoredEditor.Reuse);

    private enum RestoredEditor { None, KeepOpen, Reuse }

    private static Task CheckUnloadedReaderAsync(bool oldLog, bool newLog, string change, bool restart,
        string option = "", RestoredEditor restored = RestoredEditor.None)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var other = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(other, "stay");
        var replace = change is "rotate" or "rewrite";
        await File.WriteAllTextAsync(path, replace ? "оригин" : "замена");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        var stamp = await FileStamp.CaptureAsync(path);
        var legacy = option == "matching" || option.EndsWith("-match", StringComparison.Ordinal)
            ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251;
        var keepRestored = restored != RestoredEditor.None;
        var restore = keepRestored || option.EndsWith("-restored", StringComparison.Ordinal);
        TextEncodingKind? next = option.EndsWith("auto", StringComparison.Ordinal) ? null : TextEncodingKind.Utf8;
        var locked = option.EndsWith("locked", StringComparison.Ordinal);
        var priorLog = option.StartsWith("log", StringComparison.Ordinal);
        var priorSave = option.StartsWith("save", StringComparison.Ordinal);
        var pending = new SessionTab(117, path, legacy, SelectionStart: oldLog ? 0 : 3, Stamp: stamp, LastWorkedMs: 1)
            { AutoDetectEncoding = false, AutoRefresh = false };
        if (oldLog)
        {
            var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
            pending = pending with
            {
                LogOffset = 0, Stamp = null,
                Log = new LogTabState(legacy, Identity: proof.Identity, Size: stamp.Length, Fingerprint: new(null, proof.Digest))
            };
        }
        var storage = StorageService.OpenDefault();
        if (priorSave)
            await storage.AddRecentAsync(new RecentFileEntry(path, next) { SavedRevision = LogView.CaptureSavedRevision(path, stamp) });
        await storage.SaveSessionAsync(new SessionState([new SessionTab(116, other, TextEncodingKind.Utf8), pending], []));
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var old = Assert.Single(tabs.Values.Cast<object>(), tab => Read<string?>(tab, "Path") == path);
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            if (priorLog)
            {
                await CallAsync(peer, "OpenPathAsync", path, true, next);
                await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
                await CallAsync(peer, "CloseTabAsync", Tab(peer));
            }
            if (priorLog || priorSave)
            {
                var before = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
                Assert.Equal(next, before.Encoding);
                Assert.NotNull(priorLog ? before.Log?.Fingerprint?.Digest : before.SavedRevision?.Digest);
            }
            object? reused = null;
            if (restore)
            {
                await CallAsync(peer, "OpenPathAsync", path, false, next);
                await CallAsync(peer, "CloseTabAsync", Tab(peer));
                if (restored == RestoredEditor.Reuse)
                {
                    await CallAsync(peer, "OpenPathAsync", path, false, next);
                    Invoke(peer, "SetTabAutoRefresh", Tab(peer), false);
                    reused = Tab(peer);
                }
            }
            if (replace)
            {
                if (change == "rotate") File.Move(path, path + ".old");
                await File.WriteAllTextAsync(path, "замена");
            }
            if (change == "append") await File.AppendAllTextAsync(path, " текст");
            File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
            var disk = await FileStamp.CaptureAsync(path);
            Assert.Equal(change != "same", stamp.Sha256 != disk.Sha256);
            if (restore) await CallAsync(peer, "RestoreLastClosedAsync");
            else await CallAsync(peer, "OpenPathAsync", path, newLog, next);
            if (newLog) await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
            else Assert.StartsWith("замена", Read<TextEditor>(Tab(peer), "Editor").Text);
            if (reused is not null) Assert.Same(reused, Tab(peer));
            if (restore && !keepRestored || option.EndsWith("-close", StringComparison.Ordinal))
                await CallAsync(peer, "CloseTabAsync", Tab(peer));
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(peer, "замена"));
            if (restart)
            {
                await CloseAsync(peer);
                await CallAsync(window, "SaveSessionAsync");
                await CloseAsync(window);
                window = await StartAsync();
                tabs = (IDictionary)Field(window, "_tabs")!;
                old = Assert.Single(tabs.Values.Cast<object>(), tab => Read<string?>(tab, "Path") == path);
                Assert.Null(Read<object?>(old, "NewerDisk"));
            }
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            Assert.True(recent.LastWorkedMs > new DateTimeOffset(disk.LastWriteUtc).ToUnixTimeMilliseconds());
            Assert.Equal(next, recent.Encoding);
            Assert.Equal(newLog, recent.ViewAsLog);
            var keepProof = (priorLog || priorSave) && !replace;
            var deferred = Read<SessionTab>(old, "Deferred");
            Assert.NotNull(deferred);
            Assert.Equal(legacy, deferred.Encoding);
            Assert.Null(deferred.OriginalLogRead);
            Assert.NotSame(old, Tab(window));
            using (locked ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                       FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                await CallAsync(window, "CloseTabAsync", old);
                if (locked)
                {
                    await CallAsync(window, "ShowHomeAsync");
                    Assert.Equal(1, await HistoryHitsAsync(window, "замена"));
                }
            }
            await CallAsync(window, "SaveSessionAsync");
            var closed = Assert.Single((await StorageService.OpenDefault().LoadSessionAsync())!.ClosedTabs!, item => item.Id == pending.Id);
            var search = restart ? window : peer;
            await CallAsync(search, "ShowHomeAsync");
            var hits = await HistoryHitsAsync(search, "замена");
            var last = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(disk, await FileStamp.CaptureAsync(path));
            Assert.Multiple(
                () => Assert.Equal(1, hits),
                () => Assert.Equal(keepProof, recent.SavedRevision is not null),
                () => Assert.Equal(keepProof, last.SavedRevision is not null),
                () => Assert.Equal(next, last.Encoding),
                () => Assert.Equal(newLog, last.ViewAsLog),
                () => Assert.Equal(recent.SelectionStart, last.SelectionStart),
                () => Assert.Equal(recent.LastWorkedMs, last.LastWorkedMs),
                () => Assert.Equal((newLog && replace) || (!oldLog && change == "append") ? TextEncodingKind.Utf8 : legacy,
                    closed.Log is { } log ? log.Encoding : closed.DiskEncoding ?? closed.Encoding));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    private static Task CheckRestoredDiskAsync(bool recent, bool edit, bool auto, bool locked, bool append,
        bool ordinary, bool readFirst, bool restore)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        const TextEncodingKind legacy = TextEncodingKind.Windows1251;
        await File.WriteAllTextAsync(path, "сохранено", Revision.Legacy);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var before = new LogTabState(legacy, AutoRefresh: false, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new(null, proof.Digest));
        var original = new LogReadPreference(auto ? null : TextEncodingKind.Utf8);
        var saved = new SessionTab(117, path, legacy, LogOffset: 0, Log: before)
            { OriginalLogRead = original, AutoDetectEncoding = false, AutoRefresh = false, ClosedAtMs = 1 };
        var storage = StorageService.OpenDefault();
        // A paged tab also matches an ordinary editor. Its live buffer is not the disk.
        var live = ordinary ? new SessionTab(116, path, legacy) { AutoDetectEncoding = false, AutoRefresh = false }
            : saved with { Id = 116, ClosedAtMs = null };
        if (ordinary) saved = saved with { Log = before with { EditPages = true } };
        await storage.SaveSessionAsync(new SessionState([live], [saved]));
        if (recent) await storage.AddRecentAsync(new RecentFileEntry(path, legacy) { SavedRevision = proof });
        else await storage.RemoveRecentAsync(path);
        var window = await StartAsync();
        MainWindow? peer = null;
        var target = Tab(window);
        var log = Read<LogView?>(target, "Log");
        var editor = Read<TextEditor?>(target, "Editor");
        try
        {
            if (ordinary) Assert.IsAssignableFrom<TextEditor>(editor).Document.Insert(0, "KEEP");
            else await Assert.IsType<LogView>(log).InitialPageLoad;
            if (edit && log is not null)
            {
                await HeadlessTests.WaitForAsync(() => window.IsActive && log.IsEffectivelyVisible);
                window.UpdateLayout();
                var button = Assert.IsType<Button>(Field(log, "_editPageButton"));
                Assert.True(button.IsEffectivelyVisible && button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is { } visible
                    && TopLevel.GetTopLevel(visible.TextArea) == window);
                var page = log.VisiblePageEditor!;
                Assert.True(page.TextArea.Focus());
                page.Select(0, 0);
                window.KeyTextInput("KEEP");
                Assert.True(log.HasPendingEdit);
                Assert.Equal("KEEPсохранено", page.Text);
            }
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(peer, "ShowHomeAsync");
            Assert.Equal(recent, (await storage.GetRecentFilesAsync()).Any(entry => entry.Path == path));
            if (append) await File.AppendAllTextAsync(path, " ещё", Revision.Legacy);
            else
            {
                File.Move(path, path + ".old");
                await File.WriteAllTextAsync(path, "замена");
            }
            var stamp = await FileStamp.CaptureAsync(path);
            var verified = append ? proof : Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
            var decoder = append ? legacy : original.Encoding;
            var expected = append ? "сохранено ещё" : "замена";
            int hits;
            using (locked ? File.Open(Path.Combine(storage.RootDirectory, "recent-files.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                if (readFirst)
                {
                    await CallAsync(peer, "OpenPathAsync", path, true, decoder);
                    var first = Read<LogView>(Tab(peer), "Log");
                    await first.InitialPageLoad;
                    Assert.Equal(expected, first.VisibleLogText.Text);
                    await CallAsync(peer, "ShowHomeAsync");
                    if (!locked)
                    {
                        var published = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
                        Assert.Equal(verified.Identity.Id, published.Log?.Identity?.Id);
                    }
                }
                if (restore) await CallAsync(window, "RestoreLastClosedAsync");
                else Invoke(window, "Select", target);
                Assert.Same(target, Tab(window));
                if (ordinary)
                {
                    Assert.Same(editor, Read<TextEditor>(target, "Editor"));
                    Assert.True(Read<bool>(target, "Dirty"));
                    Assert.Equal("KEEPсохранено", editor!.Text);
                }
                else if (edit && log is not null)
                {
                    Assert.Same(log, Read<LogView>(Tab(window), "Log"));
                    Assert.True(log.HasPendingEdit);
                    Assert.Equal("KEEPсохранено", log.VisiblePageEditor!.Text);
                    Assert.Equal(legacy, log.CaptureState().Encoding);
                    Assert.Equal(original, log.OriginalLogRead);
                }
                else
                {
                    var restored = Read<LogView>(Tab(window), "Log");
                    await restored.InitialPageLoad;
                    Assert.Equal(expected, restored.VisibleLogText.Text);
                }
                hits = await HistoryHitsAsync(peer, expected);
                Assert.Equal(0, await HistoryHitsAsync(peer, "KEEP"));
            }
            await CallAsync(peer, "ShowHomeAsync");
            var fresh = StorageService.OpenDefault();
            var entry = Assert.Single(await fresh.GetRecentFilesAsync(), item => item.Path == path);
            var disk = LogView.DiskRevision(entry);
            if (ordinary) editor!.Undo();
            else if (edit) log!.DiscardPageEdits();
            await CallAsync(window, "CloseTabAsync", target);
            await CallAsync(peer, "ShowHomeAsync");
            var again = await HistoryHitsAsync(peer, expected);
            if (readFirst)
            {
                var last = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
                Assert.Multiple(
                    () => Assert.Equal(1, again),
                    () => Assert.Equal(decoder, last.Encoding),
                    () => Assert.Equal(verified.Identity.Id, last.Log?.Identity?.Id),
                    () => Assert.Equal(verified.Digest, last.Log?.Fingerprint?.Digest));
            }
            Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
            Assert.Multiple(
                () => Assert.Equal(1, hits),
                () => Assert.Equal(1, again),
                () => Assert.True(append && recent || entry.ViewAsLog),
                () => Assert.Equal(decoder, entry.Encoding),
                () => Assert.Equal(verified.Identity.Id, disk?.Identity.Id),
                () => Assert.Equal(verified.Digest, disk?.Digest));
        }
        finally
        {
            if (log?.HasPendingEdit == true) log.DiscardPageEdits();
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });
}

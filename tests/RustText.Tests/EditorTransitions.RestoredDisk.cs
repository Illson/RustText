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
                await CallAsync(window, "RestoreLastClosedAsync");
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

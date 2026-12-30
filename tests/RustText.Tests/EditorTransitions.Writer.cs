using System.Collections;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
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
    [InlineData("return", false)]
    [InlineData("return-after", false)]
    [InlineData("return-locked", false)]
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
            await CallAsync(window, "RestoreLastClosedAsync");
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
            await CallAsync(window, "CloseTabAsync", writer);
            if (historyLock is not null)
            {
                var pending = Read<IDictionary>(Field(window, "_workspace")!, "PendingSaves");
                Assert.True(pending.Contains(path));
                historyLock.Dispose();
                await CallAsync(peer, "ShowHomeAsync");
                Assert.False(pending.Contains(path));
                Assert.Equal(1, await HistoryHitsAsync(peer, expected));
            }
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            if (replace == "keep") Assert.Equal(TextEncodingKind.Windows1251, recent.Encoding);
            else Assert.NotEqual(TextEncodingKind.Windows1251, recent.Encoding);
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

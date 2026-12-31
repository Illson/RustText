using System.Collections;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("full", "keep")]
    [InlineData("full", "keep", true)]
    [InlineData("full", "append")]
    [InlineData("full", "restart", true)]
    [InlineData("full", "rewrite")]
    [InlineData("full", "return", true)]
    [InlineData("full", "direct")]
    [InlineData("full", "alone")]
    [InlineData("full", "alone", true)]
    [InlineData("offset", "keep")]
    [InlineData("offset", "append", true)]
    [InlineData("short-id", "keep")]
    [InlineData("short-id", "restart")]
    [InlineData("short-id", "rewrite", true)]
    [InlineData("hidden", "keep")]
    [InlineData("hidden", "append", true)]
    [InlineData("hidden", "restart")]
    [InlineData("hidden", "direct")]
    [InlineData("hidden", "alone")]
    public Task UnverifiedWriteBeforeAnotherReader(string state, string action, bool auto = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(profile, "protected"));
        var path = Path.Combine(folder.FullName, "moved.txt");
        await File.WriteAllTextAsync(path, "б");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        TextEncodingKind? original = auto ? null : TextEncodingKind.Utf8;
        var log = new LogTabState(original, AutoRefresh: false, Size: proof.Size, Fingerprint: new(null, proof.Digest),
            Identity: state == "short-id" ? proof.Identity with { Id = [1] } : proof.Identity);
        var bookmark = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, LastWorkedMs: 1,
            Log: state == "offset" ? null : log) { AutoDetectEncoding = auto, AutoRefresh = false };
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        var stay = Path.Combine(profile, "stay.txt");
        await File.WriteAllTextAsync(stay, "stay");
        var first = new SessionTab(116, stay, TextEncodingKind.Utf8);
        await storage.SaveSessionAsync(state == "hidden" ? new SessionState([first, bookmark], [])
            : new SessionState([first], [bookmark]));
        File.Move(path, path + ".old");
        File.Copy(path + ".old", path);
        const string saved = "Р°"; // D0 B0 reads as «а» in UTF-8. Both readings are valid.
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var writer = Tab(peer);
            if (action == "direct")
            {
                Read<TextEditor>(writer, "Editor").Document.Text = saved;
                await CallAsync(peer, "SaveAsync", false);
            }
            else (await SaveAndBlockConfirmationAsync(peer, path, saved)).Dispose();
            var entry = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(action == "direct", entry.SavedRevision is not null);
            Assert.Equal(TextEncodingKind.Windows1251, entry.Encoding);
            Assert.Equal("а"u8.ToArray(), await File.ReadAllBytesAsync(path));
            var stamp = Read<FileStamp>(writer, "Stamp");
            await CallAsync(peer, "CloseTabAsync", writer);
            if (action == "append") await File.AppendAllTextAsync(path, "++");
            if (action == "rewrite")
            {
                await File.WriteAllTextAsync(path, "я");
                File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
            }
            if (action == "return") File.Move(path + ".old", path, overwrite: true);
            var bytes = await File.ReadAllBytesAsync(path);
            var visible = System.Text.Encoding.UTF8.GetString(bytes);
            if (action != "alone")
            {
                await CallAsync(peer, "OpenPathAsync", path, true, TextEncodingKind.Utf8);
                var reader = Read<LogView>(Tab(peer), "Log");
                await reader.InitialPageLoad;
                Assert.Equal(visible, reader.VisibleLogText.Text);
                var read = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
                Assert.Equal(TextEncodingKind.Utf8, read.Log?.Encoding);
                Assert.NotNull(read.Log?.Identity);
                Assert.NotNull(read.Log?.Fingerprint);
            }
            if (action == "restart")
            {
                await CloseAsync(peer);
                await CloseAsync(window);
                window = await StartAsync();
            }
            if (state == "hidden")
            {
                var dormant = ((IDictionary)Field(window, "_tabs")!)[bookmark.Id]!;
                Assert.NotNull(Read<SessionTab?>(dormant, "Deferred"));
                await CallAsync(window, "CloseTabAsync", dormant);
            }
            var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            await CallAsync(window, "RestoreClosedAsync", Assert.Single(history, item => item.Id == bookmark.Id));
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            var same = action is not ("return" or "rewrite");
            var restoredTab = Tab(window);
            var search = peer is { IsVisible: true } ? peer : window;
            await CallAsync(search, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(search, action == "alone" ? saved : visible));
            Assert.Equal(same ? Revision.Legacy.GetString(bytes) : visible, restored.VisibleLogText.Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            if (!same) return;
            Assert.Equal(original, Assert.IsType<LogReadPreference>(restored.OriginalLogRead).Encoding);
            await CallAsync(window, "CloseTabAsync", restoredTab);
            var closedAgain = Assert.Single(history, item => item.Id == bookmark.Id);
            Assert.Equal(original, Assert.IsType<LogReadPreference>(closedAgain.OriginalLogRead).Encoding);
            File.Move(path, path + ".new");
            await File.WriteAllTextAsync(path, "проверка");
            await CallAsync(window, "RestoreClosedAsync", closedAgain);
            var reopened = Read<LogView>(Tab(window), "Log");
            await reopened.InitialPageLoad;
            Assert.Equal("проверка", reopened.VisibleLogText.Text);
            Assert.Null(reopened.OriginalLogRead);
            await CallAsync(search, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(search, "проверка"));
            Assert.Equal("проверка"u8.ToArray(), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            await CloseAsync(window);
        }
    });
}

using System.Collections;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("full", "close")]
    [InlineData("offset", "close")]
    [InlineData("no-id", "close")]
    [InlineData("short-id", "close")]
    [InlineData("bad-id", "close")]
    [InlineData("no-digest", "close")]
    [InlineData("short-id", "before")]
    [InlineData("no-id", "activate")]
    [InlineData("short-id", "activate")]
    [InlineData("full", "restart")]
    [InlineData("no-id", "restart")]
    [InlineData("short-id", "restart")]
    [InlineData("full", "evict")]
    [InlineData("no-id", "evict")]
    [InlineData("short-id", "evict")]
    [InlineData("no-digest", "evict")]
    [InlineData("full", "reader")]
    [InlineData("no-id", "reader")]
    [InlineData("short-id", "reader")]
    [InlineData("short-id", "append", true)]
    [InlineData("no-id", "rotate")]
    [InlineData("short-id", "rotate")]
    [InlineData("full", "rotate")]
    [InlineData("full", "reader-utf8")]
    [InlineData("no-id", "reader-utf8")]
    [InlineData("short-id", "reader-utf8", true)]
    [InlineData("short-id", "close", false, true)]
    [InlineData("short-id", "reader", false, true)]
    [InlineData("full", "evict", true, true)]
    [InlineData("short-id", "evict", false, true)]
    [InlineData("short-id", "rotate", true, true)]
    [InlineData("full", "locked")]
    [InlineData("full", "locked-evict")]
    [InlineData("short-id", "locked-evict", false, true)]
    [InlineData("short-id", "locked-evict", true)]
    [InlineData("full", "locked-rotate", true, true)]
    public Task VerifiedBookmarkAfterDirectSave(string state, string action, bool auto = false, bool page = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var stay = Path.Combine(profile, "stay.txt");
        await File.WriteAllTextAsync(stay, "stay");
        await File.WriteAllTextAsync(path, "б");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        TextEncodingKind? original = auto ? null : TextEncodingKind.Utf8;
        var log = new LogTabState(original, AutoRefresh: false, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new(null, proof.Digest));
        var hidden = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, LastWorkedMs: 1, Log: state switch
        {
            "offset" => null,
            "no-id" => log with { Identity = null },
            "short-id" => log with { Identity = proof.Identity with { Id = [1] } },
            "bad-id" => log with { Identity = proof.Identity with { Id = [256, .. proof.Identity.Id.Skip(1)] } },
            "no-digest" => log with { Fingerprint = null },
            _ => log
        }) { AutoDetectEncoding = auto, AutoRefresh = false };
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        await storage.SaveSessionAsync(new SessionState([new(116, stay, TextEncodingKind.Utf8), hidden], []));
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            var tab = ((IDictionary)Field(window, "_tabs")!)[hidden.Id]!;
            Assert.NotSame(tab, Tab(window));
            Assert.Equal(hidden.Log?.Identity?.Id, Read<SessionTab>(tab, "Deferred").Log?.Identity?.Id);
            if (action == "before") await CallAsync(window, "CloseTabAsync", tab);
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            const TextEncodingKind decoder = TextEncodingKind.Windows1251;
            await CallAsync(peer, "OpenSinglePathAsync", path, false, decoder, page);
            var writer = Tab(peer);
            var logWriter = page ? Read<LogView>(writer, "Log") : null;
            if (logWriter is not null) await logWriter.InitialPageLoad;
            Invoke(peer, "SetTabAutoRefresh", writer, false);
            // D0 B0 is valid with either decoder, so an accidental fallback also fails.
            const string text = "Р°";
            var editor = logWriter?.VisiblePageEditor ?? Read<TextEditor>(writer, "Editor");
            editor.Document.Text = text;
            await CallAsync(peer, "SaveAsync", false);
            Assert.False(Read<bool>(writer, "Dirty"));
            Assert.Equal("а"u8.ToArray(), await File.ReadAllBytesAsync(path));
            var recent = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(decoder, recent.Encoding);
            if (page) Assert.NotNull(recent.Log?.Fingerprint);
            else Assert.NotNull(recent.SavedRevision);
            if (action is "reader" or "reader-utf8")
            {
                var choice = action == "reader" ? decoder : TextEncodingKind.Utf8;
                await CallAsync(peer, "OpenPathAsync", path, true, choice);
                await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
                Assert.Equal(choice, Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path).Encoding);
            }
            if (action is "restart" or "evict")
            {
                await CloseAsync(peer);
                await CloseAsync(window);
                if (action == "evict") await storage.RemoveRecentAsync(path);
                window = await StartAsync();
                tab = ((IDictionary)Field(window, "_tabs")!)[hidden.Id]!;
            }
            if (action == "append") await File.AppendAllTextAsync(path, "++");
            if (action == "rotate")
            {
                File.Move(path, path + ".old");
                await File.WriteAllTextAsync(path, "я");
            }
            var bytes = await File.ReadAllBytesAsync(path);
            if (action != "before")
            {
                Assert.NotNull(Read<SessionTab?>(tab, "Deferred"));
                if (action == "activate")
                {
                    Invoke(window, "Select", tab);
                    await HeadlessTests.WaitForAsync(() => Read<object?>(tab, "Log") is not null);
                }
                else if (action is "locked" or "locked-evict" or "locked-rotate")
                {
                    if (page) await CallAsync(peer, "CloseTabAsync", writer);
                    await CallAsync(window, "SaveSessionAsync");
                    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        await CallAsync(window, "CloseTabAsync", tab);
                    await CallAsync(window, "SaveSessionAsync");
                    var paused = Assert.Single((await StorageService.OpenDefault().LoadSessionAsync())!.ClosedTabs!, item => item.Id == hidden.Id);
                    Assert.Equal(original, paused.Log?.Encoding);
                    if (action == "locked-evict")
                    {
                        await CloseAsync(peer);
                        await CloseAsync(window);
                        await storage.RemoveRecentAsync(path);
                        window = await StartAsync();
                    }
                    if (action == "locked-rotate")
                    {
                        File.Move(path, path + ".old");
                        await File.WriteAllTextAsync(path, "я");
                        bytes = await File.ReadAllBytesAsync(path);
                    }
                }
                else await CallAsync(window, "CloseTabAsync", tab);
            }
            if (action != "activate")
            {
                var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
                await CallAsync(window, "RestoreClosedAsync", Assert.Single(history, item => item.Id == hidden.Id));
            }
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            var rotated = action is "rotate" or "locked-rotate";
            var expected = rotated ? "я" : action == "append" ? text + "++" : text;
            var search = peer is { IsVisible: true } ? peer : window;
            await CallAsync(search, "ShowHomeAsync");
            // The latest explicit reader owns search, not the dormant tab's choice.
            var hits = await HistoryHitsAsync(search, action == "reader-utf8" ? "а" : expected);
            Assert.Equal(expected, restored.VisibleLogText.Text);
            Assert.Equal(1, hits);
            if (rotated) Assert.Null(restored.OriginalLogRead);
            else Assert.Equal(original, Assert.IsType<LogReadPreference>(restored.OriginalLogRead).Encoding);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });
}

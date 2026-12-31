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
            Assert.Equal(keep ? second : first, editor.Text);
            Assert.Equal(keep ? legacy : TextEncodingKind.Utf8, Read<TextEncodingKind>(Tab(window), "Encoding"));
            Assert.Equal(!keep && log, Read<bool>(Tab(window), "AutoDetectEncoding"));
            Assert.Equal(keep ? written : original, await FileStamp.CaptureAsync(path));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });
}

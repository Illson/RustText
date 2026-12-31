using System.Collections;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task DeferredHistoryOnClose(bool activate, bool unchanged) =>
        CheckDeferredHistoryAsync(activate, unchanged, restore: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DeferredHistoryKeepsIndependentLogChoice(bool activate) =>
        CheckDeferredHistoryAsync(activate, unchanged: true, restore: false, log: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DeferredHistoryAfterRestoringAutomaticReader(bool alreadyLoaded) =>
        CheckDeferredHistoryAsync(alreadyLoaded, unchanged: false, restore: true);

    private static Task CheckDeferredHistoryAsync(bool activate, bool unchanged, bool restore, bool log = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var neighbor = Path.Combine(profile, "neighbor.txt");
        await File.WriteAllTextAsync(neighbor, "stay");
        // Both decoders accept the bytes. A UTF-8 fallback must not look like a successful restore.
        const string utf8 = "тест";
        var bytes = "тест"u8.ToArray();
        var written = Revision.Legacy.GetString(bytes);
        Assert.NotEqual(utf8, written);
        await File.WriteAllBytesAsync(path, unchanged ? bytes : "original"u8.ToArray());
        var old = await FileStamp.CaptureAsync(path);
        var storage = StorageService.OpenDefault();
        var reader = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: old, LastWorkedMs: 1)
            { AutoDetectEncoding = false, AutoRefresh = false };
        if (log)
        {
            var original = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, old));
            reader = reader with
            {
                LogOffset = 0, Stamp = null,
                Log = new LogTabState(TextEncodingKind.Utf8, Identity: original.Identity, Size: old.Length,
                    Fingerprint: new(null, original.Digest))
            };
        }
        var closed = reader with { Id = 118, AutoDetectEncoding = true, ClosedAtMs = 2, SelectionLength = 1 };
        await storage.SaveSessionAsync(new SessionState([new SessionTab(116, neighbor, TextEncodingKind.Utf8), reader],
            restore ? [closed] : []));
        if (!unchanged) await DocumentFiles.SaveBytesAsync(path, bytes, old, default);
        var disk = await FileStamp.CaptureAsync(path);
        Assert.Equal(unchanged, old.Sha256 == disk.Sha256);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, disk));
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Windows1251) { SavedRevision = proof });
        var window = await StartAsync();
        try
        {
            Assert.Equal(neighbor, Read<string>(Tab(window), "Path"));
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var owner = Assert.Single(tabs.Values.Cast<object>(), tab => Read<string?>(tab, "Path") == path);
            var pending = Read<SessionTab>(owner, "Deferred");
            if (log) Assert.Equal(proof.Digest, pending.Log?.Fingerprint?.Digest);
            else Assert.Equal(old, pending.Stamp);
            Assert.Null(Read<object?>(owner, "NewerDisk"));
            var before = await RecentAsync();
            Assert.Equal(TextEncodingKind.Windows1251, before.Encoding);
            Assert.Equal(proof.Digest, before.SavedRevision?.Digest);
            Assert.True(before.LastWorkedMs > closed.ClosedAtMs);
            if (activate)
            {
                Invoke(window, "Select", owner);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(owner, "Loading") && Read<object?>(owner, "Deferred") is null);
                Assert.Same(owner, Tab(window));
                Assert.Equal(unchanged ? utf8 : written, await VisibleTextAsync(owner));
                Assert.False(Read<bool>(owner, "Dirty"));
            }
            if (restore)
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                Assert.Same(owner, Tab(window));
                var first = Read<TextEditor>(owner, "Editor");
                Assert.True(first.IsEffectivelyVisible);
                Assert.Equal(written, first.Text);
                Assert.Equal(written[..1], first.SelectedText);
                Assert.Equal(disk, Read<FileStamp>(owner, "Stamp"));
                Assert.Equal(TextEncodingKind.Windows1251, Read<TextEncodingKind>(owner, "Encoding"));
            }
            var auto = Read<bool>(owner, "AutoDetectEncoding");
            await CallAsync(window, "CloseTabAsync", owner);
            await CallAsync(window, "SaveSessionAsync");
            var state = (await StorageService.OpenDefault().LoadSessionAsync())!;
            Assert.DoesNotContain(state.Tabs, tab => tab.Path == path);
            var snapshot = Assert.Single(state.ClosedTabs!, tab => tab.Path == path);
            var recent = await RecentAsync();
            await CloseAsync(window);
            window = await StartAsync();
            await CallAsync(window, "ShowHomeAsync");
            // Only a used view has a new reading to record. A passive close still has
            // to preserve that view's own preference in Closed, separately from Recent.
            var usedOriginal = unchanged && activate;
            var hits = await HistoryHitsAsync(window, usedOriginal ? utf8 : written);
            await CallAsync(window, "RestoreLastClosedAsync");
            var reopened = Tab(window);
            Assert.Equal(path, Read<string>(reopened, "Path"));
            var text = await VisibleTextAsync(reopened);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal(disk, await FileStamp.CaptureAsync(path));
            Assert.Multiple(
                () => Assert.False(auto, "Live editor retained automatic detection"),
                () => Assert.False(snapshot.AutoDetectEncoding),
                () =>
                {
                    if (log) Assert.Equal(TextEncodingKind.Utf8, snapshot.Log?.Encoding);
                    else if (activate || restore || unchanged)
                    {
                        Assert.Equal(disk, snapshot.Stamp);
                        Assert.Equal(unchanged ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251,
                            snapshot.DiskEncoding ?? snapshot.Encoding);
                    }
                    else
                    {
                        Assert.NotNull(snapshot.ClosedAtMs);
                        Assert.Equal(TextEncodingKind.Windows1251, snapshot.DiskEncoding ?? snapshot.Encoding);
                    }
                },
                () => Assert.Equal(usedOriginal ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251, recent.Encoding),
                () =>
                {
                    if (!usedOriginal) Assert.Equal(proof.Digest, recent.SavedRevision?.Digest);
                },
                () => Assert.Equal(1, hits),
                () => Assert.Equal(unchanged ? utf8 : written, text),
                () => Assert.Equal(unchanged ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251,
                    Read<TextEncodingKind>(reopened, "Encoding")));

            async Task<string?> VisibleTextAsync(object tab)
            {
                if (log)
                {
                    var view = Read<LogView>(tab, "Log");
                    await view.InitialPageLoad;
                    Assert.True(view.IsEffectivelyVisible);
                    return view.VisibleLogText.Text;
                }
                var editor = Read<TextEditor>(tab, "Editor");
                Assert.True(editor.IsEffectivelyVisible);
                return editor.Text;
            }

            async Task<RecentFileEntry> RecentAsync() => Assert.Single(
                await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });
}

using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EmptyRecentDecoderRequiresMatchingDigest(bool validDigest)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "empty-proof.log");
        await File.WriteAllTextAsync(path, "original");
        var old = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var previous = new LogTabState(TextEncodingKind.Utf8, AutoRefresh: false, Identity: old.Identity,
            Size: old.Size, Fingerprint: new(null, old.Digest));
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, Log: previous)
            { AutoDetectEncoding = false, AutoRefresh = false, ClosedAtMs = 1 };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [closed]));

        await File.WriteAllBytesAsync(path, []);
        var stamp = await FileStamp.CaptureAsync(path);
        var empty = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
        Assert.Equal(old.Identity.Id, empty.Identity.Id);
        Assert.NotEqual(old.Digest, empty.Digest);
        var digest = validDigest ? empty.Digest : old.Digest;
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Windows1251)
            { SavedRevision = empty with { Digest = digest } });
        var input = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
        Assert.Equal(path, input.Path);
        Assert.Equal(TextEncodingKind.Windows1251, input.Encoding);
        Assert.True(input.LastWorkedMs >= new DateTimeOffset(stamp.LastWriteUtc).ToUnixTimeMilliseconds());
        var proof = Assert.IsType<SavedFileRevision>(input.SavedRevision);
        Assert.Equal(0, proof.Size);
        Assert.Equal(empty.Identity.Volume, proof.Identity.Volume);
        Assert.Equal(empty.Identity.Id, proof.Identity.Id);
        Assert.Equal(32, proof.Digest.Length);
        Assert.Equal(digest, proof.Digest);

        var window = await StartAsync();
        try
        {
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "RestoreLastClosedAsync");
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            var live = log.CaptureState().Encoding;
            await CallAsync(window, "CloseTabAsync", Tab(window));
            var saved = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(path, saved.Path);

            const string text = "Привет";
            await File.AppendAllTextAsync(path, text);
            await CallAsync(window, "RestoreLastClosedAsync");
            var reopened = Read<LogView>(Tab(window), "Log");
            await reopened.InitialPageLoad;
            Assert.True(reopened.VisibleLogText.IsEffectivelyVisible);
            TextEncodingKind? expected = validDigest ? TextEncodingKind.Windows1251 : TextEncodingKind.Utf8;
            var visible = validDigest ? Revision.Legacy.GetString(System.Text.Encoding.UTF8.GetBytes(text)) : text;
            Assert.Equal((expected, expected, visible), (live, saved.Encoding, reopened.VisibleLogText.Text));
        }
        finally { await CloseAsync(window); }
    });
}

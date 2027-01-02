using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("touch", false)]
    [InlineData("touch", true)]
    [InlineData("append", false)]
    [InlineData("append", true)]
    [InlineData("rotate", false)]
    [InlineData("rotate", true)]
    [InlineData("missing-proof", false)]
    public Task EmptyRevisionRestoresBorrowedDecoderUnlessRotated(string change, bool auto)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "empty.log");
        await File.WriteAllBytesAsync(path, []);
        var stamp = await FileStamp.CaptureAsync(path);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
        Assert.Equal(0, proof.Size);
        const TextEncodingKind borrowed = TextEncodingKind.Windows1251;
        var original = new LogReadPreference(auto ? null : TextEncodingKind.Utf8);
        var state = new LogTabState(borrowed, AutoRefresh: false, Identity: proof.Identity,
            Size: proof.Size, Fingerprint: change == "missing-proof" ? null : new(null, proof.Digest));
        var closed = new SessionTab(117, path, borrowed, LogOffset: 0, Log: state)
            { OriginalLogRead = original, AutoDetectEncoding = false, AutoRefresh = false, ClosedAtMs = 1 };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        var rotated = change == "rotate";
        if (rotated)
        {
            File.Move(path, path + ".old");
            await File.WriteAllTextAsync(path, "замена");
        }
        else if (change != "touch") await File.AppendAllTextAsync(path, "дописано", Revision.Legacy);
        File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc.AddMinutes(1));
        var window = await StartAsync();
        try
        {
            Invoke(window, "NewTab", "stay");
            Assert.DoesNotContain(await storage.GetRecentFilesAsync(), item => item.Path == path);
            await CallAsync(window, "RestoreLastClosedAsync");
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal(rotated, log.ReplacesRevision(proof));
            Assert.Equal(rotated ? original.Encoding : borrowed, log.CaptureState().Encoding);
            Assert.Equal(rotated ? null : original, log.OriginalLogRead);
            Assert.Equal(rotated ? "замена" : change == "touch" ? "" : "дописано", log.VisibleLogText.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task EmptyRevisionCannotConfirmRecentAfterGrowthOrLaterWrite(bool append, bool modifiedLater, bool useRecent)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "recent.log");
        await File.WriteAllTextAsync(path, "original");
        var old = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var previous = new LogTabState(TextEncodingKind.Utf8, Identity: old.Identity, Size: old.Size,
            Fingerprint: new(null, old.Digest));
        await File.WriteAllBytesAsync(path, []);
        var empty = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var recent = new RecentFileEntry(path, TextEncodingKind.Windows1251) { SavedRevision = empty };
        Assert.Same(empty, LogView.DiskRevision(recent));
        if (append) await File.AppendAllTextAsync(path, "new");
        using var file = DocumentFiles.OpenForRead(path);
        var decision = LogView.ResolveBookmark(file, previous, recent, modifiedLater, readingLog: true, borrowedDecoder: true);
        Assert.Equal(useRecent, decision.UseRecent);
        Assert.Equal(!useRecent, decision.Replacement is not null);
    }
}

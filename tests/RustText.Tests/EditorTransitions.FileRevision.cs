using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("rotated", true, true)]
    [InlineData("rotated", true, false)]
    [InlineData("rotated", false, true)]
    [InlineData("rotated", false, false)]
    [InlineData("same", true, false)]
    [InlineData("missing", true, true)]
    [InlineData("partial", true, false)]
    public Task BorrowedDecoderRequiresProvenRotation(string identity, bool damagedSize, bool auto)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "borrowed.log");
        const TextEncodingKind borrowed = TextEncodingKind.Windows1251;
        await File.WriteAllTextAsync(path, "исходный", Revision.Legacy);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var previous = identity switch
        {
            "missing" => null,
            "partial" => proof.Identity with { Id = [1] },
            _ => proof.Identity
        };
        var state = new LogTabState(borrowed, AutoRefresh: false, Identity: previous,
            Size: damagedSize ? -1 : proof.Size, Fingerprint: new(null, proof.Digest));
        var original = new LogReadPreference(auto ? null : TextEncodingKind.Utf8);
        var closed = new SessionTab(117, path, borrowed, LogOffset: 0, Log: state)
            { OriginalLogRead = original, AutoDetectEncoding = false, AutoRefresh = false, ClosedAtMs = 1 };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        var rotated = identity == "rotated";
        if (identity != "same")
        {
            File.Move(path, path + ".old");
            if (rotated) await File.WriteAllTextAsync(path, "замена");
            else await File.WriteAllTextAsync(path, "замена", Revision.Legacy);
        }
        var window = await StartAsync();
        try
        {
            Invoke(window, "NewTab", "stay");
            Assert.DoesNotContain(await storage.GetRecentFilesAsync(), item => item.Path == path);
            await CallAsync(window, "RestoreLastClosedAsync");
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal(identity == "same" ? "исходный" : "замена", log.VisibleLogText.Text);
            Assert.Equal(rotated ? original.Encoding : borrowed, log.CaptureState().Encoding);
            Assert.Equal(rotated ? null : original, log.OriginalLogRead);
        }
        finally { await CloseAsync(window); }
    });
}

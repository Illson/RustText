using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("full", false)]
    [InlineData("offset", false)]
    [InlineData("offset", true)]
    [InlineData("auto", true)]
    [InlineData("no-id", false)]
    [InlineData("partial-id", false)]
    [InlineData("no-fingerprint", false)]
    [InlineData("no-digest", true)]
    [InlineData("short-digest", false)]
    public Task ReopeningAnotherViewKeepsItsOwnDecoder(string evidence, bool restart)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "same.log");
        const string prefix = "skip\nline\n";
        await File.WriteAllTextAsync(path, prefix + "замена");
        var bytes = await File.ReadAllBytesAsync(path);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var first = new LogTabState(TextEncodingKind.Windows1251, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new LogFingerprint(null, proof.Digest));
        var second = first with { Encoding = TextEncodingKind.Utf8, Offset = prefix.Length, HiddenOffset = 5 };
        var state = evidence switch
        {
            "offset" or "auto" => null,
            "no-id" => second with { Identity = null },
            "partial-id" => second with { Identity = proof.Identity with { Id = [] } },
            "no-fingerprint" => second with { Fingerprint = null },
            "no-digest" => second with { Fingerprint = new(null, null!) },
            "short-digest" => second with { Fingerprint = new(null, [1]) },
            _ => second
        };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [
            new SessionTab(117, path, TextEncodingKind.Windows1251, LogOffset: 0, Log: first),
            new SessionTab(118, path, TextEncodingKind.Utf8, LogOffset: second.Offset, Log: state)
                { AutoDetectEncoding = evidence == "auto" ? null : false }]));
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Utf8));
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "RestoreLastClosedAsync");
            var opened = Read<LogView>(Tab(window), "Log");
            await opened.InitialPageLoad;
            Assert.EndsWith(Revision.Legacy.GetString(bytes.AsSpan(prefix.Length)), opened.VisibleLogText.Text);
            await CallAsync(window, "SaveSessionAsync");
            var saved = Assert.Single((await StorageService.OpenDefault().LoadSessionAsync())!.ClosedTabs!, item => item.Id == 118);
            Assert.Equal(TextEncodingKind.Utf8, saved.Encoding);
            Assert.Equal(second.Offset, saved.LogOffset);
            Assert.Null(saved.OriginalLogRead);
            if (restart)
            {
                await CloseAsync(window);
                window = await StartAsync();
            }
            await CallAsync(window, "RestoreLastClosedAsync");
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            Assert.Equal(evidence == "full" ? "замена" : prefix + "замена", restored.VisibleLogText.Text?.ReplaceLineEndings("\n"));
            Assert.Equal(evidence == "full" ? second.Offset : 0, restored.CurrentOffset);
            Assert.Equal(evidence == "auto" ? null : TextEncodingKind.Utf8, restored.CaptureState().Encoding);
            Assert.Null(restored.OriginalLogRead);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Theory]
    [InlineData("editor", false)]
    [InlineData("editor", true)]
    [InlineData("editor-no-proof", false)]
    [InlineData("editor-no-id", false)]
    [InlineData("editor-offset", false)]
    [InlineData("editor-mixed", false)]
    [InlineData("mixed", false)]
    [InlineData("editor-mixed-log", false)]
    [InlineData("editor-no-writer-id", false)]
    [InlineData("editor-bad-writer", false)]
    [InlineData("log", false)]
    [InlineData("log", true)]
    [InlineData("writer", false)]
    [InlineData("writer", true)]
    [InlineData("no-writer-id", false)]
    public Task IncompleteRecentCannotProveAReplacement(string mode, bool modifiedLater)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "incomplete.txt");
        await File.WriteAllTextAsync(path, "исходный");
        var stamp = await FileStamp.CaptureAsync(path);
        var previous = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
        var oldLog = new LogTabState(TextEncodingKind.Utf8, Identity: previous.Identity, Size: stamp.Length,
            Fingerprint: new(null, previous.Digest));
        var storage = StorageService.OpenDefault();
        var editor = mode.StartsWith("editor", StringComparison.Ordinal);
        var closed = editor ? new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: stamp)
            : new SessionTab(117, path, TextEncodingKind.Utf8, Log: oldLog, LogOffset: 0);
        await storage.SaveSessionAsync(new SessionState([], [closed with { AutoDetectEncoding = false }]));
        await File.WriteAllTextAsync(path, "заменено");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(modifiedLater ? 5 : -5));
        var current = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        Assert.Equal(previous.Size, current.Size);
        Assert.NotEqual(previous.Digest, current.Digest);
        var observed = new LogTabState(TextEncodingKind.Windows1251, Identity: current.Identity, Size: current.Size,
            Fingerprint: new(null, null!));
        await storage.AddRecentAsync(mode switch
        {
            "editor-no-proof" => new RecentFileEntry(path, observed.Encoding, true, Log: observed with { Fingerprint = null }),
            "editor-no-id" => new RecentFileEntry(path, observed.Encoding, true, Log: observed with { Identity = null }),
            "editor-offset" => new RecentFileEntry(path, observed.Encoding, true, LogOffset: 0),
            "editor-mixed" or "mixed" => new RecentFileEntry(path, observed.Encoding, true, LogOffset: 0) { SavedRevision = current },
            "editor-mixed-log" => new RecentFileEntry(path, observed.Encoding, true, Log: observed) { SavedRevision = current },
            "editor-no-writer-id" or "no-writer-id" => new RecentFileEntry(path, observed.Encoding) { SavedRevision = current with { Identity = null! } },
            "editor-bad-writer" or "writer" => new RecentFileEntry(path, observed.Encoding) { SavedRevision = current with { Digest = null! } },
            _ => new RecentFileEntry(path, observed.Encoding, true, Log: observed)
        });
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "RestoreLastClosedAsync");
            if (editor) Assert.Equal("заменено", Read<TextEditor>(Tab(window), "Editor").Text);
            else
            {
                var restored = Read<LogView>(Tab(window), "Log");
                await restored.InitialPageLoad;
                Assert.Equal("заменено", restored.VisibleLogText.Text);
                Assert.Null(restored.OriginalLogRead);
            }
            Assert.Equal("заменено"u8.ToArray(), await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("same", false)]
    [InlineData("changed", false)]
    [InlineData("changed", true)]
    [InlineData("missing", true)]
    [InlineData("malformed", false)]
    [InlineData("lowercase", false)]
    public Task EditorHistoryRequiresBothAChangedStampAndVerifiedBytes(string stampKind, bool log)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "reader.txt");
        await File.WriteAllTextAsync(path, stampKind == "changed" ? "исходный" : "заменено");
        var previous = await FileStamp.CaptureAsync(path);
        var stamp = stampKind switch
        {
            "missing" => previous with { Sha256 = null! },
            "malformed" => previous with { Sha256 = new string('x', 64) },
            "lowercase" => previous with { Sha256 = previous.Sha256.ToLowerInvariant() },
            _ => previous
        };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: stamp)
            { AutoDetectEncoding = false }]));
        await File.WriteAllTextAsync(path, "заменено");
        File.SetLastWriteTimeUtc(path, previous.LastWriteUtc);
        var actual = await FileStamp.CaptureAsync(path);
        Assert.Equal(previous.Length, actual.Length);
        Assert.Equal(previous.LastWriteUtc, actual.LastWriteUtc);
        Assert.Equal(stampKind == "changed", previous.Sha256 != actual.Sha256);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, actual));
        var bookmark = new LogTabState(TextEncodingKind.Windows1251, Identity: proof.Identity, Size: actual.Length,
            Fingerprint: new(null, proof.Digest));
        await storage.AddRecentAsync(log ? new RecentFileEntry(path, bookmark.Encoding, true, Log: bookmark)
            : new RecentFileEntry(path, bookmark.Encoding) { SavedRevision = proof });
        var window = await StartAsync();
        try
        {
            await CallAsync(window, "RestoreLastClosedAsync");
            var bytes = "заменено"u8.ToArray();
            // The same bytes decode under both encodings. Only a proven change
            // may select the other view's explicit Windows-1251 reading.
            var expected = stampKind == "changed" ? Revision.Legacy.GetString(bytes) : "заменено";
            Assert.Equal(expected, Read<TextEditor>(Tab(window), "Editor").Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });
}

using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class FileRevisionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MissingPreviousDigestDoesNotProveRewrite(bool append) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "missing.log");
        await File.WriteAllTextAsync(path, "original\n");
        var saved = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        if (append) await File.AppendAllTextAsync(path, "more\n");
        using var opened = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await opened.InitialPageLoad;
        Assert.False(opened.ReplacesRevision(saved));
        Assert.False(opened.ReplacesRevision(saved with { Digest = null! }));
    });

    [Theory]
    [InlineData(true, -1)]
    [InlineData(true, 256)]
    [InlineData(false, -1)]
    [InlineData(false, 256)]
    public Task DamagedEvidenceDoesNotProveAReplacement(bool changeId, int invalid) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "evidence.log");
        await File.WriteAllTextAsync(path, "original\n");
        var saved = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        using var opened = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await opened.InitialPageLoad;
        using var file = DocumentFiles.OpenForRead(path);
        var observed = opened.CaptureState();
        var recent = new RecentFileEntry(path, observed.Encoding, true, Log: observed);
        var previous = observed with { Identity = saved.Identity, Fingerprint = new LogFingerprint(null, saved.Digest) };
        var values = changeId ? saved.Identity.Id : saved.Digest;
        var original = values[^1];
        values[^1] = original ^ 1;
        Assert.True(opened.ReplacesRevision(saved));
        Assert.True(Resolve().UseRecent);
        values[^1] = invalid;
        Assert.Equal((false, null), Resolve());
        Assert.False(LogView.SameBookmarkRevision(previous, previous));
        Assert.False(LogView.MatchesRevision(previous, saved));
        Assert.False(opened.ReplacesRevision(saved));

        (bool UseRecent, LogTabState? Replacement) Resolve() => LogView.ResolveBookmark(file, previous, recent,
            modifiedLater: true, readingLog: true, borrowedDecoder: false);
    });

    [Theory]
    [InlineData('A', nameof(RevisionChange.Same))]
    [InlineData('b', nameof(RevisionChange.Rewritten))]
    [InlineData('x', nameof(RevisionChange.Insufficient))]
    public void EditorStampRequiresValidHexDigits(char digit, string expected)
    {
        var stamp = new FileStamp(10, DateTime.UnixEpoch, new string('a', 64));
        var other = stamp with { Sha256 = new string(digit, 64) };
        Assert.Equal(expected, FileRevision.CompareEditor(stamp, other).ToString());
        Assert.Equal(expected, FileRevision.CompareEditor(other, stamp).ToString());
    }

    [Theory]
    [InlineData("empty", true)]
    [InlineData("wrong-samples", false)]
    [InlineData("negative-size", false)]
    public Task ProofMustBeConsistentWithItsSize(string evidence, bool valid) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "empty.log");
        await File.WriteAllTextAsync(path, "before");
        var before = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        await File.WriteAllBytesAsync(path, []);
        using var opened = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await opened.InitialPageLoad;
        var empty = opened.CaptureState();
        var digest = evidence == "wrong-samples" ? before.Digest : Assert.IsType<LogFingerprint>(empty.Fingerprint).Digest;
        var state = empty with { Size = evidence == "negative-size" ? -1 : 0, Fingerprint = new(null, digest) };
        var saved = new SavedFileRevision(before.Identity, state.Size, digest);
        Assert.True(FileRevision.SameIdentity(before.Identity, empty.Identity));
        Assert.Equal((valid, valid, false), (LogView.SameBookmarkRevision(state, state),
            LogView.MatchesRevision(state, saved), opened.ReplacesRevision(saved)));
    });

    [Fact]
    public void InvalidLengthDoesNotMaskRotationOrProveTruncation()
    {
        Assert.Equal(RevisionChange.Rotated, FileRevision.CompareLog(-1, 10, false, null));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(10, -1, true, false));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(-1, 10, null, false));
    }

    [Fact]
    public void LogEvidenceDistinguishesGrowthFromRegrowth()
    {
        Assert.Equal(RevisionChange.Same, FileRevision.CompareLog(0, 0, true, true));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(0, 0, true, false));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(0, 10, true, false));
        Assert.Equal(RevisionChange.Same, FileRevision.CompareLog(10, 10, true, true));
        Assert.Equal(RevisionChange.Appended, FileRevision.CompareLog(10, 20, true, true));
        Assert.Equal(RevisionChange.Rewritten, FileRevision.CompareLog(10, 20, true, false));
        Assert.Equal(RevisionChange.Rewritten, FileRevision.CompareLog(10, 10, true, false));
        Assert.Equal(RevisionChange.Truncated, FileRevision.CompareLog(10, 5, true, null));
        Assert.Equal(RevisionChange.Rotated, FileRevision.CompareLog(10, 5, false, null));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(10, 10, null, true));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(10, 20, true, null));
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareLog(-1, 10, true, true));
    }

    [Theory]
    [InlineData("same", true, false)]
    [InlineData("append", true, false)]
    [InlineData("truncate", false, true)]
    [InlineData("regrow", false, true)]
    [InlineData("rewrite", false, true)]
    [InlineData("rotate", false, true)]
    [InlineData("middle", true, false)]
    [InlineData("time", false, false)]
    [InlineData("no-time", true, false)]
    [InlineData("no-id", false, false)]
    [InlineData("no-proof", false, false)]
    [InlineData("no-digest", false, false)]
    public Task FirstPageAndReplacementUseDifferentEvidence(string change, bool restore, bool replaces) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "copy.log");
            var original = string.Concat(Enumerable.Repeat("old\n", 256));
            await File.WriteAllTextAsync(path, original);
            var stamp = await FileStamp.CaptureAsync(path);
            LogTabState state;
            using (var first = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true)))
            {
                await first.InitialPageLoad;
                state = first.CaptureState() with { Offset = 512, HiddenOffset = 400 };
            }
            var proof = Assert.IsType<LogFingerprint>(state.Fingerprint);
            Assert.NotNull(proof.Modified);
            var saved = new SavedFileRevision(Assert.IsType<LogFileIdentity>(state.Identity), state.Size, proof.Digest);
            switch (change)
            {
                case "append": await File.AppendAllTextAsync(path, "end\n"); break;
                case "truncate": await File.WriteAllTextAsync(path, "old\n"); break;
                case "regrow": await File.WriteAllTextAsync(path, "new\n" + original); break;
                case "rewrite": await File.WriteAllTextAsync(path, "new\n" + original[4..]); break;
                case "rotate":
                    File.Move(path, path + ".old");
                    File.Copy(path + ".old", path);
                    break;
                case "middle": await File.WriteAllTextAsync(path, original[..512] + "new\n" + original[516..]); break;
                case "no-time": state = state with { Fingerprint = proof with { Modified = null } }; break;
                case "no-id": state = state with { Identity = null }; break;
                case "no-proof": state = state with { Fingerprint = null }; break;
                case "no-digest": state = state with { Fingerprint = proof with { Digest = null! } }; break;
            }
            var modified = change is "time" or "no-time" or "append" ? stamp.LastWriteUtc.AddMinutes(1) : stamp.LastWriteUtc;
            File.SetLastWriteTimeUtc(path, modified);
            Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
            using var opened = new LogView(path, state: state);
            Assert.Equal(restore ? 512 : 0, opened.CaptureState().Offset);
            await opened.InitialPageLoad;
            Assert.Equal(restore ? 512L : 0L, opened.CurrentOffset);
            Assert.Equal(restore ? 400 : 0, opened.CaptureState().HiddenOffset);
            Assert.StartsWith(change is "rewrite" or "regrow" or "middle" ? "new" : "old", opened.VisibleLogText.Text);
            Assert.Equal(replaces, opened.ReplacesRevision(saved));
            using var file = DocumentFiles.OpenForRead(path);
            var recent = new RecentFileEntry(path, state.Encoding, true, Log: opened.CaptureState());
            var decision = LogView.ResolveBookmark(file, state, recent, modified != stamp.LastWriteUtc,
                readingLog: true, borrowedDecoder: false);
            Assert.Equal(replaces, decision.UseRecent);
        });

    [Fact]
    public async Task LockedMiddleBlocksFullStampButNotOldExtentSamples()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "bounded.log");
        var bytes = new byte[4096];
        bytes[255] = 1;
        bytes[^256] = 2;
        await File.WriteAllBytesAsync(path, bytes);
        var stamp = await FileStamp.CaptureAsync(path);
        await File.AppendAllTextAsync(path, "extra");
        using var reader = LogDataReader.Open(path);
        using (var guard = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            guard.Lock(256, bytes.Length - 512);
            var expected = System.Security.Cryptography.SHA256.HashData([.. bytes[..256], .. bytes[^256..]]);
            Assert.Equal(expected, LogDataReader.ComputeBookmarkDigest(reader, bytes.Length));
            await Assert.ThrowsAnyAsync<IOException>(() => FileStamp.CaptureAsync(reader, CancellationToken.None));
        }
        var longer = await FileStamp.CaptureAsync(path);
        Assert.NotEqual(stamp.Sha256, longer.Sha256);
        Assert.Equal(RevisionChange.Insufficient, FileRevision.CompareEditor(stamp, longer));
        Assert.Equal(RevisionChange.Truncated, FileRevision.CompareEditor(longer, stamp));
    }

    [Fact]
    public async Task CapturePropagatesCancellationAndSharingViolationAndCanRetry()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "locked.txt");
        await File.WriteAllTextAsync(path, "original");
        var stamp = await FileStamp.CaptureAsync(path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileStamp.CaptureAsync(path, new CancellationToken(true)));
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => FileStamp.CaptureAsync(path));
            Assert.ThrowsAny<IOException>(() => LogView.CaptureSavedRevision(path, stamp));
        }
        Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
        Assert.NotNull(LogView.CaptureSavedRevision(path, stamp));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ResumeDistinguishesAppendFromRegrowthAndUpdatesIndex(bool append) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "resume.log");
        var original = string.Concat(Enumerable.Repeat("old\n", 256));
        await File.WriteAllTextAsync(path, original);
        using var log = new LogView(path, state: new(AutoRefresh: false));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 256);
        log.VisibleLogText.SelectionStart = 0;
        log.VisibleLogText.SelectionEnd = 3;
        Assert.Equal("old", log.VisibleLogText.SelectedText);
        if (append) await File.AppendAllTextAsync(path, "new\n");
        else await File.WriteAllTextAsync(path, "new\n" + original);
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 257 &&
            log.VisibleLogText.Text!.StartsWith(append ? "old" : "new", StringComparison.Ordinal));
        Assert.Equal(0L, log.CurrentOffset);
        Assert.Equal(append ? "old" : "", log.VisibleLogText.SelectedText);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditorSaveRequiresBothWholeContentAndTime(bool middle)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "editor.txt");
        var original = new string('a', 1024);
        await File.WriteAllTextAsync(path, original);
        var stamp = await FileStamp.CaptureAsync(path);
        var external = middle ? original.Insert(512, "b")[..1024] : original;
        await File.WriteAllTextAsync(path, external);
        File.SetLastWriteTimeUtc(path, middle ? stamp.LastWriteUtc : stamp.LastWriteUtc.AddMinutes(1));
        var current = await FileStamp.CaptureAsync(path);
        Assert.Equal(middle ? RevisionChange.Rewritten : RevisionChange.Same, FileRevision.CompareEditor(stamp, current));
        Task<FileStamp> Save(FileStamp expected) => DocumentFiles.SaveAsync(path, "mine", TextEncodingKind.Utf8,
            LineEndingKind.Lf, expected);
        await Assert.ThrowsAsync<IOException>(() => Save(stamp));
        Assert.Equal(external, await File.ReadAllTextAsync(path));
        await Save(current);
        Assert.Equal("mine", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PageSaveChecksRangeEvenWhenSamplesAndTimeMatch(bool stale) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "page.log");
        var original = string.Concat(Enumerable.Repeat("old\n", 256));
        await File.WriteAllTextAsync(path, original);
        var modified = File.GetLastWriteTimeUtc(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true, EditPages: true));
        var window = new Avalonia.Controls.Window { Content = log };
        window.Show();
        try
        {
            await log.InitialPageLoad;
            var editor = Assert.IsType<AvaloniaEdit.TextEditor>(log.VisiblePageEditor);
            var pageLength = editor.Text.Length;
            Assert.InRange(pageLength, 280, original.Length - 1);
            Assert.Equal(original[..pageLength], editor.Text);
            var saved = log.CaptureState();
            editor.Text = "mine\n";
            Assert.True(log.HasPendingEdit);
            var external = stale ? original[..276] + "new\n" + original[280..] : original;
            await File.WriteAllTextAsync(path, external);
            File.SetLastWriteTimeUtc(path, modified);
            var observed = LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path));
            Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
            Assert.True(LogView.MatchesRevision(saved, Assert.IsType<SavedFileRevision>(observed)));
            await log.SavePageEditAsync();
            Assert.Equal(stale, log.HasPendingEdit);
            if (stale) Assert.Equal("mine\n", editor.Text);
            Assert.Equal(stale ? external : "mine\n" + original[pageLength..], await File.ReadAllTextAsync(path));
        }
        finally { window.Close(); }
    });
}

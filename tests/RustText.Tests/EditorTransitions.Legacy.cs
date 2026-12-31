using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    public Task ClosingRestoredEditorKeepsEvidenceForTheNextReader(bool log, bool locked, bool activate = false,
        bool offsetOnly = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paired.txt");
        var stay = Path.Combine(profile, "stay.txt");
        await File.WriteAllTextAsync(stay, "stay");
        await File.WriteAllTextAsync(path, "начало");
        var before = await FileStamp.CaptureAsync(path);
        var deferred = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: before) { AutoDetectEncoding = false };
        var sibling = deferred with { Id = 118 };
        const TextEncodingKind decoder = TextEncodingKind.Windows1251;
        if (offsetOnly) deferred = deferred with { Encoding = decoder, LogOffset = 0, Stamp = null };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([new(116, stay, TextEncodingKind.Utf8), deferred], [sibling]));
        const string text = "сохранено123";
        await File.WriteAllBytesAsync(path, Revision.Legacy.GetBytes(text));
        File.SetLastWriteTimeUtc(path, before.LastWriteUtc);
        var stamp = await FileStamp.CaptureAsync(path);
        Assert.Equal(before.Length, stamp.Length);
        Assert.NotEqual(before.Sha256, stamp.Sha256);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
        var bookmark = new LogTabState(decoder, Identity: proof.Identity, Size: stamp.Length,
            Fingerprint: new(null, proof.Digest));
        await storage.AddRecentAsync(log ? new RecentFileEntry(path, decoder, true, Log: bookmark)
            : new RecentFileEntry(path, decoder) { SavedRevision = proof });
        var window = await StartAsync();
        try
        {
            var tab = ((System.Collections.IDictionary)Field(window, "_tabs")!)[deferred.Id]!;
            Assert.NotSame(Tab(window), tab);
            Assert.NotNull(Read<SessionTab?>(tab, "Deferred"));
            if (activate)
            {
                await CallAsync(window, "ActivateDeferredAsync", tab);
                Assert.Equal(text, Read<TextEditor>(tab, "Editor").Text);
            }
            using (locked ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                await CallAsync(window, "CloseTabAsync", tab);
            await CallAsync(window, "SaveSessionAsync");
            var fresh = StorageService.OpenDefault();
            var history = (await fresh.LoadSessionAsync())!.ClosedTabs!;
            var closed = Assert.Single(history, item => item.Id == deferred.Id);
            Assert.Equal(locked, closed.ClosedAtMs is null);
            var recent = Assert.Single(await fresh.GetRecentFilesAsync(), item => item.Path == path);
            Assert.Equal(decoder, recent.Encoding);
            // No fresh choice by this view. The other bookmark still needs the actual evidence,
            // not just a last writer and a filename with the right length and time.
            await CallAsync(window, "RestoreClosedAsync", Assert.Single(history, item => item.Id == sibling.Id));
            Assert.Equal(text, Read<TextEditor>(Tab(window), "Editor").Text);
            Assert.Equal(proof.Digest, recent.Log?.Fingerprint?.Digest ?? recent.SavedRevision?.Digest);
            Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public Task ResolvedDecoderModeSurvivesFirstReadAndNextCheckpoint(bool auto, bool log, bool unchanged)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "resolved.txt");
        var storage = StorageService.OpenDefault();
        await File.WriteAllTextAsync(path, "исходный");
        var previous = await FileStamp.CaptureAsync(path);
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: previous) { AutoDetectEncoding = !auto };
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        // Both views have the same actual decoder. Only the choice of automatic vs explicit differs.
        if (!unchanged) await File.WriteAllTextAsync(path, "заменено");
        File.SetLastWriteTimeUtc(path, previous.LastWriteUtc);
        var actual = await FileStamp.CaptureAsync(path);
        Assert.Equal(previous.Length, actual.Length);
        Assert.Equal(unchanged, previous.Sha256 == actual.Sha256);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, actual));
        TextEncodingKind? choice = auto ? null : TextEncodingKind.Utf8;
        var bookmark = new LogTabState(choice, Identity: proof.Identity, Size: actual.Length,
            Fingerprint: new(null, proof.Digest));
        await storage.AddRecentAsync(log ? new RecentFileEntry(path, choice, true, Log: bookmark)
            : new RecentFileEntry(path, choice) { SavedRevision = proof });
        var window = await StartAsync();
        try
        {
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "RestoreLastClosedAsync");
            var tab = Tab(window);
            Assert.Equal(unchanged ? "исходный" : "заменено", Read<TextEditor>(tab, "Editor").Text);
            var expectedAuto = unchanged ? !auto : auto;
            Assert.Equal(expectedAuto, Read<bool>(tab, "AutoDetectEncoding"));
            Assert.Equal(expectedAuto ? null : TextEncodingKind.Utf8, Read<TextEncodingKind?>(tab, "ReadEncoding"));
            await CallAsync(window, "SaveSessionAsync");
            var opened = Assert.Single((await StorageService.OpenDefault().LoadSessionAsync())!.Tabs, item => item.Path == path);
            Assert.Equal(expectedAuto, opened.AutoDetectEncoding);
            await CallAsync(window, "CloseTabAsync", tab);
            await CallAsync(window, "SaveSessionAsync");
            var fresh = StorageService.OpenDefault();
            var saved = Assert.Single((await fresh.LoadSessionAsync())!.ClosedTabs!, item => item.Path == path);
            Assert.Equal(expectedAuto, saved.AutoDetectEncoding);
            Assert.Equal(expectedAuto ? null : TextEncodingKind.Utf8, Assert.Single(await fresh.GetRecentFilesAsync()).Encoding);
            Assert.Equal(actual, await FileStamp.CaptureAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("before", false)]
    [InlineData("same", false)]
    [InlineData("return", false)]
    [InlineData("return", true)]
    [InlineData("rewrite", false)]
    [InlineData("rewrite", true)]
    [InlineData("existing", false)]
    [InlineData("existing", true)]
    [InlineData("saved-before-return", false)]
    [InlineData("saved-before-return", true)]
    [InlineData("unverified-before-return", false)]
    public Task EditorHistoryFollowsTheFileOpenedAfterThePrefixCheck(string change, bool log)
        => CheckEditorHistoryAsync(change, log, auto: false, padded: false);

    [Theory]
    [InlineData("rewrite", false, false)]
    [InlineData("rewrite", true, false)]
    [InlineData("rewrite", false, true)]
    [InlineData("rewrite", true, true)]
    [InlineData("edge", false, false)]
    [InlineData("edge", true, true)]
    [InlineData("append", false, true)]
    [InlineData("append", true, false)]
    [InlineData("existing", false, false)]
    [InlineData("saved-before-return", true, true)]
    [InlineData("same", true, true)]
    [InlineData("reverse", false, true)]
    [InlineData("reverse", true, false)]
    [InlineData("notified", false, false)]
    [InlineData("notified", true, true)]
    [InlineData("cancel", false, false)]
    [InlineData("missing", true, true)]
    [InlineData("next-rename", false, false)]
    [InlineData("next-rename", true, true)]
    [InlineData("next-rewrite", false, false)]
    [InlineData("next-rewrite", true, true)]
    [InlineData("next-same", false, false)]
    [InlineData("next-same", true, true)]
    public Task EditorHistoryChecksTheMiddleOfTheReadDocument(string change, bool log, bool auto)
        => CheckEditorHistoryAsync(change, log, auto, padded: true);

    // Route the continuation of the first comparison normally, but hold the next
    // background check before the editor starts to decode the returned handle.
    private sealed class HoldNextCheck(SynchronizationContext ui, HeldRead next) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => ui.Post(_ =>
        {
            next.Install();
            try { callback(state); }
            finally { SetSynchronizationContext(ui); }
        }, null);
    }

    private static Task CheckEditorHistoryAsync(string change, bool log, bool auto, bool padded)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var storage = StorageService.OpenDefault();
        var edge = padded ? new string('a', 256) : "";
        var first = edge + "замена" + edge;
        var second = (change == "edge" ? new string('b', 256) : edge) + "сохранено123" + edge;
        await File.WriteAllTextAsync(path, first);
        var original = await FileStamp.CaptureAsync(path);
        await storage.SaveSessionAsync(new SessionState([], [new SessionTab(117, path, TextEncodingKind.Utf8,
            Stamp: original) { AutoDetectEncoding = auto }]));
        File.Move(path, path + ".old");
        await File.WriteAllTextAsync(path, second, Revision.Legacy);
        File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
        var stamp = await FileStamp.CaptureAsync(path);
        Assert.Equal(original.Length, stamp.Length);
        Assert.Equal(original.LastWriteUtc, stamp.LastWriteUtc);
        Assert.NotEqual(original.Sha256, stamp.Sha256);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
        var bookmark = new LogTabState(TextEncodingKind.Windows1251, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new(null, proof.Digest));
        var entry = log ? new RecentFileEntry(path, bookmark.Encoding, true, Log: bookmark)
            : new RecentFileEntry(path, bookmark.Encoding) { SavedRevision = proof };
        await storage.AddRecentAsync(entry);
        var window = await StartAsync();
        try
        {
            if (change == "notified")
            {
                await CallAsync(window, "OpenPathAsync", path, true, TextEncodingKind.Windows1251);
                var writer = Tab(window);
                await Read<LogView>(writer, "Log").InitialPageLoad;
                Invoke(window, "SetTabAutoRefresh", writer, false);
                var reader = Invoke(window, "AddTab", 118L, null, false)!;
                Invoke(window, "SetDeferred", reader, new SessionTab(118, path, TextEncodingKind.Utf8,
                    Stamp: original) { AutoDetectEncoding = auto });
                Invoke(window, "QueueDiskRevision", writer, entry);
                Assert.NotNull(Read<object?>(reader, "NewerDisk"));
                await File.WriteAllTextAsync(path, first);
                File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
                Invoke(window, "Select", reader);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(reader, "Loading"));
                Assert.Same(reader, Tab(window));
            }
            else if (change == "before")
            {
                File.Move(path + ".old", path, overwrite: true);
                await CallAsync(window, "RestoreLastClosedAsync");
            }
            else
            {
                if (change == "reverse")
                {
                    await File.WriteAllTextAsync(path, first);
                    File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
                    Assert.Equal(original, await FileStamp.CaptureAsync(path));
                }
                object? owner = null;
                if (change == "existing")
                {
                    await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
                    owner = Tab(window);
                    Invoke(window, "SetTabAutoRefresh", owner, false);
                    Invoke(window, "QueueRecentRevision", owner, entry, false);
                }
                else if (change is "saved-before-return" or "unverified-before-return")
                {
                    await CallAsync(window, "OpenPathAsync", path, true, TextEncodingKind.Windows1251);
                    owner = Tab(window);
                    await Read<LogView>(owner, "Log").InitialPageLoad;
                    Invoke(window, "SetTabAutoRefresh", owner, false);
                    Invoke(window, "QueueRecentRevision", owner, entry, false);
                }
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ui = SynchronizationContext.Current!;
                var held = new HeldRead(ui, release.Task);
                Task reopen;
                try
                {
                    if (change.StartsWith("next-", StringComparison.Ordinal))
                        new HeldRead(new HoldNextCheck(ui, held), Task.CompletedTask).Install();
                    else held.Install();
                    try { reopen = CallAsync(window, "RestoreLastClosedAsync"); }
                    finally { SynchronizationContext.SetSynchronizationContext(ui); }
                    await HeadlessTests.WaitForAsync(() => held.Queued);
                    Assert.False(reopen.IsCompleted);
                    var tab = Tab(window);
                    if (change == "existing") Assert.Same(owner, tab);
                    else
                    {
                        Assert.True(Read<bool>(tab, "Loading"));
                        Assert.Equal(original, Read<SessionTab>(tab, "Deferred").Stamp);
                    }
                    Assert.Null(Read<object?>(tab, "NewerDisk"));
                    if (change is "saved-before-return" or "unverified-before-return")
                    {
                        Invoke(window, "QueueDiskRevision", owner!, change == "saved-before-return" ? entry
                            : new RecentFileEntry(path, TextEncodingKind.Windows1251));
                        Assert.NotNull(Read<object?>(tab, "NewerDisk"));
                    }
                    if (change == "reverse")
                    {
                        await File.WriteAllTextAsync(path, second, Revision.Legacy);
                        File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
                    }
                    if (change == "cancel") Read<CancellationTokenSource>(tab, "LoadCancellation").Cancel();
                    if (change == "missing") File.Move(path, path + ".paused");
                    var restore = change is "existing" or "saved-before-return";
                    if (change is "return" or "next-rename" or "unverified-before-return" || !padded && restore)
                    {
                        File.Move(path, path + ".paused");
                        File.Move(path + ".old", path);
                    }
                    if (change is "rewrite" or "next-rewrite" or "edge" or "append" || padded && restore)
                    {
                        await File.WriteAllTextAsync(path, first + (change == "append" ? "!" : ""));
                        File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
                        var current = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
                        Assert.Equal(proof.Identity.Id, current.Identity.Id);
                        if (change != "append") Assert.Equal(padded && change != "edge", proof.Digest.SequenceEqual(current.Digest));
                    }
                }
                finally { release.TrySetResult(); }
                if (change is "cancel" or "missing")
                {
                    if (change == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reopen);
                    else await Assert.ThrowsAsync<FileNotFoundException>(() => reopen);
                    File.Move(path + ".old", path, overwrite: true);
                    await CallAsync(window, "RestoreLastClosedAsync");
                }
                else if (change == "next-rewrite")
                {
                    await Assert.ThrowsAsync<IOException>(() => reopen);
                    await CallAsync(window, "RestoreLastClosedAsync");
                }
                else await reopen;
            }
            var replacement = change is "same" or "next-same" or "reverse";
            var expected = replacement ? second : first + (change == "append" ? "!" : "");
            var editor = Read<TextEditor>(Tab(window), "Editor");
            Assert.True(editor.IsEffectivelyVisible);
            Assert.Equal(expected, editor.Text);
            Assert.Equal(replacement ? TextEncodingKind.Windows1251 : TextEncodingKind.Utf8,
                Read<TextEncodingKind>(Tab(window), "Encoding"));
            Assert.Equal(!replacement && auto, Read<bool>(Tab(window), "AutoDetectEncoding"));
            var bytes = (replacement ? Revision.Legacy : System.Text.Encoding.UTF8).GetBytes(expected);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            if (change != "append") Assert.Equal(replacement ? stamp : original, await FileStamp.CaptureAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("complete", false)]
    [InlineData("no-id", false)]
    [InlineData("offset", false)]
    [InlineData("no-digest", false)]
    [InlineData("no-digest", true)]
    [InlineData("partial-id", false)]
    public Task IncompleteBookmarkKeepsBorrowedDecoderUntilVerifiedReplacement(string evidence, bool auto)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var storage = StorageService.OpenDefault();
        await File.WriteAllTextAsync(path, "замена");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var previous = new LogTabState(TextEncodingKind.Utf8, Identity: proof.Identity, Size: proof.Size,
            Fingerprint: new(null, proof.Digest));
        var state = evidence switch
        {
            "no-id" => previous with { Identity = null },
            "partial-id" => previous with { Identity = proof.Identity with { Id = [1] } },
            "offset" => null,
            "no-digest" => previous with { Fingerprint = null },
            _ => previous
        };
        var original = new LogReadPreference(auto ? null : TextEncodingKind.Windows1251);
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, Log: state)
            { OriginalLogRead = original, AutoDetectEncoding = false, ClosedAtMs = 1 };
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Windows1251));
        var window = await StartAsync();
        try
        {
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "RestoreLastClosedAsync");
            var log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal("замена", log.VisibleLogText.Text);
            Assert.Equal(original, log.OriginalLogRead);
            await CallAsync(window, "CloseTabAsync", Tab(window));
            await CallAsync(window, "SaveSessionAsync");
            var fresh = StorageService.OpenDefault();
            var saved = Assert.Single((await fresh.LoadSessionAsync())!.ClosedTabs!, item => item.Path == path);
            Assert.Equal(original, saved.OriginalLogRead);
            Assert.NotNull(saved.Log?.Identity);
            Assert.Equal(TextEncodingKind.Utf8, Assert.Single(await fresh.GetRecentFilesAsync()).Encoding);
            Assert.Equal("замена"u8.ToArray(), await File.ReadAllBytesAsync(path));
            File.Move(path, path + ".old");
            await File.WriteAllTextAsync(path, "начало", auto ? System.Text.Encoding.Unicode : Revision.Legacy);
            await CallAsync(window, "RestoreLastClosedAsync");
            log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            Assert.Equal("начало", log.VisibleLogText.Text);
            Assert.Null(log.OriginalLogRead);
            Assert.Equal(original.Encoding, log.CaptureState().Encoding);
        }
        finally { await CloseAsync(window); }
    });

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

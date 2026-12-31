using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class EditorRefreshTests
{
    [Fact]
    public Task ReplacedBytesWithIdenticalMetadataPreserveBomAndSplitCrLf() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "before.txt");
        var replacement = path + ".tmp";
        var firstLine = new string('x', OpenedFileText.ByteBlockSize - 4);
        await File.WriteAllTextAsync(path, firstLine + "\r\nold\rtail\n", Encoding.UTF8);
        var previous = await DocumentFiles.GetStampAsync(path);
        await File.WriteAllTextAsync(replacement, firstLine + "\r\nnew\rtail\n", Encoding.UTF8);
        File.SetLastWriteTimeUtc(replacement, previous.LastWriteUtc);
        File.Move(replacement, path, overwrite: true);

        var loaded = await OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, default);

        Assert.Equal(previous.Length, loaded.Stamp.Length);
        Assert.Equal(previous.LastWriteUtc, loaded.Stamp.LastWriteUtc);
        Assert.NotEqual(previous.Sha256, loaded.Stamp.Sha256);
        Assert.Equal(await DocumentFiles.GetStampAsync(path), loaded.Stamp);
        Assert.Equal(firstLine + "\nnew\ntail\n", loaded.Document!.Text);
        Assert.Equal(TextEncodingKind.Utf8Bom, loaded.Format!.Encoding);
        Assert.Equal(LineEndingKind.Mixed, loaded.Format.Ending);
        Assert.Equal([LineEndingKind.CrLf, LineEndingKind.Cr, LineEndingKind.Lf], loaded.Format.MixedEndings!);

        var same = await OpenedFileText.ReadRefreshAsync(path, null, loaded.Stamp, true, Thread.CurrentThread, default);
        Assert.Equal(loaded.Stamp, same.Stamp);
        Assert.Null(same.Document);
        Assert.Null(same.Format);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PageModeUsesNormalizedLineAndDocumentLengths(bool singleLine, bool exceedsLimit)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "limits.txt");
        await File.WriteAllTextAsync(path, "before");
        var previous = await DocumentFiles.GetStampAsync(path);
        var text = singleLine
            ? new string('x', OpenedFileText.MaxEditorLineLength)
            : string.Concat(Enumerable.Repeat(new string('x', 8191) + "\r\n", TextOperations.MaximumEditorCharacters / 8192));
        await File.WriteAllTextAsync(path, exceedsLimit ? text + "!" : text);

        var loaded = await OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, default);

        Assert.Equal(await DocumentFiles.GetStampAsync(path), loaded.Stamp);
        Assert.Equal(exceedsLimit, loaded.Document is null);
        Assert.Equal(exceedsLimit, loaded.Format is null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD0)]
    public async Task OversizedTextStillRejectsInvalidSuffixes(byte invalid)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "invalid.txt");
        await File.WriteAllTextAsync(path, "before");
        var previous = await DocumentFiles.GetStampAsync(path);
        var bytes = new byte[2 * OpenedFileText.ByteBlockSize + 1];
        Array.Fill(bytes, (byte)'x');
        bytes[^1] = invalid;
        await File.WriteAllBytesAsync(path, bytes);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, new CancellationToken(true)));
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private static SemaphoreSlim DocumentGate => (SemaphoreSlim)typeof(OpenedFileText)
        .GetField("LargeDocumentGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    [Fact]
    public async Task RefreshReleasesTheFileBeforeWaitingForDocumentConstruction()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "queued.txt");
        await File.WriteAllTextAsync(path, "old");
        var previous = await DocumentFiles.GetStampAsync(path);
        await File.WriteAllTextAsync(path, "new");
        var modified = File.GetLastWriteTimeUtc(path);
        var gate = DocumentGate;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = Thread.CurrentThread;
        Task<EditorRefresh> refresh;
        await gate.WaitAsync();
        try
        {
            refresh = OpenedFileText.ReadRefreshAsync(path, null, previous, true, file =>
            {
                var build = file.BuildDocumentAsync(owner, default);
                queued.SetResult();
                return build;
            }, default);
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(refresh.IsCompleted);
            using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None))
                writer.Write("end"u8);
            File.SetLastWriteTimeUtc(path, modified);
        }
        finally { gate.Release(); }

        await Assert.ThrowsAsync<IOException>(() => refresh);
    }

    [Fact]
    public Task SharedViewsJoinOnePendingRefreshAndKeepWatching() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            Assert.Same(Editor(one).Document, Editor(two).Document);
            var watch = Property(one, "FileWatch");
            var peer = Property(two, "FileWatch");

            // Hold model construction so that both views definitely observe the same in-flight read.
            var gate = DocumentGate;
            var refresh = typeof(MainWindow).GetMethod("RefreshEditorFileAsync", Hidden)!;
            Task<bool> a, b;
            await gate.WaitAsync();
            try
            {
                File.WriteAllText(path, "changed");
                a = (Task<bool>)refresh.Invoke(first, [one, watch, 0])!;
                b = (Task<bool>)refresh.Invoke(second, [two, peer, 0])!;
                Assert.NotNull(Property(watch, "Pending"));
                Assert.Same(Property(watch, "Pending"), Property(peer, "Pending"));
            }
            finally { gate.Release(); }

            Assert.False(await a);
            Assert.False(await b);
            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal("changed", Editor(one).Text);
            Assert.Same(watch, Property(one, "FileWatch"));
            Assert.Same(peer, Property(two, "FileWatch"));
            await File.WriteAllTextAsync(path, "next");
            await HeadlessTests.WaitForAsync(() => Editor(one).Text == "next");
            Assert.Same(Editor(one).Document, Editor(two).Document);
        });

    [Fact]
    public Task RestoringAClosedBookmarkKeepsTheReopenedFileShared() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            var document = Editor(two).Document;
            Editor(one).Select(1, 3);
            await (Task)typeof(MainWindow).GetMethod("CloseTabAsync", Hidden)!.Invoke(first, [one])!;
            await first.ReceivePathsAsync([path], activate: false);
            var reopened = Property(first, "ActiveTab");
            Assert.Same(document, Editor(reopened).Document);

            await (Task)typeof(MainWindow).GetMethod("RestoreLastClosedAsync", Hidden)!.Invoke(first, null)!;

            Assert.Same(reopened, Property(first, "ActiveTab"));
            Assert.Equal("rig", Editor(reopened).SelectedText);
            Assert.Same(document, Editor(reopened).Document);
            document.Insert(0, "!");
            Assert.Equal("!original", Editor(reopened).Text);
            Assert.True((bool)Property(reopened, "Dirty"));
            Editor(reopened).Undo();
            Assert.Equal("original", Editor(two).Text);
            Assert.False((bool)Property(two, "Dirty"));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ChangedBytesRespectExplicitAndDetectedEncodingsInEitherRefreshOrder(bool automaticFirst) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            const TextEncodingKind forced = TextEncodingKind.Utf16LittleEndian;
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!;
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            var stamp = await DocumentFiles.GetStampAsync(path);
            await RefreshAsync(automaticFirst);
            await RefreshAsync(!automaticFirst);

            Assert.Equal("ABCD", Editor(one).Text);
            Assert.Equal(TextEncodingKind.Utf8, Property(one, "Encoding"));
            Assert.Equal(Encoding.Unicode.GetString("ABCD"u8), Editor(two).Text);
            Assert.Equal(forced, Property(two, "Encoding"));
            Assert.NotSame(Editor(one).Document, Editor(two).Document);

            async Task RefreshAsync(bool automatic)
            {
                var (window, tab) = automatic ? (first, one) : (second, two);
                TextEncodingKind? mode = automatic ? null : forced;
                refresh.Invoke(window, [tab, true]);
                await HeadlessTests.WaitForAsync(() => Equals((stamp, mode), Property(tab, "DecodedSnapshot")));
            }
        });

    private static async Task<object> OpenSharedUtf16ViewsAndRemoveBomAsync(
        MainWindow first, MainWindow second, string path, object one)
    {
        const TextEncodingKind forced = TextEncodingKind.Utf16LittleEndian;
        typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
        await File.WriteAllTextAsync(path, "original", Encoding.Unicode);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
        var two = AddDeferredEditor(second, path, forced);
        await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;
        Assert.Same(Editor(one).Document, Editor(two).Document);
        Assert.Null(Property(one, "ReadEncoding"));
        Assert.Equal(forced, Property(two, "ReadEncoding"));
        await File.WriteAllBytesAsync(path, "ABCD"u8.ToArray());
        return two;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task IdleDraftOnlyRejoinsAnAutoDetectedEditorBasedOnTheSameBytes(bool reloadWithoutBom) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            const TextEncodingKind forced = TextEncodingKind.Utf16LittleEndian;
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            if (reloadWithoutBom)
                await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(second, [two, forced])!;
            var expected = reloadWithoutBom ? Encoding.Unicode.GetString("ABCD"u8) : "original";
            var stamp = Property(two, "Stamp");
            Editor(two).Document.Insert(0, "!");
            typeof(MainWindow).GetMethod("NewTab", Hidden)!.Invoke(second, [""]);
            two.GetType().GetProperty("LastWorked")!.SetValue(two, DateTimeOffset.Now.AddMinutes(-10));
            await (Task)typeof(MainWindow).GetMethod("UnloadIdleEditorsAsync", Hidden)!.Invoke(second, null)!;
            Assert.Null(Property(two, "Editor"));
            Assert.NotNull(Assert.IsType<SessionTab>(Property(two, "Deferred")).DraftRef);

            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;

            Assert.Equal("!" + expected, Editor(two).Text);
            Assert.Equal(stamp, Property(two, "Stamp"));
            Assert.Equal(forced, Property(two, "ReadEncoding"));
            Assert.True((bool)Property(two, "Dirty"));
            Editor(two).Document.Insert(0, "?");
            Assert.Equal(reloadWithoutBom ? "original" : "?!original", Editor(one).Text);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RestoringSharedTextPreservesOnlyDistinctLineEndingMaps(bool swapped) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            const string text = "one\none\nlast";
            const string original = "one\r\none\nlast";
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            await File.WriteAllTextAsync(path, original);
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
            var two = typeof(MainWindow).GetMethod("AddTab", Hidden)!.Invoke(second, [null, null, true])!;
            var storage = (StorageService)Property(second, "SessionStorage");
            // Swapping the two identical lines changes only the original separators.
            byte[] map = [(byte)LineEndingKind.CrLf, (byte)LineEndingKind.Lf];
            if (swapped) Array.Reverse(map);
            var saved = new SessionTab((long)Property(two, "Id"), path, TextEncodingKind.Utf8,
                LineEnding: LineEndingKind.Mixed, LineEndingMap: map, Stamp: await DocumentFiles.GetStampAsync(path))
                { AutoDetectEncoding = true, AutoRefresh = false, DraftLogMode = false };
            saved = await storage.SaveClosedDraftAsync(saved, text);
            typeof(MainWindow).GetMethod("SetDeferred", Hidden)!.Invoke(second, [two, saved]);

            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;

            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal(text, Editor(two).Text);
            Assert.False((bool)Property(one, "Dirty"));
            Assert.False((bool)Property(two, "Dirty"));
            var drafts = Tabs(second).Where(tab => Property(tab, "Path") is null);
            if (!swapped)
            {
                Assert.Empty(drafts);
                return;
            }

            var draft = Assert.Single(drafts);
            Assert.True((bool)Property(draft, "Dirty"));
            Assert.NotSame(Editor(one).Document, Editor(draft).Document);
            var format = (EditorFileFormat)Property(draft, "Format");
            Assert.Equal("one\none\r\nlast"u8.ToArray(), DocumentFiles.Encode(Editor(draft).Text,
                format.Encoding, format.Ending, [.. format.MixedEndings!]));
            Editor(draft).Document.Insert(0, "!");
            Assert.Equal(text, Editor(one).Text);
            Assert.Equal(Encoding.UTF8.GetBytes(original), await File.ReadAllBytesAsync(path));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReturningFromLogModeRechecksACleanPeerAndKeepsUnsavedEdits(bool dirty) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            var two = AddDeferredEditor(second, path, forceUtf8: false);
            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;
            var previous = (FileStamp)Property(one, "Stamp");
            Assert.Same(Editor(one).Document, Editor(two).Document);
            await File.WriteAllTextAsync(path, "updated!");
            File.SetLastWriteTimeUtc(path, previous.LastWriteUtc);

            var toggle = typeof(MainWindow).GetMethod("ToggleLogModeAsync", Hidden)!;
            await (Task)toggle.Invoke(second, [two])!;
            var log = Assert.IsType<LogView>(Property(two, "Log"));
            await log.InitialPageLoad;
            Assert.Equal("updated!", log.VisibleLogText.Text);
            if (dirty) Editor(one).Document.Insert(0, "local ");
            await (Task)toggle.Invoke(second, [two])!;

            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal(dirty ? "local original" : "updated!", Editor(two).Text);
            Assert.Equal(dirty, Property(two, "Dirty"));
            Assert.Equal(dirty ? previous : await DocumentFiles.GetStampAsync(path), Property(two, "Stamp"));
            Assert.Equal(Property(one, "Stamp"), Property(two, "Stamp"));
            Assert.Equal("updated!", await File.ReadAllTextAsync(path));
        });

    [Fact]
    public Task ReturningFromLogModeKeepsAnExplicitDecoderSeparateAfterBomRemoval() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            const TextEncodingKind forced = TextEncodingKind.Utf16LittleEndian;
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(second, [two, forced])!;
            var decoded = Encoding.Unicode.GetString("ABCD"u8);
            Assert.Equal(decoded, Editor(two).Text);
            Assert.NotSame(Editor(one).Document, Editor(two).Document);

            var toggle = typeof(MainWindow).GetMethod("ToggleLogModeAsync", Hidden)!;
            await (Task)toggle.Invoke(second, [two])!;
            await Assert.IsType<LogView>(Property(two, "Log")).InitialPageLoad;
            await (Task)toggle.Invoke(second, [two])!;

            Assert.Equal(forced, Property(two, "ReadEncoding"));
            Assert.Equal(decoded, Editor(two).Text);
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Editor(two).Document.Insert(0, "!");
            Assert.Equal("original", Editor(one).Text);
            Editor(two).Undo();
            Assert.Equal(decoded, Editor(two).Text);
            Assert.False((bool)Property(two, "Dirty"));
        });

    [Fact]
    public Task ChoosingTheSameDecoderRejoinsTheEditedDocumentAfterBomRemoval() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            const TextEncodingKind forced = TextEncodingKind.Utf16LittleEndian;
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            var reload = typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!;
            await (Task)reload.Invoke(second, [two, forced])!;
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Assert.Equal("original", Editor(one).Text);
            var document = Editor(two).Document;
            document.Insert(0, "!");
            Editor(one).Select(1, 1);

            await (Task)reload.Invoke(first, [one, forced])!;

            Assert.Same(document, Editor(one).Document);
            Assert.Same(document, Editor(two).Document);
            Assert.Equal("!" + Encoding.Unicode.GetString("ABCD"u8), Editor(one).Text);
            Assert.Equal(forced, Property(one, "ReadEncoding"));
            Assert.Equal(Property(two, "Stamp"), Property(one, "Stamp"));
            Assert.Equal(1, Editor(one).SelectionStart);
            Assert.Equal(1, Editor(one).SelectionLength);
            Assert.True((bool)Property(one, "Dirty"));
            Editor(one).Undo();
            Assert.Equal(Encoding.Unicode.GetString("ABCD"u8), Editor(two).Text);
            Assert.False((bool)Property(one, "Dirty"));
            Assert.False((bool)Property(two, "Dirty"));
        });

    [Fact]
    public Task ExplicitReloadDoesNotJoinAnIncompatibleDirtyAutoDetectedView() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            var reload = typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!;
            await (Task)reload.Invoke(second, [two, TextEncodingKind.Utf16LittleEndian])!;
            Editor(one).Document.Insert(0, "!");
            await File.WriteAllBytesAsync(path, "XYZW"u8.ToArray());

            await (Task)reload.Invoke(second, [two, TextEncodingKind.Utf16LittleEndian])!;

            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Assert.Equal("!original", Editor(one).Text);
            Assert.True((bool)Property(one, "Dirty"));
            Assert.Equal(Encoding.Unicode.GetString("XYZW"u8), Editor(two).Text);
            Assert.False((bool)Property(two, "Dirty"));
        });

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData("changed", true)]
    [InlineData("changed", false)]
    [InlineData("original", true)]
    [InlineData("original", false)]
    [InlineData("changed", true, true)]
    public Task ThirdWindowSharesTheCurrentDocumentAfterBomChanges(string? savedWithBom, bool dirty,
        bool rewriteExternally = false) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            const TextEncodingKind forced = TextEncodingKind.Utf16LittleEndian;
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(second, [two, forced])!;
            var document = Editor(two).Document;
            Assert.NotSame(Editor(one).Document, document);
            var saved = savedWithBom ?? Encoding.Unicode.GetString("ABCD"u8);
            if (savedWithBom is not null)
            {
                document.Replace(0, document.TextLength, saved);
                await (Task)typeof(MainWindow).GetMethod("SaveAsync", Hidden)!.Invoke(second, [false])!;
                Assert.Equal(Encoding.Unicode.GetBytes("\uFEFF" + saved), await File.ReadAllBytesAsync(path));
                Assert.Equal("original", Editor(one).Text);
                Assert.NotEqual(Property(one, "Stamp"), Property(two, "Stamp"));
            }
            document.Insert(0, "!");
            if (!dirty) document.UndoStack.Undo();
            if (rewriteExternally) await File.WriteAllTextAsync(path, "external", Encoding.Unicode);

            var workspace = typeof(MainWindow).GetField("_workspaceId", Hidden)!.GetValue(second);
            await (Task)typeof(MainWindow).GetMethod("OpenWorkspaceWindowAsync", Hidden)!.Invoke(first, [workspace])!;
            var third = Assert.IsType<MainWindow>(first.FindOtherWindow());
            Assert.NotSame(second, third);
            try
            {
                await HeadlessTests.WaitForAsync(() => Flag(third, "_restoreFinished"));
                TextEncodingKind? mode = savedWithBom is null ? forced : null;
                await (Task)typeof(MainWindow).GetMethod("OpenPathAsync", Hidden)!.Invoke(third, [path, false, mode])!;
                var three = Property(third, "ActiveTab");

                Assert.Same(document, Editor(three).Document);
                Assert.Equal(mode, Property(three, "ReadEncoding"));
                Assert.Equal(forced, Property(two, "ReadEncoding"));
                Assert.Equal(dirty, Property(three, "Dirty"));
                if (!dirty) Editor(three).Redo();
                Assert.Equal("!" + saved, Editor(two).Text);
                Editor(three).Undo();
                Assert.Equal(saved, Editor(two).Text);
                Assert.False((bool)Property(two, "Dirty"));
                Assert.Null(Property(one, "ReadEncoding"));
                Assert.Equal("original", Editor(one).Text);
            }
            finally { await CloseAsync(third); }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task EncodingChangePreservesOneIndependentDraft(bool forceUtf8, bool watchBoth) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!;
            refresh.Invoke(first, [one, false]);
            var two = AddDeferredEditor(second, path, forceUtf8);
            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;
            var original = Editor(one).Document;
            Assert.Same(original, Editor(two).Document);
            original.Insert(0, "local ");
            await File.WriteAllTextAsync(path, "external", Encoding.Unicode);
            refresh.Invoke(first, [one, true]);
            if (watchBoth) refresh.Invoke(second, [two, true]);
            await HeadlessTests.WaitForAsync(() => Editor(one).Text == "external");

            var draft = Assert.Single(Tabs(first).Concat(Tabs(second)), tab => Property(tab, "Path") is null);
            Assert.Equal("local original", Editor(draft).Text);
            Assert.True((bool)Property(draft, "Dirty"));
            if (forceUtf8)
            {
                Assert.Same(original, Editor(two).Document);
                Assert.True((bool)Property(two, "Dirty"));
                Assert.Equal(TextEncodingKind.Utf8, Property(two, "Encoding"));
            }
            else
            {
                Assert.Same(original, Editor(draft).Document);
                Assert.Same(Editor(one).Document, Editor(two).Document);
                Assert.False((bool)Property(two, "Dirty"));
            }
            Editor(draft).Document.Insert(0, "draft ");
            Assert.Equal(forceUtf8 ? "local original" : "external", Editor(two).Text);
            Assert.Equal("external", Editor(one).Text);
        });

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public Task SplitDecodersPreserveEachSharedRevisionOnce(bool automaticFirst, bool editSource, bool editDraft) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            Editor(one).Document.Insert(0, "!");
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!;
            var (owner, initial, other, remaining) = automaticFirst ? (first, one, second, two) : (second, two, first, one);
            refresh.Invoke(owner, [initial, true]);
            await HeadlessTests.WaitForAsync(() => !(bool)Property(initial, "Dirty"));
            var draft = Assert.Single(Drafts());
            Assert.Equal("!original", Editor(draft).Text);
            Assert.NotSame(Editor(draft).Document, Editor(remaining).Document);
            if (editSource) Editor(remaining).Document.Insert(0, "?");
            if (editDraft) Editor(draft).Document.Insert(0, "draft ");

            refresh.Invoke(other, [remaining, true]);
            await HeadlessTests.WaitForAsync(() => !(bool)Property(remaining, "Dirty"));
            Assert.Equal("ABCD", Editor(one).Text);
            Assert.Equal(Encoding.Unicode.GetString("ABCD"u8), Editor(two).Text);
            Assert.Equal(editDraft ? "draft !original" : "!original", Editor(draft).Text);
            var additional = Drafts().Where(tab => !ReferenceEquals(tab, draft));
            if (editSource || editDraft)
                Assert.Equal(editSource ? "?!original" : "!original", Editor(Assert.Single(additional)).Text);
            else Assert.Empty(additional);

            IEnumerable<object> Drafts() => Tabs(first).Concat(Tabs(second)).Where(tab => Property(tab, "Path") is null);
        });

    [Theory]
    [InlineData("idle")]
    [InlineData("restore")]
    [InlineData("log")]
    [InlineData("page edit")]
    [InlineData("corrupt")]
    public Task SplitRefreshOnlyReusesAnIntactDraftAfterDetachingItsEditor(string mode) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            var two = await OpenSharedUtf16ViewsAndRemoveBomAsync(first, second, path, one);
            Editor(one).Document.Insert(0, "!");
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!;
            refresh.Invoke(first, [one, true]);
            await HeadlessTests.WaitForAsync(() => !(bool)Property(one, "Dirty"));
            var draft = Assert.Single(Drafts());
            Assert.Equal("!original", Editor(draft).Text);

            string? corruptedCopy = null;
            if (mode is "log" or "page edit")
            {
                await (Task)typeof(MainWindow).GetMethod("ToggleLogModeAsync", Hidden)!.Invoke(first, [draft])!;
                var log = Assert.IsType<LogView>(Property(draft, "Log"));
                await log.InitialPageLoad;
                if (mode == "page edit")
                {
                    await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", Hidden)!.Invoke(log, null)!;
                    ((TextEditor)typeof(LogView).GetField("_pageEditor", Hidden)!.GetValue(log)!).Text = "edited";
                    await log.SavePageEditAsync();
                    Assert.Equal("edited", ((LogView)Property(draft, "Log")).VisibleLogText.Text);
                }
            }
            else
            {
                draft.GetType().GetProperty("LastWorked")!.SetValue(draft, DateTimeOffset.Now.AddMinutes(-10));
                await (Task)typeof(MainWindow).GetMethod("UnloadIdleEditorsAsync", Hidden)!.Invoke(first, null)!;
                Assert.Null(Property(draft, "Editor"));
                var saved = Assert.IsType<SessionTab>(Property(draft, "Deferred"));
                if (mode == "restore")
                {
                    await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(first, [draft])!;
                    Assert.Equal("!original", Editor(draft).Text);
                }
                if (mode == "corrupt")
                {
                    corruptedCopy = ((StorageService)Property(first, "SessionStorage")).GetDraftPath(saved)!;
                    await File.WriteAllTextAsync(corruptedCopy, "?original");
                }
            }

            try
            {
                refresh.Invoke(second, [two, true]);
                await HeadlessTests.WaitForAsync(() => !(bool)Property(two, "Dirty"));
            }
            finally
            {
                // Leave a readable checkpoint for the ordinary window close at teardown.
                if (corruptedCopy is not null) await File.WriteAllTextAsync(corruptedCopy, "!original");
            }
            Assert.Equal("ABCD", Editor(one).Text);
            Assert.Equal(Encoding.Unicode.GetString("ABCD"u8), Editor(two).Text);
            var additional = Drafts().Where(tab => !ReferenceEquals(tab, draft));
            if (mode is "page edit" or "corrupt") Assert.Equal("!original", Editor(Assert.Single(additional)).Text);
            else Assert.Empty(additional);

            IEnumerable<object> Drafts() => Tabs(first).Concat(Tabs(second)).Where(tab => Property(tab, "Path") is null);
        });

    private static IEnumerable<object> Tabs(MainWindow window) =>
        ((System.Collections.IDictionary)typeof(MainWindow).GetField("_tabs", Hidden)!.GetValue(window)!).Values.Cast<object>();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task DeferredOpenRefreshesOnlyCleanPeersWithWatchersDisabled(bool forceUtf8, bool dirty) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            var previous = (FileStamp)Property(one, "Stamp");
            if (dirty) Editor(one).Document.Insert(0, "local ");
            await File.WriteAllTextAsync(path, "replaced");
            File.SetLastWriteTimeUtc(path, previous.LastWriteUtc);
            var two = AddDeferredEditor(second, path, forceUtf8);
            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;

            Assert.Null(Property(two, "FileWatch"));
            Assert.Equal(!forceUtf8, Property(two, "AutoDetectEncoding"));
            Assert.True((bool)Property(one, "AutoDetectEncoding"));
            Assert.Null(Property(one, "ReadEncoding"));
            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal(dirty ? "local original" : "replaced", Editor(two).Text);
            Assert.Equal(dirty, Property(two, "Dirty"));
            Assert.Equal(dirty ? previous : await DocumentFiles.GetStampAsync(path), Property(two, "Stamp"));
            Assert.Equal(Property(one, "Stamp"), Property(two, "Stamp"));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TimestampOnlyChangeKeepsRedoAndEachViewsDecodingMode(bool forceFirst) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            TextEncodingKind? firstMode = forceFirst ? TextEncodingKind.Utf8 : null;
            TextEncodingKind? secondMode = forceFirst ? null : TextEncodingKind.Utf8;
            await File.WriteAllTextAsync(path, "a\r\nb\nc");
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, firstMode])!;
            var document = Editor(one).Document;
            document.Insert(0, "local ");
            document.UndoStack.Undo();
            Assert.False((bool)Property(one, "Dirty"));
            var previous = (FileStamp)Property(one, "Stamp");
            File.SetLastWriteTimeUtc(path, previous.LastWriteUtc.AddMinutes(1));
            var stamp = await DocumentFiles.GetStampAsync(path);
            Assert.NotEqual(previous, stamp);
            var two = AddDeferredEditor(second, path, forceUtf8: !forceFirst);
            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;

            Assert.Same(document, Editor(one).Document);
            Assert.Same(document, Editor(two).Document);
            Assert.Equal(stamp, Property(one, "Stamp"));
            Assert.Equal(stamp, Property(two, "Stamp"));
            Assert.Equal(firstMode, Property(one, "ReadEncoding"));
            Assert.Equal(secondMode, Property(two, "ReadEncoding"));
            Assert.Equal((stamp, firstMode), Property(one, "DecodedSnapshot"));
            Assert.Equal((stamp, secondMode), Property(two, "DecodedSnapshot"));
            document.UndoStack.Redo();
            Assert.Equal("local a\nb\nc", Editor(two).Text);
        });

    [Theory]
    [InlineData("\r\n", LineEndingKind.CrLf)]
    [InlineData("\r", LineEndingKind.Cr)]
    public Task TimestampOnlyChangeKeepsUndoAndNextLineEndingAfterLastDelimiterIsRemoved(
        string delimiter, LineEndingKind ending) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            await File.WriteAllTextAsync(path, "original" + delimiter);
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
            var document = Editor(one).Document;
            document.Remove(document.TextLength - 1, 1);
            var save = typeof(MainWindow).GetMethod("SaveAsync", Hidden)!;
            await (Task)save.Invoke(first, [false])!;
            Assert.Equal("original", await File.ReadAllTextAsync(path));
            Assert.False((bool)Property(one, "Dirty"));

            var previous = (FileStamp)Property(one, "Stamp");
            File.SetLastWriteTimeUtc(path, previous.LastWriteUtc.AddMinutes(1));
            var stamp = await DocumentFiles.GetStampAsync(path);
            Assert.NotEqual(previous, stamp);
            var two = AddDeferredEditor(second, path, forceUtf8: false);
            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;

            Assert.Same(document, Editor(one).Document);
            Assert.Same(document, Editor(two).Document);
            Assert.Equal(stamp, Property(one, "Stamp"));
            Assert.Equal(stamp, Property(two, "Stamp"));
            Assert.Equal(ending, ((EditorFileFormat)Property(two, "Format")).Ending);
            Editor(two).Undo();
            Assert.Equal("original\n", Editor(one).Text);
            document.UndoStack.Redo();
            document.Insert(document.TextLength, "\nnext");
            await (Task)save.Invoke(second, [false])!;
            Assert.Equal(Encoding.UTF8.GetBytes("original" + delimiter + "next"), await File.ReadAllBytesAsync(path));
        });

    [Theory]
    [InlineData("a\r\nb\nc", 3, "a\r\nbc")]
    [InlineData("a\rb\nc", 3, "a\rbc")]
    [InlineData("a\nb\r\nc", 3, "a\nbc")]
    [InlineData("a\rb\nc", 2, "a\r\r\nc")]
    public Task TimestampOnlyChangeKeepsUndoWhenSavingChangesTheDetectedLineEndings(
        string original, int removeAt, string saved) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            await File.WriteAllTextAsync(path, original);
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
            var document = Editor(one).Document;
            document.Remove(removeAt, 1);
            var save = typeof(MainWindow).GetMethod("SaveAsync", Hidden)!;
            await (Task)save.Invoke(first, [false])!;
            Assert.Equal(saved, await File.ReadAllTextAsync(path));
            Assert.False((bool)Property(one, "Dirty"));
            Assert.True(document.UndoStack.CanUndo);

            var previous = (FileStamp)Property(one, "Stamp");
            File.SetLastWriteTimeUtc(path, previous.LastWriteUtc.AddMinutes(1));
            var stamp = await DocumentFiles.GetStampAsync(path);
            Assert.NotEqual(previous.LastWriteUtc, stamp.LastWriteUtc);
            Assert.Equal(previous.Sha256, stamp.Sha256);
            var two = AddDeferredEditor(second, path, forceUtf8: true);
            await (Task)typeof(MainWindow).GetMethod("OpenDeferredTabAsync", Hidden)!.Invoke(second, [two])!;

            Assert.Same(document, Editor(one).Document);
            Assert.Same(document, Editor(two).Document);
            Assert.Equal(stamp, Property(one, "Stamp"));
            Assert.Equal(stamp, Property(two, "Stamp"));
            Editor(two).Undo();
            Assert.Equal("a\nb\nc", Editor(one).Text);
            await (Task)save.Invoke(second, [false])!;
            Assert.Equal(Encoding.UTF8.GetBytes(original), await File.ReadAllBytesAsync(path));
        });

    [Fact]
    public Task LateSmallOpenCannotRollBackARefreshedPeer() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            var two = AddDeferredEditor(second, path, forceUtf8: false);
            var stale = await OpenedFileText.ReadForPreparationAsync(path, null, default);
            await File.WriteAllTextAsync(path, "replaced");
            File.SetLastWriteTimeUtc(path, stale.Stamp.LastWriteUtc);
            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
            var opening = (Task)typeof(MainWindow).GetMethod("AttachOpenedEditorAsync", Hidden)!
                .Invoke(second, [two, stale, null, CancellationToken.None, null, null])!;
            await Assert.ThrowsAsync<IOException>(() => opening);
            Assert.Equal("replaced", Editor(one).Text);
            Assert.Equal(await DocumentFiles.GetStampAsync(path), Property(one, "Stamp"));
            Assert.Null(Property(two, "Editor"));
        });

    [Fact]
    public Task OpenRejectsSameMetadataReplacementWhileWaitingForDocumentConstruction() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, false]);
            var two = AddDeferredEditor(second, path, forceUtf8: false);
            var bytes = new byte[OpenedFileText.StreamingThresholdBytes];
            Array.Fill(bytes, (byte)'x');
            await File.WriteAllBytesAsync(path, bytes);
            var loaded = await OpenedFileText.ReadForPreparationAsync(path, null, default);
            bytes[^1] = (byte)'y';
            var replacement = path + ".tmp";
            await File.WriteAllBytesAsync(replacement, bytes);
            File.SetLastWriteTimeUtc(replacement, loaded.Stamp.LastWriteUtc);

            var gate = DocumentGate;
            Task opening;
            await gate.WaitAsync();
            try
            {
                opening = (Task)typeof(MainWindow).GetMethod("AttachOpenedEditorAsync", Hidden)!
                    .Invoke(second, [two, loaded, null, CancellationToken.None, null, null])!;
                Assert.False(opening.IsCompleted);
                File.Move(replacement, path, overwrite: true);
            }
            finally { gate.Release(); }

            await Assert.ThrowsAsync<IOException>(() => opening);
            Assert.Null(Property(two, "Editor"));
            Assert.Equal("original", Editor(one).Text);
        });

    private static object AddDeferredEditor(MainWindow window, string path, bool forceUtf8) =>
        AddDeferredEditor(window, path, forceUtf8 ? TextEncodingKind.Utf8 : null);

    private static object AddDeferredEditor(MainWindow window, string path, TextEncodingKind? forced)
    {
        var tab = typeof(MainWindow).GetMethod("AddTab", Hidden)!.Invoke(window, [null, null, true])!;
        var saved = new SessionTab((long)Property(tab, "Id"), path, forced ?? TextEncodingKind.Utf8)
            { AutoDetectEncoding = forced is null, AutoRefresh = false };
        typeof(MainWindow).GetMethod("SetDeferred", Hidden)!.Invoke(window, [tab, saved]);
        return tab;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task JoiningAStaleViewInANewEncodingRechecksTheLatestBytes(bool autoRefresh) =>
        WithStaleViewAsync(async (first, one, two, path) =>
        {
            if (autoRefresh)
            {
                typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, true]);
                await HeadlessTests.WaitForAsync(() => Editor(one).Text == "newer");
            }
            else
            {
                await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
                Assert.Null(Property(one, "FileWatch"));
                Assert.Null(Property(two, "FileWatch"));
            }

            Assert.Equal("newer", Editor(one).Text);
            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal(await DocumentFiles.GetStampAsync(path), Property(one, "Stamp"));
            Assert.Equal(Property(one, "Stamp"), Property(two, "Stamp"));
        });

    [Fact]
    public Task ReloadInANewEncodingPreservesUnsavedEditsInTheSharedView() =>
        WithStaleViewAsync(async (first, one, two, _) =>
        {
            var document = Editor(two).Document;
            document.Insert(0, "!");
            var stamp = Property(two, "Stamp");
            Editor(one).Select(2, 2);

            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;

            Assert.Same(document, Editor(one).Document);
            Assert.Same(document, Editor(two).Document);
            Assert.Equal("!older", document.Text);
            Assert.Equal(2, Editor(one).SelectionStart);
            Assert.Equal(2, Editor(one).SelectionLength);
            Assert.True((bool)Property(one, "Dirty"));
            Assert.True((bool)Property(two, "Dirty"));
            Assert.Equal(stamp, Property(one, "Stamp"));
        });

    private static Task WithStaleViewAsync(Func<MainWindow, object, object, string, Task> test) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!;
            refresh.Invoke(first, [one, false]);
            await File.WriteAllTextAsync(path, "older", Encoding.Unicode);
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            refresh.Invoke(second, [two, false]);
            Assert.Equal("older", Editor(two).Text);
            await File.WriteAllTextAsync(path, "newer", Encoding.Unicode);
            await test(first, one, two, path);
        });

    [Fact]
    public Task ReloadCannotDetachASharedEditorWhileSaveAsIsPickingATarget() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            var editor = Editor(two);
            Assert.Same(Editor(one).Document, editor.Document);
            var target = path + ".copy";
            await File.WriteAllTextAsync(target, "previous");
            var selected = await second.StorageProvider.TryGetFileFromPathAsync(target);
            Assert.NotNull(selected);
            var picker = DispatchProxy.Create<IStorageProvider, PendingPicker>();
            var chosen = ((PendingPicker)(object)picker).Chosen;
            typeof(TopLevel).GetField("_storageProvider", Hidden)!.SetValue(second, picker);
            var loaded = await OpenedFileText.ReadForPreparationAsync(path, null, default, useBlocks: true);
            var pending = new TaskCompletionSource<OpenedFileText>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = (Task)typeof(MainWindow).GetMethod("ApplyEditorReloadAsync", Hidden)!
                .Invoke(first, [one, Editor(one), pending.Task, true])!;
            var saving = (Task)typeof(MainWindow).GetMethod("SaveAsync", Hidden)!.Invoke(second, [true])!;
            try
            {
                Assert.True((bool)Property(two, "Saving"));
                pending.SetResult(loaded);
                await reload;
                Assert.Same(editor, Editor(two));
                Assert.Equal("original", editor.Text);
            }
            finally
            {
                chosen.SetResult(selected);
                await saving;
            }
            Assert.Equal("original", await File.ReadAllTextAsync(target));
            Assert.Equal("original", Editor(two).Text);
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Editor(two).Document.Insert(0, "!");
            Assert.Equal("original", Editor(one).Text);
            Assert.Equal("!original", Editor(two).Text);
        });

    public class PendingPicker : DispatchProxy
    {
        public TaskCompletionSource<IStorageFile?> Chosen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(IStorageProvider.SaveFilePickerAsync) ? Chosen.Task
                : throw new NotSupportedException(method?.Name);
    }

    private static Task WithTwoWindowsAsync(Func<MainWindow, MainWindow, string, object, Task> test) => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Second");
        var path = Path.Combine(profile, "watch.txt");
        await File.WriteAllTextAsync(path, "original");
        var first = new MainWindow();
        MainWindow? second = null;
        first.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Flag(first, "_restoreFinished"));
            await first.ReceivePathsAsync([path], activate: false);
            await (Task)typeof(MainWindow).GetMethod("OpenWorkspaceWindowAsync", Hidden)!.Invoke(first, [workspace.Id])!;
            second = Assert.IsType<MainWindow>(typeof(MainWindow).GetMethod("FindOtherWindow", Hidden)!.Invoke(first, null));
            await HeadlessTests.WaitForAsync(() => Flag(second, "_restoreFinished"));
            await test(first, second, path, Property(first, "ActiveTab"));
        }
        finally
        {
            if (second is not null) await CloseAsync(second);
            await CloseAsync(first);
        }

    });

    private static bool Flag(MainWindow window, string name) =>
        (bool)typeof(MainWindow).GetField(name, Hidden)!.GetValue(window)!;

    private static object Property(object owner, string name) =>
        owner.GetType().GetProperty(name, Hidden | BindingFlags.Public)!.GetValue(owner)!;

    private static TextEditor Editor(object tab) => (TextEditor)Property(tab, "Editor");

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => Flag(window, "_closed"));
    }
}

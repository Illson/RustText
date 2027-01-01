using System.Collections;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("full", "keep")]
    [InlineData("full", "keep", true)]
    [InlineData("full", "append")]
    [InlineData("full", "restart", true)]
    [InlineData("full", "rewrite")]
    [InlineData("full", "return", true)]
    [InlineData("full", "direct")]
    [InlineData("full", "alone")]
    [InlineData("full", "alone", true)]
    [InlineData("offset", "keep")]
    [InlineData("offset", "append", true)]
    [InlineData("short-id", "keep")]
    [InlineData("short-id", "restart")]
    [InlineData("short-id", "rewrite", true)]
    [InlineData("hidden", "keep")]
    [InlineData("hidden", "append", true)]
    [InlineData("hidden", "restart")]
    [InlineData("hidden", "direct")]
    [InlineData("hidden", "alone")]
    [InlineData("mounted", "direct")]
    [InlineData("mounted", "direct", true)]
    [InlineData("before-reader", "direct")]
    [InlineData("mounted", "keep")]
    [InlineData("mounted", "keep", true)]
    [InlineData("before-reader", "keep")]
    [InlineData("mounted", "page")]
    [InlineData("before-reader", "page")]
    [InlineData("mounted", "append", true)]
    [InlineData("mounted", "alone")]
    [InlineData("mounted", "restart")]
    [InlineData("mounted", "restart", true)]
    [InlineData("mounted", "inactive")]
    [InlineData("mounted", "reload", true)]
    [InlineData("mounted", "twice")]
    [InlineData("mounted", "resave")]
    [InlineData("mounted", "resave", true)]
    [InlineData("mounted", "rewrite")]
    [InlineData("mounted", "return", true)]
    public Task UnverifiedWriteBeforeAnotherReader(string state, string action, bool auto = false)
        => CheckWriterAndReaderAsync(state, action, auto, editorReader: false);

    [Theory]
    [InlineData("full", "direct")]
    [InlineData("full", "direct", true)]
    [InlineData("full", "page")]
    [InlineData("full", "keep")]
    [InlineData("full", "keep", true)]
    [InlineData("full", "append")]
    [InlineData("full", "restart", true)]
    [InlineData("full", "rewrite")]
    [InlineData("full", "return", true)]
    [InlineData("full", "twice")]
    [InlineData("full", "resave")]
    [InlineData("offset", "keep")]
    [InlineData("offset", "direct")]
    [InlineData("short-id", "direct")]
    [InlineData("short-id", "keep")]
    [InlineData("hidden", "keep")]
    [InlineData("hidden", "direct")]
    [InlineData("hidden", "restart")]
    [InlineData("mounted", "direct")]
    [InlineData("mounted", "keep")]
    [InlineData("mounted", "page")]
    [InlineData("mounted", "append", true)]
    [InlineData("mounted", "restart")]
    [InlineData("mounted", "inactive")]
    [InlineData("mounted", "rewrite")]
    [InlineData("mounted", "return", true)]
    [InlineData("before-reader", "direct")]
    [InlineData("before-reader", "keep")]
    public Task UnverifiedWriteBeforeEditorRead(string state, string action, bool auto = false)
        => CheckWriterAndReaderAsync(state, action, auto, editorReader: true);

    [Theory]
    [InlineData("full", "direct", "forgotten")]
    [InlineData("full", "page", "forgotten")]
    [InlineData("full", "keep", "forgotten")]
    [InlineData("full", "restart", "forgotten")]
    [InlineData("hidden", "direct", "forgotten")]
    [InlineData("hidden", "keep", "forgotten")]
    [InlineData("mounted", "direct", "forgotten")]
    [InlineData("mounted", "keep", "forgotten")]
    [InlineData("full", "direct", "closed")]
    [InlineData("full", "keep", "closed")]
    [InlineData("full", "direct", "auto")]
    [InlineData("full", "keep", "auto")]
    [InlineData("full", "direct", "removed")]
    [InlineData("full", "keep", "removed")]
    [InlineData("full", "direct", "reloaded")]
    [InlineData("full", "keep", "reloaded")]
    [InlineData("full", "keep", "changed")]
    [InlineData("full", "direct", "changed")]
    public Task UnverifiedWriteBeforeIndependentReader(string state, string action, string route)
        => CheckWriterAndReaderAsync(state, action, auto: false, editorReader: true, route);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task UnverifiedWriteBeforeStartupEditor(bool prepare, bool recent) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        var text = "а\n" + string.Concat(Enumerable.Repeat(new string('x', 127) + "\n", 32768));
        await File.WriteAllTextAsync(path, text);
        var stamp = await FileStamp.CaptureAsync(path);
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, stamp));
        var log = new LogTabState(TextEncodingKind.Windows1251, AutoRefresh: false, Size: proof.Size,
            Fingerprint: new(null, proof.Digest), Identity: proof.Identity);
        var saved = new SessionTab(117, path, TextEncodingKind.Windows1251, LogOffset: 0, Log: log)
            { OriginalLogRead = new(TextEncodingKind.Utf8), AutoDetectEncoding = false, AutoRefresh = false };
        var storage = StorageService.OpenDefault();
        await storage.SaveSessionAsync(new SessionState([], [saved]));
        if (recent) await storage.AddRecentAsync(new RecentFileEntry(path, TextEncodingKind.Windows1251)
            { SavedRevision = proof });

        using var startup = prepare ? StartupDocument.Start([path]) : null;
        if (prepare) Assert.NotNull(startup);
        var window = new MainWindow([path]) { Startup = startup };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
            Assert.StartsWith("а", Read<TextEditor>(Tab(window), "Editor").Text);
            var reader = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
            Assert.False(reader.ViewAsLog);
            Assert.Null(reader.Encoding);
            var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            await CallAsync(window, "RestoreClosedAsync", Assert.Single(history, item => item.Id == saved.Id));
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            Assert.StartsWith("Р°", restored.VisibleLogText.Text);
            await CallAsync(window, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(window, "а"));
            Assert.Equal(stamp, await FileStamp.CaptureAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true, "direct", "legacy-rotation")]
    [InlineData(false, "direct", "legacy-rotation")]
    [InlineData(true, "direct", "legacy-rewrite")]
    [InlineData(false, "direct", "legacy-rewrite")]
    [InlineData(true, "page", "legacy-rotation")]
    [InlineData(false, "page", "legacy-rotation")]
    [InlineData(true, "keep", "legacy-rotation")]
    [InlineData(false, "keep", "legacy-rotation")]
    [InlineData(true, "direct", "legacy-reload")]
    [InlineData(true, "keep", "legacy-reload")]
    [InlineData(false, "direct", "switched")]
    [InlineData(false, "keep", "switched")]
    public Task UnverifiedWriteBeforeAnotherRevision(bool editor, string action, string route)
        => CheckWriterAndReaderAsync("full", action, auto: false, editor, route);

    private static Task CheckWriterAndReaderAsync(string state, string action, bool auto, bool editorReader,
        string? route = null)
        => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(profile, "protected"));
        var path = Path.Combine(folder.FullName, "moved.txt");
        await File.WriteAllTextAsync(path, "б");
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        TextEncodingKind? original = auto ? null : TextEncodingKind.Utf8;
        var log = new LogTabState(original, AutoRefresh: false, Size: proof.Size, Fingerprint: new(null, proof.Digest),
            Identity: state == "short-id" ? proof.Identity with { Id = [1] } : proof.Identity);
        var bookmark = new SessionTab(117, path, TextEncodingKind.Utf8, LogOffset: 0, LastWorkedMs: 1,
            Log: state == "offset" ? null : log) { AutoDetectEncoding = auto, AutoRefresh = false };
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        var stay = Path.Combine(profile, "stay.txt");
        await File.WriteAllTextAsync(stay, "stay");
        var first = new SessionTab(116, stay, TextEncodingKind.Utf8);
        var mounted = state is "mounted" or "before-reader";
        await storage.SaveSessionAsync(mounted || state == "hidden" ? new SessionState([first, bookmark], [])
            : new SessionState([first], [bookmark]));
        if (mounted) File.Copy(path, path + ".old");
        else
        {
            File.Move(path, path + ".old");
            File.Copy(path + ".old", path);
        }
        const string saved = "Р°"; // D0 B0 reads as «а» in UTF-8. Both readings are valid.
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            object Paused() => ((IDictionary)Field(window, "_tabs")!)[bookmark.Id]!;
            if (mounted)
            {
                var tab = Paused();
                Invoke(window, "Select", tab);
                await HeadlessTests.WaitForAsync(() => Read<LogView?>(tab, "Log") is not null);
                var paused = Read<LogView>(tab, "Log");
                await paused.InitialPageLoad;
                Invoke(window, "SetTabAutoRefresh", tab, false);
                Assert.Equal("б", paused.VisibleLogText.Text);
                Assert.Null(Read<SessionTab?>(tab, "Deferred"));
            }
            var page = action == "page";
            if (page) await CallAsync(peer, "OpenSinglePathAsync", path, false, TextEncodingKind.Windows1251, true);
            else await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            var writer = Tab(peer);
            if (action == "direct" || page)
            {
                var logWriter = page ? Read<LogView>(writer, "Log") : null;
                if (logWriter is not null) await logWriter.InitialPageLoad;
                var editor = logWriter?.VisiblePageEditor ?? Read<TextEditor>(writer, "Editor");
                editor.Document.Text = saved;
                await CallAsync(peer, "SaveAsync", false);
            }
            else (await SaveAndBlockConfirmationAsync(peer, path, saved)).Dispose();
            var entry = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
            if (page) Assert.NotNull(entry.Log?.Fingerprint);
            else Assert.Equal(action == "direct", entry.SavedRevision is not null);
            Assert.Equal(TextEncodingKind.Windows1251, entry.Encoding);
            Assert.Equal("а"u8.ToArray(), await File.ReadAllBytesAsync(path));
            if (mounted) Assert.Equal("б", Read<LogView>(Paused(), "Log").VisibleLogText.Text);
            if (state == "before-reader") await CallAsync(window, "CloseTabAsync", Paused());
            var stamp = action == "rewrite" ? Read<FileStamp>(writer, "Stamp") : null;
            if (route == "legacy-reload")
            {
                Invoke(peer, "SetTabAutoRefresh", writer, false);
                File.Move(path, path + ".previous");
                await File.WriteAllTextAsync(path, "я");
                await CallAsync(peer, "ReloadAsync", writer, TextEncodingKind.Windows1251);
                Assert.Equal(Revision.Legacy.GetString("я"u8.ToArray()), Read<TextEditor>(writer, "Editor").Text);
            }
            if (route == "reloaded")
            {
                await CallAsync(peer, "ReloadAsync", writer, TextEncodingKind.Utf8);
                Assert.Equal("а", Read<TextEditor>(writer, "Editor").Text);
            }
            await CallAsync(peer, "CloseTabAsync", writer);
            if (action == "append") await File.AppendAllTextAsync(path, "++");
            if (action == "rewrite")
            {
                await File.WriteAllTextAsync(path, "я");
                File.SetLastWriteTimeUtc(path, stamp!.LastWriteUtc);
            }
            if (action == "return") File.Move(path + ".old", path, overwrite: true);
            var newReader = route is "legacy-rotation" or "legacy-rewrite" or "legacy-reload";
            if (newReader && route != "legacy-reload")
            {
                if (route == "legacy-rotation") File.Move(path, path + ".previous");
                await File.WriteAllTextAsync(path, "я");
            }
            var bytes = await File.ReadAllBytesAsync(path);
            var visible = System.Text.Encoding.UTF8.GetString(bytes);
            TextEncodingKind? readerChoice = route == "auto" ? null : TextEncodingKind.Utf8;
            if (newReader)
            {
                readerChoice = TextEncodingKind.Windows1251;
                visible = Revision.Legacy.GetString(bytes);
            }
            async Task RemoveAsync()
            {
                await CallAsync(peer, "ForgetRecentFileAsync", path);
                Assert.DoesNotContain(await StorageService.OpenDefault().GetRecentFilesAsync(), item => item.Path == path);
            }
            async Task ReadPeerAsync()
            {
                await CallAsync(peer, "OpenPathAsync", path, !editorReader, readerChoice);
                if (editorReader)
                {
                    Assert.Equal(visible, Read<TextEditor>(Tab(peer), "Editor").Text);
                    var recent = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
                    Assert.False(recent.ViewAsLog);
                    Assert.Equal(readerChoice, recent.Encoding);
                    return;
                }
                var reader = Read<LogView>(Tab(peer), "Log");
                await reader.InitialPageLoad;
                Assert.Equal(visible, reader.VisibleLogText.Text);
                var read = Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path);
                Assert.Equal(readerChoice, read.Log?.Encoding);
                Assert.NotNull(read.Log?.Identity);
                Assert.NotNull(read.Log?.Fingerprint);
            }
            if (route == "forgotten") await RemoveAsync();
            if (action != "alone" && route is not ("reloaded" or "legacy-reload")) await ReadPeerAsync();
            if (route == "switched")
            {
                await CallAsync(peer, "ToggleLogModeAsync", Tab(peer));
                Assert.Equal(visible, Read<TextEditor>(Tab(peer), "Editor").Text);
                await CallAsync(peer, "CloseTabAsync", Tab(peer));
            }
            if (route == "changed")
            {
                File.Move(path, path + ".previous");
                await File.WriteAllTextAsync(path, "проверка");
                visible = "проверка";
                bytes = "проверка"u8.ToArray();
            }
            if (route == "closed") await CallAsync(peer, "CloseTabAsync", Tab(peer));
            if (route == "removed") await RemoveAsync();
            if (action is "twice" or "resave")
            {
                await CallAsync(peer, "CloseTabAsync", Tab(peer));
                if (action == "resave")
                {
                    await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
                    visible = "д";
                    bytes = "д"u8.ToArray();
                    (await SaveAndBlockConfirmationAsync(peer, path, Revision.Legacy.GetString(bytes))).Dispose();
                    await CallAsync(peer, "CloseTabAsync", Tab(peer));
                    Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
                }
                await ReadPeerAsync();
            }
            if (action == "inactive") Invoke(window, "Select", ((IDictionary)Field(window, "_tabs")!)[first.Id]!);
            if (action is "restart" or "inactive")
            {
                await CloseAsync(peer);
                await CloseAsync(window);
                window = await StartAsync();
            }
            if (state == "mounted")
            {
                if (action == "restart")
                {
                    // A loaded selection is a new read. Its next close may record that
                    // reading; closing the still-dormant control must not do so.
                    Assert.Same(Paused(), Tab(window));
                    var active = Read<LogView>(Paused(), "Log");
                    await active.InitialPageLoad;
                    Assert.Equal(saved, active.VisibleLogText.Text);
                    Assert.Equal(original, Assert.IsType<LogReadPreference>(active.OriginalLogRead).Encoding);
                    Assert.Equal(TextEncodingKind.Utf8, Assert.Single(await storage.GetRecentFilesAsync(), item => item.Path == path).Encoding);
                }
                else if (action == "inactive") Assert.NotNull(Read<SessionTab?>(Paused(), "Deferred"));
                else Assert.Equal("б", Read<LogView>(Paused(), "Log").VisibleLogText.Text);
                if (action == "reload")
                {
                    await CallAsync(window, "ReloadAsync", Paused(), TextEncodingKind.Utf8);
                    var chosen = Read<LogView>(Paused(), "Log");
                    await chosen.InitialPageLoad;
                    Assert.Equal(visible, chosen.VisibleLogText.Text);
                }
                await CallAsync(window, "CloseTabAsync", Paused());
            }
            if (state == "hidden")
            {
                var dormant = ((IDictionary)Field(window, "_tabs")!)[bookmark.Id]!;
                Assert.NotNull(Read<SessionTab?>(dormant, "Deferred"));
                await CallAsync(window, "CloseTabAsync", dormant);
            }
            var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            await CallAsync(window, "RestoreClosedAsync", Assert.Single(history, item => item.Id == bookmark.Id));
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            var same = !newReader && route != "changed" && action is not ("return" or "rewrite" or "reload");
            var restoredTab = Tab(window);
            var search = peer is { IsVisible: true } ? peer : window;
            await CallAsync(search, "ShowHomeAsync");
            var searchWriter = route == "removed" || action == "alone" || state == "mounted" && action == "restart";
            Assert.Equal(1, await HistoryHitsAsync(search, searchWriter ? saved : visible));
            Assert.Equal(same ? Revision.Legacy.GetString(bytes) : visible, restored.VisibleLogText.Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            if (!same)
            {
                if (action == "reload") Assert.Null(restored.OriginalLogRead);
                return;
            }
            Assert.Equal(original, Assert.IsType<LogReadPreference>(restored.OriginalLogRead).Encoding);
            await CallAsync(window, "CloseTabAsync", restoredTab);
            var closedAgain = Assert.Single(history, item => item.Id == bookmark.Id);
            Assert.Equal(original, Assert.IsType<LogReadPreference>(closedAgain.OriginalLogRead).Encoding);
            File.Move(path, path + ".new");
            await File.WriteAllTextAsync(path, "проверка");
            await CallAsync(window, "RestoreClosedAsync", closedAgain);
            var reopened = Read<LogView>(Tab(window), "Log");
            await reopened.InitialPageLoad;
            Assert.Equal("проверка", reopened.VisibleLogText.Text);
            Assert.Null(reopened.OriginalLogRead);
            await CallAsync(search, "ShowHomeAsync");
            Assert.Equal(1, await HistoryHitsAsync(search, "проверка"));
            Assert.Equal("проверка"u8.ToArray(), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("keep")]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("utf8")]
    [InlineData("auto")]
    [InlineData("legacy")]
    [InlineData("editor")]
    [InlineData("roundtrip")]
    [InlineData("switching")]
    public Task UnverifiedSaveRespectsNewerViewDuringConfirmation(string change) => RestoreDuringConfirmation(change);

    [Theory]
    [InlineData("active", "new")]
    [InlineData("active", "after")]
    [InlineData("active", "select")]
    [InlineData("active", "keep")]
    [InlineData("other", "new")]
    [InlineData("other", "after")]
    [InlineData("other", "keep")]
    [InlineData("deferred", "new")]
    [InlineData("deferred", "after")]
    [InlineData("deferred", "keep")]
    [InlineData("deferred", "denied")]
    [InlineData("deferred", "checkpoint")]
    [InlineData("deferred", "rename")]
    public Task UnverifiedSaveKeepsLaterSelection(string start, string change) => RestoreDuringConfirmation(change, start);

    private static Task RestoreDuringConfirmation(string change, string? start = null) => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(profile, "protected"));
        var path = Path.Combine(folder.FullName, "paused.txt");
        await File.WriteAllTextAsync(path, "б");
        const TextEncodingKind utf8 = TextEncodingKind.Utf8;
        const string saved = "Р°"; // D0 B0 reads as «а» in UTF-8.
        var proof = Assert.IsType<SavedFileRevision>(LogView.CaptureSavedRevision(path, await FileStamp.CaptureAsync(path)));
        var state = new LogTabState(utf8, AutoRefresh: false, Size: proof.Size, Fingerprint: new(null, proof.Digest),
            Identity: proof.Identity);
        var closed = new SessionTab(117, path, utf8, LogOffset: 0, Log: state) { AutoDetectEncoding = false, AutoRefresh = false };
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = false });
        var stay = Path.Combine(profile, "stay.txt");
        var target = closed with { Id = 116 };
        if (start is null) await storage.SaveSessionAsync(new SessionState([target], [closed]));
        else
        {
            await File.WriteAllTextAsync(stay, "stay");
            await storage.SaveSessionAsync(new SessionState([new SessionTab(115, stay, utf8), target], [closed]));
        }
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            var tab = ((IDictionary)Field(window, "_tabs")!)[116L]!;
            if (start != "deferred")
            {
                Invoke(window, "Select", tab);
                await HeadlessTests.WaitForAsync(() => Read<LogView?>(tab, "Log") is not null);
                var original = Read<LogView>(tab, "Log");
                await original.InitialPageLoad;
                Invoke(window, "SetTabAutoRefresh", tab, false);
                Assert.Equal("б", original.VisibleLogText.Text);
            }
            else Assert.NotNull(Read<SessionTab?>(tab, "Deferred"));
            await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Windows1251);
            (await SaveAndBlockConfirmationAsync(peer, path, saved)).Dispose();
            var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            var pending = Assert.Single(history, item => item.Id == closed.Id);
            Assert.NotNull(pending.Stamp);
            if (start is not null)
            {
                var neighbor = ((IDictionary)Field(window, "_tabs")!)[115L]!;
                if (start == "other") Invoke(window, "Select", neighbor);
                window.Activate();
                await HeadlessTests.WaitForAsync(() => window.IsActive);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var stayEditor = Read<TextEditor>(neighbor, "Editor");
                Assert.True(start == "active" ? Read<LogView>(tab, "Log").VisibleLogText.Focus() : stayEditor.TextArea.Focus());
                Assert.Same(start == "active" ? tab : neighbor, Tab(window));
                if (change == "denied")
                {
                    var original = Read<SessionTab>(tab, "Deferred");
                    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "RestoreClosedAsync", pending));
                    Assert.Same(original, Read<SessionTab>(tab, "Deferred"));
                    Assert.Contains(history, item => item.Id == closed.Id);
                    await CallAsync(window, "RestoreClosedAsync", pending);
                }
                else await CheckLaterSelection(window, tab, neighbor, change);
                Assert.DoesNotContain(history, item => item.Id == closed.Id);
                var log = Read<LogView>(tab, "Log");
                await log.InitialPageLoad;
                Assert.Equal(saved, log.VisibleLogText.Text);
                Assert.Equal("stay", await File.ReadAllTextAsync(stay));
                Assert.Equal(Revision.Legacy.GetBytes(saved), await File.ReadAllBytesAsync(path));
                return;
            }
            var paused = Read<LogView>(tab, "Log");
            async Task<LogView> Reload(TextEncodingKind? encoding)
            {
                var previous = Read<LogView>(tab, "Log");
                Invoke(window, "ReloadActive", encoding);
                var next = Read<LogView>(tab, "Log");
                Assert.NotSame(previous, next);
                await next.InitialPageLoad;
                Assert.Equal(encoding == TextEncodingKind.Windows1251 ? saved : "а", next.VisibleLogText.Text);
                return next;
            }
            if (change == "before") await Reload(utf8);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ui = SynchronizationContext.Current!;
            var held = new HeldRead(ui, release.Task);
            Task reopen;
            LogView? chosen = null;
            TextEditor? editor = null;
            var version = Read<long>(tab, "RecentVersion");
            try
            {
                held.Install();
                try { reopen = CallAsync(window, "RestoreClosedAsync", pending); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => held.Queued);
                Assert.False(reopen.IsCompleted);
                Assert.Same(tab, Tab(window));
                if (change is "utf8" or "legacy" or "auto")
                    chosen = await Reload(change == "utf8" ? utf8 : change == "auto" ? null : TextEncodingKind.Windows1251);
                if (change is "editor" or "roundtrip" or "switching")
                {
                    if (change == "switching")
                    {
                        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var switching = new HeldRead(ui, resume.Task);
                        Task convert;
                        try
                        {
                            switching.Install();
                            try { convert = CallAsync(window, "ToggleLogModeAsync", tab); }
                            finally { SynchronizationContext.SetSynchronizationContext(ui); }
                            await HeadlessTests.WaitForAsync(() => switching.Queued);
                            Assert.True(Read<bool>(tab, "Loading"));
                            release.TrySetResult();
                            // A stale restore can replace the view and then wait for this
                            // very conversion. Release it in either order.
                            await HeadlessTests.WaitForAsync(() => reopen.IsCompleted || !ReferenceEquals(paused, Read<LogView?>(tab, "Log")));
                        }
                        finally { resume.TrySetResult(); }
                        await convert;
                    }
                    else await CallAsync(window, "ToggleLogModeAsync", tab);
                    editor = Assert.IsAssignableFrom<TextEditor>(Read<TextEditor?>(tab, "Editor"));
                    Assert.Equal("а", editor.Text);
                    if (change == "roundtrip")
                    {
                        await CallAsync(window, "ToggleLogModeAsync", tab);
                        editor = null;
                        chosen = Read<LogView>(tab, "Log");
                        await chosen.InitialPageLoad;
                    }
                }
            }
            finally { release.TrySetResult(); }
            await reopen;
            Assert.Same(tab, Tab(window));
            if (chosen is not null || editor is not null)
            {
                var current = Read<LogView?>(tab, "Log");
                if (current is not null) await current.InitialPageLoad;
                Assert.Equal(change == "legacy" ? saved : "а", current?.VisibleLogText.Text ?? Read<TextEditor>(tab, "Editor").Text);
                Assert.Same(chosen, current);
                Assert.Same(editor, Read<TextEditor?>(tab, "Editor"));
                Assert.Equal(change == "auto", Read<bool>(tab, "AutoDetectEncoding"));
                Assert.Equal(version, Read<long>(tab, "RecentVersion"));
                Assert.Contains(history, item => item.Id == closed.Id);
                await CallAsync(window, "RestoreClosedAsync", pending);
            }
            Assert.DoesNotContain(history, item => item.Id == closed.Id);
            var restored = Read<LogView>(Tab(window), "Log");
            await restored.InitialPageLoad;
            Assert.Equal(saved, restored.VisibleLogText.Text);
            if (change == "after") await Reload(utf8);
            Assert.Equal(Revision.Legacy.GetBytes(saved), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            await CloseAsync(window);
        }
    });

    private static async Task CheckLaterSelection(MainWindow window, object target, object neighbor, string change)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = SynchronizationContext.Current!;
        var held = new HeldRead(ui, release.Task);
        bool Restoring() => (int)Field(window, "_closedTabRestoreOperations")! != 0;
        object NewDocument()
        {
            Press(window, Key.N, PhysicalKey.N);
            var fresh = Tab(window);
            Assert.NotSame(target, fresh);
            Assert.NotSame(neighbor, fresh);
            return fresh;
        }
        var expected = target;
        try
        {
            // Raise the actual shortcut without pumping the dispatcher's pending Send callback.
            held.Install();
            try
            {
                var key = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.T, PhysicalKey = PhysicalKey.T,
                    KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift
                };
                Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement()).RaiseEvent(key);
                Assert.True(key.Handled);
            }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => held.Queued || !Restoring());
            Assert.True(held.Queued);
            Assert.True(Restoring());
            if (change == "checkpoint")
            {
                var before = Read<SessionTab>(target, "Deferred");
                await CallAsync(window, "SaveSessionAsync");
                Assert.NotSame(before, Read<SessionTab>(target, "Deferred"));
            }
            if (change == "rename") target.GetType().GetProperty("CustomTitle")!.SetValue(target, "current");
            if (change == "new") expected = NewDocument();
            if (change == "select")
            {
                Invoke(window, "Select", neighbor);
                expected = neighbor;
            }
            Assert.True(Restoring());
        }
        finally { release.TrySetResult(); }
        await HeadlessTests.WaitForAsync(() => !Restoring());
        if (change == "after") expected = NewDocument();
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        Assert.Same(expected, Tab(window));
        if (change == "rename") Assert.Equal("current", Read<string>(target, "CustomTitle"));
        if (change is "new" or "after")
        {
            var editor = Read<TextEditor>(expected, "Editor");
            window.KeyTextInput("Q");
            Assert.Equal("Q", editor.Text);
            Assert.Same(expected, Tab(window));
            Assert.Equal("stay", Read<TextEditor>(neighbor, "Editor").Text);
        }
    }
}

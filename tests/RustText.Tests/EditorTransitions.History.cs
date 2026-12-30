using System.Collections;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    private enum Change { ReopenAndClose, Choose1251, Checkpoint, Append, Rewrite, Rotate }

    // The writer's decoder is valid only for the bytes it wrote and their append-only extensions.
    // Neither observing the file nor checkpointing it is a choice of decoder.
    private sealed record Revision(string Written, TextEncodingKind? Preference, bool Borrowed, bool Replaced = false)
    {
        public static Encoding Legacy => CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        public TextEncodingKind? Decoder => Borrowed ? TextEncodingKind.Windows1251 : Preference;
        // The external writer always replaces with UTF-8, even after an explicit choice of 1251.
        public Encoding Writer => Replaced ? new UTF8Encoding(false) : Legacy;
        public byte[] Bytes => Writer.GetBytes(Written);
        public string Text => (Decoder == TextEncodingKind.Windows1251 ? Legacy : Encoding.UTF8).GetString(Bytes);
        public Revision After(Change change) => change switch
        {
            Change.Choose1251 => this with { Preference = TextEncodingKind.Windows1251, Borrowed = false },
            Change.Rewrite or Change.Rotate => this with { Written = "замена", Borrowed = false, Replaced = true },
            Change.Append => this with { Written = Written + "дописано" },
            _ => this
        };
    }

    [Fact]
    public Task ReplaceAfterReopen() => ReplayHistoryAsync([Change.ReopenAndClose, Change.Rewrite]);

    [Fact]
    public Task ReplaceWithoutReopen() => ReplayHistoryAsync([Change.Rewrite]);

    [Fact]
    public Task RotateAfterReopen() => ReplayHistoryAsync([Change.ReopenAndClose, Change.Rotate]);

    [Fact]
    public Task RotateWithoutReopen() => ReplayHistoryAsync([Change.Rotate]);

    [Fact]
    public Task AppendWithoutReopen() => ReplayHistoryAsync([Change.Append]);

    [Fact]
    public Task AppendAfterReopen() => ReplayHistoryAsync([Change.ReopenAndClose, Change.Append]);

    [Fact]
    public Task ExplicitDecoderSurvivesReplacement() => ReplayHistoryAsync([Change.Choose1251, Change.Rewrite]);

    [Fact]
    public Task RetryAfterRotation() => ReplayHistoryAsync(
        [Change.ReopenAndClose, Change.Append, Change.ReopenAndClose, Change.Rotate], auto: true, blockHistory: true);

    private static Task ReplayHistoryAsync(Change[] commands, bool auto = false, bool blockHistory = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moved.txt");
        await File.WriteAllTextAsync(path, "начало");
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            Invoke(window, "NewTab", "other");
            await CallAsync(window, "OpenTabWindow", Tab(window), null);
            peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            Invoke(window, "NewTab", "receiver");
            TextEncodingKind? original = auto ? null : TextEncodingKind.Utf8;
            await CallAsync(peer, "OpenPathAsync", path, true, original);
            await Read<LogView>(Tab(peer), "Log").InitialPageLoad;
            await CallAsync(peer, "MoveTabToWorkspaceAsync", Tab(peer), target.Id);
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var moved = Assert.Single(tabs.Values.Cast<object>(), tab => Read<string?>(tab, "Path") == path);
            Assert.NotSame(Tab(window), moved);
            Assert.NotNull(Read<object?>(moved, "Deferred"));
            Assert.Null(Read<LogView?>(moved, "Log"));
            Assert.Equal("начало"u8.ToArray(), await File.ReadAllBytesAsync(path));

            const TextEncodingKind legacy = TextEncodingKind.Windows1251;
            await CallAsync(peer, "OpenPathAsync", path, false, legacy);
            var writer = Tab(peer);
            var disk = new Revision("сохранено", original, Borrowed: true);
            Read<TextEditor>(writer, "Editor").Document.Text = disk.Written;
            using var historyLock = blockHistory ? File.Open(Path.Combine(StorageService.OpenDefault().RootDirectory,
                "recent-files.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
            await CallAsync(peer, "SaveAsync", false);
            Invoke(peer, "SetTabAutoRefresh", writer, false);
            Assert.Equal(disk.Bytes, await File.ReadAllBytesAsync(path));
            await CallAsync(window, "CloseTabAsync", moved);
            var first = await SnapshotAsync(open: false);
            Assert.Equal(legacy, first.Log?.Encoding);
            Assert.NotNull(first.Log!.Identity);
            Assert.NotNull(first.Log.Fingerprint);
            Assert.Equal(original, Assert.IsType<LogReadPreference>(first.OriginalLogRead).Encoding);
            var pending = Read<IDictionary>(Field(window, "_workspace")!, "PendingSaves");
            Assert.Equal(blockHistory, pending.Contains(path));
            await CallAsync(peer, "ShowHomeAsync");

            var lostPreference = false;
            foreach (var command in commands)
            {
                var next = disk.After(command);
                switch (command)
                {
                    case Change.ReopenAndClose:
                    case Change.Choose1251:
                        Assert.Equal(disk.Text, await RestoreAsync());
                        if (command == Change.Choose1251)
                        {
                            var borrowed = Read<LogView>(Tab(window), "Log");
                            await CallAsync(window, "OpenPathAsync", path, true, legacy);
                            var chosen = Read<LogView>(Tab(window), "Log");
                            Assert.NotSame(borrowed, chosen);
                            await chosen.InitialPageLoad;
                            Assert.Equal(disk.Text, chosen.VisibleLogText.Text);
                        }
                        var live = await SnapshotAsync(open: true);
                        await CallAsync(window, "CloseTabAsync", Tab(window));
                        var closed = await SnapshotAsync(open: false);
                        // Observe loss now, but still exercise the next actual read and search before reporting it.
                        if (next.Borrowed)
                            lostPreference |= live.OriginalLogRead != first.OriginalLogRead || closed.OriginalLogRead != first.OriginalLogRead;
                        else
                        {
                            Assert.Null(live.OriginalLogRead);
                            Assert.Null(closed.OriginalLogRead);
                        }
                        break;
                    case Change.Checkpoint:
                        await SnapshotAsync(open: false);
                        break;
                    case Change.Append:
                        await File.AppendAllTextAsync(path, "дописано", disk.Writer);
                        break;
                    case Change.Rotate:
                    case Change.Rewrite:
                        if (command == Change.Rotate) File.Move(path, path + ".old");
                        await File.WriteAllTextAsync(path, "замена");
                        break;
                }
                disk = next;
                Assert.Equal(disk.Bytes, await File.ReadAllBytesAsync(path));
            }

            var visible = await RestoreAsync();
            var hits = await HistoryHitsAsync(peer, disk.Text);
            RecentFileEntry? retried = null;
            if (blockHistory)
            {
                Assert.True(pending.Contains(path));
                historyLock!.Dispose();
                await CallAsync(peer, "ShowHomeAsync");
                Assert.False(pending.Contains(path));
                retried = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            }
            await CallAsync(window, "CloseTabAsync", Tab(window));
            var afterClose = await HistoryHitsAsync(peer, disk.Text);
            var final = await SnapshotAsync(open: false);
            var recent = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
            Assert.Equal(path, recent.Path);
            Assert.Equal(disk.Bytes, await File.ReadAllBytesAsync(path));
            if (lostPreference && disk.Replaced && disk.Decoder != legacy && visible == Revision.Legacy.GetString(disk.Bytes)
                && hits == 0 && afterClose == 0)
                throw new HistoryFailure("wrong-decoder", $"UTF-8 read as Windows-1251; search hits: {hits} -> {afterClose}");
            Assert.Equal(disk.Text, visible);
            Assert.Equal(1, hits);
            Assert.Equal(1, afterClose);
            if (lostPreference) throw new HistoryFailure("lost-choice", "checkpoint dropped the original decoder");
            if (blockHistory)
            {
                Assert.Equal(path, retried!.Path);
                Assert.Equal(disk.Decoder, retried.Encoding);
            }
            Assert.Equal(disk.Decoder, final.Log?.Encoding);
            Assert.Equal(disk.Decoder, recent.Encoding);
            Assert.Equal(disk.Bytes.Length, recent.Log?.Size);
            var identity = Assert.IsType<LogFileIdentity>(final.Log?.Identity);
            Assert.Equal(identity.Volume, recent.Log?.Identity?.Volume);
            Assert.Equal(identity.Id, recent.Log?.Identity?.Id);
            if (!disk.Borrowed)
            {
                await CallAsync(peer, "CloseTabAsync", writer);
                var last = Assert.Single(await StorageService.OpenDefault().GetRecentFilesAsync());
                Assert.Equal(disk.Decoder, last.Encoding);
                Assert.Equal(identity.Id, last.Log?.Identity?.Id);
                Assert.Equal(recent.Log?.Fingerprint?.Digest, last.Log?.Fingerprint?.Digest);
                Assert.Equal(disk.Bytes, await File.ReadAllBytesAsync(path));

                // Do not let the live windows or their shared Recent cache mask a stale checkpoint.
                await CloseAsync(peer);
                await CloseAsync(window);
                window = await StartAsync();
                Assert.Equal(disk.Text, await RestoreAsync());
                Assert.Equal(disk.Decoder, (await SnapshotAsync(open: true)).Log?.Encoding);
                Assert.Equal(disk.Bytes, await File.ReadAllBytesAsync(path));
            }
            using var file = DocumentFiles.OpenForRead(path);
            var digest = LogDataReader.ComputeBookmarkDigest(file, disk.Bytes.Length).Select(b => (int)b).ToArray();
            Assert.Equal(digest, final.Log?.Fingerprint?.Digest);
            Assert.Equal(digest, recent.Log?.Fingerprint?.Digest);

            async Task<string?> RestoreAsync()
            {
                await CallAsync(window, "RestoreLastClosedAsync");
                Assert.Equal(path, Read<string>(Tab(window), "Path"));
                var log = Read<LogView>(Tab(window), "Log");
                await log.InitialPageLoad;
                Assert.True(log.VisibleLogText.IsEffectivelyVisible);
                return log.VisibleLogText.Text;
            }

            async Task<SessionTab> SnapshotAsync(bool open)
            {
                await CallAsync(window, "SaveSessionAsync");
                var store = StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);
                var session = (await store.LoadSessionAsync())!;
                Assert.DoesNotContain(open ? session.ClosedTabs! : session.Tabs, tab => tab.Path == path);
                return Assert.Single(open ? session.Tabs : session.ClosedTabs!, tab => tab.Path == path);
            }
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    private sealed class HistoryFailure(string kind, string details) : Exception($"{kind}: {details}")
    {
        public string Kind => kind;
    }

    private static async Task<int> HistoryHitsAsync(MainWindow window, string query)
    {
        var input = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), box => Equals(box.PlaceholderText, "Текст внутри файлов"));
        input.Text = query;
        var find = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Найти в файлах"));
        find.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string? notice = null;
        await HeadlessTests.WaitForAsync(() => (notice = window.GetVisualDescendants().OfType<TextBlock>()
            .Select(b => b.Text).FirstOrDefault(t => t?.StartsWith("Найдено файлов:", StringComparison.Ordinal) == true)) is not null);
        window.UpdateLayout();
        var hits = window.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "moved.txt");
        Assert.Equal($"Найдено файлов: {hits}", notice);
        return hits;
    }
}

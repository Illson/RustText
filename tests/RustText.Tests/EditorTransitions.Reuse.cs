using Avalonia.Controls;
using Avalonia.Headless;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("rewrite", true)]
    [InlineData("rewrite", false)]
    [InlineData("shared", true)]
    [InlineData("shared", false)]
    [InlineData("same-choice", true)]
    [InlineData("unchanged", false)]
    [InlineData("current", true)]
    [InlineData("timestamp", false)]
    [InlineData("edited", true)]
    [InlineData("append", false)]
    public Task ReusingAnEditorChecksItsBytesAsWellAsTheDecoder(string change, bool legacy) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "existing.txt");
        var choice = legacy ? TextEncodingKind.Windows1251 : TextEncodingKind.Utf8;
        await File.WriteAllTextAsync(path, "old");
        var original = await FileStamp.CaptureAsync(path);
        var storage = StorageService.OpenDefault();
        var closed = new SessionTab(117, path, change == "same-choice" ? choice : TextEncodingKind.Utf8,
            Stamp: original, SelectionStart: 1, SelectionLength: 1) { AutoDetectEncoding = false };
        await storage.SaveSessionAsync(new SessionState([], [closed]));
        var window = await StartAsync();
        MainWindow? peer = null;
        try
        {
            if (change == "current") await ReplaceAsync();
            await CallAsync(window, "OpenPathAsync", path, false, choice);
            var owner = Tab(window);
            Invoke(window, "SetTabAutoRefresh", owner, false);
            var editor = Read<TextEditor>(owner, "Editor");
            var before = editor.Document;
            if (change is "shared" or "timestamp")
            {
                Invoke(window, "NewTab", "other");
                await CallAsync(window, "OpenTabWindow", Tab(window), null);
                peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
                await CallAsync(peer, "OpenPathAsync", path, false, choice);
                Invoke(peer, "SetTabAutoRefresh", Tab(peer), false);
                Assert.Same(before, Read<TextEditor>(Tab(peer), "Editor").Document);
            }
            if (change is "current" or "unchanged" or "edited" or "timestamp")
            {
                before.Insert(0, "!");
                if (change != "edited") editor.Undo();
            }
            if (change == "timestamp") File.SetLastWriteTimeUtc(path, original.LastWriteUtc.AddMinutes(-1));
            else if (change == "append") await File.AppendAllTextAsync(path, "+");
            else if (change is not ("unchanged" or "current")) await ReplaceAsync();
            var disk = await FileStamp.CaptureAsync(path);
            Assert.Equal(change == "edited" ? "!old" : change == "current" ? "new" : "old", editor.Text);
            await CallAsync(window, "OpenPathAsync", path, true, TextEncodingKind.Windows1251);
            await Read<LogView>(Tab(window), "Log").InitialPageLoad;
            var entry = Assert.Single(await storage.GetRecentFilesAsync());
            Assert.NotNull(entry.Log?.Identity);
            Assert.NotNull(entry.Log?.Fingerprint);
            Assert.Equal(TextEncodingKind.Windows1251, entry.Encoding);
            await CallAsync(window, "RestoreLastClosedAsync");
            Assert.Same(owner, Tab(window));
            var reopened = Read<TextEditor>(owner, "Editor");
            var text = change switch
            {
                "unchanged" or "timestamp" => "old",
                "edited" => "!old",
                "append" => "old+",
                _ => "new"
            };
            Assert.Equal(text, reopened.Text);
            var expected = change is "unchanged" or "append" or "timestamp"
                ? TextEncodingKind.Utf8 : TextEncodingKind.Windows1251;
            Assert.Equal(expected, Read<TextEncodingKind>(owner, "Encoding"));
            Assert.Equal(change == "edited", Read<bool>(owner, "Dirty"));
            if (change != "edited")
            {
                Assert.Equal(disk, Read<FileStamp>(owner, "Stamp"));
                Assert.Equal(text.Substring(1, 1), reopened.SelectedText);
            }
            if (peer is not null)
            {
                var other = Read<TextEditor>(Tab(peer), "Editor");
                if (legacy || change == "timestamp")
                {
                    Assert.Same(reopened.Document, other.Document);
                    Assert.Equal(disk, Read<FileStamp>(Tab(peer), "Stamp"));
                }
                else Assert.Equal("old", other.Text);
            }
            if (change is "current" or "unchanged" or "timestamp")
            {
                Assert.Same(before, reopened.Document);
                reopened.Redo();
                Assert.Equal("!" + text, reopened.Text);
                reopened.Undo();
            }
            Assert.Equal(disk, await FileStamp.CaptureAsync(path));
        }
        finally
        {
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            await CloseAsync(window);
        }

        async Task ReplaceAsync()
        {
            await File.WriteAllTextAsync(path, "new");
            File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
            var current = await FileStamp.CaptureAsync(path);
            Assert.Equal(original.Length, current.Length);
            Assert.Equal(original.LastWriteUtc, current.LastWriteUtc);
            Assert.NotEqual(original.Sha256, current.Sha256);
        }
    });

    [Theory]
    [InlineData("before", false, false)]
    [InlineData("during", false, false)]
    [InlineData("after", false, false)]
    [InlineData("roundtrip", true, false)]
    [InlineData("during", true, false)]
    [InlineData("after", true, false)]
    [InlineData("before", false, true)]
    [InlineData("during", false, true)]
    [InlineData("after", false, true)]
    [InlineData("during", true, true)]
    [InlineData("after", true, true)]
    public Task ReusingAnEditorKeepsNewerNavigation(string when, bool caretOnly, bool replaceShared) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "navigation.txt");
        const string initial = "old abc";
        await File.WriteAllTextAsync(path, initial);
        var original = await FileStamp.CaptureAsync(path);
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: original,
            SelectionStart: 1, SelectionLength: caretOnly ? 0 : 1) { AutoDetectEncoding = false };
        await StorageService.OpenDefault().SaveSessionAsync(new SessionState([], [closed]));
        var window = await StartAsync();
        MainWindow? peer = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            var owner = Tab(window);
            Invoke(window, "SetTabAutoRefresh", owner, false);
            var editor = Read<TextEditor>(owner, "Editor");
            var disk = replaceShared ? "new xyz" : initial;
            if (replaceShared)
            {
                Invoke(window, "NewTab", "other");
                await CallAsync(window, "OpenTabWindow", Tab(window), null);
                peer = Assert.IsType<MainWindow>(window.FindOtherWindow());
                await HeadlessTests.WaitForAsync(() => (bool)Field(peer, "_restoreFinished")!);
                await CallAsync(peer, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
                Invoke(peer, "SetTabAutoRefresh", Tab(peer), false);
                var other = Read<TextEditor>(Tab(peer), "Editor");
                Assert.Same(editor.Document, other.Document);
                other.Select(0, 3);
                other.CaretOffset = 3;
                await File.WriteAllTextAsync(path, disk);
                File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
                window.Activate();
            }
            Assert.True(editor.TextArea.Focus());
            editor.CaretOffset = 0;
            if (when == "before") Navigate(editor);
            var ui = SynchronizationContext.Current!;
            var held = new HeldRead(ui, release.Task);
            held.Install();
            Task reopen;
            try { reopen = CallAsync(window, "RestoreLastClosedAsync"); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => held.Queued || reopen.IsCompleted);
            Assert.True(held.Queued);
            Assert.False(reopen.IsCompleted);
            Assert.Same(owner, Tab(window));
            Assert.Equal(initial, editor.Text);
            if (when is "during" or "roundtrip") Navigate(editor);
            if (when == "roundtrip") editor.CaretOffset = 0;
            release.TrySetResult();
            await reopen;
            Assert.Same(owner, Tab(window));
            var current = Read<TextEditor>(owner, "Editor");
            Assert.Equal(disk, current.Text);
            if (peer is not null)
            {
                var other = Read<TextEditor>(Tab(peer), "Editor");
                Assert.Same(current.Document, other.Document);
                Assert.Equal("new", other.SelectedText);
            }
            else Assert.Same(editor, current);
            if (when == "after") Navigate(current);
            var start = when switch { "before" => 1, "roundtrip" => 0, _ => 4 };
            var length = when == "before" ? 1 : caretOnly ? 0 : 2;
            Assert.Equal(disk.Substring(start, length), current.SelectedText);
            Assert.Equal(start + length, current.CaretOffset);
            window.KeyTextInput("Ж");
            Assert.Equal(disk.Remove(start, length).Insert(start, "Ж"), current.Text);
            current.Undo();
            Assert.Equal(disk, current.Text);
            Assert.False(Read<bool>(owner, "Dirty"));
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(disk), await File.ReadAllBytesAsync(path));

            void Navigate(TextEditor target)
            {
                if (!caretOnly) target.Select(4, 2);
                target.CaretOffset = caretOnly ? 4 : 6;
                Assert.Equal(caretOnly ? "" : target.Text.Substring(4, 2), target.SelectedText);
                Assert.Equal(caretOnly ? 4 : 6, target.CaretOffset);
            }
        }
        finally
        {
            release.TrySetResult();
            if (peer is { IsVisible: true }) await CloseAsync(peer);
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("read")]
    [InlineData("edit")]
    [InlineData("another")]
    [InlineData("renamed")]
    [InlineData("changed")]
    public Task ReusingAnEditorRespectsChangesDuringTheRead(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "handoff.txt");
        await File.WriteAllTextAsync(path, "old");
        var original = await FileStamp.CaptureAsync(path);
        var closed = new SessionTab(117, path, TextEncodingKind.Utf8, Stamp: original, SelectionStart: 1,
            SelectionLength: 1) { AutoDetectEncoding = false, CustomTitle = "saved title" };
        await StorageService.OpenDefault().SaveSessionAsync(new SessionState([], [closed]));
        var window = await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, TextEncodingKind.Utf8);
            var owner = Tab(window);
            Invoke(window, "SetTabAutoRefresh", owner, false);
            var editor = Read<TextEditor>(owner, "Editor");
            Assert.True(editor.TextArea.Focus());
            editor.CaretOffset = 0;
            await File.WriteAllTextAsync(path, "new");
            File.SetLastWriteTimeUtc(path, original.LastWriteUtc);
            var ui = SynchronizationContext.Current!;
            var held = new HeldRead(ui, release.Task);
            held.Install();
            Task reopen;
            try { reopen = CallAsync(window, "RestoreLastClosedAsync"); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => held.Queued || reopen.IsCompleted);
            Assert.True(held.Queued);
            Assert.False(reopen.IsCompleted);
            Assert.Equal("old", editor.Text);
            if (action == "edit") window.KeyTextInput("Z");
            if (action == "another") Invoke(window, "NewTab", "other");
            if (action == "renamed")
            {
                owner.GetType().GetProperty("CustomTitle")!.SetValue(owner, "live title");
                Invoke(window, "UpdateTab", owner);
            }
            if (action == "changed") await File.WriteAllTextAsync(path, "two");
            var selected = Tab(window);
            release.TrySetResult();
            if (action == "changed") await Assert.ThrowsAsync<IOException>(() => reopen);
            else await reopen;
            Assert.Same(selected, Tab(window));
            var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
            var after = Read<TextEditor>(owner, "Editor");
            if (action is "edit" or "changed")
            {
                Assert.Equal(closed.Id, Assert.Single(history).Id);
                Assert.Same(editor, after);
                Assert.Equal(action == "edit" ? "Zold" : "old", after.Text);
                Assert.Equal(action == "edit", Read<bool>(owner, "Dirty"));
                Assert.NotEqual(closed.CustomTitle, Read<string?>(owner, "CustomTitle"));
                if (action == "edit") after.Undo();
                Assert.Equal("old", after.Text);
            }
            else
            {
                Assert.Empty(history);
                Assert.Equal("new", after.Text);
                Assert.Equal("e", after.SelectedText);
                var title = action == "renamed" ? "live title" : closed.CustomTitle;
                Assert.Equal(title, Read<string?>(owner, "CustomTitle"));
                Assert.Equal(title, Read<TextBlock>(owner, "Label").Text);
            }
            Assert.Equal(action == "changed" ? "two" : "new", await File.ReadAllTextAsync(path));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });
}

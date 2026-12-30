using System.Collections;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task PendingHistoryDoesNotRestoreClearedIntent(bool clearQuery, bool forgetPath)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "query.log");
        await File.WriteAllTextAsync(path, "one\r\ntwo");
        var window = await StartAsync();
        LogView? log = null;
        try
        {
            Invoke(window, "NewTab", "stay");
            await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            log = Read<LogView>(Tab(window), "Log");
            await log.InitialPageLoad;
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
            var editor = log.VisiblePageEditor!;
            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            var gate = (SemaphoreSlim)Field(Field(window, "_storage")!, "_recentGate")!;
            var pending = Read<IDictionary>(Field(window, "_workspace")!, "PendingSaves");
            var recent = Path.Combine(StorageService.OpenDefault().RootDirectory, "recent-files.json");
            var before = await File.ReadAllBytesAsync(recent);
            var timer = (DispatcherTimer)Field(log, "_searchDebounce")!;
            var results = (StackPanel)Field(log, "_searchResultButtons")!;
            var saved = "Жone\r\ntwo"u8.ToArray();
            // FileShare.ReadWrite permits fresh readers but prevents atomic replacement of Recent.
            using (File.Open(recent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await gate.WaitAsync();
                try
                {
                    Press(window, Key.S, PhysicalKey.S);
                    await HeadlessTests.WaitForAsync(() => pending.Contains(path));
                    Assert.Equal(saved, await File.ReadAllBytesAsync(path));
                    Assert.True(query.Focus());
                    window.KeyTextInput("Жone");
                    Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.None);
                    Assert.True((bool)Field(log, "_submitOnTick")!);
                    if (clearQuery)
                    {
                        Press(window, Key.A, PhysicalKey.A);
                        Press(window, Key.Back, PhysicalKey.Backspace, RawInputModifiers.None);
                        Assert.True(string.IsNullOrEmpty(query.Text));
                        Assert.False((bool)Field(log, "_submitOnTick")!);
                    }
                    Assert.True(log.IsWritingPage);
                    Assert.Empty(results.Children);
                }
                finally { gate.Release(); }

                await HeadlessTests.WaitForAsync(() => !log.HasPendingEdit && editor.IsEffectivelyVisible && !timer.IsEnabled
                    && Field(log, "_searchCancellation") is null && !(bool)Field(log, "_reloadingSavedPage")!);
                Assert.True(query.IsFocused);
                Assert.Equal(clearQuery ? "" : "Жone", query.Text);
                Assert.Equal(clearQuery ? "" : "Жone", editor.SelectedText);
                if (clearQuery) Assert.Empty(results.Children);
                else Assert.True(Assert.Single(results.Children).IsEffectivelyVisible);
                await CallAsync(window, "CloseTabAsync", Tab(window));
                Assert.True(pending.Contains(path));
                Assert.Equal(before, await File.ReadAllBytesAsync(recent));
            }

            // Queue the retry before removal, but deliver its UI response last. Otherwise the
            // retry's read can hold recent-files.json open during removal on Windows.
            var write = pending[path]!;
            var ui = SynchronizationContext.Current!;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refresh = new HeldRead(ui, release.Task);
            Task retry, forget;
            try
            {
                await gate.WaitAsync();
                try
                {
                    SynchronizationContext.SetSynchronizationContext(refresh);
                    try { retry = CallAsync(window, "ShowHomeAsync"); }
                    finally { SynchronizationContext.SetSynchronizationContext(ui); }
                    Assert.False(retry.IsCompleted);
                    Assert.NotNull(Read<Task?>(write, "InFlight"));
                    forget = forgetPath ? CallAsync(window, "ForgetRecentFileAsync", path) : Task.CompletedTask;
                    Assert.Equal(!forgetPath, pending.Contains(path));
                    Assert.Equal(!forgetPath, forget.IsCompleted);
                }
                finally { gate.Release(); }
                await forget;
                await HeadlessTests.WaitForAsync(() => refresh.Queued);
                Assert.False(retry.IsCompleted);
                Assert.False(Read<bool>(write, "Committed"));
                CheckRecent(await StorageService.OpenDefault().GetRecentFilesAsync());
            }
            finally { release.TrySetResult(); }
            await retry;
            Assert.True(Read<bool>(write, "Committed"));
            Assert.False(pending.Contains(path));
            CheckRecent((IReadOnlyList<RecentFileEntry>)Field(window, "_recent")!);
            window.UpdateLayout();
            var rows = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)
                .Select(AutomationProperties.GetName).ToArray();
            Assert.Single(rows, name => name == "Удалить из истории: query.log");
            Assert.Equal(forgetPath ? 0 : 1, rows.Count(name => name == "Удалить из недавних: query.log"));
            await CallAsync(window, "ShowHomeAsync");
            await CallAsync(window, "SaveSessionAsync");
            await CallAsync(window, "SaveSessionAsync");
            var store = StorageService.OpenDefault();
            CheckRecent(await store.GetRecentFilesAsync());
            Assert.Single((await store.LoadSessionAsync())!.ClosedTabs!, tab => tab.Path == path);
            Assert.Equal(saved, await File.ReadAllBytesAsync(path));

            void CheckRecent(IReadOnlyList<RecentFileEntry> entries)
            {
                if (forgetPath) Assert.Empty(entries);
                else Assert.Equal(path, Assert.Single(entries).Path);
            }
        }
        finally
        {
            if (log?.HasPendingEdit == true) log.DiscardPageEdits();
            await CloseAsync(window);
        }
    });
}

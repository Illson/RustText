using System.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("OpenTabLevelFilterAsync", "before")]
    [InlineData("OpenTabLevelFilterAsync", "after")]
    [InlineData("OpenTabLevelFilterAsync", "search")]
    [InlineData("OpenTabLevelFilterAsync", "last")]
    [InlineData("OpenTabLevelFilterAsync", "alone")]
    [InlineData("ToggleMarkdownAsync", "before")]
    [InlineData("ToggleMarkdownAsync", "after")]
    [InlineData("ToggleMarkdownAsync", "search")]
    [InlineData("ToggleMarkdownAsync", "last")]
    [InlineData("ToggleMarkdownAsync", "alone")]
    public Task DeferredCommandDuringOpen(string command, string order) => HeadlessTests.RunAsync(async profile =>
    {
        var left = Path.Combine(profile, "left.xml");
        var background = Path.Combine(profile, "help.md");
        var second = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(left, "left");
        await File.WriteAllTextAsync(background, "# Help");
        await File.WriteAllTextAsync(second, "second");
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, left, TextEncodingKind.Utf8), new(2, background, TextEncodingKind.Utf8)]));
        var window = await StartAsync();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var original = Tab(window);
            var deferred = tabs.Values.Cast<object>().Single(t => Read<string>(t, "Path") == background);
            Assert.NotNull(Read<object?>(deferred, "Deferred"));
            Assert.True(Read<TextEditor>(original, "Editor").TextArea.Focus());
            var ui = SynchronizationContext.Current!;
            var read = new HeldRead(ui, first.Task);
            var probe = new HeldRead(ui, mode.Task);
            Task Open() => HoldCompletion(probe, () => window.ReceivePathsAsync([second], activate: true));
            var opening = Task.CompletedTask;
            if (order == "last")
            {
                opening = Open();
                await HeadlessTests.WaitForAsync(() => probe.Queued);
            }
            var activating = HoldCompletion(read, () => CallAsync(window, command, deferred));
            await HeadlessTests.WaitForAsync(() => read.Queued);
            Assert.True(Read<bool>(deferred, "Loading"));
            Assert.Same(original, Tab(window));
            if (order is not ("alone" or "last"))
            {
                opening = Open();
                await HeadlessTests.WaitForAsync(() => probe.Queued);
            }
            Assert.Equal(order == "alone", opening.IsCompleted);
            Assert.DoesNotContain(tabs.Values.Cast<object>(), t => Read<string>(t, "Path") == second);
            var query = (TextBox)Field(window, "_searchInput")!;
            if (order == "search")
            {
                Press(window, Key.H, PhysicalKey.H);
                window.KeyTextInput("P");
                Assert.Equal("P", query.Text);
            }
            if (order is "after" or "last")
            {
                mode.SetResult();
                await opening;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
            first.SetResult();
            await activating;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Null(Read<object?>(deferred, "Deferred"));
            if (order is "alone" or "last")
            {
                Assert.Same(deferred, Tab(window));
                Assert.NotNull(Read<object?>(deferred, command == "ToggleMarkdownAsync" ? "MarkdownPreview" : "EditorLogFilter"));
                return;
            }
            mode.TrySetResult();
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var current = Tab(window);
            var focus = window.FocusManager!.GetFocusedElement();
            var added = tabs.Values.Cast<object>().Single(t => Read<string>(t, "Path") == second);
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(current, "Saving"));
            Assert.Equal("left"u8.ToArray(), await File.ReadAllBytesAsync(left));
            Assert.Equal("# Help"u8.ToArray(), await File.ReadAllBytesAsync(background));
            Assert.Equal(order == "search" ? "second"u8.ToArray() : "Zsecond"u8.ToArray(), await File.ReadAllBytesAsync(second));
            Assert.Equal(order == "search" ? "PZ" : "", query.Text ?? "");
            Assert.Same(order == "search" ? original : added, current);
            Assert.Same(order == "search" ? query : Read<TextEditor>(added, "Editor").TextArea, focus);
        }
        finally
        {
            first.TrySetResult();
            mode.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("json", true)]
    [InlineData("json", false)]
    [InlineData("lines", true)]
    [InlineData("lines", false)]
    [InlineData("search", true)]
    [InlineData("search", false)]
    [InlineData("replace", true)]
    [InlineData("replace", false)]
    public Task EditorCommandDuringOpen(string command, bool overlap) => HeadlessTests.RunAsync(async profile =>
    {
        var left = Path.Combine(profile, "left.json");
        var second = Path.Combine(profile, "second.txt");
        var text = command switch
        {
            "lines" => "line\nline\nend",
            "replace" => "{\"a\":\"a\"}",
            _ => "{\"a\":1}"
        };
        await File.WriteAllTextAsync(left, text);
        await File.WriteAllTextAsync(second, "second");
        var window = await StartAsync(left);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var original = Tab(window);
            var editor = Read<TextEditor>(original, "Editor");
            if (command == "search") ((TextBox)Field(window, "_searchInput")!).Text = "a";
            if (command == "replace")
            {
                Invoke(window, "OpenSearchPanel", true);
                ((ToggleButton)Field(window, "_regexOption")!).IsChecked = true;
                ((TextBox)Field(window, "_searchInput")!).Text = "a";
                ((TextBox)Field(window, "_replacement")!).Text = "b";
            }
            Assert.True(editor.TextArea.Focus());
            if (command == "replace") editor.Select(2, 1);
            else editor.Select(0, 0);
            var ui = SynchronizationContext.Current!;
            var operation = new HeldRead(ui, first.Task);
            var commandTask = HoldCompletion(operation, () => command switch
            {
                "json" => CallAsync(window, "FormatJsonAsync"),
                "replace" => CallAsync(window, "ReplaceAsync", false),
                "lines" => CallAsync(window, "FormatLinesAsync", true),
                _ => CallAsync(window, "NavigateSearchAsync", false)
            });
            await HeadlessTests.WaitForAsync(() => operation.Queued);
            Assert.False(commandTask.IsCompleted);
            if (!overlap)
            {
                first.SetResult();
                await commandTask;
            }
            var probe = new HeldRead(ui, mode.Task);
            var opening = HoldCompletion(probe, () => window.ReceivePathsAsync([second], activate: true));
            await HeadlessTests.WaitForAsync(() => probe.Queued);
            Assert.False(opening.IsCompleted);
            first.TrySetResult();
            await commandTask;
            if (command == "search") Assert.Equal("a", editor.SelectedText);
            else Assert.NotEqual(text, editor.Text);
            mode.SetResult();
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var current = Tab(window);
            var focus = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(current, "Saving"));
            Assert.Equal(text, await File.ReadAllTextAsync(left));
            Assert.Equal("Zsecond"u8.ToArray(), await File.ReadAllBytesAsync(second));
            Assert.Equal(second, Read<string>(current, "Path"));
            Assert.Same(Read<TextEditor>(current, "Editor").TextArea, focus);
        }
        finally
        {
            first.TrySetResult();
            mode.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("OpenTabLevelFilterAsync", false)]
    [InlineData("OpenTabLevelFilterAsync", true)]
    [InlineData("ToggleMarkdownAsync", false)]
    [InlineData("ToggleMarkdownAsync", true)]
    public Task DeferredCommandLifetime(string command, bool deactivate) => HeadlessTests.RunAsync(async profile =>
    {
        var left = Path.Combine(profile, "left.xml");
        var help = Path.Combine(profile, "help.md");
        var transient = Path.Combine(profile, "temporary.xml");
        await File.WriteAllTextAsync(left, "left");
        await File.WriteAllTextAsync(help, "# Help");
        await File.WriteAllTextAsync(transient, "temporary");
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, left, TextEncodingKind.Utf8), new(2, help, TextEncodingKind.Utf8)]));
        var window = await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var tabs = (IDictionary)Field(window, "_tabs")!;
            var original = Tab(window);
            var deferred = tabs.Values.Cast<object>().Single(t => Read<string>(t, "Path") == help);
            Assert.NotNull(Read<object?>(deferred, "Deferred"));
            var editor = Read<TextEditor>(original, "Editor");
            Assert.True(editor.TextArea.Focus());
            var read = new HeldRead(SynchronizationContext.Current!, release.Task);
            var opening = deactivate ? Task.CompletedTask : window.ReceivePathsAsync([transient], activate: true);
            using (var block = deactivate ? null : File.Open(transient, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(deactivate, opening.IsCompleted);
                var activating = HoldCompletion(read, () => CallAsync(window, command, deferred));
                await opening;
                await HeadlessTests.WaitForAsync(() => read.Queued);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.Equal(2, tabs.Count);
                Assert.False(activating.IsCompleted);
                if (deactivate)
                {
                    Read<Action>(window.PlatformImpl!, "Deactivated")();
                    Assert.False(window.IsActive);
                    Read<Action>(window.PlatformImpl!, "Activated")();
                    Assert.True(window.IsActive);
                }
                release.SetResult();
                await activating;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
            Assert.Null(Read<object?>(deferred, "Deferred"));
            Assert.Same(deactivate ? original : deferred, Tab(window));
            var view = Read<object?>(deferred, command == "ToggleMarkdownAsync" ? "MarkdownPreview" : "EditorLogFilter");
            Assert.Equal(!deactivate, view is not null);
            if (deactivate)
            {
                Assert.Same(editor.TextArea, window.FocusManager!.GetFocusedElement());
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(original, "Saving"));
                Assert.Equal("Zleft"u8.ToArray(), await File.ReadAllBytesAsync(left));
            }
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });

    private static Task HoldCompletion(HeldRead hold, Func<Task> start)
    {
        var ui = SynchronizationContext.Current!;
        hold.Install();
        try { return start(); }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
    }
}

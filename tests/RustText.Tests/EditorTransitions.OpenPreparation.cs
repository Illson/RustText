using System.Collections;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("idle")]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("after")]
    [InlineData("search")]
    [InlineData("deactivate")]
    [InlineData("editor")]
    [InlineData("open")]
    [InlineData("idle", false)]
    [InlineData("during", false)]
    [InlineData("editor", false)]
    public Task OpenModeDetectionRespectsLaterInput(string order, bool batch = true) => HeadlessTests.RunAsync(async profile =>
    {
        var xml = Path.Combine(profile, "left.xml");
        var path = Path.Combine(profile, "new.txt");
        var logPath = Path.Combine(profile, "last.log");
        await File.WriteAllTextAsync(xml, "left");
        await File.WriteAllTextAsync(path, "new");
        await File.WriteAllTextAsync(logPath, "last");
        var window = await StartAsync(logPath, xml);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            object Find(string file) => ((IDictionary)Field(window, "_tabs")!).Values.Cast<object>()
                .Single(tab => Read<string>(tab, "Path") == file);
            var left = Find(xml);
            var editor = Read<TextEditor>(left, "Editor");
            var last = Find(logPath);
            var log = Read<LogView>(last, "Log");
            await log.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(left, Tab(window));
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            var query = (TextBox)Field(window, "_searchInput")!;
            if (order is "before" or "after" or "deactivate") Press(window, Key.H, PhysicalKey.H);
            if (order == "before") window.KeyTextInput("P");
            var ui = SynchronizationContext.Current!;
            var hold = new HeldRead(ui, release.Task);
            Task opening;
            hold.Install();
            try { opening = window.ReceivePathsAsync(batch ? [path, logPath] : [path], activate: true); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.Same(left, Tab(window));
            Assert.False(opening.IsCompleted);
            Assert.Equal(2, ((IDictionary)Field(window, "_tabs")!).Count);
            if (order is "during" or "search") Press(window, Key.H, PhysicalKey.H);
            if (order is "during" or "editor") window.KeyTextInput("P");
            if (order == "deactivate")
            {
                Read<Action>(window.PlatformImpl!, "Deactivated")();
                Assert.False(window.IsActive);
                Read<Action>(window.PlatformImpl!, "Activated")();
                Assert.True(window.IsActive);
                Assert.True(query.IsFocused);
            }
            if (order == "open") await window.ReceivePathsAsync([xml], activate: true);
            if (order == "after")
            {
                // The selected item changes synchronously. Deliver the key after selection but before Loaded.
                var item = Read<TabItem>(last, "Item");
                item.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TabItem.IsSelectedProperty && item.IsSelected)
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (query.IsFocused) query.RaiseEvent(new TextInputEventArgs
                                { RoutedEvent = InputElement.TextInputEvent, Text = "P" });
                        }, DispatcherPriority.Normal);
                };
            }
            if (order is "before" or "during") Assert.Equal("P", query.Text);
            if (order == "editor") Assert.Equal("Pleft", editor.Text);
            release.SetResult();
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (order == "after") Assert.Equal("P", query.Text);
            var added = Find(path);
            var text = Read<TextEditor>(added, "Editor");
            Assert.Equal("new", text.Text);
            var selected = Tab(window);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !Read<bool>(added, "Saving"));
            var expected = order switch { "editor" => "PZleft", "open" => "Zleft", _ => "left" };
            var input = order is "during" or "after" or "search" or "deactivate";
            var expectedQuery = order switch
            {
                "during" or "after" => "PZ",
                "before" => "P",
                "search" or "deactivate" => "Z",
                _ => ""
            };
            Assert.Equal(expectedQuery, query.Text ?? "");
            Assert.Equal(expected, editor.Text);
            Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(xml));
            Assert.Equal("last"u8.ToArray(), await File.ReadAllBytesAsync(logPath));
            Assert.Equal(!batch && order == "idle" ? "Znew"u8.ToArray() : "new"u8.ToArray(), await File.ReadAllBytesAsync(path));
            var keep = order is "editor" or "open" or "during" or "search" or "deactivate";
            Assert.Same(keep ? left : batch ? last : added, selected);
            Assert.Same(input ? query : keep ? editor.TextArea : batch ? log.VisibleLogText : text.TextArea, focused);
            Assert.Same(selected, Tab(window));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("empty-first")]
    [InlineData("empty-second")]
    [InlineData("pending")]
    [InlineData("failure")]
    [InlineData("missing")]
    public Task LastOpenDuringDetectionChoosesDocument(string order) => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first.txt");
        var second = Path.Combine(profile, "second.txt");
        var xml = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        await File.WriteAllTextAsync(xml, "left");
        var empty = order is "empty-first" or "empty-second";
        var window = empty ? await StartAsync() : await StartAsync(xml);
        var a = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var b = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (!empty) Press(window, Key.H, PhysicalKey.H);
            var query = (TextBox)Field(window, "_searchInput")!;
            if (!empty) Assert.True(query.IsFocused);
            var ui = SynchronizationContext.Current!;
            Task Start(string path, HeldRead hold)
            {
                hold.Install();
                try { return window.ReceivePathsAsync([path], activate: true); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
            }
            var prior = order is "pending" or "failure" or "missing";
            var holdA = new HeldRead(ui, a.Task);
            var holdB = new HeldRead(ui, b.Task);
            var one = prior ? window.ReceivePathsAsync([xml], activate: true) : Start(first, holdA);
            if (!prior) await HeadlessTests.WaitForAsync(() => holdA.Queued);
            if (order == "missing") File.Delete(second);
            using var block = order == "failure" ? File.Open(second, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            if (!empty) Assert.True(query.IsFocused);
            var two = Start(second, holdB);
            if (order != "missing") await HeadlessTests.WaitForAsync(() => holdB.Queued);
            if (order is "second" or "empty-second")
            {
                b.SetResult();
                await two;
                a.SetResult();
                await one;
            }
            else
            {
                a.SetResult();
                await one;
                b.SetResult();
                await two;
            }
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var selected = Tab(window);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(selected, "Saving"));
            var failed = order is "failure" or "missing";
            Assert.Equal(failed ? xml : second, Read<string>(selected, "Path"));
            Assert.Same(Read<TextEditor>(selected, "Editor").TextArea, focused);
            Assert.Equal("", query.Text ?? "");
            Assert.Equal("first"u8.ToArray(), await File.ReadAllBytesAsync(first));
            Assert.Equal(failed ? "Zleft"u8.ToArray() : "left"u8.ToArray(), await File.ReadAllBytesAsync(xml));
            if (!failed) Assert.Equal("Zsecond"u8.ToArray(), await File.ReadAllBytesAsync(second));
        }
        finally
        {
            a.TrySetResult();
            b.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public Task RememberingOpenModeRespectsLaterInput(bool batch, bool type) => HeadlessTests.RunAsync(async profile =>
    {
        var xml = Path.Combine(profile, "left.xml");
        var path = Path.Combine(profile, "large.txt");
        await File.WriteAllTextAsync(xml, "left");
        using (var file = File.Create(path)) file.SetLength(100L * 1024 * 1024 + 1);
        var window = await StartAsync(xml);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var left = Tab(window);
            var editor = Read<TextEditor>(left, "Editor");
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("L");
            Assert.Equal("Lleft", editor.Text);
            var opening = batch ? window.ReceivePathsAsync([path], activate: true) : CallAsync(window, "OpenPathAsync", path, false, null);
            var dialog = Assert.Single(window.OwnedWindows);
            await File.WriteAllTextAsync(path, "large"); // Only the prompt needs a large file.
            dialog.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
            var query = (TextBox)Field(window, "_searchInput")!;
            var gate = Read<SemaphoreSlim>(Field(window, "_workspace")!, "SettingsGate");
            await gate.WaitAsync();
            try
            {
                dialog.Close(true);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(window.IsActive);
                Assert.False(opening.IsCompleted);
                Assert.Same(left, Tab(window));
                if (type)
                {
                    Press(window, Key.H, PhysicalKey.H);
                    Assert.True(query.IsFocused);
                    window.KeyTextInput("P");
                    Assert.Equal("P", query.Text);
                }
            }
            finally { gate.Release(); }
            await opening;
            var added = ((IDictionary)Field(window, "_tabs")!).Values.Cast<object>().Single(tab => Read<string>(tab, "Path") == path);
            var log = Read<LogView>(added, "Log");
            await log.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving"));
            Assert.Equal(type ? "PZ" : "", query.Text ?? "");
            Assert.Same(type ? query : log.VisibleLogText, focused);
            Assert.Same(type ? left : added, Tab(window));
            Assert.True((await StorageService.OpenForTesting(profile).LoadSettingsAsync()).OpenLargeFilesAsLog);
            Assert.Equal(type ? "Lleft"u8.ToArray() : "left"u8.ToArray(), await File.ReadAllBytesAsync(xml));
            Assert.Equal("large"u8.ToArray(), await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });
}

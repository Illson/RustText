using System.Collections;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("once")]
    [InlineData("during")]
    [InlineData("after")]
    [InlineData("during-input")]
    public Task ReopenXmlFromSearch(string order) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "target.xml");
        var peer = Path.Combine(profile, "peer.xml");
        await File.WriteAllTextAsync(path, "target");
        await File.WriteAllTextAsync(peer, "peer");
        var window = await StartAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.True(query.IsFocused);
            var opening = window.ReceivePathsAsync([path], activate: true);
            var tab = Tab(window);
            var item = Read<TabItem>(tab, "Item");
            var hold = new HeldRead(SynchronizationContext.Current!, release.Task);
            // OpenPaths yields before replacing the waiting placeholder with the reading surface.
            item.PropertyChanged += HoldLoad;
            void HoldLoad(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != ContentControl.ContentProperty) return;
                item.PropertyChanged -= HoldLoad;
                hold.Install();
            }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            if (order is "during" or "during-input") await window.ReceivePathsAsync([path], activate: true);
            Assert.Same(tab, Tab(window));
            Assert.True(Read<bool>(tab, "Loading"));
            Assert.False(opening.IsCompleted);
            Assert.True(query.IsFocused);
            if (order == "during-input") window.KeyTextInput("a");
            release.SetResult();
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (order == "after")
            {
                Assert.True(query.Focus());
                await window.ReceivePathsAsync([path], activate: true);
            }
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Select(0, 0);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Saving"));
            var interrupted = order == "during-input";
            Assert.Equal(interrupted ? "aZ" : "", query.Text ?? "");
            Assert.Same(interrupted ? query : editor.TextArea, focused);
            Assert.Equal(interrupted ? "target"u8.ToArray() : "Ztarget"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Equal("peer"u8.ToArray(), await File.ReadAllBytesAsync(peer));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public Task BusyCloseSelectionKeepsSaveAndTypingTogether(bool beforeLoaded, bool editPeer = false) => HeadlessTests.RunAsync(async profile =>
    {
        var x = Path.Combine(profile, "x.xml");
        var y = Path.Combine(profile, "y.xml");
        await File.WriteAllTextAsync(x, "x");
        await File.WriteAllTextAsync(y, "y");
        var window = await StartAsync(x);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var busy = Tab(window);
            var target = Read<TextEditor>(busy, "Editor");
            await window.ReceivePathsAsync([y], activate: true);
            var peer = Tab(window);
            var other = Read<TextEditor>(peer, "Editor");
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(target.TextArea.Focus());
            target.Select(0, 0);
            window.KeyTextInput("X");
            var ui = SynchronizationContext.Current!;
            var hold = new HeldRead(ui, release.Task);
            hold.Install();
            Task saving;
            try { saving = CallAsync(window, "SaveAsync", false); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("Y");
            Assert.Same(peer, Tab(window));
            window.Close();
            Assert.Same(busy, Tab(window));
            Assert.True(other.TextArea.IsFocused);
            if (!beforeLoaded) await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(beforeLoaded, other.TextArea.IsFocused);
            // Headless KeyPress drains Loaded first. Route the key directly from the actual focus.
            var save = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, PhysicalKey = PhysicalKey.S, KeyModifiers = KeyModifiers.Control
            };
            Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement()).RaiseEvent(save);
            Assert.True(save.Handled);
            Assert.True(Read<bool>(busy, "Saving"));
            Assert.False(Read<bool>(peer, "Saving"));
            if (editPeer)
            {
                Assert.True(other.TextArea.IsFocused);
                other.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "P" });
                Assert.Equal("YPy", other.Text);
            }
            release.SetResult();
            await saving;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal("Xx"u8.ToArray(), await File.ReadAllBytesAsync(x));
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(busy, "Saving") && !Read<bool>(peer, "Saving"));
            var savedX = await File.ReadAllBytesAsync(x);
            var savedY = await File.ReadAllBytesAsync(y);
            Assert.Equal(editPeer ? "YPZy" : "Yy", other.Text);
            Assert.Equal(editPeer ? "Xx" : "XZx", target.Text);
            Assert.Same(editPeer ? peer : busy, Tab(window));
            Assert.True((editPeer ? other : target).TextArea.IsFocused);
            Assert.Equal(!editPeer, Read<bool>(peer, "Dirty"));
            Assert.Equal(editPeer ? "Xx"u8.ToArray() : "XZx"u8.ToArray(), savedX);
            Assert.Equal(editPeer ? "YPZy"u8.ToArray() : "y"u8.ToArray(), savedY);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("idle")]
    [InlineData("cancel")]
    [InlineData("input")]
    [InlineData("selection")]
    [InlineData("deactivate")]
    [InlineData("idle", true)]
    [InlineData("input", true)]
    [InlineData("hidden", true)]
    [InlineData("disabled", true)]
    public Task OpenFocusRespectsLatestIntent(string interrupt, bool paged = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(path, "left");
        var peer = Path.Combine(profile, "peer.xml");
        await File.WriteAllTextAsync(peer, "peer");
        var window = await StartAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogView? log = null;
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var previous = Tab(window);
            var editor = Read<TextEditor>(previous, "Editor");
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);

            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.True(query.IsFocused);
            var ui = SynchronizationContext.Current!;
            var hold = new HeldRead(ui, release.Task);
            Task opening;
            hold.Install();
            try { opening = CallAsync(window, "OpenSinglePathAsync", path, false, null, paged); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            var tab = Tab(window);
            Assert.NotSame(previous, tab);
            if (paged)
            {
                log = Read<LogView>(tab, "Log");
                Assert.False(log.InitialPageLoad.IsCompleted);
            }
            else Assert.False(opening.IsCompleted);
            if (interrupt == "input")
            {
                window.KeyTextInput("a");
                Assert.Equal("a", query.Text);
            }
            else if (interrupt == "selection")
            {
                Invoke(window, "Select", previous);
                Assert.Same(previous, Tab(window));
                Invoke(window, "Select", tab);
            }
            else if (interrupt == "cancel") Read<CancellationTokenSource>(tab, "LoadCancellation").Cancel();
            else if (interrupt == "hidden") log!.IsVisible = false;
            else if (interrupt == "disabled") log!.IsEnabled = false;
            else if (interrupt == "deactivate")
            {
                // Headless does not deactivate the previous window when another is shown.
                Read<Action>(window.PlatformImpl!, "Deactivated")();
                Assert.False(window.IsActive);
                Read<Action>(window.PlatformImpl!, "Activated")();
                Assert.True(window.IsActive);
            }
            Assert.True(query.IsFocused);
            release.SetResult();
            if (interrupt == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
                Assert.Same(previous, Tab(window));
                tab = previous;
            }
            else await opening;
            if (log is not null) await log.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var focused = window.FocusManager!.GetFocusedElement();
            if (log is not null)
            {
                log.IsVisible = log.IsEnabled = true;
                window.UpdateLayout();
            }
            var target = log?.VisiblePageEditor ?? Read<TextEditor>(tab, "Editor");
            if (interrupt == "idle") target.Select(0, 0);
            else target.Document.Insert(0, "Z");
            window.KeyTextInput("b");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Dirty") && !Read<bool>(tab, "Saving")
                && (log is null || !log.HasPendingEdit && !log.IsWritingPage && log.VisiblePageEditor is not null));
            var expected = interrupt switch { "idle" => "bleft", "cancel" => "left", _ => "Zleft" };
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
            Assert.Equal(interrupt == "cancel" ? "Zpeer"u8.ToArray() : "peer"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            Assert.Same(interrupt == "idle" ? target.TextArea : query, focused);
            Assert.Equal(interrupt switch { "idle" => "", "input" => "ab", _ => "b" }, query.Text ?? "");
        }
        finally
        {
            release.TrySetResult();
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LocalQueryTraversalResolvesFirstInputBeforeSave(bool typeFirst) =>
        CheckLocalQueryAsync(typeFirst, useTab: false, deactivate: false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task LocalQueryTabAcrossActivation(bool typeFirst, bool deactivate) =>
        CheckLocalQueryAsync(typeFirst, useTab: true, deactivate);

    private static Task CheckLocalQueryAsync(bool typeFirst, bool useTab, bool deactivate) => HeadlessTests.RunAsync(async profile =>
    {
        var left = Path.Combine(profile, "left.xml");
        var right = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(left, "left");
        await File.WriteAllTextAsync(right, "right");
        var window = await StartAsync(left);
        LogView? log = null;
        try
        {
            var peer = Tab(window);
            await CallAsync(window, "OpenSinglePathAsync", right, false, null, true);
            var page = Tab(window);
            log = Read<LogView>(page, "Log");
            await log.InitialPageLoad;
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("P");
            Assert.True(log.HasPendingEdit);
            var other = Read<TextEditor>(peer, "Editor");
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("L");
            Assert.True(Read<bool>(peer, "Dirty"));
            if (useTab)
            {
                Press(window, Key.H, PhysicalKey.H);
                for (var i = 0; i < 50 && !query.IsFocused; i++)
                    Press(window, Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
                Assert.True(query.IsFocused);
            }
            else Assert.True(query.Focus(NavigationMethod.Tab));
            Assert.Same(peer, Tab(window));
            if (deactivate)
            {
                Read<Action>(window.PlatformImpl!, "Deactivated")();
                Assert.False(window.IsActive);
                Read<Action>(window.PlatformImpl!, "Activated")();
                Assert.True(window.IsActive);
                Assert.True(query.IsFocused);
                Assert.Same(peer, Tab(window));
            }
            if (typeFirst)
            {
                window.KeyTextInput("x");
                Assert.Equal("x", query.Text);
                Assert.Same(page, Tab(window));
            }
            Press(window, Key.S, PhysicalKey.S);
            Assert.Same(page, Tab(window));
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            Assert.True(editor.TextArea.IsFocused);
            window.KeyTextInput("Z");
            Assert.Equal("PZright", editor.Text);
            Assert.Equal("Lleft", other.Text);
            Assert.True(Read<bool>(peer, "Dirty"));
            Assert.Equal("left"u8.ToArray(), await File.ReadAllBytesAsync(left));
            Assert.Equal("Pright"u8.ToArray(), await File.ReadAllBytesAsync(right));
        }
        finally
        {
            log?.DiscardPageEdits();
            await HeadlessTests.WaitForAsync(() => !Read<bool>(Tab(window), "Saving"));
            await CloseAsync(window);
        }
    });
}

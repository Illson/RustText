using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("plain", false, "idle")]
    [InlineData("zoom", false, "idle")]
    [InlineData("wheel", false, "idle")]
    [InlineData("wheel-peer", false, "idle")]
    [InlineData("scroll", false, "idle")]
    [InlineData("wheel", false, "type")]
    [InlineData("wheel-peer", false, "select")]
    [InlineData("zoom", false, "select")]
    [InlineData("zoom", false, "type")]
    [InlineData("header", false, "idle")]
    [InlineData("loaded", false, "idle")]
    [InlineData("loaded", false, "select")]
    [InlineData("once", false, "idle")]
    [InlineData("once", true, "idle")]
    [InlineData("repeat", false, "idle")]
    [InlineData("repeat", true, "idle")]
    [InlineData("repeat", false, "select")]
    [InlineData("repeat", true, "select")]
    [InlineData("repeat", false, "type")]
    [InlineData("repeat", true, "type")]
    [InlineData("repeat-last", false, "select")]
    [InlineData("repeat-last", true, "type")]
    [InlineData("loading", false, "idle")]
    [InlineData("loading", false, "select")]
    [InlineData("loading", false, "type")]
    public Task RestoreShortcutDuringRead(string order, bool cancel, string later) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "x.xml");
            var y = Path.Combine(profile, "y.xml");
            await File.WriteAllTextAsync(x, "one");
            await File.WriteAllTextAsync(y, "other");
            var window = await StartAsync(y);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var peer = Tab(window);
                var neighbor = Read<TextEditor>(peer, "Editor");
                await window.ReceivePathsAsync([x], activate: true);
                await CallAsync(window, "CloseTabAsync", Tab(window));
                var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
                Assert.Equal(x, history.First().Path);
                Invoke(window, "SplitGroup", Read<object>(peer, "Group"), Orientation.Horizontal);
                await HeadlessTests.WaitForAsync(() => window.IsActive);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var ui = SynchronizationContext.Current!;
                var hold = new HeldRead(ui, release.Task);
                var loading = order == "loading";
                if (loading) hold.Install();
                Task opening;
                try { opening = CallAsync(window, "OpenPathAsync", x, false, null); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                var target = Tab(window);
                if (loading) await HeadlessTests.WaitForAsync(() => hold.Queued);
                else await opening;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(neighbor.TextArea.Focus());
                neighbor.Select(0, 0);
                window.KeyTextInput("Y");
                Assert.Same(peer, Tab(window));
                Assert.Equal("Yother", neighbor.Text);
                Assert.Equal(loading, Read<bool>(target, "Loading"));
                var wheel = order is "wheel" or "wheel-peer" or "scroll";
                var replace = wheel || order is "header" or "loaded" or "zoom" or "plain";
                if (replace)
                {
                    Invoke(window, "SetTabAutoRefresh", target, false);
                    await File.WriteAllTextAsync(x, "new");
                }
                // Route from the real focus without draining the Send callback that releases HeldRead.
                if (!loading) hold.Install();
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
                await HeadlessTests.WaitForAsync(() => hold.Queued);
                bool Restoring() => (int)Field(window, "_closedTabRestoreOperations")! != 0;
                Assert.True(loading ? !opening.IsCompleted : Restoring());
                Assert.Same(target, Tab(window));
                Assert.True(neighbor.TextArea.IsFocused);
                void ClickHeader(object tab)
                {
                    var item = Read<TabItem>(tab, "Item");
                    var point = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Assert.Same(tab, Tab(window));
                }
                var old = loading ? null : Read<TextEditor>(target, "Editor");
                if (wheel || order == "zoom")
                {
                    var size = old!.FontSize;
                    if (wheel)
                    {
                        var view = (order == "wheel-peer" ? neighbor : old).TextArea.TextView;
                        var point = view.TranslatePoint(new Point(12, 12), window)!.Value;
                        window.MouseWheel(point, new Vector(0, 1), order == "scroll"
                            ? RawInputModifiers.None : RawInputModifiers.Control);
                    }
                    else Press(window, Key.OemPlus, PhysicalKey.Equal);
                    Assert.Equal(order == "scroll" ? size : size + 1, old.FontSize);
                    Assert.Same(target, Tab(window));
                    Assert.True(neighbor.TextArea.IsFocused);
                }
                bool? headerFocusedAtDetach = null;
                if (order is "header" or "loaded")
                {
                    ClickHeader(peer);
                    var header = Read<TabItem>(target, "Item");
                    old!.DetachedFromVisualTree += (_, _) => headerFocusedAtDetach = header.IsFocused;
                    // MouseUp itself pumps Loaded. Resume after the release route but before delivery.
                    if (order == "header")
                        header.PointerReleased += (_, _) => Dispatcher.UIThread.Post(release.SetResult, DispatcherPriority.Send);
                    ClickHeader(target);
                    if (order == "loaded")
                    {
                        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                        Assert.True(old!.TextArea.IsFocused);
                    }
                }
                if (order == "repeat")
                    Press(window, Key.T, PhysicalKey.T, RawInputModifiers.Control | RawInputModifiers.Shift);
                if (cancel) Read<TextEditor>(target, "Editor").Document.Insert(0, "X");
                if (later == "select")
                {
                    if (replace) ClickHeader(peer);
                    else Invoke(window, "Select", peer);
                }
                if (later == "type") window.KeyTextInput("Z");
                if (order == "repeat-last")
                    Press(window, Key.T, PhysicalKey.T, RawInputModifiers.Control | RawInputModifiers.Shift);
                if (order != "header")
                {
                    Assert.True(loading ? !opening.IsCompleted : Restoring());
                    release.SetResult();
                }
                await opening;
                await HeadlessTests.WaitForAsync(() => !Restoring());
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var editor = Read<TextEditor>(target, "Editor");
                if (replace) Assert.NotSame(old, editor);
                if (order is "header" or "loaded") Assert.Equal(order == "header", headerFocusedAtDetach);
                var usePeer = later != "idle";
                var otherText = later == "type" ? "YZother" : "Yother";
                var disk = replace ? "new" : "one";
                var targetText = cancel ? "Xone" : disk;
                Assert.Same(usePeer ? peer : target, Tab(window));
                if (!cancel) Assert.Equal(loading, history.Any(entry => entry.Path == x));
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(target, "Saving") && !Read<bool>(peer, "Saving"));
                Assert.Equal(Encoding.UTF8.GetBytes(usePeer ? disk : targetText), await File.ReadAllBytesAsync(x));
                Assert.Equal(Encoding.UTF8.GetBytes(usePeer ? otherText : "other"), await File.ReadAllBytesAsync(y));
                var caret = editor.CaretOffset;
                window.KeyTextInput("Q");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(target, "Saving") && !Read<bool>(peer, "Saving"));
                var expectedX = usePeer ? targetText : targetText.Insert(caret, "Q");
                var expectedY = usePeer ? otherText.Replace("other", "Qother") : otherText;
                Assert.Equal(expectedY, neighbor.Text);
                Assert.Equal(expectedX, editor.Text);
                Assert.Equal(Encoding.UTF8.GetBytes(usePeer ? disk : expectedX), await File.ReadAllBytesAsync(x));
                Assert.Equal(Encoding.UTF8.GetBytes(usePeer ? expectedY : "other"), await File.ReadAllBytesAsync(y));
                Assert.Same(usePeer ? peer : target, Tab(window));
                Assert.True((usePeer ? neighbor : editor).TextArea.IsFocused);
            }
            finally
            {
                release.TrySetResult();
                await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData("stay")]
    [InlineData("peer")]
    [InlineData("after")]
    public Task ReloadingFocusedEditorKeepsLatestDestination(string destination) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "target.txt");
            var y = Path.Combine(profile, "neighbor.txt");
            await File.WriteAllTextAsync(x, "old");
            await File.WriteAllTextAsync(y, "other");
            var window = await StartAsync(y);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var peer = Tab(window);
                var neighbor = Read<TextEditor>(peer, "Editor");
                await window.ReceivePathsAsync([x], activate: true);
                await CallAsync(window, "CloseTabAsync", Tab(window));
                Invoke(window, "SplitGroup", Read<object>(peer, "Group"), Orientation.Horizontal);
                await CallAsync(window, "OpenPathAsync", x, false, TextEncodingKind.Utf8);
                var target = Tab(window);
                Invoke(window, "SetTabAutoRefresh", target, false);
                var old = Read<TextEditor>(target, "Editor");
                await File.WriteAllTextAsync(x, "new");
                await HeadlessTests.WaitForAsync(() => window.IsActive);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(old.TextArea.Focus());
                old.Select(0, 0);
                neighbor.Select(0, 0);
                var ui = SynchronizationContext.Current!;
                var hold = new HeldRead(ui, release.Task);
                hold.Install();
                Task read;
                try
                {
                    read = CallAsync(window, "ReloadAsync", target, TextEncodingKind.Utf8);
                }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => hold.Queued || read.IsCompleted);
                Assert.True(hold.Queued);
                // Clicking past the last character supersedes the original request without leaving the editor.
                var view = old.TextArea.TextView;
                var point = view.TranslatePoint(new Point(view.Bounds.Width / 2, 8), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.True(old.TextArea.IsFocused);
                Assert.Equal(3, old.CaretOffset);
                if (destination == "peer") Assert.True(neighbor.TextArea.Focus());
                Assert.False(read.IsCompleted);
                release.SetResult();
                await read;
                if (destination == "after") Assert.True(neighbor.TextArea.Focus());
                var current = Read<TextEditor>(target, "Editor");
                Assert.NotSame(old, current);
                Assert.Equal("new", current.Text);
                Assert.Equal(3, current.CaretOffset);
                var stay = destination == "stay";
                window.KeyTextInput("Q");
                Assert.Equal(stay ? "newQ" : "new", current.Text);
                Assert.Equal(stay ? "other" : "Qother", neighbor.Text);
                Assert.Same(stay ? target : peer, Tab(window));
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(Tab(window), "Saving") && !Read<bool>(Tab(window), "Dirty"));
                Assert.Equal(Encoding.UTF8.GetBytes(current.Text), await File.ReadAllBytesAsync(x));
                Assert.Equal(Encoding.UTF8.GetBytes(neighbor.Text), await File.ReadAllBytesAsync(y));
            }
            finally
            {
                release.TrySetResult();
                await CloseAsync(window);
            }
        });
}

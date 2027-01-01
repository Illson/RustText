using System.Collections;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("new")]
    [InlineData("existing")]
    [InlineData("after-loaded")]
    [InlineData("batch")]
    [InlineData("recent")]
    [InlineData("repeat")]
    [InlineData("input")]
    [InlineData("reselect")]
    [InlineData("search")]
    public Task LastOpenOwnsInputAcrossGroups(string order) => CheckLastOpen(order, remove: false);

    [Theory]
    [InlineData("new")]
    [InlineData("after-loaded")]
    [InlineData("repeat")]
    [InlineData("editor")]
    [InlineData("input")]
    [InlineData("reselect")]
    [InlineData("search")]
    [InlineData("close")]
    public Task RemovingLastOpenKeepsInputWithSelection(string order) => CheckLastOpen(order, remove: true);

    private static Task CheckLastOpen(string order, bool remove) => HeadlessTests.RunAsync(async profile =>
    {
        var y = Path.Combine(profile, "left.xml");
        var x = Path.Combine(profile, "right.xml");
        var path = Path.Combine(profile, order == "editor" ? "last.xml" : "last.log");
        var other = Path.Combine(profile, "other.xml");
        await File.WriteAllTextAsync(y, "left");
        await File.WriteAllTextAsync(x, "right");
        await File.WriteAllTextAsync(path, "last");
        await File.WriteAllTextAsync(other, "other");
        var window = await StartAsync(y);
        try
        {
            var left = Tab(window);
            var editor = Read<TextEditor>(left, "Editor");
            await window.ReceivePathsAsync([x], activate: true);
            var right = Tab(window);
            var peer = Read<TextEditor>(right, "Editor");
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            object? previous = null;
            if (order == "existing")
            {
                await window.ReceivePathsAsync([x], activate: true);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var opening = CallAsync(window, "OpenPathAsync", path, true, null);
                await opening;
                previous = Read<object>(opening, "Result");
                Assert.Equal(path, Read<string>(previous, "Path"));
                Assert.Same(Read<object>(right, "Group"), Read<object>(previous, "Group"));
                await Read<LogView>(previous, "Log").InitialPageLoad;
                await window.ReceivePathsAsync([x], activate: true);
            }
            await window.ReceivePathsAsync([y], activate: true);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(left, Tab(window));
            Assert.True(peer.IsEffectivelyVisible);
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            peer.Select(0, 0);
            TextBox? search = null;
            if (order == "search")
            {
                Press(window, Key.F, PhysicalKey.F);
                search = Assert.IsType<TextBox>(Field(window, "_searchInput"));
                Assert.True(search.IsFocused);
            }

            var loaded = Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
            var first = window.ReceivePathsAsync([x], activate: true);
            Assert.Same(right, Tab(window));
            if (order == "after-loaded")
            {
                await first;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(peer.TextArea.IsFocused);
            }
            else if (search is not null) Assert.True(search.IsFocused);
            else Assert.True(editor.TextArea.IsFocused);
            var second = order == "recent"
                ? CallAsync(window, "OpenRecentAsync", new RecentFileEntry(path, null, ViewAsLog: true))
                : window.ReceivePathsAsync(order == "batch" ? [other, path] : [path], activate: true);
            var target = Tab(window);
            Assert.Equal(path, Read<string>(target, "Path"));
            Assert.Same(Read<object>(right, "Group"), Read<object>(target, "Group"));
            if (previous is not null) Assert.Same(previous, target);
            Assert.Equal(order == "after-loaded", loaded.GetTask().IsCompleted);
            var last = Task.CompletedTask;
            if (order is "reselect" or "repeat")
                last = window.ReceivePathsAsync([order == "reselect" ? y : path], activate: true);
            if (order == "input")
            {
                Assert.True(editor.TextArea.IsFocused);
                editor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Y" });
                Assert.Equal("Yleft", editor.Text);
            }
            // The chosen path already has a tab, but the dispatcher has not started reading it.
            if (remove) Assert.True(Read<bool>(target, "Loading"));
            if (order == "close") last = CallAsync(window, "CloseTabAsync", target);
            using (var block = remove && order != "close" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                await Task.WhenAll(first, second, last);
            Assert.Equal(!remove, (bool)Invoke(window, "IsOpenTab", target)!);
            var log = Read<LogView?>(target, "Log");
            if (!remove)
            {
                Assert.NotNull(log);
                await log.InitialPageLoad;
                Assert.True(log.VisibleLogText.IsReadOnly);
                Assert.Equal("last", log.VisibleLogText.Text);
            }
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var selected = Tab(window);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !Read<bool>(right, "Saving"));
            var keepLeft = order is "input" or "reselect";
            var expected = order == "input" ? "YZleft" : keepLeft ? "Zleft" : "left";
            Assert.Equal("last"u8.ToArray(), await File.ReadAllBytesAsync(path));
            var expectRight = remove && !keepLeft && search is null;
            var peerBytes = await File.ReadAllBytesAsync(x);
            Assert.Equal("other"u8.ToArray(), await File.ReadAllBytesAsync(other));
            var bytes = await File.ReadAllBytesAsync(y);
            if (!keepLeft && ReferenceEquals(selected, target) && ReferenceEquals(focused, editor.TextArea)
                && bytes.AsSpan().SequenceEqual("Zleft"u8))
                Assert.Fail("Last log selected but XML still focused: Ctrl+S saved Zleft to left.xml");
            Assert.Equal(Encoding.UTF8.GetBytes(expected), bytes);
            Assert.Equal(expected, editor.Text);
            Assert.Equal(expectRight ? "Zright"u8.ToArray() : "right"u8.ToArray(), peerBytes);
            Assert.Equal(expectRight ? "Zright" : "right", peer.Text);
            Assert.Same(keepLeft ? left : remove ? right : target, selected);
            if (remove && search is not null)
            {
                Assert.Same(search, focused);
                Assert.Equal("Z", search.Text);
            }
            else Assert.Same(keepLeft ? editor.TextArea : expectRight ? peer.TextArea : log!.VisibleLogText, focused);
            Assert.Same(selected, Tab(window));
        }
        finally { await CloseAsync(window); }
    });
}

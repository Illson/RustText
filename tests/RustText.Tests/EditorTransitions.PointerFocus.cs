using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Fact]
    public Task CloseButtonRemainsKeyboardAccessibleAndPointerCloseReturnsToNeighbor() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "x.xml");
            var y = Path.Combine(profile, "y.xml");
            await File.WriteAllTextAsync(x, "one");
            await File.WriteAllTextAsync(y, "other");
            var window = await StartAsync(y);
            try
            {
                var peer = Tab(window);
                var other = Read<TextEditor>(peer, "Editor");
                await window.ReceivePathsAsync([x], activate: true);
                var tab = Tab(window);
                var header = Read<TabItem>(tab, "Item");
                await HeadlessTests.VisibleTabHeaderPointAsync(window, header);
                var close = CloseButton(header);
                Assert.True(close.Focus(NavigationMethod.Tab));
                Assert.True(close.IsFocused);
                Assert.True(Read<TextEditor>(tab, "Editor").TextArea.Focus());
                var point = close.TranslatePoint(new Rect(close.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await HeadlessTests.WaitForAsync(() => !(bool)Invoke(window, "IsOpenTab", tab)!);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var focused = window.FocusManager!.GetFocusedElement();
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(peer, "Saving"));
                Assert.Equal("Zother"u8.ToArray(), await File.ReadAllBytesAsync(y));
                Assert.Equal("one"u8.ToArray(), await File.ReadAllBytesAsync(x));
                Assert.Same(other.TextArea, focused);
                Assert.Same(peer, Tab(window));
            }
            finally { await CloseAsync(window); }
        });

    private static Button CloseButton(TabItem header) =>
        Assert.Single(header.GetVisualDescendants().OfType<Button>(),
            candidate => Equals(ToolTip.GetTip(candidate), "Закрыть вкладку"));

    [Theory]
    [InlineData("idle")]
    [InlineData("before")]
    [InlineData("before", true)]
    [InlineData("after")]
    [InlineData("after", true)]
    [InlineData("unchanged")]
    [InlineData("input")]
    [InlineData("select")]
    [InlineData("close-button")]
    [InlineData("close-button", true)]
    [InlineData("button-input")]
    [InlineData("button-input", true)]
    [InlineData("button-after")]
    [InlineData("button-after", true)]
    [InlineData("button-select")]
    [InlineData("button-select", true)]
    public Task BackgroundCloseDuringRestore(string action, bool targetSide = false) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "x.xml");
            var y = Path.Combine(profile, "y.xml");
            var b = Path.Combine(profile, "b.xml");
            await File.WriteAllTextAsync(x, "one");
            await File.WriteAllTextAsync(y, "other");
            await File.WriteAllTextAsync(b, "background");
            var window = await StartAsync(y);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var peer = Tab(window);
                var other = Read<TextEditor>(peer, "Editor");
                await window.ReceivePathsAsync([x], activate: true);
                await CallAsync(window, "CloseTabAsync", Tab(window));
                await CallAsync(window, "OpenPathAsync", x, false, null);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var target = Tab(window);
                Assert.Equal(x, Read<string>(target, "Path"));
                Invoke(window, "SplitGroup", Read<object>(peer, "Group"), Orientation.Horizontal);
                var side = targetSide ? target : peer;
                Invoke(window, "Select", side);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var opening = CallAsync(window, "OpenPathAsync", b, false, null);
                await opening;
                var background = Read<object>(opening, "Result");
                Assert.Equal(b, Read<string>(background, "Path"));
                var header = Read<TabItem>(background, "Item");
                Assert.Same(Read<object>(side, "Group"), Read<object>(background, "Group"));
                Invoke(window, "Select", side);
                Invoke(window, "Select", peer);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(other.TextArea.Focus());
                other.Select(0, 0);
                Assert.Same(peer, Tab(window));
                Assert.Equal(x, Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs")).First().Path);
                Invoke(window, "SetTabAutoRefresh", target, false);
                var current = action == "unchanged" ? "one" : "new";
                if (action != "unchanged") await File.WriteAllTextAsync(x, current);
                var ui = SynchronizationContext.Current!;
                var hold = new HeldRead(ui, release.Task);
                hold.Install();
                try
                {
                    var key = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent, Key = Key.T, PhysicalKey = PhysicalKey.T,
                        KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift
                    };
                    other.TextArea.RaiseEvent(key);
                    Assert.True(key.Handled);
                }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                bool Restoring() => (int)Field(window, "_closedTabRestoreOperations")! != 0;
                await HeadlessTests.WaitForAsync(() => hold.Queued);
                Assert.True(Restoring());
                Assert.True(other.TextArea.IsFocused);

                async Task CloseBackground()
                {
                    var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, header);
                    var button = MouseButton.Middle;
                    if (action is "close-button" or "button-after" or "button-select" or "button-input")
                    {
                        var close = CloseButton(header);
                        point = close.TranslatePoint(new Rect(close.Bounds.Size).Center, window)!.Value;
                        button = MouseButton.Left;
                    }
                    window.MouseDown(point, button);
                    window.MouseUp(point, button);
                    await HeadlessTests.WaitForAsync(() => !(bool)Invoke(window, "IsOpenTab", background)!);
                    Assert.True((bool)Invoke(window, "IsOpenTab", peer)!);
                    Assert.True((bool)Invoke(window, "IsOpenTab", target)!);
                }

                var after = action is "after" or "button-after";
                if (!after && action != "idle") await CloseBackground();
                var input = action is "input" or "button-input";
                if (input) window.KeyTextInput("Y");
                if (action is "select" or "button-select")
                {
                    var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, Read<TabItem>(peer, "Item"));
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                Assert.True(Restoring());
                release.SetResult();
                await HeadlessTests.WaitForAsync(() => !Restoring());
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                if (after) await CloseBackground();
                var editor = Read<TextEditor>(target, "Editor");
                var caret = editor.CaretOffset;
                var selected = Tab(window);
                var focused = window.FocusManager!.GetFocusedElement();
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(target, "Saving") && !Read<bool>(peer, "Saving"));
                var usePeer = input || action is "select" or "button-select";
                var expected = input ? "YZother" : usePeer ? "Zother" : "other";
                Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(y));
                Assert.Equal(Encoding.UTF8.GetBytes(usePeer ? current : current.Insert(caret, "Z")), await File.ReadAllBytesAsync(x));
                Assert.Equal("background"u8.ToArray(), await File.ReadAllBytesAsync(b));
                Assert.Same(usePeer ? peer : target, selected);
                Assert.Same((usePeer ? other : editor).TextArea, focused);
                Assert.Same(selected, Tab(window));
            }
            finally
            {
                release.TrySetResult();
                await CloseAsync(window);
            }
        });
}

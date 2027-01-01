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
    [Theory]
    [InlineData("idle")]
    [InlineData("before")]
    [InlineData("before", true)]
    [InlineData("after")]
    [InlineData("after", true)]
    [InlineData("unchanged")]
    [InlineData("input")]
    [InlineData("select")]
    [InlineData("close-button", true)]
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
                    if (action == "close-button")
                    {
                        var close = Assert.Single(header.GetVisualDescendants().OfType<Button>(),
                            candidate => Equals(ToolTip.GetTip(candidate), "Закрыть вкладку"));
                        point = close.TranslatePoint(new Rect(close.Bounds.Size).Center, window)!.Value;
                        button = MouseButton.Left;
                    }
                    window.MouseDown(point, button);
                    window.MouseUp(point, button);
                    await HeadlessTests.WaitForAsync(() => !(bool)Invoke(window, "IsOpenTab", background)!);
                    Assert.True((bool)Invoke(window, "IsOpenTab", peer)!);
                    Assert.True((bool)Invoke(window, "IsOpenTab", target)!);
                }

                if (action is not ("after" or "idle")) await CloseBackground();
                if (action == "input") window.KeyTextInput("Y");
                if (action == "select")
                {
                    var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, Read<TabItem>(peer, "Item"));
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                Assert.True(Restoring());
                release.SetResult();
                await HeadlessTests.WaitForAsync(() => !Restoring());
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                if (action == "after") await CloseBackground();
                var editor = Read<TextEditor>(target, "Editor");
                var caret = editor.CaretOffset;
                var selected = Tab(window);
                var focused = window.FocusManager!.GetFocusedElement();
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(target, "Saving") && !Read<bool>(peer, "Saving"));
                var usePeer = action is "input" or "select";
                var expected = action == "input" ? "YZother" : usePeer ? "Zother" : "other";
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

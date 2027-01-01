using System.Collections;
using System.Text;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(Key.Left, PhysicalKey.ArrowLeft, true, "other")]
    [InlineData(Key.Left, PhysicalKey.ArrowLeft, false, "Yother")]
    [InlineData(Key.Back, PhysicalKey.Backspace, true, "ther")]
    [InlineData(Key.V, PhysicalKey.V, true, "YPther")]
    [InlineData(Key.X, PhysicalKey.X, true, "")]
    [InlineData(Key.LeftShift, PhysicalKey.ShiftLeft, true, "Yother")]
    public Task BusyCloseEditorKeyChoosesSaveTarget(
        Key key, PhysicalKey physical, bool beforeLoaded, string expectedPeer) => HeadlessTests.RunAsync(async profile =>
    {
        var x = Path.Combine(profile, "x.xml");
        var y = Path.Combine(profile, "y.xml");
        await File.WriteAllTextAsync(x, "x");
        await File.WriteAllTextAsync(y, "other");
        var window = await StartAsync(x);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = Task.CompletedTask;
        try
        {
            if (key == Key.V) await window.Clipboard!.SetTextAsync("P");
            var busy = Tab(window);
            var target = Read<TextEditor>(busy, "Editor");
            await window.ReceivePathsAsync([y], activate: true);
            var peer = Tab(window);
            var other = Read<TextEditor>(peer, "Editor");
            UseLocalBindings(target);
            UseLocalBindings(other);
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
            try { saving = CallAsync(window, "SaveAsync", false); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            target.Document.Insert(target.Document.TextLength, "!");
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("Y");
            Assert.Equal("Yother", other.Text);
            Assert.Equal(1, other.CaretOffset);
            Assert.Same(peer, Tab(window));
            window.Close();
            Assert.Same(busy, Tab(window));
            Assert.True(other.TextArea.IsFocused);
            if (!beforeLoaded) await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var focused = Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement());
            Assert.Same(beforeLoaded ? other.TextArea : target.TextArea, focused);
            // KeyPress drains Loaded, so route the first key from the actual focus in both orders.
            var input = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical,
                KeyModifiers = key is Key.V or Key.X ? KeyModifiers.Control : KeyModifiers.None
            };
            focused.RaiseEvent(input);
            if (key != Key.LeftShift) Assert.True(input.Handled);
            if (key == Key.Left) Assert.Equal(0, (beforeLoaded ? other : target).CaretOffset);
            var editedPeer = beforeLoaded && key != Key.LeftShift;
            Assert.Same(editedPeer ? peer : busy, Tab(window));
            release.SetResult();
            await saving;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (key == Key.V) Assert.Equal("YPother", other.Text);
            if (key == Key.X)
            {
                Assert.Equal("Yother", await window.Clipboard!.TryGetTextAsync());
                Assert.Equal("", other.Text);
            }
            Assert.Equal("Xx"u8.ToArray(), await File.ReadAllBytesAsync(x));
            Press(window, Key.Delete, PhysicalKey.Delete, RawInputModifiers.None);
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(busy, "Saving") && !Read<bool>(peer, "Saving"));
            var expectedTarget = editedPeer ? "Xx!" : key == Key.Left ? "x!" : "X!";
            Assert.Equal(expectedPeer, other.Text);
            Assert.Equal(expectedTarget, target.Text);
            Assert.Equal(Encoding.UTF8.GetBytes(editedPeer ? "Xx" : expectedTarget), await File.ReadAllBytesAsync(x));
            Assert.Equal(Encoding.UTF8.GetBytes(editedPeer ? expectedPeer : "other"), await File.ReadAllBytesAsync(y));
            Assert.Same(editedPeer ? peer : busy, Tab(window));
            Assert.True((editedPeer ? other : target).TextArea.IsFocused);
        }
        finally
        {
            release.TrySetResult();
            await saving;
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(Key.CapsLock, PhysicalKey.CapsLock, "before")]
    [InlineData(Key.CapsLock, PhysicalKey.CapsLock, "after")]
    [InlineData(Key.NumLock, PhysicalKey.NumLock, "before")]
    [InlineData(Key.Scroll, PhysicalKey.ScrollLock, "before")]
    [InlineData(Key.VolumeMute, PhysicalKey.AudioVolumeMute, "before")]
    [InlineData(Key.Pause, PhysicalKey.Pause, "before")]
    [InlineData(Key.PrintScreen, PhysicalKey.PrintScreen, "before")]
    [InlineData(Key.F12, PhysicalKey.F12, "before")]
    [InlineData(Key.K, PhysicalKey.K, "unbound")]
    [InlineData(Key.LeftShift, PhysicalKey.ShiftLeft, "before")]
    [InlineData(Key.Left, PhysicalKey.ArrowLeft, "before")]
    [InlineData(Key.Left, PhysicalKey.ArrowLeft, "after")]
    [InlineData(Key.A, PhysicalKey.A, "text")]
    public Task KeyDuringDocumentHandoff(Key key, PhysicalKey physical, string order) => HeadlessTests.RunAsync(async profile =>
    {
        var x = Path.Combine(profile, "x.xml");
        var y = Path.Combine(profile, "y.xml");
        await File.WriteAllTextAsync(x, "right");
        await File.WriteAllTextAsync(y, "left");
        var window = await StartAsync(x);
        try
        {
            var right = Tab(window);
            var target = Read<TextEditor>(right, "Editor");
            await window.ReceivePathsAsync([y], activate: true);
            var left = Tab(window);
            var other = Read<TextEditor>(left, "Editor");
            UseLocalBindings(target);
            UseLocalBindings(other);
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            target.Select(1, 0);
            Assert.True(other.TextArea.Focus());
            other.Select(1, 0);
            Assert.Same(left, Tab(window));
            var opening = window.ReceivePathsAsync([x], activate: true);
            Assert.Same(right, Tab(window));
            Assert.True(other.TextArea.IsFocused);
            if (order == "after")
            {
                await opening;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
            // Avoid pumping Loaded until the actual owner has received the key.
            var owner = Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement());
            Assert.Same(order == "after" ? target.TextArea : other.TextArea, owner);
            var input = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical,
                KeyModifiers = order == "unbound" ? KeyModifiers.Control : KeyModifiers.None
            };
            owner.RaiseEvent(input);
            Assert.Equal(key == Key.Left, input.Handled);
            if (key == Key.Left) Assert.Equal(0, (order == "after" ? target : other).CaretOffset);
            if (order == "text")
                owner.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "a" });
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var focused = window.FocusManager.GetFocusedElement();
            var selected = Tab(window);
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !Read<bool>(right, "Saving"));
            var chooseLeft = order == "text" || key == Key.Left && order == "before";
            var expectedLeft = order == "text" ? "laZeft" : chooseLeft ? "Zleft" : "left";
            var expectedRight = chooseLeft ? "right" : key == Key.Left ? "Zright" : "rZight";
            Assert.Equal(Encoding.UTF8.GetBytes(expectedLeft), await File.ReadAllBytesAsync(y));
            Assert.Equal(Encoding.UTF8.GetBytes(expectedRight), await File.ReadAllBytesAsync(x));
            Assert.Equal(expectedLeft, other.Text);
            Assert.Equal(expectedRight, target.Text);
            Assert.Same(chooseLeft ? other.TextArea : target.TextArea, focused);
            Assert.Same(chooseLeft ? left : right, selected);
        }
        finally { await CloseAsync(window); }
    });

    private static void UseLocalBindings(TextEditor editor)
    {
        // AvaloniaEdit shares KeyBindings across headless dispatchers. Recreate only the
        // tested gestures on this editor, keeping its actual command handlers and route.
        var handler = editor.TextArea.DefaultInputHandler;
        if (handler.CaretNavigation.KeyBindings.First().CheckAccess()) return;
        var navigation = handler.CaretNavigation.KeyBindings;
        var editing = handler.Editing.KeyBindings;
        navigation.Clear();
        editing.Clear();
        navigation.Add(new KeyBinding { Gesture = new KeyGesture(Key.Left), Command = EditingCommands.MoveLeftByCharacter });
        editing.Add(new KeyBinding { Gesture = new KeyGesture(Key.Back), Command = EditingCommands.Backspace });
        editing.Add(new KeyBinding { Gesture = new KeyGesture(Key.Delete), Command = EditingCommands.Delete });
    }
}
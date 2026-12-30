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
                KeyModifiers = key == Key.V ? KeyModifiers.Control : KeyModifiers.None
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
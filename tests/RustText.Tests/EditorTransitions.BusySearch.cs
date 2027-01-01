using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using AvaloniaEdit;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("none", "before")]
    [InlineData("tab", "before")]
    [InlineData("window", "before")]
    [InlineData("tab", "after")]
    [InlineData("window", "after")]
    [InlineData("tab", "input")]
    [InlineData("window", "input")]
    public Task BusySearchClosePreservesRecipient(string close, string order) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "X.xml");
        await File.WriteAllTextAsync(path, "x");
        var window = await StartAsync(path);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task saving = Task.CompletedTask;
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var tab = Tab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("X");
            var ui = SynchronizationContext.Current!;
            var hold = new HeldRead(ui, release.Task);
            hold.Install();
            try { saving = CallAsync(window, "SaveAsync", false); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.True(query.IsFocused);
            var opening = window.ReceivePathsAsync([path], activate: true);
            Assert.Same(query, window.FocusManager!.GetFocusedElement());
            // Headless key helpers drain Loaded; route pre-delivery input directly.
            if (order == "input")
            {
                query.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "P" });
                Assert.Equal("P", query.Text);
            }
            if (order == "after")
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var source = Assert.IsAssignableFrom<InputElement>(window.FocusManager.GetFocusedElement());
            Assert.Same(order == "after" ? editor.TextArea : (InputElement)query, source);
            Assert.True(Read<bool>(tab, "Saving"));
            if (close == "tab")
            {
                var key = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.W, PhysicalKey = PhysicalKey.W, KeyModifiers = KeyModifiers.Control
                };
                source.RaiseEvent(key);
                Assert.True(key.Handled);
            }
            else if (close == "window") window.Close();
            Assert.True(window.IsVisible);
            Assert.Same(tab, Tab(window));
            release.SetResult();
            await saving;
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal("Xx"u8.ToArray(), await File.ReadAllBytesAsync(path));
            var focused = window.FocusManager.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Saving"));
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Same(tab, Tab(window));
            var search = order == "input";
            Assert.Multiple(
                () => Assert.Same(search ? (InputElement)query : editor.TextArea, focused),
                () => Assert.Equal(search ? "PZ" : "", query.Text ?? ""),
                () => Assert.Equal(search ? "Xx" : "XZx", editor.Text),
                () => Assert.Equal(search ? "Xx"u8.ToArray() : "XZx"u8.ToArray(), bytes));
        }
        finally
        {
            release.TrySetResult();
            await saving;
            await CloseAsync(window);
        }
    });
}

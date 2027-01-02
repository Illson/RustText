using System.Collections;
using System.Text;
using Avalonia;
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
    [InlineData("during")]
    [InlineData("after")]
    [InlineData("before-loaded")]
    [InlineData("peer")]
    [InlineData("peer-before")]
    [InlineData("type-before")]
    [InlineData("header")]
    public Task ReturningToPageDuringReload(string order) => HeadlessTests.RunAsync(async profile =>
    {
        var leftPath = Path.Combine(profile, "left.xml"); // no asynchronous log detection before selection
        var rightPath = Path.Combine(profile, "right.xml");
        const string page = "right\r\nsecond";
        await File.WriteAllTextAsync(leftPath, "left");
        await File.WriteAllTextAsync(rightPath, page);
        var window = await StartAsync(leftPath);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogView? log = null;
        try
        {
            var left = Tab(window);
            var recipient = Read<TextEditor>(left, "Editor");
            await CallAsync(window, "OpenSinglePathAsync", rightPath, false, null, true);
            var right = Tab(window);
            log = Read<LogView>(right, "Log");
            await log.InitialPageLoad;
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            Assert.True(log.HasPendingEdit);

            HeldRead? hold = null;
            void HoldReload(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != Visual.IsVisibleProperty || editor.IsVisible) return;
                editor.PropertyChanged -= HoldReload;
                hold = new HeldRead(SynchronizationContext.Current!, release.Task);
                hold.Install();
            }
            editor.PropertyChanged += HoldReload;
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => hold?.Queued == true && !editor.IsVisible && log.VisibleLogText.IsEffectivelyVisible);
            var reload = Assert.IsType<TaskCompletionSource>(Field(log, "_pageLoadFinished")).Task;
            Assert.False(reload.IsCompleted);
            Assert.Equal(Encoding.UTF8.GetBytes("Ж" + page), await File.ReadAllBytesAsync(rightPath));

            await window.ReceivePathsAsync([leftPath], activate: true);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(left, Tab(window));
            Assert.True(recipient.TextArea.IsFocused);
            recipient.Select(0, 0);
            Task returning = Task.CompletedTask;
            if (order != "after")
            {
                if (order == "header")
                {
                    var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, Read<TabItem>(right, "Item"));
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                else returning = window.ReceivePathsAsync([rightPath], activate: true);
                Assert.Same(right, Tab(window));
                if (order is "during" or "peer" or "header")
                {
                    await returning;
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                }
                if (order is "peer" or "peer-before") await window.ReceivePathsAsync([leftPath], activate: true);
                if (order == "type-before")
                {
                    Assert.True(recipient.TextArea.IsFocused);
                    recipient.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Y" });
                    Assert.Equal("Yleft", recipient.Text);
                }
            }
            Assert.False(reload.IsCompleted);
            var viewerFocused = log.VisibleLogText.IsFocused;
            release.SetResult();
            await returning;
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            if (order == "after") await window.ReceivePathsAsync([rightPath], activate: true);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(reload.IsCompletedSuccessfully);
            Assert.Same(editor, log.VisiblePageEditor);
            Assert.False(log.HasPendingEdit);

            var peer = order is "peer" or "peer-before" or "type-before";
            var selected = Tab(window);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            var typedRight = log.HasPendingEdit;
            var typedLeft = Read<bool>(left, "Dirty");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Dirty") && !Read<bool>(left, "Saving")
                && !log.HasPendingEdit && editor.IsEffectivelyVisible);
            var leftBytes = await File.ReadAllBytesAsync(leftPath);
            var rightBytes = await File.ReadAllBytesAsync(rightPath);
            if (!peer && ReferenceEquals(selected, right) && ReferenceEquals(focused, recipient.TextArea)
                && typedLeft && !typedRight && leftBytes.AsSpan().SequenceEqual("Zleft"u8)
                && rightBytes.SequenceEqual(Encoding.UTF8.GetBytes("Ж" + page)))
                Assert.Fail("wrong-file: Ctrl+S saved Z in the left file instead of the selected right page");
            Assert.Equal(Encoding.UTF8.GetBytes(peer ? order == "type-before" ? "YZleft" : "Zleft" : "left"), leftBytes);
            Assert.Equal(Encoding.UTF8.GetBytes((peer ? "Ж" : "ЖZ") + page), rightBytes);
            Assert.Same(peer ? left : right, selected);
            Assert.Same(peer ? recipient.TextArea : editor.TextArea, focused);
            Assert.Equal(peer, typedLeft);
            Assert.Equal(!peer, typedRight);
            if (order is "during" or "header") Assert.True(viewerFocused);
        }
        finally
        {
            release.TrySetResult();
            if (log is not null) await HeadlessTests.WaitForAsync(() => !log.IsWritingPage);
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });
}

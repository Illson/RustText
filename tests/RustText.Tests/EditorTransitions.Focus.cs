using System.Collections;
using System.Text;
using Avalonia;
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
    [Fact]
    public Task ReloadBeforeHandoff() => CheckRecipientAsync(reloadFirst: true);

    [Fact]
    public Task HandoffBeforeReload() => CheckRecipientAsync(reloadFirst: false);

    // Reserve the read continuation as the page editor is hidden. Let the UI keep
    // running so selection and the actual Loaded focus request can straddle it.
    private sealed class HeldRead(SynchronizationContext ui, Task release) : SynchronizationContext
    {
        // A hot Task.Run could otherwise complete synchronously, bypassing Post entirely.
        private static readonly AsyncLocal<Task?> Dispatching = new(change =>
        {
            if (change.ThreadContextChanged && change.CurrentValue is { IsCompleted: false } ready
                && !Dispatcher.UIThread.CheckAccess()) ready.Wait(TimeSpan.FromSeconds(8));
        });

        public void Install()
        {
            var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatching.Value = dispatched.Task;
            SetSynchronizationContext(this);
            Dispatcher.UIThread.Post(() =>
            {
                SetSynchronizationContext(ui);
                Dispatching.Value = null;
                dispatched.SetResult();
            }, DispatcherPriority.Send);
        }

        public bool Queued { get; private set; }
        public override void Post(SendOrPostCallback callback, object? state) =>
            ui.Post(async _ => { Queued = true; await release; callback(state); }, null);
    }

    private static Task CheckRecipientAsync(bool reloadFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var leftPath = Path.Combine(profile, "left.xml"); // no asynchronous log detection before selection
        var rightPath = Path.Combine(profile, "right.log");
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
            bool? readAtFocus = null;
            recipient.TextArea.GotFocus += (_, _) => readAtFocus ??= reload.IsCompleted;
            var opening = window.ReceivePathsAsync([leftPath], activate: true);
            Assert.Same(left, Tab(window));
            Assert.False(recipient.TextArea.IsFocused);
            if (!reloadFirst)
            {
                await opening;
                Assert.False(readAtFocus);
            }
            Assert.False(reload.IsCompleted);
            release.SetResult();
            await opening;
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(reload.IsCompletedSuccessfully);
            Assert.Same(editor, log.VisiblePageEditor);
            Assert.False(log.HasPendingEdit);

            // Do not repair focus or stop at a bad tab highlight. Exercise the next save even on the broken revision.
            var selected = Tab(window);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            var typedLeft = recipient.Text == "Zleft" && Read<bool>(left, "Dirty");
            var typedRight = log.HasPendingEdit;
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Dirty") && !Read<bool>(left, "Saving")
                && !log.HasPendingEdit && editor.IsEffectivelyVisible);
            var leftBytes = await File.ReadAllBytesAsync(leftPath);
            var rightBytes = await File.ReadAllBytesAsync(rightPath);
            if (reloadFirst && readAtFocus is null && ReferenceEquals(selected, right)
                && ReferenceEquals(focused, editor.TextArea) && typedRight && !typedLeft
                && leftBytes.AsSpan().SequenceEqual("left"u8) && rightBytes.SequenceEqual(Encoding.UTF8.GetBytes("ЖZ" + page)))
                Assert.Fail("wrong-file: Ctrl+S wrote Z to the right log and left the selected file unchanged");
            Assert.Equal(reloadFirst, readAtFocus);
            Assert.Same(left, selected);
            Assert.Same(recipient.TextArea, focused);
            Assert.True(typedLeft);
            Assert.False(typedRight);
            Assert.Equal("Zleft"u8.ToArray(), leftBytes);
            Assert.Equal(Encoding.UTF8.GetBytes("Ж" + page), rightBytes);
        }
        finally
        {
            release.TrySetResult();
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });
}

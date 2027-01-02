using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("recent", "ok")]
    [InlineData("recent", "open")]
    [InlineData("recent", "verify")]
    [InlineData("recent", "open", "select")]
    [InlineData("recent", "open", "type")]
    [InlineData("recent", "verify", "select")]
    [InlineData("recent", "verify", "type")]
    [InlineData("batch", "ok")]
    [InlineData("batch", "open")]
    public Task ReopeningAnEditorKeepsTheSelectedRecipient(string command, string block, string later = "idle") =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "x.xml");
            var y = Path.Combine(profile, "y.xml");
            await File.WriteAllTextAsync(x, "target");
            await File.WriteAllTextAsync(y, "peer");
            var window = await StartAsync(y);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var peer = Tab(window);
                var neighbor = Read<TextEditor>(peer, "Editor");
                const TextEncodingKind encoding = TextEncodingKind.Windows1251;
                await CallAsync(window, "OpenPathAsync", x, false, encoding);
                var target = Tab(window);
                var original = Read<TextEditor>(target, "Editor");
                Invoke(window, "SplitGroup", Read<object>(target, "Group"), Orientation.Horizontal);
                await window.ReceivePathsAsync([y], activate: true);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(neighbor.TextArea.Focus());
                Assert.Same(peer, Tab(window));
                original.Select(0, 0);
                neighbor.Select(0, 0);
                var status = window.FindControl<TextBlock>("StatusText")!;
                status.Text = "";
                FileStream BlockRead() => new(x, FileMode.Open, FileAccess.Read, FileShare.None);
                void CheckError()
                {
                    var error = Assert.ThrowsAny<IOException>(() => { using var attempt = DocumentFiles.OpenForRead(x); });
                    Assert.Equal(WorkspaceCatalogStore.ErrorMessage(error), status.Text);
                }
                Task Recent() => CallAsync(window, "OpenRecentAsync", new RecentFileEntry(x, encoding, SelectionStart: 2));
                var verify = block == "verify";
                var ui = SynchronizationContext.Current!;
                var hold = new HeldRead(ui, release.Task);
                using (var first = block == "open" ? BlockRead() : null)
                {
                    if (verify) hold.Install();
                    Task opening;
                    try
                    {
                        opening = command == "batch" ? CallAsync(window, "OpenPathsAsync", new[] { x }, false, encoding)
                            : CallAsync(window, "GuardAsync", (Func<Task>)Recent);
                    }
                    finally { SynchronizationContext.SetSynchronizationContext(ui); }
                    Assert.Same(target, Tab(window));
                    if (verify)
                    {
                        await HeadlessTests.WaitForAsync(() => hold.Queued);
                        Assert.False(opening.IsCompleted);
                    }
                    else
                    {
                        await opening;
                        if (first is not null) CheckError();
                    }
                    // A more recent choice may precede the failed read or just its Loaded handoff.
                    if (later == "select") await window.ReceivePathsAsync([y], activate: true);
                    if (later == "type")
                    {
                        Assert.True(neighbor.TextArea.IsFocused);
                        neighbor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Y" });
                        Assert.Equal("Ypeer", neighbor.Text);
                    }
                    if (verify)
                    {
                        using var second = BlockRead();
                        release.SetResult();
                        await opening;
                        CheckError();
                    }
                }
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var editor = Read<TextEditor>(target, "Editor");
                if (block != "ok") Assert.Same(original, editor);
                var bookmark = command == "recent" && block == "ok";
                Assert.Equal(bookmark ? 2 : 0, editor.CaretOffset);
                var choosePeer = later != "idle";
                Assert.Same(choosePeer ? peer : target, Tab(window));
                var focused = window.FocusManager!.GetFocusedElement();
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(Tab(window), "Saving") && !Read<bool>(Tab(window), "Dirty"));
                var expectedY = later == "type" ? "YZpeer" : choosePeer ? "Zpeer" : "peer";
                var expectedX = choosePeer ? "target" : bookmark ? "taZrget" : "Ztarget";
                Assert.Equal(System.Text.Encoding.ASCII.GetBytes(expectedY), await File.ReadAllBytesAsync(y));
                Assert.Equal(System.Text.Encoding.ASCII.GetBytes(expectedX), await File.ReadAllBytesAsync(x));
                Assert.Equal(expectedY, neighbor.Text);
                Assert.Equal(expectedX, editor.Text);
                Assert.Same(choosePeer ? neighbor.TextArea : editor.TextArea, focused);
            }
            finally
            {
                release.TrySetResult();
                await CloseAsync(window);
            }
        });
}

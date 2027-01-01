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
    [InlineData("idle")]
    [InlineData("early")]
    [InlineData("late")]
    [InlineData("peer")]
    [InlineData("return")]
    [InlineData("cancel")]
    [InlineData("cancel-peer")]
    [InlineData("cancel-handoff")]
    [InlineData("early", true)]
    [InlineData("late", true)]
    [InlineData("peer", true)]
    [InlineData("return", true)]
    [InlineData("early", true, true)]
    [InlineData("peer", true, true)]
    public Task HeaderHandoffFollowsOpeningTab(string order, bool split = false, bool paged = false) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "target.xml");
            var other = Path.Combine(profile, "other.xml");
            await File.WriteAllTextAsync(path, "target");
            await File.WriteAllTextAsync(other, "other");
            var window = await StartAsync(other);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LogView? log = null;
            try
            {
                await HeadlessTests.WaitForAsync(() => window.IsActive);
                var peer = Tab(window);
                var neighbor = Read<TextEditor>(peer, "Editor");
                neighbor.Select(0, 0);
                if (split) Invoke(window, "SplitGroup", Read<object>(peer, "Group"), Orientation.Horizontal);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var ui = SynchronizationContext.Current!;
                var hold = new HeldRead(ui, release.Task);
                Task opening;
                hold.Install();
                try { opening = CallAsync(window, "OpenSinglePathAsync", path, false, null, paged); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => hold.Queued);
                var tab = Tab(window);
                Assert.Equal(path, Read<string>(tab, "Path"));
                if (paged)
                {
                    log = Read<LogView>(tab, "Log");
                    Assert.False(log.InitialPageLoad.IsCompleted);
                }
                else
                {
                    Assert.True(Read<bool>(tab, "Loading"));
                    Assert.Null(Read<TextEditor?>(tab, "Editor"));
                }
                async Task ChooseAsync(object selected)
                {
                    var item = Read<TabItem>(selected, "Item");
                    var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, item);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Assert.Same(selected, Tab(window));
                }
                if (order is not ("idle" or "late"))
                {
                    await ChooseAsync(tab);
                    if (order is "peer" or "return") await ChooseAsync(peer);
                    if (order == "return") await ChooseAsync(tab);
                    if (order != "peer") Assert.True(Read<TabItem>(tab, "Item").IsFocused);
                }
                var cancelled = order is "cancel" or "cancel-peer" or "cancel-handoff";
                if (cancelled) Read<CancellationTokenSource>(tab, "LoadCancellation").Cancel();
                bool? headerAtRemoval = null;
                if (order is "cancel-peer" or "cancel-handoff")
                {
                    var header = Read<TabItem>(peer, "Item");
                    Read<TabItem>(tab, "Item").DetachedFromVisualTree += (_, _) => headerAtRemoval = header.IsFocused;
                    // Finish the cancelled open after the click, on either side of the peer's Loaded handoff.
                    if (order == "cancel-handoff")
                        header.PointerReleased += (_, _) => Dispatcher.UIThread.Post(release.SetResult, DispatcherPriority.Send);
                    await ChooseAsync(peer);
                    if (order == "cancel-peer")
                        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                }
                if (order != "cancel-handoff") release.SetResult();
                if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
                else await opening;
                if (log is not null) await log.InitialPageLoad;
                if (order == "late") await ChooseAsync(tab);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                if (order is "cancel-peer" or "cancel-handoff") Assert.Equal(order == "cancel-handoff", headerAtRemoval);
                var choosePeer = order == "peer" || cancelled;
                var target = cancelled ? null : log?.VisiblePageEditor ?? Read<TextEditor>(tab, "Editor");
                Assert.Same(choosePeer ? peer : tab, Tab(window));
                var owner = window.FocusManager!.GetFocusedElement();
                window.KeyTextInput("Z");
                Assert.Equal(choosePeer ? "Zother" : "other", neighbor.Text);
                if (target is not null) Assert.Equal(choosePeer ? "target" : "Ztarget", target.Text);
                Assert.Same(choosePeer ? neighbor.TextArea : target!.TextArea, owner);
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(Tab(window), "Saving") && !Read<bool>(Tab(window), "Dirty")
                    && (log is null || !log.HasPendingEdit && !log.IsWritingPage && log.VisiblePageEditor is not null));
                Assert.Equal(choosePeer ? "target"u8.ToArray() : "Ztarget"u8.ToArray(), await File.ReadAllBytesAsync(path));
                Assert.Equal(choosePeer ? "Zother"u8.ToArray() : "other"u8.ToArray(), await File.ReadAllBytesAsync(other));
            }
            finally
            {
                release.TrySetResult();
                if (log is not null)
                {
                    await HeadlessTests.WaitForAsync(() => !log.IsWritingPage);
                    log.DiscardPageEdits();
                }
                await CloseAsync(window);
            }
        });
}

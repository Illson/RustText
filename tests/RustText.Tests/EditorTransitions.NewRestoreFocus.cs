using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("once")]
    [InlineData("repeat")]
    [InlineData("repeated")]
    [InlineData("type-first")]
    [InlineData("type-last")]
    [InlineData("choose-peer")]
    [InlineData("next")]
    public Task RestoringNewTabFromSearch(string order) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "x.xml");
            var y = Path.Combine(profile, "y.xml");
            await File.WriteAllTextAsync(x, "one");
            await File.WriteAllTextAsync(y, "other");
            var window = await StartAsync(y);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var peer = Tab(window);
                var neighbor = Read<TextEditor>(peer, "Editor");
                var next = Path.Combine(profile, "next.xml");
                if (order == "next")
                {
                    await File.WriteAllTextAsync(next, "next");
                    await window.ReceivePathsAsync([next], activate: true);
                    await CallAsync(window, "CloseTabAsync", Tab(window));
                }
                await window.ReceivePathsAsync([x], activate: true);
                await CallAsync(window, "CloseTabAsync", Tab(window));
                var history = Assert.IsType<List<SessionTab>>(Field(window, "_closedTabs"));
                Assert.Equal(x, history.First().Path);
                await HeadlessTests.WaitForAsync(() => window.IsActive && ReferenceEquals(peer, Tab(window)));
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                neighbor.Select(0, 0);
                Press(window, Key.F, PhysicalKey.F);
                var query = Assert.IsType<TextBox>(Field(window, "_searchInput"));
                Assert.True(query.IsFocused);
                Assert.Empty(query.Text ?? "");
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
                    Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement()).RaiseEvent(key);
                    Assert.True(key.Handled);
                }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => hold.Queued);
                bool Restoring() => (int)Field(window, "_closedTabRestoreOperations")! != 0;
                var target = Tab(window);
                Assert.NotSame(peer, target);
                Assert.True(Restoring());
                Assert.True(Read<bool>(target, "Loading"));
                Assert.True(query.IsFocused);
                void Restore() => Press(window, Key.T, PhysicalKey.T, RawInputModifiers.Control | RawInputModifiers.Shift);
                if (order == "type-first") window.KeyTextInput("a");
                if (order == "choose-peer") await window.ReceivePathsAsync([y], activate: true);
                if (order is not ("once" or "next")) Restore();
                if (order == "repeated") Restore();
                if (order == "type-last") window.KeyTextInput("a");
                Assert.True(Restoring());
                Assert.Equal(x, history.First().Path);
                Assert.Same(order == "choose-peer" ? peer : target, Tab(window));
                release.SetResult();
                await HeadlessTests.WaitForAsync(() => !Restoring());
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var editor = Read<TextEditor>(target, "Editor");
                Assert.Equal("one", editor.Text);
                Assert.DoesNotContain(history, item => item.Path == x);
                if (order == "next")
                {
                    Assert.Equal(next, history.First().Path);
                    Restore();
                    await HeadlessTests.WaitForAsync(() => !Restoring());
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                    Assert.Empty(history);
                    Assert.Equal(next, Read<string>(Tab(window), "Path"));
                }
                var selected = Tab(window);
                var focused = window.FocusManager!.GetFocusedElement();
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(selected, "Saving"));
                var typed = order is "type-first" or "type-last";
                var chosePeer = order == "choose-peer";
                var expected = typed || chosePeer || order == "next" ? "one" : "Zone";
                var expectedY = chosePeer ? "Zother" : "other";
                var xBytes = await File.ReadAllBytesAsync(x);
                var yBytes = await File.ReadAllBytesAsync(y);
                Assert.Equal(typed ? "aZ" : "", query.Text ?? "");
                Assert.Equal(expected, editor.Text);
                Assert.Equal(expectedY, neighbor.Text);
                Assert.Equal(Encoding.UTF8.GetBytes(expected), xBytes);
                Assert.Equal(Encoding.UTF8.GetBytes(expectedY), yBytes);
                if (order == "next") Assert.Equal("Znext"u8.ToArray(), await File.ReadAllBytesAsync(next));
                else Assert.Same(chosePeer ? peer : target, selected);
                Assert.Same(typed ? query : Read<TextEditor>(selected, "Editor").TextArea, focused);
            }
            finally
            {
                release.TrySetResult();
                await HeadlessTests.WaitForAsync(() => (int)Field(window, "_closedTabRestoreOperations")! == 0);
                await CloseAsync(window);
            }
        });
}

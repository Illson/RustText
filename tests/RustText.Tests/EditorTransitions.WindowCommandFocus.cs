using System.Collections;
using System.Text;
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
    [InlineData(Key.G, PhysicalKey.G, "before")]
    [InlineData(Key.G, PhysicalKey.G, "after")]
    [InlineData(Key.J, PhysicalKey.J, "before")]
    [InlineData(Key.J, PhysicalKey.J, "after")]
    [InlineData(Key.S, PhysicalKey.S, "before")]
    [InlineData(Key.S, PhysicalKey.S, "after")]
    [InlineData(Key.T, PhysicalKey.T, "before")]
    [InlineData(Key.T, PhysicalKey.T, "input-first")]
    [InlineData(Key.G, PhysicalKey.G, "input-last")]
    [InlineData(Key.F, PhysicalKey.F, "before")]
    [InlineData(Key.H, PhysicalKey.H, "before")]
    [InlineData(Key.F3, PhysicalKey.F3, "before")]
    [InlineData(Key.F3, PhysicalKey.F3, "hit-before")]
    [InlineData(Key.F3, PhysicalKey.F3, "hit-after")]
    public Task WindowCommandDuringPageHandoff(Key key, PhysicalKey physical, string order) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var x = Path.Combine(profile, "right.xml");
            var y = Path.Combine(profile, "left.xml");
            await File.WriteAllTextAsync(x, "right");
            await File.WriteAllTextAsync(y, "left");
            var window = await StartAsync(y);
            LogView? log = null;
            try
            {
                var left = Tab(window);
                var other = Read<TextEditor>(left, "Editor");
                await CallAsync(window, "OpenSinglePathAsync", x, false, null, true);
                var right = Tab(window);
                log = Read<LogView>(right, "Log");
                await log.InitialPageLoad;
                var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
                Invoke(window, "SplitGroup", group, Orientation.Horizontal);
                await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var page = log.VisiblePageEditor!;
                var after = order is "after" or "hit-after";
                var hit = order is "hit-before" or "hit-after";
                if (hit)
                {
                    log.FocusSearch();
                    Assert.IsType<TextBox>(Field(log, "_searchBox")).Text = "r";
                    await log.NavigateMatchAsync(false);
                    Assert.Equal("r", page.SelectedText);
                }
                page.Select(0, 0);
                Assert.True(other.TextArea.Focus());
                other.Select(0, 0);
                Assert.Same(left, Tab(window));
                var opening = window.ReceivePathsAsync([x], activate: true);
                Assert.Same(right, Tab(window));
                Assert.True(other.TextArea.IsFocused);
                if (after)
                {
                    await opening;
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                }
                // KeyPress would run Loaded before the shortcut reaches the actual focus.
                InputElement Owner() => Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement());
                void Type() => Owner().RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Y" });
                Assert.Same(after ? page.TextArea : other.TextArea, Owner());
                if (order == "input-first") Type();
                var command = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical,
                    KeyModifiers = key switch
                    {
                        Key.J or Key.S or Key.T => KeyModifiers.Control | KeyModifiers.Shift,
                        Key.F3 => KeyModifiers.None,
                        _ => KeyModifiers.Control
                    }
                };
                Owner().RaiseEvent(command);
                Assert.True(command.Handled);
                if (order == "input-last") Type();
                await opening;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                if (hit) Assert.Equal("r", page.SelectedText);
                var selected = Tab(window);
                var focused = Owner();
                window.KeyTextInput("Z");
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving")
                    && !log.HasPendingEdit && !log.IsWritingPage && log.VisiblePageEditor is not null);
                var typed = order is "input-first" or "input-last";
                var query = key switch
                {
                    Key.F or Key.F3 when !hit => Assert.IsType<TextBox>(Field(log, "_searchBox")),
                    Key.H => Assert.IsType<TextBox>(Field(window, "_searchInput")),
                    _ => null
                };
                Assert.Equal(Encoding.UTF8.GetBytes(typed ? "YZleft" : "left"), await File.ReadAllBytesAsync(y));
                var expected = typed || query is not null ? "right" : hit ? "Zight" : "Zright";
                Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(x));
                Assert.Same(typed ? left : right, selected);
                Assert.Same(typed ? other.TextArea : query is not null ? query : page.TextArea, focused);
                if (query is not null) Assert.Equal("Z", query.Text);
            }
            finally
            {
                log?.DiscardPageEdits();
                await CloseAsync(window);
            }
        });
}

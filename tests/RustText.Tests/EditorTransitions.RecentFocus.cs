using System.Collections;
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
    [InlineData("select")]
    [InlineData("type")]
    public Task RecentFocusAtRestoredScroll(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "recent.json");
        var peer = Path.Combine(profile, "peer.xml");
        var text = "Ж🙂" + new string('\n', 100);
        await File.WriteAllTextAsync(path, text, System.Text.Encoding.Unicode);
        await File.WriteAllTextAsync(peer, "peer");
        var window = await StartAsync(path);
        try
        {
            var recent = Tab(window);
            var editor = Read<TextEditor>(recent, "Editor");
            await window.ReceivePathsAsync([peer], activate: true);
            var neighbor = Tab(window);
            var other = Read<TextEditor>(neighbor, "Editor");
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            Assert.Equal(0, editor.VerticalOffset);
            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            IInputElement? ownerAtScroll = null;
            scroll.PropertyChanged += (_, e) =>
            {
                if (e.Property == ScrollViewer.OffsetProperty && scroll.Offset.Y == 80)
                    ownerAtScroll = window.FocusManager?.GetFocusedElement();
            };

            await CallAsync(window, "OpenRecentAsync", new RecentFileEntry(path, null,
                SelectionStart: 2, SelectionLength: 4, Reversed: true, ScrollY: 80, SelectionUsesUtf8: true));
            Assert.Same(recent, Tab(window));
            Assert.True(other.TextArea.IsFocused);
            var choosePeer = action != "idle";
            if (action == "select") await window.ReceivePathsAsync([peer], activate: true);
            if (action == "type")
            {
                // KeyTextInput pumps Loaded first; route this input from the actual owner before delivery.
                var owner = Assert.IsAssignableFrom<InputElement>(window.FocusManager?.GetFocusedElement());
                owner.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Y" });
                Assert.Equal("Ypeer", other.Text);
                Assert.Same(neighbor, Tab(window));
            }
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

            var target = choosePeer ? other : editor;
            Assert.True(window.IsActive);
            Assert.Same(window, TopLevel.GetTopLevel(target.TextArea));
            Assert.Same(choosePeer ? neighbor : recent, Tab(window));
            Assert.True(target.TextArea.IsFocused);
            Assert.Equal("🙂", editor.SelectedText);
            window.KeyTextInput("Z");
            Assert.Equal(choosePeer ? text : "ЖZ" + text[3..], editor.Text);
            Assert.Equal(action == "type" ? "YZpeer" : choosePeer ? "Zpeer" : "peer", other.Text);
            Assert.Same(target.TextArea, ownerAtScroll);
        }
        finally { await CloseAsync(window); }
    });
}

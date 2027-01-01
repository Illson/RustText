using System.Collections;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RecentLogFocus(bool bookmark, bool reselectXml) => HeadlessTests.RunAsync(async profile =>
    {
        var xmlPath = Path.Combine(profile, "peer.xml");
        var logPath = Path.Combine(profile, "visible.log");
        const string page = "first\r\nsecond";
        await File.WriteAllTextAsync(xmlPath, "peer");
        await File.WriteAllTextAsync(logPath, page);
        var window = await StartAsync(xmlPath);
        try
        {
            var xml = Tab(window);
            var editor = Read<TextEditor>(xml, "Editor");
            await window.ReceivePathsAsync([logPath], activate: true);
            var tab = Tab(window);
            var original = Read<LogView>(tab, "Log");
            await original.InitialPageLoad;
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await window.ReceivePathsAsync([xmlPath], activate: true);
            await HeadlessTests.WaitForAsync(() => window.IsActive && original.VisibleLogText.IsEffectivelyVisible);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(xml, Tab(window));
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            Assert.Equal(0, original.CurrentOffset);
            var state = bookmark ? original.CaptureState() with { Offset = 7 } : null;

            var loaded = Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            await CallAsync(window, "OpenRecentAsync", new RecentFileEntry(logPath, null, ViewAsLog: true, Log: state));
            Assert.Same(tab, Tab(window));
            var log = Read<LogView>(tab, "Log");
            Assert.Equal(bookmark, !ReferenceEquals(original, log));
            // Make the newer choice before Loaded, not after the new page has settled.
            if (reselectXml)
            {
                var opening = window.ReceivePathsAsync([xmlPath], activate: true);
                Assert.Same(xml, Tab(window));
                Assert.False(loaded.GetTask().IsCompleted);
                await opening;
            }
            await log.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(window.IsActive);
            Assert.True(log.VisibleLogText.IsEffectivelyVisible);
            Assert.True(log.VisibleLogText.IsReadOnly);
            Assert.Equal(bookmark ? 7 : 0, log.CurrentOffset);
            Assert.Contains("second", log.VisibleLogText.Text);

            var selected = Tab(window);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            var dirty = Read<bool>(xml, "Dirty");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(xml, "Dirty") && !Read<bool>(xml, "Saving"));
            var xmlBytes = await File.ReadAllBytesAsync(xmlPath);
            var logBytes = await File.ReadAllBytesAsync(logPath);
            Assert.Equal("first\r\nsecond"u8.ToArray(), logBytes);
            if (!reselectXml && ReferenceEquals(tab, selected) && ReferenceEquals(editor.TextArea, focused)
                && dirty && xmlBytes.AsSpan().SequenceEqual("Zpeer"u8))
                Assert.Fail("Log selected but XML retained focus: Ctrl+S saved Zpeer to peer.xml");
            Assert.Equal(reselectXml ? "Zpeer"u8.ToArray() : "peer"u8.ToArray(), xmlBytes);
            Assert.Equal(reselectXml, dirty);
            Assert.Same(reselectXml ? xml : tab, selected);
            Assert.Same(reselectXml ? editor.TextArea : log.VisibleLogText, focused);
        }
        finally { await CloseAsync(window); }
    });
}

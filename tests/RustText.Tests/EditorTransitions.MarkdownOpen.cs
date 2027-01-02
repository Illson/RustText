using System.Collections;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task DeferredMarkdownRespectsNewOpen(bool markdownFirst, bool search) => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first.txt");
        var help = Path.Combine(profile, "help.md");
        var second = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        await File.WriteAllTextAsync(help, "# Help\n```\n" + string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", 1024)) + "```\n");
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, first, TextEncodingKind.Utf8), new(2, help, TextEncodingKind.Utf8)]));
        var window = await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var left = Tab(window);
            Assert.Equal(first, Read<string>(left, "Path"));
            Assert.True(Read<TextEditor>(left, "Editor").TextArea.Focus());
            var button = window.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "MarkdownMode");
            var markdown = button.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            var gate = (SemaphoreSlim)typeof(OpenedFileText).GetField("LargeDocumentGate",
                BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Task opening;
            await gate.WaitAsync();
            try
            {
                Assert.True(button.Focus(NavigationMethod.Tab));
                Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.None);
                Assert.False(markdown.IsSelected);
                Assert.False(Loaded());
                var ui = SynchronizationContext.Current!;
                var hold = new HeldRead(ui, release.Task);
                hold.Install();
                try { opening = window.ReceivePathsAsync([second], activate: true); }
                finally { SynchronizationContext.SetSynchronizationContext(ui); }
                await HeadlessTests.WaitForAsync(() => hold.Queued);
                Assert.False(opening.IsCompleted);
                Assert.Equal(2, ((IDictionary)Field(window, "_tabs")!).Count);
                Assert.Same(left, Tab(window));
                if (search) Press(window, Key.H, PhysicalKey.H);
                if (!markdownFirst)
                {
                    release.SetResult();
                    await opening;
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                    Assert.False(Loaded());
                }
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var beforeRelease = Path.GetFileName(Read<string>(Tab(window), "Path"));
            var beforeFocus = window.FocusManager!.GetFocusedElement()?.GetType().Name;
            if (markdownFirst)
            {
                Assert.False(opening.IsCompleted);
                release.SetResult();
                await opening;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
            var tabs = ((IDictionary)Field(window, "_tabs")!).Values.Cast<object>().ToArray();
            var added = tabs.Single(tab => Read<string>(tab, "Path") == second);
            var query = (TextBox)Field(window, "_searchInput")!;
            var selected = Read<string>(Tab(window), "Path");
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => tabs.All(tab => !Read<bool>(tab, "Saving")));
            var original = await File.ReadAllBytesAsync(first);
            var saved = await File.ReadAllBytesAsync(second);
            Assert.Multiple(
                () => Assert.True(selected == (search ? first : second),
                    $"First completion: {beforeRelease}/{beforeFocus}; final: {Path.GetFileName(selected)}/{focused?.GetType().Name}"),
                () => Assert.Same(search ? query : Read<TextEditor>(added, "Editor").TextArea, focused),
                () => Assert.Equal(search ? "Z" : "", query.Text ?? ""),
                () => Assert.Equal("first"u8.ToArray(), original),
                () => Assert.Equal(search ? "second"u8.ToArray() : "Zsecond"u8.ToArray(), saved));
        }
        finally
        {
            release.TrySetResult();
            foreach (var dialog in window.OwnedWindows.OfType<Window>().ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });
}

using System.Collections;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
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
                (var right, log) = await OpenSplitPageAsync(window, x);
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

    [Theory]
    [InlineData("idle")]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("clean")]
    [InlineData("escape")]
    [InlineData("replace")]
    [InlineData("peer")]
    [InlineData("reopen")]
    [InlineData("reopen-escape")]
    [InlineData("close-enter")]
    [InlineData("close-space")]
    public Task PageHandoffFromWindowSearch(string order) => HeadlessTests.RunAsync(async profile =>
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
            (var right, log) = await OpenSplitPageAsync(window, x);
            var page = log.VisiblePageEditor!;
            Assert.True(page.TextArea.Focus());
            page.Select(0, 0);
            if (order != "clean") window.KeyTextInput("A");
            Assert.Equal(order != "clean", log.HasPendingEdit);
            page.Select(0, 0);
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            Assert.Same(left, Tab(window));
            Press(window, Key.F, PhysicalKey.F);
            var global = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            var local = Assert.IsType<TextBox>(Field(log, "_searchBox"));
            Assert.True(global.IsFocused);
            await CallAsync(window, "OpenRecentAsync", new RecentFileEntry(x, null));
            Assert.Same(right, Tab(window));
            Assert.Same(log, Read<LogView>(right, "Log"));
            Assert.True(global.IsFocused);
            if (order is "after" or "reopen" or "reopen-escape" or "close-enter" or "close-space")
            {
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.True(page.TextArea.IsFocused);
                if (order != "after") Press(window, Key.H, PhysicalKey.H);
            }
            if (order is "close-enter" or "close-space")
            {
                var panel = window.FindControl<Border>("PanelHost")!;
                var close = panel.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "Закрыть поиск (Esc)");
                Assert.True(close.Focus(NavigationMethod.Tab));
                if (order == "close-enter") Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.None);
                else Press(window, Key.Space, PhysicalKey.Space, RawInputModifiers.None);
                Assert.False(panel.IsVisible);
            }
            // KeyPress would process the pending Loaded callback first.
            else if (order != "idle")
            {
                var (key, physical) = order switch
                {
                    "escape" or "reopen-escape" => (Key.Escape, PhysicalKey.Escape),
                    "replace" => (Key.H, PhysicalKey.H),
                    _ => (Key.F, PhysicalKey.F)
                };
                var command = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical,
                    KeyModifiers = key == Key.Escape ? KeyModifiers.None : KeyModifiers.Control
                };
                var sender = Assert.IsAssignableFrom<InputElement>(window.FocusManager?.GetFocusedElement());
                Assert.Same(order == "after" ? page.TextArea : (InputElement)global, sender);
                sender.RaiseEvent(command);
                Assert.True(command.Handled);
            }
            if (order == "peer") await window.ReceivePathsAsync([y], activate: true);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var focused = window.FocusManager?.GetFocusedElement();
            var selected = Tab(window);
            window.KeyTextInput("Z");
            var text = page.Text;
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !log.IsWritingPage
                && (order == "peer" || !log.HasPendingEdit) && log.VisiblePageEditor is not null);
            var expected = order switch { "clean" or "peer" => "right", "replace" => "Aright", _ => "ZAright" };
            Assert.Equal(Encoding.UTF8.GetBytes(order == "peer" ? "Zleft" : "left"), await File.ReadAllBytesAsync(y));
            Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(x));
            Assert.Equal(order == "peer" ? "Aright" : expected, text);
            Assert.Same(order == "peer" ? left : right, selected);
            var field = order switch { "clean" => local, "replace" => global, _ => null };
            Assert.Same(order == "peer" ? other.TextArea : field is not null ? (InputElement)field : page.TextArea, focused);
            if (field is not null) Assert.Equal("Z", field.Text);
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("percent", "idle")]
    [InlineData("percent", "next")]
    [InlineData("percent", "previous")]
    [InlineData("percent", "after")]
    [InlineData("percent", "empty")]
    [InlineData("percent", "input")]
    [InlineData("percent", "choose-query")]
    [InlineData("query", "idle")]
    [InlineData("query", "next")]
    [InlineData("query", "previous")]
    [InlineData("query", "after")]
    [InlineData("query", "empty")]
    [InlineData("query", "input")]
    [InlineData("query", "choose-query")]
    public Task LocalFieldDuringPageHandoff(string source, string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "page.xml");
        const string original = "right";
        await File.WriteAllTextAsync(path, original);
        var window = await StartAsync();
        LogView? log = null;
        try
        {
            await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
            var tab = Tab(window);
            log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is { } editor
                && TopLevel.GetTopLevel(editor.TextArea) == window);
            // Finish the initial open before choosing the source of the second handoff.
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var page = log.VisiblePageEditor!;
            var query = Assert.IsType<TextBox>(Field(log, "_searchBox"));
            var percent = Assert.IsType<TextBox>(Field(log, "_percentBox"));
            log.FocusSearch();
            var fromPercent = source == "percent";
            var match = fromPercent ? "ri" : "r";
            if (action != "empty")
            {
                query.Text = match;
                await log.NavigateMatchAsync(false);
                Assert.Equal(match, page.SelectedText);
            }
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            page.Select(0, 0);
            if (fromPercent) Assert.True(percent.Focus());
            var field = fromPercent ? percent : query;
            Assert.True(field.IsFocused);
            field.SelectAll();
            Assert.False(log.HasPendingEdit);
            await CallAsync(window, "OpenRecentAsync", new RecentFileEntry(path, null));
            Assert.Same(tab, Tab(window));
            Assert.Same(log, Read<LogView>(tab, "Log"));
            Assert.Same(page, log.VisiblePageEditor);
            InputElement Owner() => Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement());
            Assert.Same(field, Owner());
            if (action == "after")
            {
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.Same(page.TextArea, Owner());
            }
            // KeyPress would run Loaded before the shortcut reaches the actual focus.
            if (action == "input")
                Owner().RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = fromPercent ? "7" : "P" });
            else if (action != "idle")
            {
                var choose = action == "choose-query";
                var command = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = choose ? Key.F : Key.F3,
                    PhysicalKey = choose ? PhysicalKey.F : PhysicalKey.F3,
                    KeyModifiers = choose ? KeyModifiers.Control : action == "previous" ? KeyModifiers.Shift : KeyModifiers.None
                };
                Owner().RaiseEvent(command);
                Assert.True(command.Handled);
            }
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(tab, Tab(window));
            Assert.Same(page, log.VisiblePageEditor);
            var hit = action is "next" or "previous" or "after";
            Assert.Equal(hit ? match : "", page.SelectedText);
            var focused = Owner();
            window.KeyTextInput("Z");
            var percentText = percent.Text;
            var queryText = query.Text;
            var pageText = page.Text;
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !log.HasPendingEdit && !log.IsWritingPage && log.VisiblePageEditor is not null);
            var target = action switch { "input" => field, "empty" or "choose-query" => query, _ => null };
            var expected = hit ? "Z" + original[match.Length..] : target is null ? "Z" + original : original;
            Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
            Assert.Equal(expected, pageText);
            Assert.Same((InputElement?)target ?? page.TextArea, focused);
            Assert.Equal(target == percent ? "7Z" : "0", percentText);
            Assert.Equal(target != query ? match : action == "input" ? "PZ" : "Z", queryText);
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    private static async Task<(object Tab, LogView Log)> OpenSplitPageAsync(MainWindow window, string path)
    {
        await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
        var right = Tab(window);
        var log = Read<LogView>(right, "Log");
        await log.InitialPageLoad;
        var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
        Invoke(window, "SplitGroup", group, Orientation.Horizontal);
        await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        return (right, log);
    }
}

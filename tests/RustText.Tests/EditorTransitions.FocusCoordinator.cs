using System.Collections;
using Avalonia;
using Avalonia.Input.Raw;
using Avalonia.Controls;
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
    private static async Task<(LogView Log, TextBox Query)> OpenSplitQueryAsync(RustText.Demo.MainWindow window, string path)
    {
        await CallAsync(window, "OpenSinglePathAsync", path, false, null, true);
        var right = Tab(window);
        var log = Read<LogView>(right, "Log");
        await log.InitialPageLoad;
        var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
        Invoke(window, "SplitGroup", group, Orientation.Horizontal);
        await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        Press(window, Key.F, PhysicalKey.F);
        var query = Assert.IsType<TextBox>(Field(log, "_searchBox"));
        Assert.True(query.IsFocused);
        return (log, query);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DraftPageSaveKeepsTheCurrentKeyboardOwner(bool navigate)
        => CheckDraftReplacementAsync(navigate ? "left" : "idle", split: false);

    [Theory]
    [InlineData("percent", false)]
    [InlineData("idle", true)]
    [InlineData("percent", true)]
    [InlineData("percent-peer", true)]
    [InlineData("query", false)]
    [InlineData("query-before", false)]
    [InlineData("query-enter", true)]
    [InlineData("query-caret", false)]
    [InlineData("query-after", false)]
    [InlineData("query-input", false)]
    [InlineData("query-select", true)]
    [InlineData("percent-input", false)]
    [InlineData("percent-late", true)]
    [InlineData("global", true)]
    public Task DraftPageSaveFromLocalField(string action, bool split) => CheckDraftReplacementAsync(action, split);

    private static Task CheckDraftReplacementAsync(string action, bool split) => HeadlessTests.RunAsync(async profile =>
    {
        var percent = action is "percent" or "percent-peer" or "percent-input";
        var choosePeer = action == "percent-peer";
        var fromQuery = action.StartsWith("query", StringComparison.Ordinal) && action != "query-after";
        var path = Path.Combine(profile, "left.xml");
        if (split) await File.WriteAllTextAsync(path, "left");
        var window = split ? await StartAsync(path) : await StartAsync();
        var peer = split ? Tab(window) : null;
        var other = split ? Read<TextEditor>(peer!, "Editor") : null;
        other?.Select(0, 0);
        var tab = Invoke(window, "AddTab", null, null, true)!;
        try
        {
            var storage = (StorageService)typeof(MainWindow).GetProperty("SessionStorage", Private)!.GetValue(window)!;
            var saved = await storage.SaveClosedDraftAsync(new SessionTab(Read<long>(tab, "Id"), null, TextEncodingKind.Utf8)
                { DraftOffset = 0, DraftLogMode = false }, "right");
            Invoke(window, "SetDeferred", tab, saved);
            await CallAsync(window, "OpenDeferredTabAsync", tab);
            var log = Read<LogView>(tab, "Log");
            await log.InitialPageLoad;
            if (split)
            {
                var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
                Invoke(window, "SplitGroup", group, Orientation.Vertical);
            }
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = log.VisiblePageEditor!;
            if (fromQuery) Press(window, Key.F, PhysicalKey.F);
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            Assert.Equal("Жright", editor.Text);
            Assert.True(log.HasPendingEdit);
            var box = Assert.IsType<TextBox>(Field(log, "_percentBox"));
            var query = Assert.IsType<TextBox>(Field(log, "_searchBox"));
            if (fromQuery) Assert.True(query.Focus());
            if (action == "query-caret") window.KeyTextInput("right");
            if (percent)
            {
                Assert.True(box.IsEffectivelyVisible && box.IsEffectivelyEnabled && !box.IsReadOnly);
                var point = box.TranslatePoint(new Rect(box.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.True(box.IsFocused);
                box.SelectAll();
                window.KeyTextInput("42");
                Assert.Equal("42", box.Text);
                Assert.True(box.IsFocused && log.HasPendingEdit);
            }
            var gate = Read<SemaphoreSlim>(Field(window, "_workspace")!, "SaveGate");
            await gate.WaitAsync();
            try
            {
                Press(window, Key.S, PhysicalKey.S);
                Assert.True(log.IsWritingPage && editor.IsReadOnly);
                Assert.True(percent ? box.IsFocused : fromQuery ? query.IsFocused : editor.TextArea.IsFocused);
                if (action is "query-before" or "query-enter") window.KeyTextInput("right");
                if (action == "query-enter")
                {
                    Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.None);
                    Assert.True(Assert.IsType<bool>(Field(log, "_submitOnTick")));
                }
                if (action == "query-caret") Press(window, Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.None);
                if (action is "query-input" or "query-select")
                {
                    window.KeyTextInput("QX");
                    Assert.Equal("QX", query.Text);
                    if (action == "query-select")
                    {
                        query.SelectionStart = 1;
                        query.SelectionEnd = 2;
                    }
                }
                if (action is "percent-input" or "percent-late")
                {
                    Assert.True(box.Focus());
                    box.SelectAll();
                    window.KeyTextInput("7");
                    Assert.Equal("7", box.Text);
                }
                if (action == "global")
                {
                    Press(window, Key.H, PhysicalKey.H);
                    Assert.True(Assert.IsType<TextBox>(Field(window, "_searchInput")).IsFocused);
                }
                if (choosePeer)
                {
                    Assert.True(other!.TextArea.Focus());
                    Assert.Same(peer, Tab(window));
                    Assert.True(log.IsWritingPage);
                }
                if (action == "left")
                {
                    UseLocalBindings(editor);
                    Press(window, Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.None);
                    Assert.Equal(0, editor.CaretOffset);
                }
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => !log.IsWritingPage);
            var replacement = Read<LogView>(tab, "Log");
            Assert.NotSame(log, replacement);
            await replacement.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var current = replacement.VisiblePageEditor!;
            var offset = current.CaretOffset;
            Assert.Same(choosePeer ? peer : tab, Tab(window));
            if (action is "query-before" or "query-after" or "query-enter" or "query-caret")
            {
                if (action == "query-after")
                {
                    Press(window, Key.F, PhysicalKey.F);
                    window.KeyTextInput("right");
                }
                var boxAfter = Assert.IsType<TextBox>(Field(replacement, "_searchBox"));
                Assert.True(boxAfter.IsFocused);
                Assert.Equal("right", boxAfter.Text);
                var timer = Assert.IsType<DispatcherTimer>(Field(replacement, "_searchDebounce"));
                var results = Assert.IsType<StackPanel>(Field(replacement, "_searchResultButtons"));
                await HeadlessTests.WaitForAsync(() => !timer.IsEnabled && Field(replacement, "_searchCancellation") is null);
                if (action == "query-caret") Assert.Empty(results.Children);
                else
                {
                    Assert.True(Assert.Single(results.Children).IsEffectivelyVisible);
                    Assert.Equal("right", current.SelectedText);
                }
                Assert.True(boxAfter.IsFocused);
            }
            var owner = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Assert.Equal("Жright", await storage.LoadDraftAsync(Read<SessionTab>(tab, "Recovery"), fullEditor: true));
            if (split) Assert.Equal(choosePeer ? "Zleft" : "left", other!.Text);
            var (field, expected) = action switch
            {
                "global" => (Field(window, "_searchInput"), "Z"),
                "query-caret" => (Field(replacement, "_searchBox"), "righZt"),
                "query-before" or "query-after" or "query-enter" => (Field(replacement, "_searchBox"), "rightZ"),
                "query-input" => (Field(replacement, "_searchBox"), "QXZ"),
                "query-select" => (Field(replacement, "_searchBox"), "QZ"),
                "percent-input" or "percent-late" => (Field(replacement, "_percentBox"), "7Z"),
                _ => (null, null)
            };
            if (expected is not null)
            {
                Assert.Equal("Жright", current.Text);
                Assert.Same(field, owner);
                Assert.Equal(expected, Assert.IsType<TextBox>(field).Text);
                Assert.False(replacement.HasPendingEdit);
                return;
            }
            var target = (choosePeer ? other! : current).TextArea;
            Assert.Equal((choosePeer ? "Жright" : "Жright".Insert(offset, "Z"), (IInputElement?)target),
                (current.Text, owner));
            Assert.True(target.IsFocused);
            Assert.Equal(!choosePeer, replacement.HasPendingEdit);
        }
        finally
        {
            if (Read<LogView?>(tab, "Log") is { } log)
            {
                await HeadlessTests.WaitForAsync(() => !log.IsWritingPage);
                log.DiscardPageEdits();
            }
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("idle")]
    [InlineData("left")]
    [InlineData("click")]
    [InlineData("scroll")]
    [InlineData("peer-before")]
    [InlineData("peer-after")]
    [InlineData("reopen-page")]
    [InlineData("reopen-page-close")]
    public Task PageSaveKeepsTheCurrentKeyboardOwner(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var reopen = action is "reopen-page" or "reopen-page-close";
        var path = Path.Combine(profile, reopen ? "right.xml" : "right.log");
        var peer = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(path, "right");
        await File.WriteAllTextAsync(peer, "left");
        var window = await StartAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogView? log = null;
        try
        {
            var left = Tab(window);
            var other = Read<TextEditor>(left, "Editor");
            other.Select(0, 0);
            (log, _) = await OpenSplitQueryAsync(window, path);
            Press(window, Key.Escape, PhysicalKey.Escape, RawInputModifiers.None);
            var right = Tab(window);
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.IsFocused);
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(1, editor.CaretOffset);
            var pending = Read<IDictionary>(Field(window, "_workspace")!, "PendingSaves");
            var gate = (SemaphoreSlim)Field(Field(window, "_storage")!, "_recentGate")!;
            HeldRead? hold = null;
            void HoldReload(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != Visual.IsVisibleProperty || editor.IsVisible) return;
                editor.PropertyChanged -= HoldReload;
                hold = new HeldRead(SynchronizationContext.Current!, release.Task);
                hold.Install();
            }
            editor.PropertyChanged += HoldReload;
            await gate.WaitAsync();
            try
            {
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => pending.Contains(path));
                Assert.True(log.IsWritingPage && editor.IsReadOnly && editor.TextArea.IsFocused);
                Assert.Equal("Жright"u8.ToArray(), await File.ReadAllBytesAsync(path));
                if (reopen)
                {
                    var field = Assert.IsType<TextBox>(Field(log, "_percentBox"));
                    Assert.True(field.Focus());
                    var opening = window.ReceivePathsAsync([path], activate: true);
                    Assert.Same(right, Tab(window));
                    Assert.True(field.IsFocused && log.IsWritingPage);
                    if (action == "reopen-page-close") window.Close();
                    await opening;
                    Assert.Same(right, Tab(window));
                    Assert.True(window.IsVisible && log.IsWritingPage);
                }
                else if (action != "idle")
                {
                    var view = editor.TextArea.TextView;
                    var point = view.TranslatePoint(new Point(view.Bounds.Width / 2, 8), window)!.Value;
                    if (action == "click")
                    {
                        window.MouseDown(point, MouseButton.Left);
                        window.MouseUp(point, MouseButton.Left);
                        Assert.Equal(editor.Text.Length, editor.CaretOffset);
                    }
                    else if (action == "scroll") window.MouseWheel(point, new Vector(0, -1));
                    else
                    {
                        Assert.Equal(1, editor.CaretOffset);
                        UseLocalBindings(editor);
                        Press(window, Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.None);
                        Assert.Equal(0, editor.CaretOffset);
                    }
                }
                Assert.True(editor.TextArea.IsFocused);
                if (action == "peer-before") await window.ReceivePathsAsync([peer], activate: true);
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => hold?.Queued == true && !editor.IsVisible);
            if (action == "peer-after") await window.ReceivePathsAsync([peer], activate: true);
            release.SetResult();
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var choosePeer = action is "peer-before" or "peer-after";
            var owner = window.FocusManager!.GetFocusedElement();
            Assert.Same(choosePeer ? left : right, Tab(window));
            var offset = editor.CaretOffset;
            window.KeyTextInput("Z");
            var expected = choosePeer ? "Жright" : "Жright".Insert(offset, "Z");
            Assert.Equal(expected, editor.Text);
            Assert.Equal(choosePeer ? "Zleft" : "left", other.Text);
            Assert.Same(choosePeer ? other.TextArea : editor.TextArea, owner);
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !log.HasPendingEdit && editor.IsEffectivelyVisible);
            Assert.Equal(choosePeer ? "Zleft"u8.ToArray() : "left"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task EscapeDuringPageSave(bool beforeHide, bool choosePeer) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "right.log");
        var peer = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(path, "right");
        await File.WriteAllTextAsync(peer, "left");
        var window = await StartAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogView? log = null;
        try
        {
            var left = Tab(window);
            var other = Read<TextEditor>(left, "Editor");
            TextBox query;
            (log, query) = await OpenSplitQueryAsync(window, path);
            var right = Tab(window);
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("Ж");
            Assert.True(query.Focus());
            Assert.True(query.IsFocused);
            var pending = Read<IDictionary>(Field(window, "_workspace")!, "PendingSaves");
            var gate = (SemaphoreSlim)Field(Field(window, "_storage")!, "_recentGate")!;
            HeldRead? hold = null;
            void HoldReload(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != Avalonia.Visual.IsVisibleProperty || editor.IsVisible) return;
                editor.PropertyChanged -= HoldReload;
                hold = new HeldRead(SynchronizationContext.Current!, release.Task);
                hold.Install();
            }
            editor.PropertyChanged += HoldReload;
            await gate.WaitAsync();
            try
            {
                Press(window, Key.S, PhysicalKey.S);
                await HeadlessTests.WaitForAsync(() => pending.Contains(path));
                Assert.True(log.IsWritingPage);
                Assert.Equal("Жright"u8.ToArray(), await File.ReadAllBytesAsync(path));
                if (beforeHide)
                {
                    Press(window, Key.Escape, PhysicalKey.Escape, RawInputModifiers.None);
                    Assert.True(editor.TextArea.IsFocused);
                }
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => hold?.Queued == true && !editor.IsVisible);
            if (!beforeHide)
            {
                Assert.True(query.IsFocused);
                Press(window, Key.Escape, PhysicalKey.Escape, RawInputModifiers.None);
                Assert.True(log.VisibleLogText.IsFocused);
            }
            Assert.False(query.IsEffectivelyVisible);
            if (choosePeer) await window.ReceivePathsAsync([peer], activate: true);
            release.SetResult();
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(choosePeer ? left : right, Tab(window));
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            var dirty = log.HasPendingEdit;
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !log.HasPendingEdit && editor.IsEffectivelyVisible);
            Assert.Equal(choosePeer ? "Zleft"u8.ToArray() : "left"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            Assert.Equal(choosePeer ? "Жright"u8.ToArray() : "ЖZright"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Same(choosePeer ? other.TextArea : editor.TextArea, focused);
            Assert.Equal(!choosePeer, dirty);
        }
        finally
        {
            release.TrySetResult();
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task SaveFromQueryDuringXmlHandoff(bool beforeLoaded, bool pressControl) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "right.log");
        var peer = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(path, "right");
        await File.WriteAllTextAsync(peer, "left");
        var window = await StartAsync(peer);
        LogView? log = null;
        try
        {
            var left = Tab(window);
            var other = Read<TextEditor>(left, "Editor");
            UseLocalBindings(other);
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("L");
            Assert.True(Read<bool>(left, "Dirty"));
            TextBox query;
            (log, query) = await OpenSplitQueryAsync(window, path);
            var opening = window.ReceivePathsAsync([peer], activate: true);
            Assert.Same(left, Tab(window));
            Assert.True(query.IsFocused);
            if (!beforeLoaded) await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Same(beforeLoaded ? query : other.TextArea, window.FocusManager!.GetFocusedElement());

            // KeyPress drains Loaded. Route each key from the current focus without pumping the dispatcher.
            bool Down(Key key, PhysicalKey physical)
            {
                var input = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical, KeyModifiers = KeyModifiers.Control
                };
                Assert.IsAssignableFrom<InputElement>(window.FocusManager.GetFocusedElement()).RaiseEvent(input);
                return input.Handled;
            }
            if (pressControl) Down(Key.LeftCtrl, PhysicalKey.ControlLeft);
            Assert.True(Down(Key.S, PhysicalKey.S));
            Assert.Same(left, Tab(window));
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving"));
            Assert.Equal("Lleft"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            var focused = window.FocusManager.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving"));
            Assert.Equal("right"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Equal("LZleft"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            Assert.Same(other.TextArea, focused);
            Assert.Empty(query.Text ?? "");
            Assert.False(log.HasPendingEdit);
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("query", "caps")]
    [InlineData("percent", "caps")]
    [InlineData("query", "text")]
    [InlineData("query", "backspace")]
    [InlineData("query", "caret")]
    [InlineData("query", "idle")]
    [InlineData("query", "after")]
    [InlineData("percent", "text")]
    [InlineData("percent", "backspace")]
    [InlineData("percent", "caret")]
    [InlineData("percent", "idle")]
    [InlineData("percent", "after")]
    public Task LocalInputDuringXmlHandoff(string source, string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "right.log");
        var peer = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(path, "right");
        await File.WriteAllTextAsync(peer, "left");
        var window = await StartAsync(peer);
        LogView? log = null;
        try
        {
            var left = Tab(window);
            var other = Read<TextEditor>(left, "Editor");
            await HeadlessTests.WaitForAsync(() => window.IsActive && TopLevel.GetTopLevel(other.TextArea) == window);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("L");
            Assert.True(Read<bool>(left, "Dirty"));
            TextBox query;
            (log, query) = await OpenSplitQueryAsync(window, path);
            var right = Tab(window);
            var page = log.VisiblePageEditor!;
            Assert.True(page.TextArea.Focus());
            page.Select(0, 0);
            window.KeyTextInput("R");
            Assert.True(log.HasPendingEdit);
            var field = source == "query" ? query : Assert.IsType<TextBox>(Field(log, "_percentBox"));
            Assert.True(field.Focus());
            field.SelectAll();
            window.KeyTextInput("7");
            Assert.Equal("7", field.Text);
            Assert.Equal(1, field.CaretIndex);
            Assert.Same(right, Tab(window));

            var opening = window.ReceivePathsAsync([peer], activate: true);
            Assert.Same(left, Tab(window));
            Assert.Same(field, window.FocusManager!.GetFocusedElement());
            // Dispatch to the actual recipient before Loaded, without another focus change.
            if (action == "caps")
            {
                var toggle = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.CapsLock, PhysicalKey = PhysicalKey.CapsLock
                };
                field.RaiseEvent(toggle);
                Assert.False(toggle.Handled);
            }
            if (action == "text")
                field.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "P" });
            if (action is "backspace" or "caret")
            {
                var key = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = action == "backspace" ? Key.Back : Key.Left,
                    PhysicalKey = action == "backspace" ? PhysicalKey.Backspace : PhysicalKey.ArrowLeft
                };
                field.RaiseEvent(key);
                Assert.True(key.Handled);
                Assert.Equal(0, field.CaretIndex);
            }
            Assert.Equal(action switch { "text" => "7P", "backspace" => "", _ => "7" }, field.Text);
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (action == "after") window.KeyTextInput("P");
            var owner = window.FocusManager.GetFocusedElement();
            var selected = Tab(window);
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(left, "Saving") && !log.IsWritingPage && log.VisiblePageEditor is not null);
            var local = action is "text" or "backspace" or "caret";
            var xml = action == "after" ? "LPleft" : "Lleft";
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(local ? "left" : xml), await File.ReadAllBytesAsync(peer));
            Assert.Equal(local ? "Rright"u8.ToArray() : "right"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Same(local ? right : left, selected);
            Assert.Same(local ? (IInputElement)field : other.TextArea, owner);
            Assert.Equal(xml, other.Text);
            Assert.Equal(local, Read<bool>(left, "Dirty"));
            Assert.Equal(!local, log.HasPendingEdit);
        }
        finally
        {
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("once")]
    [InlineData("during")]
    [InlineData("after")]
    [InlineData("during-input")]
    public Task ReopenXmlFromSearch(string order) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "target.xml");
        var peer = Path.Combine(profile, "peer.xml");
        await File.WriteAllTextAsync(path, "target");
        await File.WriteAllTextAsync(peer, "peer");
        var window = await StartAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.True(query.IsFocused);
            var opening = window.ReceivePathsAsync([path], activate: true);
            var tab = Tab(window);
            var item = Read<TabItem>(tab, "Item");
            var hold = new HeldRead(SynchronizationContext.Current!, release.Task);
            // OpenPaths yields before replacing the waiting placeholder with the reading surface.
            item.PropertyChanged += HoldLoad;
            void HoldLoad(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != ContentControl.ContentProperty) return;
                item.PropertyChanged -= HoldLoad;
                hold.Install();
            }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            if (order is "during" or "during-input") await window.ReceivePathsAsync([path], activate: true);
            Assert.Same(tab, Tab(window));
            Assert.True(Read<bool>(tab, "Loading"));
            Assert.False(opening.IsCompleted);
            Assert.True(query.IsFocused);
            if (order == "during-input") window.KeyTextInput("a");
            release.SetResult();
            await opening;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (order == "after")
            {
                Assert.True(query.Focus());
                await window.ReceivePathsAsync([path], activate: true);
            }
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Select(0, 0);
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Saving"));
            var interrupted = order == "during-input";
            Assert.Equal(interrupted ? "aZ" : "", query.Text ?? "");
            Assert.Same(interrupted ? query : editor.TextArea, focused);
            Assert.Equal(interrupted ? "target"u8.ToArray() : "Ztarget"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Equal("peer"u8.ToArray(), await File.ReadAllBytesAsync(peer));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public Task BusyCloseSelectionKeepsSaveAndTypingTogether(bool beforeLoaded, bool editPeer = false) =>
        CheckBusyCloseAsync(beforeLoaded, editPeer);

    [Theory]
    [InlineData("once")]
    [InlineData("twice")]
    [InlineData("three")]
    [InlineData("after")]
    [InlineData("open-first")]
    [InlineData("choose-peer")]
    [InlineData("type-peer")]
    public Task BusyCloseWhileSelectionIsInTransit(string order) =>
        CheckBusyCloseAsync(beforeLoaded: true, editPeer: order == "type-peer", order);

    private static Task CheckBusyCloseAsync(bool beforeLoaded, bool editPeer, string? order = null) => HeadlessTests.RunAsync(async profile =>
    {
        var x = Path.Combine(profile, "x.xml");
        var y = Path.Combine(profile, "y.xml");
        await File.WriteAllTextAsync(x, "x");
        await File.WriteAllTextAsync(y, "y");
        var window = await StartAsync(x);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var busy = Tab(window);
            var target = Read<TextEditor>(busy, "Editor");
            await window.ReceivePathsAsync([y], activate: true);
            var peer = Tab(window);
            var other = Read<TextEditor>(peer, "Editor");
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(target.TextArea.Focus());
            target.Select(0, 0);
            window.KeyTextInput("X");
            var ui = SynchronizationContext.Current!;
            var hold = new HeldRead(ui, release.Task);
            hold.Install();
            Task saving;
            try { saving = CallAsync(window, "SaveAsync", false); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("Y");
            Assert.Same(peer, Tab(window));
            Task? opening = null;
            if (order == "open-first") opening = window.ReceivePathsAsync([x], activate: true);
            else window.Close();
            Assert.Same(busy, Tab(window));
            Assert.True(other.TextArea.IsFocused);
            if (!beforeLoaded || order == "after")
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (order is null)
            {
                Assert.Equal(beforeLoaded, other.TextArea.IsFocused);
                // Headless KeyPress drains Loaded first. Route the key directly from the actual focus.
                var save = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, PhysicalKey = PhysicalKey.S, KeyModifiers = KeyModifiers.Control
                };
                Assert.IsAssignableFrom<InputElement>(window.FocusManager!.GetFocusedElement()).RaiseEvent(save);
                Assert.True(save.Handled);
                Assert.True(Read<bool>(busy, "Saving"));
                Assert.False(Read<bool>(peer, "Saving"));
            }
            else if (order != "once")
            {
                Assert.Equal(order != "after", other.TextArea.IsFocused);
                window.Close();
                if (order == "three") window.Close();
                Assert.Same(busy, Tab(window));
                if (order == "choose-peer") await window.ReceivePathsAsync([y], activate: true);
                if (opening is not null) await opening;
            }
            if (editPeer)
            {
                Assert.True(other.TextArea.IsFocused);
                other.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "P" });
                Assert.Equal("YPy", other.Text);
            }
            release.SetResult();
            await saving;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal("Xx"u8.ToArray(), await File.ReadAllBytesAsync(x));
            var focused = window.FocusManager!.GetFocusedElement();
            window.KeyTextInput("Z");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(busy, "Saving") && !Read<bool>(peer, "Saving"));
            var savedX = await File.ReadAllBytesAsync(x);
            var savedY = await File.ReadAllBytesAsync(y);
            var toPeer = editPeer || order == "choose-peer";
            var expectedY = editPeer ? "YPZy" : "YZy";
            Assert.Equal(toPeer ? System.Text.Encoding.UTF8.GetBytes(expectedY) : "y"u8.ToArray(), savedY);
            Assert.Equal(toPeer ? "Xx"u8.ToArray() : "XZx"u8.ToArray(), savedX);
            Assert.Equal(toPeer ? expectedY : "Yy", other.Text);
            Assert.Equal(toPeer ? "Xx" : "XZx", target.Text);
            Assert.Same(toPeer ? peer : busy, Tab(window));
            Assert.Same((toPeer ? other : target).TextArea, focused);
            Assert.True((toPeer ? other : target).TextArea.IsFocused);
            Assert.Equal(!toPeer, Read<bool>(peer, "Dirty"));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("idle")]
    [InlineData("cancel")]
    [InlineData("input")]
    [InlineData("query-again")]
    [InlineData("query-click")]
    [InlineData("replace-again")]
    [InlineData("selection")]
    [InlineData("deactivate")]
    [InlineData("idle", true)]
    [InlineData("input", true)]
    [InlineData("hidden", true)]
    [InlineData("disabled", true)]
    public Task OpenFocusRespectsLatestIntent(string interrupt, bool paged = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "left.xml");
        await File.WriteAllTextAsync(path, "left");
        var peer = Path.Combine(profile, "peer.xml");
        await File.WriteAllTextAsync(peer, "peer");
        var window = await StartAsync(peer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogView? log = null;
        try
        {
            await HeadlessTests.WaitForAsync(() => window.IsActive);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var previous = Tab(window);
            var editor = Read<TextEditor>(previous, "Editor");
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);

            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.True(query.IsFocused);
            var ui = SynchronizationContext.Current!;
            var hold = new HeldRead(ui, release.Task);
            Task opening;
            hold.Install();
            try { opening = CallAsync(window, "OpenSinglePathAsync", path, false, null, paged); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            var tab = Tab(window);
            Assert.NotSame(previous, tab);
            if (paged)
            {
                log = Read<LogView>(tab, "Log");
                Assert.False(log.InitialPageLoad.IsCompleted);
            }
            else Assert.False(opening.IsCompleted);
            if (interrupt == "input")
            {
                window.KeyTextInput("a");
                Assert.Equal("a", query.Text);
            }
            else if (interrupt == "query-click")
            {
                var point = query.TranslatePoint(new Rect(query.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            else if (interrupt == "query-again") Press(window, Key.F, PhysicalKey.F);
            else if (interrupt == "replace-again") Press(window, Key.H, PhysicalKey.H);
            else if (interrupt == "selection")
            {
                Invoke(window, "Select", previous);
                Assert.Same(previous, Tab(window));
                Invoke(window, "Select", tab);
            }
            else if (interrupt == "cancel") Read<CancellationTokenSource>(tab, "LoadCancellation").Cancel();
            else if (interrupt == "hidden") log!.IsVisible = false;
            else if (interrupt == "disabled") log!.IsEnabled = false;
            else if (interrupt == "deactivate")
            {
                // Headless does not deactivate the previous window when another is shown.
                Read<Action>(window.PlatformImpl!, "Deactivated")();
                Assert.False(window.IsActive);
                Read<Action>(window.PlatformImpl!, "Activated")();
                Assert.True(window.IsActive);
            }
            Assert.True(query.IsFocused);
            release.SetResult();
            if (interrupt == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
                Assert.Same(previous, Tab(window));
                tab = previous;
            }
            else await opening;
            if (log is not null) await log.InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var focused = window.FocusManager!.GetFocusedElement();
            if (log is not null)
            {
                log.IsVisible = log.IsEnabled = true;
                window.UpdateLayout();
            }
            var target = log?.VisiblePageEditor ?? Read<TextEditor>(tab, "Editor");
            if (interrupt == "idle") target.Select(0, 0);
            else target.Document.Insert(0, "Z");
            window.KeyTextInput("b");
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Dirty") && !Read<bool>(tab, "Saving")
                && (log is null || !log.HasPendingEdit && !log.IsWritingPage && log.VisiblePageEditor is not null));
            var expected = interrupt switch { "idle" => "bleft", "cancel" => "left", _ => "Zleft" };
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
            Assert.Equal(interrupt == "cancel" ? "Zpeer"u8.ToArray() : "peer"u8.ToArray(), await File.ReadAllBytesAsync(peer));
            Assert.Same(interrupt == "idle" ? target.TextArea : query, focused);
            Assert.Equal(interrupt switch { "idle" => "", "input" => "ab", _ => "b" }, query.Text ?? "");
        }
        finally
        {
            release.TrySetResult();
            log?.DiscardPageEdits();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LocalQueryTraversalResolvesFirstInputBeforeSave(bool typeFirst) =>
        CheckLocalQueryAsync(typeFirst, useTab: false, deactivate: false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task LocalQueryTabAcrossActivation(bool typeFirst, bool deactivate) =>
        CheckLocalQueryAsync(typeFirst, useTab: true, deactivate);

    [Fact]
    public Task UnhandledKeyDoesNotCompleteTraversal() =>
        CheckLocalQueryAsync(typeFirst: false, useTab: true, deactivate: false, toggle: true);

    private static Task CheckLocalQueryAsync(
        bool typeFirst, bool useTab, bool deactivate, bool toggle = false) => HeadlessTests.RunAsync(async profile =>
    {
        var left = Path.Combine(profile, "left.xml");
        var right = Path.Combine(profile, "right.log");
        await File.WriteAllTextAsync(left, "left");
        await File.WriteAllTextAsync(right, "right");
        var window = await StartAsync(left);
        LogView? log = null;
        try
        {
            var peer = Tab(window);
            await CallAsync(window, "OpenSinglePathAsync", right, false, null, true);
            var page = Tab(window);
            log = Read<LogView>(page, "Log");
            await log.InitialPageLoad;
            var group = Assert.Single(((IEnumerable)Invoke(window, "Groups", [null])!).Cast<object>());
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            await HeadlessTests.WaitForAsync(() => window.IsActive && log.VisiblePageEditor is not null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Press(window, Key.F, PhysicalKey.F);
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            var editor = log.VisiblePageEditor!;
            Assert.True(editor.TextArea.Focus());
            editor.Select(0, 0);
            window.KeyTextInput("P");
            Assert.True(log.HasPendingEdit);
            var other = Read<TextEditor>(peer, "Editor");
            Assert.True(other.TextArea.Focus());
            other.Select(0, 0);
            window.KeyTextInput("L");
            Assert.True(Read<bool>(peer, "Dirty"));
            if (useTab)
            {
                Press(window, Key.H, PhysicalKey.H);
                for (var i = 0; i < 50 && !query.IsFocused; i++)
                    Press(window, Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
                Assert.True(query.IsFocused);
            }
            else Assert.True(query.Focus(NavigationMethod.Tab));
            Assert.Same(peer, Tab(window));
            if (deactivate)
            {
                Read<Action>(window.PlatformImpl!, "Deactivated")();
                Assert.False(window.IsActive);
                Read<Action>(window.PlatformImpl!, "Activated")();
                Assert.True(window.IsActive);
                Assert.True(query.IsFocused);
                Assert.Same(peer, Tab(window));
            }
            if (toggle)
            {
                Press(window, Key.CapsLock, PhysicalKey.CapsLock, RawInputModifiers.None);
                Assert.True(query.IsFocused);
                Assert.Same(peer, Tab(window));
            }
            if (typeFirst)
            {
                window.KeyTextInput("x");
                Assert.Equal("x", query.Text);
                Assert.Same(page, Tab(window));
            }
            Press(window, Key.S, PhysicalKey.S);
            Assert.Same(page, Tab(window));
            await HeadlessTests.WaitForAsync(() => log.StatusText.StartsWith("Страница сохранена.", StringComparison.Ordinal));
            Assert.True(editor.TextArea.IsFocused);
            window.KeyTextInput("Z");
            Assert.Equal("PZright", editor.Text);
            Assert.Equal("Lleft", other.Text);
            Assert.True(Read<bool>(peer, "Dirty"));
            Assert.Equal("left"u8.ToArray(), await File.ReadAllBytesAsync(left));
            Assert.Equal("Pright"u8.ToArray(), await File.ReadAllBytesAsync(right));
        }
        finally
        {
            log?.DiscardPageEdits();
            await HeadlessTests.WaitForAsync(() => !Read<bool>(Tab(window), "Saving"));
            await CloseAsync(window);
        }
    });
}

using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SearchPanelLayoutReviewTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, 12)]
    [InlineData(false, 48)]
    [InlineData(true, 48)]
    public Task ClosingLevelFilterKeepsTextInNarrowEditor(bool replace, int fontSize) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "ordinary.log");
        await File.WriteAllLinesAsync(path, Enumerable.Repeat("Error hit", 160));
        var window = new MainWindow([path]) { Width = 650, Height = 360 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tab = Assert.Single(Tabs(window));
            await Property<LogView>(tab, "Log").InitialPageLoad;
            await (Task)Call(window, "ToggleLogModeAsync", tab)!;
            Split(window, Orientation.Horizontal);
            Call(window, "Select", tab);
            SetColumnWidth(window, tab, 120);
            Call(window, "ShowEditorLevelFilter", tab);
            var filter = Property<EditorLogFilter>(tab, "EditorLogFilter");
            filter.PanelControl.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => filter.SourceLines?.Count == 160);
            Call(window, "ResizeText", fontSize - 12d);
            window.UpdateLayout();
            if (replace) Press(window, Key.H);
            else
            {
                var close = Assert.Single(filter.PanelControl.GetVisualDescendants().OfType<Button>(),
                    b => AutomationProperties.GetName(b) == "Сбросить и закрыть фильтр уровней");
                close.BringIntoView();
                await ClickButtonAsync(window, close);
            }
            Assert.Null(Property<EditorLogFilter?>(tab, "EditorLogFilter"));
            var editor = Property<DocumentEditor>(tab, "Editor");
            Assert.Equal(fontSize, editor.FontSize);
            Assert.False(editor.IsReadOnly);
            foreach (var width in new[] { 120, 159, 160, 161, 320, 120 })
            {
                SetColumnWidth(window, tab, width);
                var view = editor.TextArea.TextView;
                Assert.True(view.IsEffectivelyVisible && view.Bounds.Width > 0 && view.Bounds.Height > 0,
                    $"Column {width}: empty viewport {view.Bounds}");
                view.EnsureVisualLines();
                var line = view.VisualLines[0].TextLines[0];
                Assert.True(view.Bounds.Width >= line.Width && line.Width > 0 && view.Bounds.Height >= line.Height);
                if (width == 320) Assert.True(Property<Control>(tab, "MinimapDock").IsEffectivelyVisible);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    [InlineData(120, 6)]
    [InlineData(120, 8)]
    [InlineData(120, 11)]
    [InlineData(120, 12)]
    [InlineData(180, 12)]
    [InlineData(120, 36)]
    [InlineData(120, 36, true)]
    [InlineData(120, 36, false, true)]
    [InlineData(109, 36, true, true)]
    [InlineData(117, 36, true, true)]
    [InlineData(320, 36, true)]
    [InlineData(160)]
    [InlineData(180)]
    [InlineData(220)]
    [InlineData(240)]
    public Task StackedFilterKeepsTextVisibleDuringReplaceInAnotherGroup(int width, int zoom = 0,
        bool settings = false, bool toolbar = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "ordinary.log");
        var other = Path.Combine(profile, "other.txt");
        var lines = Enumerable.Range(1, 80).Select(i => $"Error hit {i}").ToArray();
        await File.WriteAllLinesAsync(path, lines);
        await File.WriteAllLinesAsync(other, Enumerable.Repeat("plain hit", 80));
        if (toolbar) await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
        var window = new MainWindow([path, other]) { Width = 650, Height = 360 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tab = Tabs(window).Single(t => Property<string>(t, "Path") == path);
            var editorTab = Tabs(window).Single(t => t != tab);
            Split(window, Orientation.Vertical);
            Call(window, "Select", tab);
            await (Task)Call(window, "ToggleLogModeAsync", tab)!;
            var nested = width > 0;
            if (nested) Call(window, "SplitGroup", Property<object>(tab, "Group"), Orientation.Horizontal);
            Call(window, "Select", tab);
            if (nested) SetColumnWidth(window, tab, width);
            Call(window, "ShowEditorLevelFilter", tab);
            var filter = Property<EditorLogFilter>(tab, "EditorLogFilter");
            filter.PanelControl.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => filter.SourceLines?.Count == 80);
            Call(window, "Select", editorTab);
            Press(window, Key.H);
            Field<TextBox>(window, "_searchInput").Text = "hit";
            var results = Field<ListBox>(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80 && results.Bounds.Height > 0);
            if (settings)
            {
                var changing = (Task)Call(window, "ShowSettingsAsync")!;
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
                var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
                dialog.UpdateLayout();
                T Setting<T>(string id) where T : Control => Assert.Single(dialog.GetVisualDescendants().OfType<T>(),
                    c => AutomationProperties.GetAutomationId(c) == id);
                Setting<TextBox>("SettingsFontSize").Text = (12 + zoom).ToString();
                await ClickButtonAsync(dialog, Setting<Button>("SettingsSave"));
                await changing;
            }
            else
            {
                for (var i = 0; i < zoom; i++) Call(window, "ResizeText", 1d);
            }
            AssertLineAndResult("Projection");
            // Keep Replace active in the peer group: a mouse click would move focus and restart search.
            if (zoom == 36) await ResizeWithReplaceAsync("Projection");
            filter.PanelControl.SetLevels(LogLevel.All);
            AssertLineAndResult("Source");
            if (zoom == 36) await ResizeWithReplaceAsync("Source");
            filter.PanelControl.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => filter.SourceLines?.Count == 80);
            if (zoom > 0)
            {
                window.UpdateLayout();
                var all = Field<Button>(filter.PanelControl, "_toggleAll");
                all.BringIntoView();
                await ClickButtonAsync(window, all);
                Assert.False(filter.IsFiltering);
                filter.PanelControl.SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => filter.SourceLines?.Count == 80);
            }
            var view = filter.VisibleEditor.TextArea.TextView;
            Call(window, "CloseSearchPanel");
            if (nested) SetColumnWidth(window, tab, 320);
            window.Height = 850;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 850);
            window.UpdateLayout();
            Assert.True(view.Bounds.Height >= view.DefaultLineHeight && filter.PanelControl.Bounds.Width >= view.Bounds.Width);

            async Task ResizeWithReplaceAsync(string phase)
            {
                foreach (var height in new[] { 450, 600, 650, 850, 360 })
                {
                    window.Height = height;
                    await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
                    AssertLineAndResult($"{phase} at {height}");
                }
            }

            void AssertLineAndResult(string phase)
            {
                window.UpdateLayout();
                Assert.Equal(12d + zoom, filter.VisibleEditor.FontSize);
                var text = filter.VisibleEditor.TextArea.TextView;
                Assert.True(text.IsEffectivelyVisible && text.Bounds.Width > 0 && text.Bounds.Height > 0,
                    $"{phase}: empty viewport {text.Bounds}");
                text.EnsureVisualLines();
                var line = text.VisualLines[0].TextLines[0];
                var hit = Assert.IsType<ListBoxItem>(results.ContainerFromIndex(0));
                var scroll = Assert.Single(results.GetVisualDescendants().OfType<ScrollViewer>());
                var controls = filter.PanelControl.FindAncestorOfType<ScrollViewer>()!;
                Assert.True(line.Width > 0 && text.Bounds.Width >= line.Width && text.Bounds.Height >= line.Height,
                    $"{phase}: viewport {text.Bounds}, line {line.Width}×{line.Height}, filter {controls.Viewport}, results {scroll.Viewport}");
                Assert.True(results.IsEffectivelyVisible && hit.Bounds.Height > 0 && scroll.Viewport.Height >= hit.Bounds.Height);
                Assert.True(filter.PanelControl.IsEffectivelyVisible && controls.Viewport.Width > 0 && controls.Viewport.Height > 0);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MaximizedFindLeavesAFullLineOfTheFilteredProjection(bool narrow) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "ordinary.log");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 80).SelectMany(i =>
            new[] { $"Error needle {i}", $"Info needle {i}" }));
        var window = new MainWindow([path]) { Width = narrow ? 650 : 1080, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tab = Tabs(window).Single();
            await (Task)Call(window, "ToggleLogModeAsync", tab)!;
            var source = Property<DocumentEditor>(tab, "Editor");
            if (narrow) Split(window, Orientation.Horizontal);
            Call(window, "Select", tab);
            Call(window, "ShowEditorLevelFilter", tab);
            var filter = Property<EditorLogFilter>(tab, "EditorLogFilter");
            filter.PanelControl.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => filter.SourceLines?.Count == 80);
            Assert.False(source.IsVisible);
            Assert.NotSame(source, filter.VisibleEditor);
            Assert.DoesNotContain("Info", filter.VisibleEditor.Text);
            window.UpdateLayout();
            if (narrow)
                Assert.True(filter.PanelControl.Bounds.Height > 40, $"Filter did not wrap: {filter.PanelControl.Bounds}");

            Press(window, Key.F);
            Field<TextBox>(window, "_searchInput").Text = "needle";
            var results = Field<ListBox>(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80 && results.Bounds.Height > 0);
            var grip = SearchGrip(window.FindControl<Border>("PanelHost")!);
            var originalHeight = results.Bounds.Height;
            Drag(window, grip, -70);
            Assert.True(results.Bounds.Height >= originalHeight + 60);
            Drag(window, grip, -700);
            AssertFullLine();
            if (narrow)
            {
                window.Height = 360;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Size == new Size(650, 360));
                window.UpdateLayout();
                AssertFullLine();
            }

            void AssertFullLine()
            {
                var view = filter.VisibleEditor.TextArea.TextView;
                Assert.True(view.IsEffectivelyVisible && view.Bounds.Height >= view.DefaultLineHeight,
                    $"Projection {view.Bounds}, line {view.DefaultLineHeight}, filter {filter.PanelControl.Bounds}, results {results.Bounds}");
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public Task StackedLogAndReplaceKeepBothResultsAndLogTextVisible(bool logFirst, bool nested) => HeadlessTests.RunAsync(async profile =>
    {
        var logPath = Path.Combine(profile, "local.log");
        var editorPath = Path.Combine(profile, "editor.txt");
        var lines = Enumerable.Range(1, 80).Select(i => nested ? $"hit row {i:D6}" : $"hit {i}").ToArray();
        await File.WriteAllLinesAsync(logPath, lines);
        await File.WriteAllLinesAsync(editorPath, lines);
        var window = new MainWindow([logPath, editorPath]) { Width = 650, Height = 360 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tabs = Tabs(window);
            var logTab = tabs.Single(t => Property<string>(t, "Path") == logPath);
            var editorTab = tabs.Single(t => t != logTab);
            var log = Property<LogView>(logTab, "Log");
            await log.InitialPageLoad;
            Split(window, Orientation.Vertical);
            if (nested)
            {
                Call(window, "Select", logTab);
                Call(window, "SplitGroup", Property<object>(logTab, "Group"), Orientation.Horizontal);
            }
            window.UpdateLayout();
            Assert.Equal(new Size(650, 360), window.Bounds.Size);
            var localHits = Field<StackPanel>(log, "_searchResultButtons");
            var globalHits = Field<ListBox>(window, "_searchResults");
            if (logFirst)
            {
                await OpenLocalAsync(useButton: false);
                await OpenGlobalAsync();
            }
            else
            {
                await OpenGlobalAsync();
                await OpenLocalAsync(useButton: true);
                Call(window, "Select", editorTab);
                await HeadlessTests.WaitForAsync(() => globalHits.ItemCount == 80);
            }
            window.UpdateLayout();
            Assert.True(globalHits.IsEffectivelyVisible);
            var globalHit = Assert.IsType<ListBoxItem>(globalHits.ContainerFromIndex(0));
            var globalScroll = Assert.Single(globalHits.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(globalScroll.Viewport.Height >= globalHit.Bounds.Height && globalHit.Bounds.Height > 0);
            var logText = log.VisibleLogText;
            var textViewport = Assert.Single(logText.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
            var textLine = Assert.Single(logText.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
            var hit = localHits.Children[0];
            var localScroll = Assert.Single(log.GetVisualDescendants().OfType<ScrollViewer>(), v => v.Content == localHits);
            var hitTop = hit.TranslatePoint(default, log)!.Value.Y;
            var textTop = logText.TranslatePoint(default, log)!.Value.Y;
            Assert.True(textLine.Length >= lines[0].Length && textViewport.Height >= textLine.Height && textViewport.Width >= textLine.Width
                && hit.Bounds.Height > 0 && localScroll.Viewport.Height >= hit.Bounds.Height && hitTop >= 0
                && hitTop + hit.Bounds.Height <= log.Bounds.Height && textTop >= 0
                && textTop + logText.Bounds.Height <= log.Bounds.Height,
                $"Log {log.Bounds}, text {logText.Bounds} at {textTop}, viewport {textViewport}, line {textLine.Length} chars / {textLine.Width}×{textLine.Height}, hit {hit.Bounds} at {hitTop}, global {globalHits.Bounds}");
            if (nested)
            {
                Assert.InRange(log.Bounds.Width, 1, 330);
                Assert.InRange(log.Bounds.Height, 1, 99);
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                log.SetFont(null, 14);
                window.UpdateLayout();
                Assert.Equal(0, Field<ScrollViewer>(log, "_lineGutterScrollViewer").Width);
                var zoomedLine = Assert.Single(logText.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
                Assert.True(zoomedLine.Length >= lines[0].Length,
                    $"Text {logText.Bounds}, line {zoomedLine.Length} chars / {zoomedLine.Width} DIP");
                var input = Field<TextBox>(log, "_searchBox");
                var inputViewport = Assert.Single(input.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
                var inputLine = Assert.Single(input.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
                var commands = input.FindAncestorOfType<ScrollViewer>()!;
                var inputLeft = input.TranslatePoint(default, commands)!.Value.X;
                Assert.True(inputViewport.Width >= inputLine.Width && inputLine.Length == input.Text!.Length
                    && inputLeft >= 0 && inputLeft + input.Bounds.Width <= commands.Viewport.Width + 1,
                    $"Local input {input.Bounds} at {inputLeft}, commands {commands.Viewport}, query viewport {inputViewport}, line {inputLine.Length} chars / {inputLine.Width} DIP");
            }
            logText.ClearSelection();
            var point = Center(window, hit);
            Assert.True(window.InputHitTest(point) is Visual target && (target == hit || hit.IsVisualAncestorOf(target)));
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => logText.SelectedText == "hit");

            // Return to the regular stacked layout without resetting the local query or hit list.
            Call(window, "CloseSearchPanel");
            var regularSize = nested ? new Size(1050, 1000) : new Size(650, 850);
            window.Width = regularSize.Width;
            window.Height = regularSize.Height;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Size == regularSize);
            window.UpdateLayout();
            if (nested)
            {
                var gutter = Field<ScrollViewer>(log, "_lineGutterScrollViewer");
                var restored = gutter.Width;
                log.SetFont(null, 14);
                Assert.True(restored > 0);
                Assert.Equal(restored, gutter.Width);
            }
            var grip = SearchGrip(log);
            Assert.True(grip.IsEffectivelyVisible);
            Assert.Equal("hit", Field<TextBox>(log, "_searchBox").Text);
            var initial = localScroll.Bounds.Height;
            Drag(window, grip, -45);
            Assert.True(localScroll.Bounds.Height >= initial + 40,
                $"Log after resize: {log.Bounds}; result list: {initial} → {localScroll.Bounds.Height}");

            async Task OpenGlobalAsync()
            {
                Call(window, "Select", editorTab);
                Press(window, Key.H);
                Assert.True(Field<TextBox>(window, "_replacement").IsVisible);
                Field<TextBox>(window, "_searchInput").Text = "hit";
                await HeadlessTests.WaitForAsync(() => globalHits.ItemCount == 80);
            }

            async Task OpenLocalAsync(bool useButton)
            {
                Call(window, "Select", logTab);
                if (useButton)
                {
                    var button = Field<Button>(log, "_openSearchButton");
                    window.UpdateLayout();
                    button.BringIntoView();
                    await HeadlessTests.WaitForAsync(() => IsOverButton(Center(window, button)));
                    var point = Center(window, button);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);

                    bool IsOverButton(Point point) => window.InputHitTest(point) is Visual target
                        && (target == button || button.IsVisualAncestorOf(target));
                }
                else Press(window, Key.F);
                var input = Field<TextBox>(log, "_searchBox");
                Assert.True(input.IsFocused, $"Local search: {input.IsEffectivelyVisible}; focus: {window.FocusManager?.GetFocusedElement()}");
                input.Text = "hit";
                await HeadlessTests.WaitForAsync(() => localHits.Children.Count >= 5);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ShortLogPaneKeepsCancelOrStopSaveClickableWithoutSearch(bool saving) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "editable.log");
        const string original = "original line\n";
        const string edited = "edited line\n";
        await File.WriteAllTextAsync(path, original);
        var publishing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new LogView(path, state: new LogTabState(AutoRefresh: false, EditPages: saving), draftName: saving ? "Draft" : null)
        {
            CommitDraftPage = async (_, _, _, _, token) =>
            {
                publishing.SetResult(token);
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        var window = new Window { Width = 320, Height = 90, Content = log };
        window.Show();
        Task? save = null;
        try
        {
            await log.InitialPageLoad;
            if (!saving) await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", Private)!.Invoke(log, null)!;
            window.UpdateLayout();
            var editor = Assert.IsType<AvaloniaEdit.TextEditor>(log.VisiblePageEditor);
            editor.Text = edited;
            Assert.True(log.HasPendingEdit);
            if (saving)
            {
                save = log.SavePageEditAsync();
                await HeadlessTests.WaitForAsync(() => publishing.Task.IsCompleted);
                Assert.False(save.IsCompleted);
            }
            window.UpdateLayout();
            Assert.InRange(log.Bounds.Height, 1, 99);
            Assert.False(log.CaptureState().SearchVisible);
            var button = Field<Button>(log, "_cancelPageButton");
            Assert.Equal(saving ? "Остановить сохранение" : "Отменить", button.Content);
            await ClickButtonAsync(window, button);

            if (save is not null)
            {
                Assert.True((await publishing.Task).IsCancellationRequested);
                await save;
                Assert.False(log.IsWritingPage);
                Assert.True(log.HasPendingEdit);
                Assert.Equal(edited, editor.Text);
                Assert.False(editor.IsReadOnly);
                Assert.Empty(Directory.EnumerateFiles(profile, ".rusttext-page-*.pending"));
            }
            else
            {
                await HeadlessTests.WaitForAsync(() => log.IsReadOnly && log.VisibleLogText.Text == "original line");
                Assert.False(log.HasPendingEdit);
            }
            Assert.Equal(original, await File.ReadAllTextAsync(path));

            window.Width = 850;
            window.Height = 400;
            await HeadlessTests.WaitForAsync(() => log.Bounds.Size == new Size(850, 400));
            if (!saving) await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", Private)!.Invoke(log, null)!;
            Assert.Equal("Отменить", button.Content);
            await ClickButtonAsync(window, button);
            await HeadlessTests.WaitForAsync(() => !log.HasPendingEdit && (saving ? editor.Text == original : log.IsReadOnly));
        }
        finally
        {
            log.Dispose();
            if (save is not null) await save;
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(120)]
    [InlineData(180)]
    [InlineData(259)]
    [InlineData(260)]
    [InlineData(320)]
    [InlineData(360)]
    [InlineData(400)]
    [InlineData(500)]
    [InlineData(320, 850)]
    [InlineData(120, 850)]
    [InlineData(120, 900)]
    [InlineData(180, 850)]
    public Task LocalLogQueryStaysReadableBesideReplace(int width, int expanded = 600) => WithLogBesideReplaceAsync(width, async (window, log) =>
    {
        var input = Field<TextBox>(log, "_searchBox");
        var commands = input.FindAncestorOfType<ScrollViewer>()!;
        foreach (var height in new[] { 360, expanded })
        {
            window.Height = height;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
            window.UpdateLayout();
            Assert.Equal("row", input.Text);
            var viewport = Assert.Single(input.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
            var line = Assert.Single(input.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
            var x = input.TranslatePoint(default, commands)!.Value.X;
            Assert.True(viewport.Width >= line.Width && line.Width > 0 && viewport.Height >= line.Height
                && x >= 0 && x + input.Bounds.Width <= commands.Viewport.Width + 1,
                $"Log {log.Bounds}, commands {commands.Viewport}, query {input.Bounds}, viewport {viewport}, line {line.Width}×{line.Height}");
        }

        var close = commands.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "×"));
        close.BringIntoView();
        window.UpdateLayout();
        var left = close.TranslatePoint(default, commands)!.Value.X;
        Assert.True(left >= 0 && left + close.Bounds.Width <= commands.Viewport.Width + 1,
            $"Log {log.Bounds}, commands {commands.Viewport}, close {close.Bounds} at {left}");
        await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center(window, close)) is Visual hit && (hit == close || close.IsVisualAncestorOf(hit)));
        var point = Center(window, close);
        var results = Field<ListBox>(window, "_searchResults");
        var host = window.FindControl<Border>("PanelHost")!;
        var hostHeight = host.Bounds.Height;
        var before = results.Bounds.Height;
        window.MouseDown(point, MouseButton.Left);
        window.UpdateLayout();
        var pressed = Center(window, close);
        window.MouseUp(point, MouseButton.Left);
        window.UpdateLayout();
        Assert.Equal(point.X, pressed.X, 3);
        Assert.Equal(point.Y, pressed.Y, 3);
        Assert.False(input.IsEffectivelyVisible);
        Assert.True(results.IsEffectivelyVisible && results.Bounds.Height < before);
        Assert.True(host.Bounds.Height < hostHeight);
    });

    [Fact]
    public Task ResizingAcrossTabActionWrapSettlesWithOneEditorLine() =>
        WithLocalSearchAsync(120, "row", async (window, log, peer) =>
        {
            var tab = Tabs(window).Single(t => Property<LogView?>(t, "Log") == log);
            await (Task)Call(window, "ToggleLogModeAsync", tab)!;
            var editor = Property<DocumentEditor>(tab, "Editor");
            Call(window, "ResizeText", 36d);
            await OpenReplaceAsync(window, peer);
            var tabs = editor.FindAncestorOfType<WorkspaceTabs>()!;
            var changes = 0;
            tabs.SizeChanged += (_, _) => changes++;
            foreach (var height in new[] { 850, 360, 550, 590, 600, 629, 630, 631, 600, 360 })
            {
                changes = 0;
                window.Height = height;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
                window.UpdateLayout();
                var view = editor.TextArea.TextView;
                Assert.True(view.Bounds.Width > 0 && view.Bounds.Height > 0);
                view.EnsureVisualLines();
                var line = view.VisualLines[0].TextLines[0];
                // A stale header can leave the layout cycling between two sizes.
                Assert.True(view.Bounds.Height >= line.Height && changes < 10,
                    $"Window {height}: {changes} resizes, viewport {view.Bounds}, line {line.Height}");
            }
        }, toolbar: true);

    [Fact]
    public Task ToolbarLeavesRoomForBothSearchesAtMaximumZoom() =>
        WithLocalSearchAsync(120, "row", async (window, log, peer) =>
        {
            Call(window, "ResizeText", 36d);
            await OpenReplaceAsync(window, peer);
            var results = Field<ListBox>(window, "_searchResults");
            var query = Field<TextBox>(window, "_searchInput");
            var commands = query.FindAncestorOfType<ScrollViewer>()!;
            var local = Field<StackPanel>(log, "_searchResultButtons");
            var hit = Assert.IsType<ListBoxItem>(results.ContainerFromIndex(0));
            foreach (var height in new[] { 360, 380, 420, 600, 360 })
            {
                window.Height = height;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
                window.UpdateLayout();
                var box = log.VisibleLogText;
                var viewport = Assert.Single(box.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
                var line = Assert.Single(box.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
                Assert.True(viewport.Height >= line.Height && line.Height > 0 && viewport.Width >= line.Width,
                    $"Window {height}: viewport {viewport}, line {line.Width}×{line.Height}");
                Assert.True(local.FindAncestorOfType<ScrollViewer>()!.Viewport.Height >= local.Children[0].Bounds.Height);
                Assert.True(Assert.Single(results.GetVisualDescendants().OfType<ScrollViewer>()).Viewport.Height >= hit.Bounds.Height);
                Assert.True(commands.Viewport.Height >= query.Bounds.Height && query.Bounds.Width > 0);
            }
            var toggle = Assert.Single(commands.GetVisualDescendants().OfType<Button>(),
                b => AutomationProperties.GetName(b) == "Скрыть список результатов");
            toggle.BringIntoView();
            await ClickButtonAsync(window, toggle);
            Assert.False(results.IsVisible);
            await ClickButtonAsync(window, toggle);
            Assert.True(results.IsVisible);
        }, toolbar: true);

    [Theory]
    [InlineData(120, 880, 930, 1264, 1314)]
    [InlineData(180, 830, 880, 1042, 1092)]
    [InlineData(320, 768, 818, 922, 972)]
    [InlineData(500, 768, 818, 864, 914)]
    public Task ZoomedLogKeepsOneLineBesideReplace(int width, int sourceAt12, int sourceAt48,
        int filteredAt12, int filteredAt48) => WithLogBesideReplaceAsync(width, async (window, log) =>
    {
        await ResizeAsync(12, sourceAt12);
        for (var size = 13; size <= 48; size++)
        {
            Call(window, "ResizeText", 1d);
            CheckLine(size);
        }
        await ResizeAsync(48, sourceAt48);
        Call(window, "ResizeText", -36d);
        CheckLine(12);
        Assert.Equal(6, log.VisibleLogText.Padding.Top);

        log.OpenInlineLevelFilter();
        Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Other);
        await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text?.Contains("row") == true
            && Field<StackPanel>(log, "_searchResultButtons").Children.Count > 0);
        Assert.Same(Field<TextBox>(log, "_filteredLogText"), log.VisibleLogText);
        await ResizeAsync(12, filteredAt12);
        Call(window, "ResizeText", 36d);
        await ResizeAsync(48, filteredAt48);

        window.Height = filteredAt48;
        await HeadlessTests.WaitForAsync(() => window.Bounds.Height == filteredAt48);
        CheckLine(48);
        var first = Assert.IsType<Button>(Field<StackPanel>(log, "_searchResultButtons").Children[0]);
        log.VisibleLogText.ClearSelection();
        await ClickButtonAsync(window, first);
        await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "row");

        async Task ResizeAsync(int size, int transition)
        {
            // Straddle the return of the log toolbars in both directions. The filter delays it.
            var heights = new[] { 600, 850, 900, transition - 1, transition, transition + 1, 1500 }.Order().ToArray();
            foreach (var height in heights.Concat(heights.Reverse().Skip(1)).Append(360))
            {
                window.Height = height;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
                CheckLine(size);
                Assert.Equal(height >= transition, Field<Button>(log, "_openSearchButton").IsEffectivelyVisible);
            }
        }

        void CheckLine(int size)
        {
            window.UpdateLayout();
            var text = log.VisibleLogText;
            Assert.Equal(size, text.FontSize);
            var viewport = Assert.Single(text.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
            var line = Assert.Single(text.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
            var results = Field<ListBox>(window, "_searchResults");
            var hit = Assert.IsType<ListBoxItem>(results.ContainerFromIndex(0));
            var local = Field<StackPanel>(log, "_searchResultButtons");
            var localScroll = local.FindAncestorOfType<ScrollViewer>()!;
            var input = Field<TextBox>(log, "_searchBox");
            var commands = input.FindAncestorOfType<ScrollViewer>()!;
            Assert.True(commands.Viewport.Height >= input.Bounds.Height && input.Bounds.Height > 0,
                $"Log {log.Bounds}, commands {commands.Viewport}, query {input.Bounds}");
            Assert.True(text.Bounds.Y >= 0 && viewport.Width >= line.Width && line.Width > 0 && line.Height > 0 && viewport.Height >= line.Height,
                $"Font {size}, window {window.Bounds}, log {log.Bounds}, text {text.Bounds}, viewport {viewport}, line {line.Width}×{line.Height}, commands {commands.Viewport}, local {localScroll.Viewport}, global {results.Bounds}");
            Assert.True(localScroll.Viewport.Height >= local.Children[0].Bounds.Height && local.Children[0].Bounds.Height > 0,
                $"Font {size}, log {log.Bounds}, local {localScroll.Viewport}, hit {local.Children[0].Bounds}");
            Assert.True(Assert.Single(results.GetVisualDescendants().OfType<ScrollViewer>()).Viewport.Height >= hit.Bounds.Height && hit.Bounds.Height > 0);
        }
    });

    [Theory]
    [InlineData(120, false, true)]
    [InlineData(120, false, false)]
    [InlineData(320, true, false)]
    [InlineData(320, false, true)]
    [InlineData(320, true, true)]
    public Task ClosedLogSearchLeavesALineBesideReplace(int width, bool filtered, bool escapeFirst) =>
        WithLocalSearchAsync(width, "row long enough to scroll", async (window, log, peer) =>
        {
            if (!escapeFirst) await OpenReplaceAsync(window, peer);
            var input = Field<TextBox>(log, "_searchBox");
            var filter = Field<LogLevelFilterPanel>(log, "_levelFilter");
            if (filtered)
            {
                log.OpenInlineLevelFilter();
                filter.SetLevels(LogLevel.Other);
                await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text?.Contains("row") == true
                    && Field<StackPanel>(log, "_searchResultButtons").Children.Count > 0);
            }
            await ResizeAsync(600);
            Assert.True(input.IsEffectivelyVisible);
            if (escapeFirst)
            {
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                CheckLine();
                await OpenReplaceAsync(window, peer);
            }
            else
            {
                var close = input.FindAncestorOfType<ScrollViewer>()!.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "Закрыть поиск (Esc)");
                close.BringIntoView();
                await ClickButtonAsync(window, close);
            }
            CheckLine();
            Call(window, "ResizeText", 36d);
            foreach (var height in new[] { 600, 850, 1500, 360, 600 })
            {
                await ResizeAsync(height);
                CheckLine();
            }
            log.WordWrap = false;
            CheckLine();
            await ResizeAsync(360);
            CheckLine();
            await ResizeAsync(600);
            filter.SetLevels(LogLevel.All);
            CheckLine();
            var open = Field<Button>(log, "_openSearchButton");
            open.BringIntoView();
            await ClickButtonAsync(window, open);
            Assert.True(input.IsFocused);

            async Task ResizeAsync(int height)
            {
                window.Height = height;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
                window.UpdateLayout();
            }

            void CheckLine()
            {
                window.UpdateLayout();
                Assert.False(input.IsEffectivelyVisible);
                var box = log.VisibleLogText;
                var viewport = Assert.Single(box.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
                var line = Assert.Single(box.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
                var content = Field<Grid>(log, "_contentViewport");
                Assert.True(box.Bounds.Y >= 0 && content.Bounds.Height >= line.Height && viewport.Height >= line.Height
                    && viewport.Width > 0 && line.Height > 0,
                    $"Log {log.Bounds}, content {content.Bounds}, text {box.Bounds}, viewport {viewport}, line {line.Height}");
            }
        });

    [Fact]
    public Task MaximizedLogSearchLeavesAnEditablePageLine() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "page.log");
        await File.WriteAllLinesAsync(path, Enumerable.Repeat("row", 80));
        var window = new MainWindow([path]) { Width = 840, Height = 690 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            await ClickButtonAsync(window, Field<Button>(log, "_editPageButton"));
            await HeadlessTests.WaitForAsync(() => log.VisiblePageEditor is not null);
            for (var size = 12; size < 48; size++) Call(window, "ResizeText", 1d);
            await SearchPageAsync(window, log);
            var results = Field<StackPanel>(log, "_searchResultButtons").FindAncestorOfType<ScrollViewer>()!;
            var before = results.Viewport.Height;
            var grip = SearchGrip(log);
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center(window, grip)) is Visual target
                && (target == grip || grip.IsVisualAncestorOf(target)));
            Drag(window, grip, -800);
            Assert.True(results.Viewport.Height > before);
            AssertPageLine(window, log);
            await TypeAndCancelAsync(window, log);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(120, true)]
    [InlineData(120, false)]
    [InlineData(180, false)]
    [InlineData(180, true)]
    public Task NarrowPageEditorKeepsInputBesideReplace(int width, bool zoomFirst) =>
        WithLocalSearchAsync(320, "row long enough to scroll", async (window, log, peer) =>
        {
            var tab = Tabs(window).Single(t => Property<LogView?>(t, "Log") == log);
            log.CloseSearch();
            if (zoomFirst)
            {
                window.Height = 1050;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 1050);
                SetColumnWidth(window, tab, width);
                Call(window, "ResizeText", 36d);
            }
            var edit = Field<Button>(log, "_editPageButton");
            window.UpdateLayout();
            edit.BringIntoView();
            await ClickButtonAsync(window, edit);
            await HeadlessTests.WaitForAsync(() => log.VisiblePageEditor is not null);
            if (!zoomFirst)
            {
                Call(window, "ResizeText", 36d);
                SetColumnWidth(window, tab, width);
            }
            window.Height = 600;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 600);
            await SearchPageAsync(window, log);
            await OpenReplaceAsync(window, peer);
            foreach (var column in new[] { width, 320, width })
            {
                SetColumnWidth(window, tab, column);
                Assert.Equal(column, log.Bounds.Width);
                var input = Field<TextBox>(log, "_searchBox");
                var query = Assert.Single(input.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
                var viewport = Assert.Single(input.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
                Assert.True(viewport.Width >= query.Width && query.Width > 0, $"Query {query.Width}, viewport {viewport}");
                Assert.True(Field<ListBox>(window, "_searchResults").ItemCount > 0);
                AssertPageLine(window, log);
                log.WordWrap = false;
                AssertPageLine(window, log);
                log.WordWrap = true;
            }
            window.Height = 360;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 360);
            AssertPageLine(window, log);
            window.Height = 600;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 600);
            if (zoomFirst) Assert.True(log.CloseSearch());
            AssertPageLine(window, log);
            await TypeAndCancelAsync(window, log);
        }, toolbar: true);

    [Theory]
    [InlineData("monospace", 120)]
    [InlineData("jetbrains_mono", 120)]
    [InlineData("jetbrains_mono", 180)]
    [InlineData("jetbrains_mono", 120, true)]
    public Task OpenLevelFilterKeepsTypedGlyphAndCaretAfterReturningToSource(string font, int width, bool zoomFirst = false) =>
        WithLocalSearchAtSizeAsync(width, "Error row word", async (window, log, peer) =>
        {
            var tab = Tabs(window).Single(t => Property<LogView?>(t, "Log") == log);
            Assert.True(log.CloseSearch());
            if (zoomFirst)
            {
                Call(window, "Select", peer);
                Call(window, "SplitGroup", Property<object>(peer, "Group"), Orientation.Horizontal);
                SetColumnWidth(window, peer, 180);
                Call(window, "Select", tab);
                SetColumnWidth(window, tab, width);
            }
            await (Task)Call(window, "ToggleLogModeAsync", tab)!;
            var editor = Property<DocumentEditor>(tab, "Editor");
            var original = editor.Text;
            var spacing = editor.Options.LineHeightFactor;
            Call(window, "ShowEditorLevelFilter", tab);
            var filter = Property<EditorLogFilter>(tab, "EditorLogFilter");
            filter.PanelControl.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => filter.SourceLines?.Count == 80);
            filter.PanelControl.SetLevels(LogLevel.All);
            if (!zoomFirst) Call(window, "ResizeText", 36d);
            Assert.True(editor.WordWrap);
            Assert.Equal(48, editor.FontSize);
            window.UpdateLayout();
            Assert.Equal(width, editor.FindAncestorOfType<WorkspaceTabs>()!.Bounds.Width);
            editor.TextArea.Focus();
            Press(window, Key.F);
            Assert.True(Field<TextBox>(window, "_searchInput").IsFocused);
            window.KeyTextInput("row");
            var results = Field<ListBox>(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80);
            editor.TextArea.Focus();
            editor.Select(0, 0);
            editor.CaretOffset = 0;
            editor.TextArea.Caret.BringCaretToView();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var view = editor.TextArea.TextView;
            Assert.Equal(default, view.ScrollOffset);
            try
            {
                window.KeyTextInput("Ж");
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                await HeadlessTests.WaitForAsync(() => results.ItemCount == 80);
                window.UpdateLayout();
                Assert.StartsWith("ЖError", editor.Text);
                Assert.Equal(1, editor.CaretOffset);
                Assert.True(editor.TextArea.IsFocused && filter.PanelControl.IsEffectivelyVisible);
                view.EnsureVisualLines();
                var line = view.VisualLines[0].TextLines[0];
                var cell = line.GetDistanceFromCharacterHit(new(0, 1));
                var caret = editor.TextArea.Caret.CalculateCaretRectangle().Translate(-view.ScrollOffset);
                Assert.True(view.ScrollOffset == default && cell > 0 && view.Bounds.Width >= 2 * cell
                    && view.Bounds.Height >= Math.Max(line.Height, view.DefaultLineHeight)
                    && new Rect(view.Bounds.Size).Contains(caret),
                    $"Viewport {view.Bounds}, cell {cell}×{line.Height}, spacing {view.DefaultLineHeight}, caret {caret}, offset {view.ScrollOffset}");
                Assert.Equal(1, view.VisualLines[0].FirstDocumentLine.LineNumber);
                await ClickControlAsync(window, Assert.IsType<ListBoxItem>(results.ContainerFromIndex(0)));
                await HeadlessTests.WaitForAsync(() => editor.SelectedText == "row");
            }
            finally { editor.Undo(); }
            Assert.Equal(original, editor.Text);
            window.Height = 850;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == 850);
            window.UpdateLayout();
            Assert.Equal(spacing, editor.Options.LineHeightFactor);
        }, toolbar: true, font: font, wrap: true, fontSize: zoomFirst ? 48 : null);

    [Theory]
    [InlineData("monospace", 120, false)]
    [InlineData("jetbrains_mono", 120, true)]
    [InlineData("jetbrains_mono", 180, false)]
    [InlineData("jetbrains_mono", 120, true, true)]
    [InlineData("jetbrains_mono", 120, false, true)]
    [InlineData("jetbrains_mono", 120, true, false, 1)]
    [InlineData("jetbrains_mono", 120, false, true, 1)]
    [InlineData("monospace", 120, false, true, 2)]
    public Task CompactPageKeepsTypedGlyphAndBothSearches(string font, int width, bool replaceFirst,
        bool splitPeer = false, int scrollingHeaders = 0) =>
        WithLocalSearchAsync(320, "row word\tsecond", async (window, log, peer) =>
        {
            var tab = Tabs(window).Single(t => Property<LogView?>(t, "Log") == log);
            var path = Property<string>(tab, "Path");
            var original = await File.ReadAllTextAsync(path);
            var local = Field<StackPanel>(log, "_searchResultButtons");
            var global = Field<ListBox>(window, "_searchResults");
            var input = Field<TextBox>(log, "_searchBox");
            Assert.True(log.CloseSearch());
            input.Text = "";
            await ResizeAsync(900);
            await ClickButtonAsync(window, Field<Button>(log, "_editPageButton"));
            await HeadlessTests.WaitForAsync(() => log.VisiblePageEditor is not null && !Field<bool>(log, "_busy"));
            var editor = log.VisiblePageEditor!;
            if (scrollingHeaders > 0)
            {
                Call(window, "NewTab", "");
                Call(window, "Select", tab);
            }
            if (splitPeer)
            {
                Call(window, "Select", peer);
                Call(window, "SplitGroup", Property<object>(peer, "Group"), Orientation.Horizontal);
                Call(window, "Select", peer);
                if (scrollingHeaders == 2)
                {
                    Call(window, "NewTab", "");
                    Call(window, "Select", peer);
                }
                SetColumnWidth(window, peer, 180);
                if (!replaceFirst) Call(window, "Select", tab);
            }
            if (replaceFirst)
            {
                await OpenReplaceAsync(window, peer);
                var open = Field<Button>(log, "_openSearchButton");
                open.BringIntoView();
                await ClickButtonAsync(window, open);
                Assert.True(input.IsFocused);
                window.KeyTextInput("row");
            }
            else await SearchPageAsync(window, log);
            await HeadlessTests.WaitForAsync(() => local.Children.Count > 0 && editor.SelectedText == "row");
            if (replaceFirst) Call(window, "Select", peer);
            else await OpenReplaceAsync(window, peer);
            await HeadlessTests.WaitForAsync(() => global.ItemCount == 80);
            SetColumnWidth(window, tab, width);
            Call(window, "ResizeText", 36d);
            Assert.True(log.WordWrap);
            var peerEditor = Property<DocumentEditor>(peer, "Editor");
            var heights = splitPeer ? new[] { 360, 361, 383, 384, 385, 400, 385, 384, 383, 361, 360 } : [360, 400, 360];
            foreach (var height in heights)
            {
                await ResizeAsync(height);
                AssertBothSearches($"Window {height}");
            }

            void AssertBothSearches(string phase)
            {
                Assert.Equal(width, log.Bounds.Width);
                if (scrollingHeaders > 0) Assert.True(log.FindAncestorOfType<WorkspaceTabs>()!.HeaderViewport!.ScrollBarMaximum.X > 0);
                if (scrollingHeaders == 2) Assert.True(peerEditor.FindAncestorOfType<WorkspaceTabs>()!.HeaderViewport!.ScrollBarMaximum.X > 0);
                AssertPageLine(window, log);
                var query = Assert.Single(input.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
                Assert.True(Assert.Single(input.GetVisualDescendants().OfType<ScrollViewer>()).Viewport.Width >= query.Width);
                var hit = Assert.IsType<ListBoxItem>(global.ContainerFromIndex(0));
                Assert.True(Assert.Single(global.GetVisualDescendants().OfType<ScrollViewer>()).Viewport.Height >= hit.Bounds.Height);
                Assert.True(local.FindAncestorOfType<ScrollViewer>()!.Viewport.Height >= local.Children[0].Bounds.Height);
                var other = peerEditor.TextArea.TextView;
                other.EnsureVisualLines();
                Assert.True(other.Bounds.Height >= Math.Max(other.VisualLines[0].TextLines[0].Height, other.DefaultLineHeight),
                    $"{phase}: peer {other.Bounds}, line {other.VisualLines[0].TextLines[0].Height}, spacing {other.DefaultLineHeight}");
            }

            if (scrollingHeaders > 0 && splitPeer)
            {
                var splitter = Assert.Single(window.GetVisualDescendants().OfType<GridSplitter>(),
                    s => s.ResizeDirection == GridResizeDirection.Rows);
                foreach (var delta in new[] { 50, -50 })
                {
                    await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center(window, splitter)) is Visual hit
                        && (hit == splitter || splitter.IsVisualAncestorOf(hit)));
                    var before = splitter.Bounds.Y;
                    Drag(window, splitter, delta);
                    AssertBothSearches($"Drag {delta}");
                    Assert.True((splitter.Bounds.Y - before) * delta > 0, $"Drag {delta}: {before} → {splitter.Bounds.Y}");
                }
            }
            peerEditor.TextArea.ClearSelection();
            await ClickControlAsync(window, Assert.IsType<ListBoxItem>(global.ContainerFromIndex(0)));
            await HeadlessTests.WaitForAsync(() => peerEditor.SelectedText == "row");
            var commands = Field<TextBox>(window, "_searchInput").FindAncestorOfType<ScrollViewer>()!;
            var toggle = Assert.Single(commands.GetVisualDescendants().OfType<Button>(),
                b => AutomationProperties.GetName(b) == "Скрыть список результатов");
            toggle.BringIntoView();
            await ClickButtonAsync(window, toggle);
            Assert.False(global.IsVisible);
            await ClickButtonAsync(window, toggle);
            Assert.True(global.IsVisible);
            foreach (var column in new[] { 320, 126, width })
            {
                SetColumnWidth(window, tab, column);
                AssertPageLine(window, log);
            }
            log.WordWrap = false;
            AssertPageLine(window, log);
            log.WordWrap = true;
            window.UpdateLayout();
            var first = Assert.IsType<Button>(local.Children[0]);
            var label = Assert.IsType<TextBlock>(first.Content);
            Assert.True(label.Bounds.Width > 0 && label.Bounds.Height > 0, $"Result {first.Bounds}, label {label.Bounds}");
            editor.TextArea.ClearSelection();
            await ClickButtonAsync(window, first);
            await HeadlessTests.WaitForAsync(() => editor.SelectedText == "row");
            if (replaceFirst)
            {
                var localCommands = input.FindAncestorOfType<ScrollViewer>()!;
                var close = Assert.Single(localCommands.GetVisualDescendants().OfType<Button>(),
                    b => AutomationProperties.GetName(b) == "Закрыть поиск (Esc)");
                close.BringIntoView();
                window.UpdateLayout();
                Assert.True(close.Bounds.Width <= localCommands.Viewport.Width);
                await ClickButtonAsync(window, close);
                Assert.False(input.IsEffectivelyVisible);
            }
            var view = editor.TextArea.TextView;
            editor.TextArea.Focus();
            window.KeyPress(Key.Home, RawInputModifiers.Control, PhysicalKey.Home, "");
            window.KeyRelease(Key.Home, RawInputModifiers.Control, PhysicalKey.Home, "");
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(0, editor.CaretOffset);
            Assert.Equal(default, view.ScrollOffset);
            try
            {
                window.KeyTextInput("Ж");
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.StartsWith("Жrow", editor.Text);
                Assert.Equal(1, editor.CaretOffset);
                AssertPageLine(window, log);
                Assert.Equal(1, view.VisualLines[0].FirstDocumentLine.LineNumber);
                Assert.Equal(default, view.ScrollOffset);
                Assert.True(new Rect(view.Bounds.Size).Contains(editor.TextArea.Caret.CalculateCaretRectangle()));
                Call(window, "CloseSearchPanel");
                window.UpdateLayout();
                AssertPageLine(window, log);
                Assert.True(log.HasPendingEdit);
                var save = Field<Button>(log, "_savePageButton");
                save.BringIntoView();
                await ClickButtonAsync(window, save);
                await HeadlessTests.WaitForAsync(() => log.IsReadOnly && !log.HasPendingEdit);
                Assert.Equal("Ж" + original, await File.ReadAllTextAsync(path));
            }
            finally { log.DiscardPageEdits(); }

            async Task ResizeAsync(int height)
            {
                window.Height = height;
                await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
                window.UpdateLayout();
            }
        }, toolbar: true, font: font, wrap: true);

    private static async Task SearchPageAsync(MainWindow window, LogView log)
    {
        var editor = log.VisiblePageEditor!;
        editor.TextArea.ClearSelection();
        editor.TextArea.Focus();
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        Assert.True(Field<TextBox>(log, "_searchBox").IsFocused);
        window.KeyTextInput("row");
        await HeadlessTests.WaitForAsync(() => Field<StackPanel>(log, "_searchResultButtons").Children.Count > 0);
        window.UpdateLayout();
    }

    private static void AssertPageLine(MainWindow window, LogView log)
    {
        window.UpdateLayout();
        var editor = log.VisiblePageEditor!;
        Assert.Equal(48, editor.FontSize);
        var view = editor.TextArea.TextView;
        Assert.True(view.Bounds.Width > 0 && view.Bounds.Height > 0, $"Log {log.Bounds}, text {view.Bounds}");
        view.EnsureVisualLines();
        var line = view.VisualLines[0].TextLines[0];
        var cell = line.GetDistanceFromCharacterHit(new(0, 1));
        Assert.True(cell > 0 && view.Bounds.Width >= 2 * cell && line.Height > 0
            && view.Bounds.Height >= Math.Max(line.Height, view.DefaultLineHeight),
            $"Log {log.Bounds}, text {view.Bounds}, cell {cell}×{line.Height}");
    }

    private static async Task TypeAndCancelAsync(MainWindow window, LogView log)
    {
        var editor = log.VisiblePageEditor!;
        editor.TextArea.Focus();
        editor.Select(0, 0);
        try
        {
            window.KeyTextInput("Ж");
            Assert.StartsWith("Жrow", editor.Text);
            AssertPageLine(window, log);
            var view = editor.TextArea.TextView;
            Assert.Equal(1, view.VisualLines[0].FirstDocumentLine.LineNumber);
            Assert.Equal(default, view.ScrollOffset);
            window.MouseMove(Center(window, view));
            var save = Field<Button>(log, "_savePageButton");
            save.BringIntoView();
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center(window, save)) is Visual target
                && (target == save || save.IsVisualAncestorOf(target)));
            var cancel = Field<Button>(log, "_cancelPageButton");
            cancel.BringIntoView();
            await ClickButtonAsync(window, cancel);
            await HeadlessTests.WaitForAsync(() => log.IsReadOnly && log.VisibleLogText.Text?.StartsWith("row") == true);
        }
        finally { log.DiscardPageEdits(); }
        window.UpdateLayout();
        var box = log.VisibleLogText;
        var viewport = Assert.Single(box.GetVisualDescendants().OfType<ScrollViewer>()).Viewport;
        var line = Assert.Single(box.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines[0];
        Assert.True(viewport.Height >= line.Height && viewport.Width > 0);
    }

    private static Task WithLogBesideReplaceAsync(int width, Func<MainWindow, LogView, Task> check) =>
        WithLocalSearchAsync(width, "row", async (window, log, peer) =>
        {
            await OpenReplaceAsync(window, peer);
            await check(window, log);
        });

    private static async Task OpenReplaceAsync(MainWindow window, object peer)
    {
        Call(window, "Select", peer);
        Press(window, Key.H);
        Field<TextBox>(window, "_searchInput").Text = "row";
        await HeadlessTests.WaitForAsync(() => Field<ListBox>(window, "_searchResults").ItemCount == 80);
        window.UpdateLayout();
    }

    private static Task WithLocalSearchAsync(int width, string row, Func<MainWindow, LogView, object, Task> check,
        bool toolbar = false, string font = "default", bool? wrap = null) =>
        WithLocalSearchAtSizeAsync(width, row, check, toolbar, font, wrap, null);

    private static Task WithLocalSearchAtSizeAsync(int width, string row, Func<MainWindow, LogView, object, Task> check,
        bool toolbar, string font, bool? wrap, double? fontSize) => HeadlessTests.RunAsync(async profile =>
    {
        if (toolbar) await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings
            { ShowToolbar = true, EditorFont = font, WordWrap = wrap, FontSize = fontSize });
        var path = Path.Combine(profile, "local.log");
        var other = Path.Combine(profile, "other.txt");
        foreach (var file in new[] { path, other }) await File.WriteAllLinesAsync(file, Enumerable.Repeat(row, 80));
        var window = new MainWindow([path, other]) { Width = 650, Height = 360 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tab = Tabs(window).Single(t => Property<string>(t, "Path") == path);
            var peer = Tabs(window).Single(t => t != tab);
            var log = Property<LogView>(tab, "Log");
            await log.InitialPageLoad;
            Split(window, Orientation.Vertical);
            Call(window, "Select", tab);
            Call(window, "SplitGroup", Property<object>(tab, "Group"), Orientation.Horizontal);
            Call(window, "Select", tab);
            SetColumnWidth(window, tab, width);
            Press(window, Key.F);
            var input = Field<TextBox>(log, "_searchBox");
            Assert.True(input.IsFocused);
            window.KeyTextInput("row");
            await HeadlessTests.WaitForAsync(() => Field<StackPanel>(log, "_searchResultButtons").Children.Count > 0);
            await check(window, log, peer);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(0, false)]
    [InlineData(36, false)]
    [InlineData(36, true)]
    public Task MaximizedFindReservesTheSeparateTabActionsRow(int zoom, bool zoomFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "moderately-long-document-name.log");
        await File.WriteAllLinesAsync(path, Enumerable.Repeat("Error hit", 80));
        var window = new MainWindow([path]) { Width = 650, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tab = Tabs(window).Single();
            await (Task)Call(window, "ToggleLogModeAsync", tab)!;
            Split(window, Orientation.Horizontal);
            Call(window, "Select", tab);
            SetColumnWidth(window, tab, 240);
            var editor = Property<DocumentEditor>(tab, "Editor");
            editor.TextArea.Focus();
            Press(window, Key.F);
            Field<TextBox>(window, "_searchInput").Text = "hit";
            var results = Field<ListBox>(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount > 0 && results.Bounds.Height > 0);
            if (zoomFirst) Zoom();
            var before = results.Bounds.Height;
            Drag(window, SearchGrip(window.FindControl<Border>("PanelHost")!), -700);
            Assert.True(results.Bounds.Height > before);
            if (!zoomFirst) Zoom();
            window.UpdateLayout();
            var view = editor.TextArea.TextView;
            Assert.Equal(12d + zoom, editor.FontSize);
            view.EnsureVisualLines();
            var line = view.VisualLines[0].TextLines[0];
            Assert.True(view.Bounds.Height >= line.Height, $"View {view.Bounds}, line {line.Height}");

            void Zoom()
            {
                for (var i = 0; i < zoom; i++) Call(window, "ResizeText", 1d);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(600, false)]
    [InlineData(360, false)]
    [InlineData(360, true)]
    public Task ToolActivationKeepsPressedCommandInPlaceUntilRelease(int height, bool loseCapture) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "other.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Repeat("row", 80));
        var window = new MainWindow([path]) { Width = 650, Height = 600 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            window.Activate();
            var tab = Tabs(window).Single();
            Call(window, "ShowProxyChecker");
            Split(window, Orientation.Vertical);
            window.UpdateLayout();
            var checker = Assert.Single(window.GetVisualDescendants().OfType<ProxyCheckerView>());
            var start = Assert.Single(checker.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Проверить"));
            var list = Assert.Single(checker.GetVisualDescendants().OfType<ListBox>());
            Assert.Single(checker.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>()).Text = "invalid"; // No port: rejected before probing.
            Call(window, "Select", tab);
            Press(window, Key.H);
            Field<TextBox>(window, "_searchInput").Text = "row";
            var results = Field<ListBox>(window, "_searchResults");
            await HeadlessTests.WaitForAsync(() => results.ItemCount == 80 && results.Bounds.Height > 0);
            window.Height = height;
            await HeadlessTests.WaitForAsync(() => window.Bounds.Height == height);
            window.UpdateLayout();
            start.BringIntoView();
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center(window, start)) is Visual hit && (hit == start || start.IsVisualAncestorOf(hit)));
            var point = Center(window, start);
            var before = checker.Bounds.Height;
            IPointer? pointer = null;
            start.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            var clicks = 0;
            start.Click += (_, _) => clicks++;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.UpdateLayout();
            var pressed = Center(window, start);
            Assert.False(results.IsEffectivelyVisible);
            Assert.True(start.IsFocused);
            if (loseCapture)
            {
                Assert.True(pointer!.Captured is Visual captured && (captured == start || start.IsVisualAncestorOf(captured)));
                pointer.Capture(checker);
                window.UpdateLayout();
                Assert.True(checker.Bounds.Height > before);
            }
            window.MouseUp(point, MouseButton.Left);
            window.UpdateLayout();
            Assert.Equal(loseCapture ? 0 : 1, clicks);
            Assert.Equal(point.X, pressed.X, 3);
            Assert.Equal(point.Y, pressed.Y, 3);
            Assert.True(checker.Bounds.Height > before);
            if (!loseCapture)
            {
                await HeadlessTests.WaitForAsync(() => list.ItemCount == 1);
                Assert.Equal(ProxyCheckStatus.Invalid, Assert.IsType<ProxyCheckResult>(list.Items[0]).Status);
            }
        }
        finally { await CloseAsync(window); }
    });

    private static void SetColumnWidth(MainWindow window, object tab, double width)
    {
        window.UpdateLayout();
        var item = Property<TabItem>(tab, "Item");
        var split = item.GetVisualAncestors().OfType<Grid>().First(grid =>
            grid.ColumnDefinitions.Count == 3 && grid.Children.OfType<GridSplitter>().Any());
        var pane = item.GetVisualAncestors().OfType<Control>().First(control => control.Parent == split);
        split.ColumnDefinitions[Grid.GetColumn(pane)].Width = new GridLength(width);
        window.UpdateLayout();
    }

    private static Task ClickButtonAsync(Window window, Button button) => ClickControlAsync(window, button);

    private static async Task ClickControlAsync(Window window, ContentControl control)
    {
        window.UpdateLayout();
        Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled, $"Unavailable: {control.Content}");
        // Layout can update before the headless renderer publishes the new hit-test geometry.
        await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center(window, control)) is Visual target
            && (target == control || control.IsVisualAncestorOf(target)));
        var point = Center(window, control);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void Press(Window window, Key key) => window.RaiseEvent(new KeyEventArgs
    {
        RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = KeyModifiers.Control
    });

    private static void Split(MainWindow window, Orientation orientation) =>
        Call(window, "SplitGroup", Field<object>(window, "_root"), orientation);

    private static object[] Tabs(MainWindow window) => Field<IDictionary>(window, "_tabs").Values.Cast<object>().ToArray();
    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, Private)!.GetValue(instance)!;
    private static T Property<T>(object instance, string name) => (T)instance.GetType().GetProperty(name)!.GetValue(instance)!;
    private static object? Call(MainWindow window, string name, params object?[] parameters) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, parameters);

    private static Control SearchGrip(Control scope) => Assert.Single(scope.GetVisualDescendants().OfType<Control>(),
        control => AutomationProperties.GetAutomationId(control) == "SearchResultsResize");

    private static Point Center(Window window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static void Drag(Window window, Control grip, double delta)
    {
        window.UpdateLayout();
        var start = Center(window, grip);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Vector(0, delta), RawInputModifiers.LeftMouseButton);
        window.MouseUp(start + new Vector(0, delta), MouseButton.Left);
        window.UpdateLayout();
    }

    private static async Task CloseAsync(Window window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }
}

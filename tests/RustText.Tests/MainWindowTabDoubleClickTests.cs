using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class MainWindowTabDoubleClickTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task BatchOpenShowsAllLoadingHeadersBeforeReadingFiles() => HeadlessTests.RunAsync(async profile =>
    {
        var paths = new[] { Path.Combine(profile, "one.txt"), Path.Combine(profile, "two.txt"), Path.Combine(profile, "three.txt") };
        foreach (var path in paths) await File.WriteAllTextAsync(path, path);
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        try
        {
            var open = (Task)Invoke(window, "OpenPathsAsync", paths, false, null)!;
            var tabs = ((System.Collections.IDictionary)Field<object>(window, "_tabs")).Values.Cast<object>().ToArray();
            Assert.Equal(3, tabs.Length);
            Assert.All(tabs, tab =>
            {
                var mark = (TextBlock)Property(tab, "LoadMark")!;
                Assert.True(mark.IsVisible);
                Assert.Equal("↻", mark.Text);
                Assert.Null(Property(tab, "Editor"));
            });
            await open;
            Assert.All(tabs, tab =>
            {
                Assert.NotNull(Property(tab, "Editor"));
                Assert.False(((TextBlock)Property(tab, "LoadMark")!).IsVisible);
            });
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task DragFromTabPaddingAnimatesReorderingAndCanBeCancelledOrDetached() => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow { Width = 1050, Height = 720 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        var workspace = Field<object>(window, "_workspace");
        var windows = (System.Collections.IList)Property(workspace, "Windows")!;
        try
        {
            foreach (var text in new[] { "first tab", "second tab", "third tab" }) Invoke(window, "NewTab", text);
            var tabs = (WorkspaceTabs)Property(Field<object>(window, "_active"), "Tabs")!;
            var original = tabs.Items.OfType<TabItem>().ToArray();
            await HeadlessTests.WaitForAsync(() => original.All(tab => tab.Bounds.Width > 0));
            Point Padding(TabItem tab) => tab.TranslatePoint(new Point(3, tab.Bounds.Height - 3), window)!.Value;
            var afterLast = original[^1].TranslatePoint(new Point(original[^1].Bounds.Width + 12, 16), window)!.Value;
            var start = Padding(original[0]);
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(afterLast, RawInputModifiers.LeftMouseButton);
            var drag = workspace.GetType().GetField("Drag")!.GetValue(workspace);
            Assert.NotNull(drag);
            Assert.True(((Window)Property(drag, "Preview")!).IsVisible);
            await HeadlessTests.WaitForAsync(() => original[1].RenderTransform is TranslateTransform { X: < -1 });
            window.MouseUp(afterLast, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal(new[] { original[1], original[2], original[0] }, tabs.Items.OfType<TabItem>());

            await HeadlessTests.WaitForAsync(() => Padding(original[0]).X > Padding(original[2]).X);
            var outside = new Point(window.Bounds.Width + 120, Padding(original[0]).Y + 90);
            start = Padding(original[0]);
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            drag = workspace.GetType().GetField("Drag")!.GetValue(workspace);
            Assert.NotNull(drag);
            var preview = (Window)Property(drag, "Preview")!;
            Assert.Equal("first tab  ●", Assert.IsType<TextBlock>(Assert.IsType<Border>(preview.Content).Child).Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            window.MouseUp(outside, MouseButton.Left, RawInputModifiers.None);
            Assert.False(preview.IsVisible);
            Assert.Single(windows);

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            Assert.NotNull(workspace.GetType().GetField("Drag")!.GetValue(workspace));
            Assert.Null(Invoke(window, "DropWindowAt", window.PointToScreen(outside)));
            window.MouseUp(outside, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal(2, windows.Count);
            Assert.Equal(2, tabs.Items.Count);
            var detached = Assert.IsType<MainWindow>(windows[1]);
            Assert.Equal(1, TabCount(detached));
        }
        finally
        {
            foreach (var open in windows.Cast<MainWindow>().Reverse().ToArray()) await CloseAsync(open);
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task DraggingBetweenRowsInsertsBeforeTheTargetTab(int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow([]) { Width = 680, Height = 720 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        try
        {
            for (var index = 1; index <= 8; index++)
                Invoke(window, "NewTab", $"tab {index}");

            var tabs = (WorkspaceTabs)Property(Field<object>(window, "_active"), "Tabs")!;
            tabs.MaxTabRows = maxRows;
            var original = tabs.Items.OfType<TabItem>().ToArray();
            tabs.SelectedItem = original[0];
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() => original.All(tab => tab.Bounds.Width > 0)
                && tabs.HeaderViewport is { Offset.Y: 0 } header
                && header.Viewport.Height == maxRows * WorkspaceTabs.HeaderRowHeight);
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);

            Point InWindow(TabItem item, Point position) => item.TranslatePoint(position, window)!.Value;
            var start = InWindow(original[0], new Point(3, original[0].Bounds.Height - 3));
            var firstRowTop = InWindow(original[0], default).Y;
            var targetIndex = Array.FindIndex(original, item => InWindow(item, default).Y > firstRowTop);
            Assert.InRange(targetIndex, 2, original.Length - 1);
            if (maxRows == 1) targetIndex++;
            var target = original[targetIndex];
            var drop = InWindow(target, new Point(target.Bounds.Width / 4, target.Bounds.Height / 2));
            if (maxRows == 1) drop = drop.WithY(drop.Y - WorkspaceTabs.HeaderRowHeight);
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            if (maxRows == 1)
            {
                window.MouseWheel(drop, new Vector(0, -1), RawInputModifiers.LeftMouseButton);
                window.UpdateLayout();
                Assert.Equal(WorkspaceTabs.HeaderRowHeight, viewport.Offset.Y);
                var marker = Assert.Single(tabs.GetVisualDescendants().OfType<Border>(), border => border.Name == "TabDropMarker");
                Assert.True(marker.IsVisible);
                Assert.Equal(target.TranslatePoint(default, viewport)!.Value.X, Canvas.GetLeft(marker), precision: 3);
            }
            window.MouseUp(drop, MouseButton.Left, RawInputModifiers.None);

            var expected = original.Skip(1).ToList();
            expected.Insert(targetIndex - 1, original[0]);
            Assert.Equal(expected, tabs.Items.OfType<TabItem>());
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(205, 1)]
    [InlineData(257, 1)]
    [InlineData(270, 1)]
    [InlineData(370, 1)]
    [InlineData(270, 2)]
    [InlineData(381, 2)]
    public Task NarrowSplitKeepsDraftTitleAndCloseButtonAccessible(int width, int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow([]) { Width = 680, Height = 720 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        try
        {
            Invoke(window, "NewTab", "I" + new string('\n', 10_000));
            for (var index = 2; index <= 14; index++)
                Invoke(window, "NewTab", $"{index}" + (index == 13 ? new string('\n', 1000) : ""));
            var group = Field<object>(window, "_active");
            var tabs = Assert.IsType<WorkspaceTabs>(Property(group, "Tabs"));
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            var split = Assert.IsType<Grid>(Assert.Single(window.GetVisualDescendants().OfType<GridSplitter>()).Parent);
            split.ColumnDefinitions[0].Width = new GridLength(width);
            tabs.MaxTabRows = maxRows;
            tabs.SelectedIndex = 0;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var last = Assert.IsType<TabItem>(tabs.Items[^1]);
            Assert.Equal(width, tabs.Bounds.Width);
            Assert.Equal(13, tabs.Items.Count);
            AssertDraftHeader(Assert.IsType<TabItem>(tabs.Items[0]), "I");
            ScrollToLastRow(window, viewport);
            AssertDraftHeader(last, "13");

            ClickTabClose(window, last);
            await HeadlessTests.WaitForAsync(() => tabs.Items.Count != 13);
            Assert.Equal(12, tabs.Items.Count);
            Assert.DoesNotContain(last, tabs.Items);

            void AssertDraftHeader(TabItem item, string expectedTitle)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                var labels = item.GetVisualDescendants().OfType<TextBlock>();
                var title = Assert.Single(labels, text => text.Text == expectedTitle);
                Assert.Equal(expectedTitle, ToolTip.GetTip(title));
                Assert.False(Assert.Single(title.TextLayout.TextLines).HasCollapsed);
                var titlePoint = title.TranslatePoint(new Point(1, title.Bounds.Height / 2), window)!.Value;
                Assert.Same(title, window.InputHitTest(titlePoint));
                var count = Assert.Single(labels, text => text.Text?.EndsWith(" стр.") == true);
                Assert.False(Assert.Single(count.TextLayout.TextLines).HasCollapsed);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ClosingTheLastBackgroundRowClampsTheOffsetWithoutRevealingTheFirstTab() =>
        HeadlessTests.RunAsync(async _ =>
        {
            var window = new MainWindow([]) { Width = 680, Height = 720 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            try
            {
                for (var index = 1; index <= 16; index++)
                    Invoke(window, "NewTab", $"tab {index}");
                var tabs = Assert.IsType<WorkspaceTabs>(Property(Field<object>(window, "_active"), "Tabs"));
                tabs.SelectedIndex = 0;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
                var items = tabs.Items.OfType<TabItem>().ToArray();
                var lastRow = items.Where(item => item.Bounds.Y == items[^1].Bounds.Y).Reverse().ToArray();
                ScrollToLastRow(window, viewport);
                var bottom = viewport.Offset.Y;
                Assert.True(bottom > WorkspaceTabs.HeaderRowHeight);

                foreach (var item in lastRow)
                {
                    ClickTabClose(window, item);
                    await HeadlessTests.WaitForAsync(() => !tabs.Items.Contains(item));
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                }

                Assert.Same(items[0], tabs.SelectedItem);
                Assert.Equal(bottom - WorkspaceTabs.HeaderRowHeight, viewport.ScrollBarMaximum.Y);
                Assert.Equal(viewport.ScrollBarMaximum.Y, viewport.Offset.Y);
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task DoubleClickOnBlankTabStripCreatesTabButContentAndToolbarDoNot() =>
        HeadlessTests.RunAsync(async _ =>
        {
            var window = new MainWindow([]) { Width = 1100, Height = 760 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            try
            {
                Invoke(window, "NewTab", "tab under test");
                var group = Field<object>(window, "_active");
                var tabs = (WorkspaceTabs)group.GetType().GetProperty("Tabs")!.GetValue(group)!;
                var bar = Assert.Single(tabs.GetVisualDescendants().OfType<Border>(), border => border.Name == "TabBar");
                var actions = Assert.IsAssignableFrom<Panel>(tabs.HeaderActions);
                await HeadlessTests.WaitForAsync(() => bar.Bounds.Width > 500 && bar.Bounds.Height > 0
                    && tabs.Items.OfType<TabItem>().Any(item => item.Bounds.Width > 0));

                var lastTabRight = tabs.Items.OfType<TabItem>()
                    .Select(item => item.TranslatePoint(new Point(item.Bounds.Width, item.Bounds.Height / 2), window)!.Value.X)
                    .Max();
                var firstActionLeft = actions.Children.OfType<Button>()
                    .Select(button => button.TranslatePoint(new Point(0, button.Bounds.Height / 2), window)!.Value.X)
                    .Min();
                Assert.True(firstActionLeft - lastTabRight > 20,
                    $"Expected blank tab-strip space between tabs and toolbar, got {firstActionLeft - lastTabRight:0.#}px.");
                var barOrigin = bar.TranslatePoint(new Point(0, 0), window)!.Value;
                var blankPoint = new Point((lastTabRight + firstActionLeft) / 2, barOrigin.Y + bar.Bounds.Height / 2);

                var initialCount = TabCount(window);
                DoubleClick(window, blankPoint);
                await HeadlessTests.WaitForAsync(() => TabCount(window) == initialCount + 1);

                var afterBlankDoubleClick = TabCount(window);
                var contentPoint = new Point(barOrigin.X + 100, barOrigin.Y + bar.Bounds.Height + 80);
                DoubleClick(window, contentPoint);
                await Task.Delay(60);
                Assert.Equal(afterBlankDoubleClick, TabCount(window));

                var restoreButton = Assert.Single(actions.Children.OfType<Button>(), button =>
                    Equals(ToolTip.GetTip(button), "Восстановить закрытую вкладку"));
                var restorePoint = restoreButton.TranslatePoint(
                    new Point(restoreButton.Bounds.Width / 2, restoreButton.Bounds.Height / 2), window)!.Value;
                DoubleClick(window, restorePoint);
                await Task.Delay(60);
                Assert.Equal(afterBlankDoubleClick, TabCount(window));

                var levels = Assert.IsType<Button>(Property(group, "LevelFilterButton"));
                Assert.False(levels.IsEnabled);
                DoubleClick(window, levels.TranslatePoint(new Rect(levels.Bounds.Size).Center, window)!.Value);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.Equal(afterBlankDoubleClick, TabCount(window));
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
            }
        });

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    public Task DoubleClickOnLogTabPaddingHonorsCloseSettingAfterLayout(bool closeOnDoubleClick, int maxRows) => HeadlessTests.RunAsync(async profile =>
    {
        var window = new MainWindow([]) { Width = 680, Height = 720 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        try
        {
            var paths = Enumerable.Range(0, 12).Select(i => Path.Combine(profile, i == 3 ? "f03.log" : $"f{i:00}.txt")).ToArray();
            foreach (var path in paths) await File.WriteAllTextAsync(path, "sample");
            await (Task)Invoke(window, "OpenPathsAsync", paths, false, null)!;
            var group = Field<object>(window, "_active");
            var tabs = Assert.IsType<WorkspaceTabs>(Property(group, "Tabs"));
            var levels = Assert.IsType<Button>(Property(group, "LevelFilterButton"));
            tabs.MaxTabRows = maxRows;

            var workspace = Field<object>(window, "_workspace");
            var settings = (UserSettings)Property(workspace, "Settings")!;
            workspace.GetType().GetProperty("Settings")!.SetValue(workspace,
                settings with { CloseTabOnDoubleClick = closeOnDoubleClick });

            var original = tabs.Items.OfType<TabItem>().ToArray();
            var log = original[3];
            tabs.SelectedItem = original[0];
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.False(levels.IsEnabled);
            log.BringIntoView();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            var point = log.TranslatePoint(new Point(log.Bounds.Width / 3, 7), window)!.Value;
            Click(window, point);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Assert.Same(log, tabs.SelectedItem);
            Assert.True(levels.IsEffectivelyVisible && levels.IsEffectivelyEnabled);
            Assert.Equal(point, log.TranslatePoint(new Point(log.Bounds.Width / 3, 7), window)!.Value);
            Click(window, point);

            if (closeOnDoubleClick) await HeadlessTests.WaitForAsync(() => TabCount(window) < original.Length);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(original.Where(item => !closeOnDoubleClick || item != log), tabs.Items.OfType<TabItem>());
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MiddleClickOnTabClosesItAndLetsYouTypeInTheRemainingTab(bool closeSelectedTab) =>
        HeadlessTests.RunAsync(async _ =>
        {
            var window = new MainWindow([]) { Width = 1100, Height = 760 };
            try
            {
                window.Show();
                await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
                Invoke(window, "NewTab", "first tab");
                Invoke(window, "NewTab", "second tab");
                var tabs = (WorkspaceTabs)Property(Field<object>(window, "_active"), "Tabs")!;
                var items = tabs.Items.OfType<TabItem>().ToArray();
                Assert.Equal(2, items.Length);
                Assert.Same(items[1], tabs.SelectedItem);
                await HeadlessTests.WaitForAsync(() => items.All(item => item.Bounds.Width > 0));

                var target = items[closeSelectedTab ? 1 : 0];
                var remaining = items[closeSelectedTab ? 0 : 1];
                var surface = Assert.Single(target.GetVisualDescendants().OfType<Border>(),
                    border => border.Name == "TabSurface");
                var targetPoint = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, 1), window)!.Value;
                var contentPoint = targetPoint + new Point(0, 100);

                MiddleClick(contentPoint);
                Assert.Equal(2, TabCount(window));
                Assert.Same(items[1], tabs.SelectedItem);

                var activeEditor = Assert.Single(Assert.IsType<Grid>(items[1].Content).Children.OfType<TextEditor>());
                var remainingEditor = Assert.Single(Assert.IsType<Grid>(remaining.Content).Children.OfType<TextEditor>());
                Assert.True(activeEditor.TextArea.Focus());
                remainingEditor.CaretOffset = 3;

                MiddleClick(targetPoint);
                await HeadlessTests.WaitForAsync(() => TabCount(window) == 1);
                Assert.Same(remaining, Assert.Single(tabs.Items));
                Assert.Same(remaining, tabs.SelectedItem);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                window.KeyTextInput("Z");
                Assert.Equal(closeSelectedTab ? "firZst tab" : "secZond tab", remainingEditor.Text);

                void MiddleClick(Point point)
                {
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Middle, RawInputModifiers.None);
                    window.MouseUp(point, MouseButton.Middle, RawInputModifiers.None);
                }
            }
            finally { await CloseAsync(window); }
        });

    [Fact]
    public Task MiddleClickInAnotherGroupKeepsTheCtrlWTarget() => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow([]) { Width = 1100, Height = 760 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        try
        {
            foreach (var text in new[] { "left background", "left selected", "right selected" })
                Invoke(window, "NewTab", text);
            var group = Field<object>(window, "_active");
            var left = (WorkspaceTabs)Property(group, "Tabs")!;
            var items = left.Items.OfType<TabItem>().ToArray();
            Invoke(window, "SplitGroup", group, Orientation.Horizontal);
            left.SelectedItem = items[1];
            var activeGroup = Field<object>(window, "_active");
            var right = (WorkspaceTabs)Property(activeGroup, "Tabs")!;
            Assert.Same(items[2], Assert.Single(right.Items));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            items[0].BringIntoView();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);

            var header = Assert.Single(items[0].GetVisualDescendants().OfType<Border>(), b => b.Name == "TabSurface");
            var point = header.TranslatePoint(new Point(header.Bounds.Width / 2, 1), window)!.Value;
            Assert.Same(items[0], window.GetVisualAt(point)?.FindAncestorOfType<TabItem>(includeSelf: true));
            window.MouseDown(point, MouseButton.Middle);
            window.MouseUp(point, MouseButton.Middle);
            await HeadlessTests.WaitForAsync(() => TabCount(window) == 2);
            Assert.Same(items[1], Assert.Single(left.Items));
            Assert.Same(activeGroup, Field<object>(window, "_active"));

            window.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, "w");
            window.KeyRelease(Key.W, RawInputModifiers.Control, PhysicalKey.W, "w");
            await HeadlessTests.WaitForAsync(() => TabCount(window) == 1);
            Assert.Empty(right.Items);
            Assert.Same(items[1], Assert.Single(left.Items));
        }
        finally { await CloseAsync(window); }
    });

    private static void DoubleClick(Window window, Point point)
    {
        Click(window, point);
        Click(window, point);
    }

    private static void Click(Window window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
    }

    private static void ScrollToLastRow(Window window, ScrollViewer viewport)
    {
        var point = viewport.TranslatePoint(new Point(10, WorkspaceTabs.HeaderRowHeight / 2), window)!.Value;
        window.MouseWheel(point, new Vector(0, -viewport.ScrollBarMaximum.Y / WorkspaceTabs.HeaderRowHeight));
        window.UpdateLayout();
        Assert.Equal(viewport.ScrollBarMaximum.Y, viewport.Offset.Y);
    }

    private static void ClickTabClose(Window window, TabItem item)
    {
        var close = Assert.Single(item.GetVisualDescendants().OfType<Button>(),
            button => Equals(ToolTip.GetTip(button), "Закрыть вкладку"));
        var point = close.TranslatePoint(new Rect(close.Bounds.Size).Center, window)!.Value;
        Click(window, point);
    }

    private static int TabCount(MainWindow window) => ((System.Collections.IDictionary)Field<object>(window, "_tabs")).Count;

    private static object? Property(object owner, string name) => owner.GetType().GetProperty(name)!.GetValue(owner);

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static object? Invoke(object owner, string name, params object?[] args) =>
        owner.GetType().GetMethod(name, Private)!.Invoke(owner, args);
}

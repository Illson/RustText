using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WorkspaceTabsScrollTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(1, 10)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    public Task MouseWheelScrollsOverflowingRowsWithoutChangingSelection(int maxRows, int wheelEventsPerRow) => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = new WorkspaceTabs
        {
            Width = 640,
            Height = 360,
            MaxTabRows = maxRows,
            HeaderActions = new Button { Content = "Actions", Width = 72 }
        };
        var firstContent = new TextBlock { Text = "Tab content" };
        var firstTab = AddTab(tabs, "First tab", firstContent);
        tabs.SelectedItem = firstTab;

        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is
                { Viewport.Width: > 0, Viewport.Height: > 0 } && firstTab.Bounds.Height > 0);
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var position = tabs.GetVisualDescendants().OfType<Track>()
                .SingleOrDefault(track => track.Name == "TabScrollPosition");
            var oneRowHeight = viewport.Viewport.Height;
            Assert.Equal(0, viewport.ScrollBarMaximum.Y);
            Assert.DoesNotContain(viewport.GetVisualDescendants().OfType<ScrollBar>(), bar => bar.IsVisible);
            Assert.False(position?.IsVisible ?? false);

            for (var index = 2; index <= 24; index++)
                AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" });

            var lastTab = Assert.IsType<TabItem>(tabs.Items[^1]);
            await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum.Y > 0 && lastTab.Bounds.Height > 0);
            Assert.Equal(oneRowHeight * maxRows, viewport.Viewport.Height, precision: 3);
            Assert.Equal(0, viewport.ScrollBarMaximum.X);
            Assert.Equal(maxRows == 1, position?.IsVisible ?? false);
            if (maxRows == 1) Assert.Empty(VisibleVerticalScrollBars(viewport));
            else Assert.Single(VisibleVerticalScrollBars(viewport));
            Assert.DoesNotContain(viewport.GetVisualDescendants().OfType<ScrollBar>(),
                bar => bar.IsVisible && bar.Orientation == Orientation.Horizontal);

            var actions = Assert.IsType<Button>(tabs.HeaderActions);
            var actionsBeforeScroll = CenterInWindow(actions, window);
            var headerPoint = CenterInWindow(viewport, window);
            var wheelDelta = new Vector(0, -1d / wheelEventsPerRow);
            for (var index = 1; index < wheelEventsPerRow; index++)
            {
                window.MouseWheel(headerPoint, wheelDelta);
                window.UpdateLayout();
                Assert.Equal(0, viewport.Offset.Y);
                Assert.True(IsInViewport(firstTab, viewport));
            }
            window.MouseWheel(headerPoint, wheelDelta);
            await HeadlessTests.WaitForAsync(() => viewport.Offset.Y == oneRowHeight);
            window.UpdateLayout();
            Assert.Same(firstTab, tabs.SelectedItem);
            var offset = viewport.Offset.Y;

            var actionsAfterScroll = CenterInWindow(actions, window);
            if (maxRows == 1)
            {
                Assert.NotNull(position);
                Assert.False(position.IsHitTestVisible);
                Assert.Equal(2, position.Bounds.Height);
                Assert.Equal(viewport.ScrollBarMaximum.Y, position.Maximum);
                Assert.Equal(oneRowHeight, position.ViewportSize);
                Assert.Equal(offset, position.Value);
                var thumb = Assert.IsType<Thumb>(position.Thumb);
                Assert.True(thumb.Bounds.X > 0);
                Assert.NotEmpty(HeadlessTests.FindColorRows(thumb, (int)(thumb.Bounds.Width / 2), FocusTheme.Muted.Color));

                Assert.Equal(actionsBeforeScroll, actionsAfterScroll);
                window.MouseWheel(actionsAfterScroll, new Vector(0, -1));
                Assert.Equal(offset, viewport.Offset.Y);
            }
            else
            {
                Assert.Equal(actionsBeforeScroll.Y - offset, actionsAfterScroll.Y, precision: 3);
                Assert.True(actionsAfterScroll.Y < viewport.TranslatePoint(default, window)!.Value.Y);
            }

            window.MouseWheel(CenterInWindow(firstContent, window), new Vector(0, -1));
            Assert.Equal(offset, viewport.Offset.Y);

            window.MouseWheel(headerPoint, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => viewport.Offset.Y == 0);
            Assert.Same(firstTab, tabs.SelectedItem);
            Assert.False(IsInViewport(lastTab, viewport));

            if (maxRows == 2)
            {
                window.MouseWheel(headerPoint, new Vector(0, -0.5));
                await HeadlessTests.WaitForAsync(() => viewport.Offset.Y == oneRowHeight / 2);
                tabs.MaxTabRows = 1;
                await HeadlessTests.WaitForAsync(() => viewport.Viewport.Height == oneRowHeight);
                Assert.Equal(oneRowHeight, viewport.Offset.Y);
                tabs.MaxTabRows = maxRows;
                await HeadlessTests.WaitForAsync(() => viewport.Viewport.Height == maxRows * oneRowHeight);
            }

            tabs.SelectedItem = lastTab;
            await HeadlessTests.WaitForAsync(() => IsInViewport(lastTab, viewport));
            Assert.True(viewport.Offset.Y > 0);
            Assert.Same(lastTab, tabs.SelectedItem);

            if (maxRows == 1)
            {
                Assert.NotNull(position);
                Assert.Equal(position.Maximum, position.Value);
                tabs.MaxTabRows = 2;
                await HeadlessTests.WaitForAsync(() => viewport.Viewport.Height == 2 * oneRowHeight
                    && IsInViewport(lastTab, viewport));
                Assert.True(viewport.ScrollBarMaximum.Y > 0);
                Assert.Single(VisibleVerticalScrollBars(viewport));
                Assert.False(position.IsVisible);

                tabs.MaxTabRows = 1;
                await HeadlessTests.WaitForAsync(() => viewport.Viewport.Height == oneRowHeight
                    && IsInViewport(lastTab, viewport));
                Assert.True(viewport.ScrollBarMaximum.Y > 0);
                Assert.Empty(VisibleVerticalScrollBars(viewport));
                Assert.True(position.IsVisible);
                Assert.Same(lastTab, tabs.SelectedItem);
            }
            else
            {
                Assert.True(actions.Focus());
                await HeadlessTests.WaitForAsync(() => viewport.Offset.Y == 0 && CenterInWindow(actions, window) == actionsBeforeScroll);
                Assert.Equal(actionsBeforeScroll, CenterInWindow(actions, window));
                Assert.Same(lastTab, tabs.SelectedItem);
            }

            tabs.SelectedItem = firstTab;
            await HeadlessTests.WaitForAsync(() => IsInViewport(firstTab, viewport));
            Assert.Equal(0, viewport.Offset.Y);

            foreach (var extraTab in tabs.Items.Skip(1).ToArray()) tabs.Items.Remove(extraTab);
            await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum.Y == 0
                && viewport.Viewport.Height == oneRowHeight);
            Assert.DoesNotContain(viewport.GetVisualDescendants().OfType<ScrollBar>(), bar => bar.IsVisible);
            Assert.False(position?.IsVisible ?? false);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task WheelScrollInterpolatesAndAccumulatesRapidInput(int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = new WorkspaceTabs { Width = 640, Height = 360, MaxTabRows = maxRows };
        for (var index = 1; index <= 32; index++)
            AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" });
        var firstTab = Assert.IsType<TabItem>(tabs.Items[0]);
        tabs.SelectedItem = firstTab;

        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            const double row = WorkspaceTabs.HeaderRowHeight;
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { } header
                && header.ScrollBarMaximum.Y >= 3 * row);
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var offsets = new List<double>();
            viewport.ScrollChanged += (_, change) =>
            {
                if (ReferenceEquals(change.Source, viewport) && change.OffsetDelta.Y != 0)
                    offsets.Add(viewport.Offset.Y);
            };

            var point = CenterInWindow(viewport, window);
            window.MouseWheel(point, new Vector(0, -1));
            window.MouseWheel(point, new Vector(0, -1));
            window.MouseWheel(point, new Vector(0, -1));
            window.MouseWheel(point, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => viewport.Offset.Y == 2 * row);
            Assert.Contains(offsets, offset => offset > 0 && offset < 2 * row && offset % row != 0);
            Assert.Same(firstTab, tabs.SelectedItem);

            offsets.Clear();
            var maximum = viewport.ScrollBarMaximum.Y;
            window.MouseWheel(point, new Vector(0, -maximum / row));
            // An extra event headed past the pending end must not bypass the animation.
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => viewport.Offset.Y == maximum);
            Assert.Contains(offsets, offset => offset > 2 * row && offset < maximum && offset % row != 0);
            Assert.Same(firstTab, tabs.SelectedItem);

            window.UpdateLayout();
            window.MouseWheel(point, new Vector(0, 1));
            var lastTab = Assert.IsType<TabItem>(tabs.Items[^1]);
            var expectedOffset = maximum;
            if (maxRows == 1)
            {
                tabs.SelectedItem = lastTab;
            }
            else
            {
                var bar = Assert.Single(VisibleVerticalScrollBars(viewport));
                var thumb = Assert.Single(bar.GetVisualDescendants().OfType<Thumb>());
                var start = CenterInWindow(thumb, window);
                var end = start.WithY(start.Y - 10);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                expectedOffset = viewport.Offset.Y;
                Assert.True(expectedOffset < maximum);
            }

            var frames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ => frames.SetResult()));
            await frames.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(expectedOffset, viewport.Offset.Y);
            if (maxRows == 1) Assert.True(IsInViewport(lastTab, viewport));
            else Assert.Same(firstTab, tabs.SelectedItem);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task ArrowHomeAndEndKeysSelectAndRevealWrappedTabs() => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = new WorkspaceTabs { Width = 640, Height = 360 };
        var items = Enumerable.Range(1, 16)
            .Select(index => AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" }))
            .ToArray();
        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { ScrollBarMaximum.Y: > 0 });
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            Assert.True(items[0].Focus());

            Press(Key.Right, PhysicalKey.ArrowRight, items[1]);
            Press(Key.Right, PhysicalKey.ArrowRight, items[2]);
            Press(Key.Left, PhysicalKey.ArrowLeft, items[1]);
            Press(Key.End, PhysicalKey.End, items[^1]);
            await HeadlessTests.WaitForAsync(() => IsInViewport(items[^1], viewport));
            tabs.Width = 360;
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() => IsInViewport(items[^1], viewport));
            Press(Key.Home, PhysicalKey.Home, items[0]);
            await HeadlessTests.WaitForAsync(() => IsInViewport(items[0], viewport));

            void Press(Key key, PhysicalKey physicalKey, TabItem expected)
            {
                window.KeyPress(key, RawInputModifiers.None, physicalKey, "");
                window.KeyRelease(key, RawInputModifiers.None, physicalKey, "");
                Assert.Same(expected, tabs.SelectedItem);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UnlimitedRowsReflowInItemOrderAsTheWindowNarrows() => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = new WorkspaceTabs { Width = 640, Height = 500, MaxTabRows = 0 };
        var items = Enumerable.Range(1, 16)
            .Select(index => AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" }))
            .ToArray();
        tabs.SelectedItem = items[^1];
        var window = new Window { Width = 640, Height = 500, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { Viewport.Width: > 0 }
                && items.All(item => item.Bounds.Height > 0));
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var wideRows = AssertRowOrder(items, viewport);
            Assert.True(wideRows > 2);
            Assert.Equal(0, viewport.ScrollBarMaximum.Y);
            Assert.All(items, item => Assert.True(IsInViewport(item, viewport)));

            tabs.Width = 405;
            window.UpdateLayout();

            Assert.True(AssertRowOrder(items, viewport) > wideRows);
            Assert.Equal(0, viewport.ScrollBarMaximum.X);
            Assert.Equal(0, viewport.ScrollBarMaximum.Y);
            Assert.All(items, item => Assert.True(IsInViewport(item, viewport)));
            Assert.Same(items[^1], tabs.SelectedItem);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task WrappedTabsUseTheSpaceBelowToolbarWithoutStretchingSparseLastRow() => HeadlessTests.RunAsync(async _ =>
    {
        var actions = new Button { Content = "Actions", Width = 204, Height = 25 };
        var tabs = new WorkspaceTabs { Width = 640, Height = 500, MaxTabRows = 0, HeaderActions = actions };
        var firstTab = AddTab(tabs, "Tab", new TextBlock { Text = "Tab content" });
        var window = new Window { Width = 640, Height = 500, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { Viewport.Width: > 0 }
                && firstTab.Bounds.Width > 0);
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var naturalWidth = firstTab.Bounds.Width;

            for (var index = 2; index <= 14; index++)
                AddTab(tabs, "Tab", new TextBlock { Text = $"Content {index}" });
            var items = tabs.Items.OfType<TabItem>().ToArray();
            await HeadlessTests.WaitForAsync(() => items.All(item => item.Bounds.Width > 0));

            Point InViewport(Control item) => item.TranslatePoint(default, viewport)!.Value;
            double RightEdge(Control item) => InViewport(item).X + item.Bounds.Width;

            var rows = items.GroupBy(item => InViewport(item).Y).Select(row => row.ToArray()).ToArray();
            Assert.Equal(4, rows.Length);
            Assert.Equal(0, viewport.ScrollBarMaximum.X);
            Assert.Equal(0, viewport.ScrollBarMaximum.Y);

            var actionOrigin = InViewport(actions);
            var topRow = rows[0];
            var topRowStart = InViewport(topRow[0]).Y;
            Assert.InRange(actionOrigin.Y, topRowStart, topRowStart + topRow[0].Bounds.Height - actions.Bounds.Height);
            Assert.InRange(actionOrigin.X - RightEdge(topRow[^1]), 0, 9);
            Assert.All(topRow, item => Assert.True(item.Bounds.Width > naturalWidth));

            foreach (var row in rows[1..^1])
            {
                Assert.True(row.Length > topRow.Length);
                Assert.True(InViewport(row[0]).Y >= actionOrigin.Y + actions.Bounds.Height);
                Assert.True(RightEdge(row[^1]) > actionOrigin.X + actions.Bounds.Width / 2);
                Assert.InRange(viewport.Viewport.Width - RightEdge(row[^1]), -1, 5);
                Assert.All(row, item => Assert.True(item.Bounds.Width > naturalWidth));
            }

            var finalTab = Assert.Single(rows[^1]);
            Assert.Equal(naturalWidth, finalTab.Bounds.Width, precision: 3);
            Assert.All(items, item => Assert.True(IsInViewport(item, viewport)));
        }
        finally
        {
            window.Close();
        }
    });

    private static TabItem AddTab(WorkspaceTabs tabs, string name, Control content)
    {
        var item = new TabItem { Header = name, Content = content, Classes = { "focus-tab" } };
        tabs.Items.Add(item);
        return item;
    }

    private static IEnumerable<ScrollBar> VisibleVerticalScrollBars(ScrollViewer viewport) =>
        viewport.GetVisualDescendants().OfType<ScrollBar>()
            .Where(bar => bar.IsVisible && bar.Orientation == Orientation.Vertical);

    private static Point CenterInWindow(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static bool IsInViewport(TabItem item, ScrollViewer viewport) =>
        item.TranslatePoint(default, viewport) is { } origin
        && origin.Y >= -0.5 && origin.Y + item.Bounds.Height <= viewport.Viewport.Height + 0.5;

    private static int AssertRowOrder(TabItem[] items, ScrollViewer viewport)
    {
        var origins = items.Select(item => item.TranslatePoint(default, viewport)!.Value).ToArray();
        for (var index = 1; index < origins.Length; index++)
        {
            var previous = origins[index - 1];
            var current = origins[index];
            Assert.True(current.Y > previous.Y || current.Y == previous.Y && current.X > previous.X);
        }

        return origins.Select(origin => origin.Y).Distinct().Count();
    }
}

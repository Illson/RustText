using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WorkspaceTabsScrollTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task MouseWheelScrollsOverflowingTabsWithoutChangingSelection(int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var horizontal = maxRows == 1;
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
            var oneRowHeight = viewport.Viewport.Height;
            Assert.Equal(default, viewport.ScrollBarMaximum);
            Assert.Empty(VisibleScrollBars(viewport));

            for (var index = 2; index <= 24; index++)
                AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" });

            var lastTab = Assert.IsType<TabItem>(tabs.Items[^1]);
            await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum != default && lastTab.Bounds.Height > 0);
            Assert.Equal(oneRowHeight * maxRows, viewport.Viewport.Height, precision: 3);
            Assert.Equal(0, horizontal ? viewport.ScrollBarMaximum.Y : viewport.ScrollBarMaximum.X);
            if (horizontal) Assert.Equal(1, AssertRowOrder(tabs.Items.OfType<TabItem>().ToArray(), viewport));
            var bar = Assert.Single(VisibleScrollBars(viewport));
            Assert.Equal(horizontal ? Orientation.Horizontal : Orientation.Vertical, bar.Orientation);
            var thumb = Assert.Single(bar.GetVisualDescendants().OfType<Thumb>());
            var grip = Assert.Single(thumb.GetVisualDescendants().OfType<Border>(), border => border.Name == "TabScrollGrip");
            Assert.Equal(2, horizontal ? grip.Bounds.Height : grip.Bounds.Width);

            var actions = Assert.IsType<Button>(tabs.HeaderActions);
            var actionsBeforeScroll = CenterInWindow(actions, window);
            var headerPoint = CenterInWindow(viewport, window);
            window.MouseWheel(headerPoint, new Vector(0, -0.5));
            var offset = horizontal ? new Vector(48, 0) : new Vector(0, oneRowHeight / 2);
            await HeadlessTests.WaitForAsync(() => viewport.Offset == offset);
            window.UpdateLayout();
            Assert.Same(firstTab, tabs.SelectedItem);
            Assert.Equal(horizontal ? offset.X : offset.Y, bar.Value);
            Assert.NotEmpty(HeadlessTests.FindColorRows(thumb, (int)(thumb.Bounds.Width / 2), FocusTheme.Muted.Color));

            var actionsAfterScroll = CenterInWindow(actions, window);
            if (horizontal)
            {
                Assert.Equal(actionsBeforeScroll, actionsAfterScroll);
                window.MouseWheel(actionsAfterScroll, new Vector(0, -1));
                Assert.Equal(offset, viewport.Offset);
            }
            else
            {
                var expectedY = actionsBeforeScroll.Y - offset.Y;
                Assert.InRange(actionsAfterScroll.Y, expectedY - 0.5, expectedY + 0.5);
            }

            window.MouseWheel(CenterInWindow(firstContent, window), new Vector(0, -1));
            Assert.Equal(offset, viewport.Offset);

            window.MouseWheel(headerPoint, horizontal ? new Vector(0.5, 0) : new Vector(0, 0.5));
            await HeadlessTests.WaitForAsync(() => viewport.Offset == default);
            Assert.Same(firstTab, tabs.SelectedItem);
            Assert.False(IsInViewport(lastTab, viewport));

            tabs.SelectedItem = lastTab;
            await HeadlessTests.WaitForAsync(() => IsInViewport(lastTab, viewport));
            Assert.True(horizontal ? viewport.Offset.X > 0 : viewport.Offset.Y > 0);
            Assert.Same(lastTab, tabs.SelectedItem);

            if (horizontal)
            {
                tabs.MaxTabRows = 2;
                await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum.Y > 0
                    && IsInViewport(lastTab, viewport));
                Assert.Equal(0, viewport.Offset.X);
                Assert.Equal(Orientation.Vertical, Assert.Single(VisibleScrollBars(viewport)).Orientation);

                tabs.MaxTabRows = 1;
                await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum.X > 0
                    && IsInViewport(lastTab, viewport));
                Assert.Equal(0, viewport.Offset.Y);
                Assert.Equal(Orientation.Horizontal, Assert.Single(VisibleScrollBars(viewport)).Orientation);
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
            Assert.Equal(default, viewport.Offset);

            foreach (var extraTab in tabs.Items.Skip(1).ToArray()) tabs.Items.Remove(extraTab);
            await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum == default
                && viewport.Viewport.Height == oneRowHeight);
            Assert.Empty(VisibleScrollBars(viewport));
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
        var horizontal = maxRows == 1;
        var step = horizontal ? 96 : WorkspaceTabs.HeaderRowHeight;
        double OnAxis(Vector value) => horizontal ? value.X : value.Y;

        var tabs = CreateOverflowingTabs(maxRows);
        var firstTab = Assert.IsType<TabItem>(tabs.Items[0]);

        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { } header
                && OnAxis(header.ScrollBarMaximum) >= 3 * step);
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var offsets = new List<double>();
            viewport.ScrollChanged += (_, change) =>
            {
                if (ReferenceEquals(change.Source, viewport) && OnAxis(change.OffsetDelta) != 0)
                    offsets.Add(OnAxis(viewport.Offset));
            };

            var point = CenterInWindow(viewport, window);
            window.MouseWheel(point, new Vector(0, -1));
            window.MouseWheel(point, new Vector(0, -1));
            window.MouseWheel(point, new Vector(0, -1));
            window.MouseWheel(point, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => OnAxis(viewport.Offset) == 2 * step);
            Assert.Contains(offsets, offset => offset > 0 && offset < 2 * step && offset % step != 0);
            Assert.Same(firstTab, tabs.SelectedItem);

            offsets.Clear();
            var maximum = OnAxis(viewport.ScrollBarMaximum);
            window.MouseWheel(point, new Vector(0, -maximum / step));
            // An extra event headed past the pending end must not bypass the animation.
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => OnAxis(viewport.Offset) == maximum);
            Assert.Contains(offsets, offset => offset > 2 * step && offset < maximum && offset % step != 0);
            Assert.Same(firstTab, tabs.SelectedItem);

            window.UpdateLayout();
            window.MouseWheel(point, new Vector(0, 1));
            var lastTab = Assert.IsType<TabItem>(tabs.Items[^1]);
            var expectedOffset = maximum;
            if (horizontal)
            {
                tabs.SelectedItem = lastTab;
            }
            else
            {
                var bar = Assert.Single(VisibleScrollBars(viewport));
                var thumb = Assert.Single(bar.GetVisualDescendants().OfType<Thumb>());
                var start = CenterInWindow(thumb, window);
                var end = start.WithY(start.Y - 10);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                expectedOffset = OnAxis(viewport.Offset);
                Assert.True(expectedOffset < maximum);
            }

            await NextFrameAsync(window);
            await NextFrameAsync(window);
            Assert.Equal(expectedOffset, OnAxis(viewport.Offset));
            if (horizontal) Assert.True(IsInViewport(lastTab, viewport));
            else Assert.Same(firstTab, tabs.SelectedItem);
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
    public Task ContinuousWheelInputMovesBeforeTheLastEvent(int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = CreateOverflowingTabs(maxRows);
        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            var target = maxRows == 1 ? new Vector(288, 0) : new Vector(0, 105);
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { } viewport
                && viewport.ScrollBarMaximum.X >= target.X && viewport.ScrollBarMaximum.Y >= target.Y);
            var header = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var point = CenterInWindow(header, window);
            var pointer = new Pointer(0, PointerType.Mouse, true);
            var beforeLastInput = new TaskCompletionSource<Vector>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inputCount = 0;
            window.RequestAnimationFrame(SendWheelInput);

            var offset = await beforeLastInput.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotEqual(default, offset);
            Assert.InRange(maxRows == 1 ? offset.X : offset.Y, 0, maxRows == 1 ? target.X : target.Y);
            await HeadlessTests.WaitForAsync(() => header.Offset == target);
            Assert.Same(tabs.Items[0], tabs.SelectedItem);

            void SendWheelInput(TimeSpan _)
            {
                var previous = header.Offset;
                // Raise the event without flushing the headless renderer between inputs.
                header.RaiseEvent(new PointerWheelEventArgs(header, pointer, window, point, 0,
                    PointerPointProperties.None, KeyModifiers.None, new Vector(0, -0.25)));
                if (++inputCount == 12) beforeLastInput.SetResult(previous);
                else window.RequestAnimationFrame(SendWheelInput);
            }
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task HoldingScrollThumbStopsWheelAnimationBeforeDragging(int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = CreateOverflowingTabs(maxRows);
        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { } header
                && header.ScrollBarMaximum != default && VisibleScrollBars(header).Any());
            var viewport = Assert.IsType<ScrollViewer>(tabs.HeaderViewport);
            var thumb = Assert.Single(Assert.Single(VisibleScrollBars(viewport)).GetVisualDescendants().OfType<Thumb>());
            var point = CenterInWindow(thumb, window);
            Vector? capturedOffset = null;
            thumb.DragStarted += (_, _) => capturedOffset = viewport.Offset;

            // Headless can render the whole animation between MouseWheel and MouseDown.
            var wheel = new PointerWheelEventArgs(thumb, new Pointer(0, PointerType.Mouse, true), window, point, 0,
                PointerPointProperties.None, KeyModifiers.None, new Vector(0, -0.5));
            thumb.AddHandler(InputElement.PointerPressedEvent, (_, _) => thumb.RaiseEvent(wheel), RoutingStrategies.Tunnel);
            window.MouseDown(point, MouseButton.Left);
            Assert.True(wheel.Handled);
            Assert.NotNull(capturedOffset);
            var horizontal = maxRows == 1;
            var offsetAtCapture = capturedOffset.Value;
            Assert.True(horizontal ? offsetAtCapture.X < 48 : offsetAtCapture.Y < WorkspaceTabs.HeaderRowHeight / 2);
            var thumbAtCapture = CenterInWindow(thumb, window);

            var frame = await NextFrameAsync(window);
            var holdUntil = frame + TimeSpan.FromMilliseconds(200);
            while (frame < holdUntil) frame = await NextFrameAsync(window);

            Assert.Equal(offsetAtCapture, viewport.Offset);
            Assert.Equal(thumbAtCapture, CenterInWindow(thumb, window));
            var end = horizontal ? point.WithX(point.X + 12) : point.WithY(point.Y + 12);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.True(horizontal ? viewport.Offset.X > offsetAtCapture.X : viewport.Offset.Y > offsetAtCapture.Y);
            Assert.Same(tabs.Items[0], tabs.SelectedItem);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task ArrowHomeAndEndKeysSelectAndRevealTabs(int maxRows) => HeadlessTests.RunAsync(async _ =>
    {
        var tabs = new WorkspaceTabs { Width = 640, Height = 360, MaxTabRows = maxRows };
        var items = Enumerable.Range(1, 16)
            .Select(index => AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" }))
            .ToArray();
        var window = new Window { Width = 640, Height = 360, Content = tabs };
        try
        {
            window.Show();
            await HeadlessTests.WaitForAsync(() => tabs.HeaderViewport is { } header && header.ScrollBarMaximum != default);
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

    private static WorkspaceTabs CreateOverflowingTabs(int maxRows)
    {
        var tabs = new WorkspaceTabs { Width = 640, Height = 360, MaxTabRows = maxRows };
        for (var index = 1; index <= 40; index++)
            AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" });
        tabs.SelectedIndex = 0;
        return tabs;
    }

    private static Task<TimeSpan> NextFrameAsync(Window window)
    {
        var frame = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.RequestAnimationFrame(frame.SetResult);
        return frame.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static TabItem AddTab(WorkspaceTabs tabs, string name, Control content)
    {
        var item = new TabItem { Header = name, Content = content, Classes = { "focus-tab" } };
        tabs.Items.Add(item);
        return item;
    }

    private static IEnumerable<ScrollBar> VisibleScrollBars(ScrollViewer viewport) =>
        viewport.GetVisualDescendants().OfType<ScrollBar>().Where(bar => bar.IsVisible);

    private static Point CenterInWindow(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static bool IsInViewport(TabItem item, ScrollViewer viewport) =>
        item.TranslatePoint(default, viewport) is { } origin
        && new Rect(viewport.Viewport).Inflate(0.5).Contains(new Rect(origin, item.Bounds.Size));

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

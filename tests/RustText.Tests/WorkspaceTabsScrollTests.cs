using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.VisualTree;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class WorkspaceTabsScrollTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public Task MouseWheelScrollsOverflowingRowsWithoutChangingSelection(int maxRows) => HeadlessTests.RunAsync(async _ =>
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
            var oneRowHeight = viewport.Viewport.Height;
            Assert.Equal(0, viewport.ScrollBarMaximum.Y);
            Assert.DoesNotContain(viewport.GetVisualDescendants().OfType<ScrollBar>(), bar => bar.IsVisible);

            for (var index = 2; index <= 24; index++)
                AddTab(tabs, $"Tab {index}", new TextBlock { Text = $"Content {index}" });

            var lastTab = Assert.IsType<TabItem>(tabs.Items[^1]);
            await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum.Y > 0 && lastTab.Bounds.Height > 0);
            Assert.Equal(oneRowHeight * maxRows, viewport.Viewport.Height, precision: 3);
            Assert.Equal(0, viewport.ScrollBarMaximum.X);
            Assert.Single(viewport.GetVisualDescendants().OfType<ScrollBar>(),
                bar => bar.IsVisible && bar.Orientation == Orientation.Vertical);
            Assert.DoesNotContain(viewport.GetVisualDescendants().OfType<ScrollBar>(),
                bar => bar.IsVisible && bar.Orientation == Orientation.Horizontal);

            var headerPoint = CenterInWindow(viewport, window);
            window.MouseWheel(headerPoint, new Vector(0, -1));
            window.UpdateLayout();
            Assert.True(viewport.Offset.Y > 0);
            Assert.Same(firstTab, tabs.SelectedItem);
            var offset = viewport.Offset.Y;

            var actions = Assert.IsType<Button>(tabs.HeaderActions);
            window.MouseWheel(CenterInWindow(actions, window), new Vector(0, -1));
            Assert.Equal(offset, viewport.Offset.Y);

            window.MouseWheel(CenterInWindow(firstContent, window), new Vector(0, -1));
            Assert.Equal(offset, viewport.Offset.Y);

            window.MouseWheel(headerPoint, new Vector(0, 1));
            Assert.True(viewport.Offset.Y < offset);
            Assert.Same(firstTab, tabs.SelectedItem);
            Assert.False(IsInViewport(lastTab, viewport));

            tabs.SelectedItem = lastTab;
            await HeadlessTests.WaitForAsync(() => IsInViewport(lastTab, viewport));
            Assert.True(viewport.Offset.Y > 0);
            Assert.Same(lastTab, tabs.SelectedItem);

            tabs.SelectedItem = firstTab;
            await HeadlessTests.WaitForAsync(() => IsInViewport(firstTab, viewport));
            Assert.Equal(0, viewport.Offset.Y);

            foreach (var extraTab in tabs.Items.Skip(1).ToArray()) tabs.Items.Remove(extraTab);
            await HeadlessTests.WaitForAsync(() => viewport.ScrollBarMaximum.Y == 0
                && viewport.Viewport.Height == oneRowHeight);
            Assert.DoesNotContain(viewport.GetVisualDescendants().OfType<ScrollBar>(), bar => bar.IsVisible);
        }
        finally
        {
            window.Close();
        }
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

    private static TabItem AddTab(WorkspaceTabs tabs, string name, Control content)
    {
        var item = new TabItem { Header = name, Content = content, Classes = { "focus-tab" } };
        tabs.Items.Add(item);
        return item;
    }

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

using Avalonia.Controls;
using Avalonia.Media;

namespace RustText.Demo;

public partial class MainWindow
{
    private void SetTabContextMenu(WorkTab tab, ContextMenu context)
    {
        var colors = new MenuItem { Header = Ui.Text("Применить цвет к вкладке") };
        context.Items.Insert(0, colors);
        context.Opening += (_, _) =>
        {
            if (colors.Items.Count == 0) PopulateTabColorMenu(tab, colors);
            var selected = WorkspaceTabs.GetTabTint(tab.Item)?.Color;
            foreach (var item in colors.Items.OfType<MenuItem>())
                item.IsChecked = Equals(item.Tag, selected);
            colors.IsEnabled = !_closing && !_workspaceSwitchPending && !tab.CheckingSession && !tab.Closing;
        };
        tab.Item.ContextMenu = context;
    }

    private void PopulateTabColorMenu(WorkTab tab, MenuItem menu)
    {
        foreach (var (name, hex) in ColorPresets)
        {
            var color = Color.Parse(hex);
            var item = Command(name, () => Run(() => ChangeTabColorAsync(tab, color)));
            item.Tag = color;
            item.ToggleType = MenuItemToggleType.Radio;
            item.Icon = new Border
            {
                Width = 12, Height = 12, CornerRadius = new(6), Background = new SolidColorBrush(color)
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var reset = Command(Ui.Text("Сбросить цвет"), () => Run(() => ChangeTabColorAsync(tab, null)));
        reset.ToggleType = MenuItemToggleType.Radio;
        menu.Items.Add(reset);
    }

    private async Task ChangeTabColorAsync(WorkTab tab, Color? color)
    {
        if (_closing || _workspaceSwitchPending || tab.CheckingSession || tab.Closing
            || !_tabs.TryGetValue(tab.Id, out var current) || !ReferenceEquals(current, tab)
            || WorkspaceTabs.GetTabTint(tab.Item)?.Color == color) return;

        ApplyTabColor(tab, color);
        if (!tab.IsTransient) await SaveSessionAsync();
    }

    private static void ApplyTabColor(WorkTab tab, Color? color)
    {
        WorkspaceTabs.SetTabTint(tab.Item, color is { } shade ? new SolidColorBrush(shade, 0.22) : null);
        tab.Item.Classes.Set("tinted", color.HasValue);
    }

    private static string? TabColorHex(WorkTab tab) =>
        WorkspaceTabs.GetTabTint(tab.Item) is { } tint ? RgbHex(tint.Color) : null;
}

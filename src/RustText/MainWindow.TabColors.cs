using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace RustText.Demo;

public partial class MainWindow
{
    private void SetTabContextMenu(WorkTab tab, ContextMenu context)
    {
        context.Items.Insert(0, CreateTabActionStrip(tab, context));
        context.Items.Insert(1, new Separator());
        tab.Item.ContextMenu = context;
    }

    private Button CreateTabColorButton(WorkTab tab, ContextMenu context)
    {
        var ring = new Border
        {
            Width = 14, Height = 14, CornerRadius = new(7),
            BorderBrush = FocusTheme.Toolbar, BorderThickness = new Thickness(1.5),
            Background = Brushes.Transparent
        };
        var button = new Button { Content = ring };
        PrepareTabMenuAction(button, "TabMenuColor", Ui.Text("Применить цвет к вкладке"));
        var swatches = new List<(Color Color, ToggleButton Button)>();
        var palette = new WrapPanel { ItemSpacing = 4, LineSpacing = 4, MaxWidth = 8 * 24 + 7 * 4 };
        Flyout flyout = null!;
        var reset = FocusButton(Button(Ui.Text("Сбросить цвет"), () =>
        {
            flyout.Hide();
            context.Close();
            Run(() => ChangeTabColorAsync(tab, null));
        }));
        reset.HorizontalAlignment = HorizontalAlignment.Stretch;
        reset.HorizontalContentAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(reset, Ui.Text("Сбросить цвет"));
        foreach (var (name, hex) in ColorPresets)
        {
            var color = Color.Parse(hex);
            var swatch = new ToggleButton
            {
                Content = new Border
                {
                    Width = 14, Height = 14, CornerRadius = new(7), Background = new SolidColorBrush(color)
                }
            };
            swatch.Classes.Add("workspace-swatch");
            swatch.Width = 24;
            swatch.Height = 24;
            swatch.MinWidth = 24;
            swatch.MinHeight = 24;
            swatch.Padding = new Thickness(0);
            AutomationProperties.SetName(swatch, name);
            AutomationProperties.SetAutomationId(swatch, $"TabColor-{hex[1..]}");
            ToolTip.SetTip(swatch, name);
            ToolTip.SetShowOnDisabled(swatch, true);
            swatch.Click += (_, _) =>
            {
                flyout.Hide();
                context.Close();
                Run(() => ChangeTabColorAsync(tab, color));
            };
            swatches.Add((color, swatch));
            palette.Children.Add(swatch);
        }
        flyout = new Flyout
        {
            Content = new StackPanel { Spacing = 8, Margin = new Thickness(10), Children = { palette, reset } },
            Placement = PlacementMode.Bottom
        };
        button.Flyout = flyout;
        context.Closed += (_, _) => flyout.Hide();
        context.Opening += (_, _) =>
        {
            var selected = WorkspaceTabs.GetTabTint(tab.Item)?.Color;
            ring.Background = selected is { } shade ? new SolidColorBrush(shade) : Brushes.Transparent;
            button.IsEnabled = !_closing && !_workspaceSwitchPending && !tab.CheckingSession && !tab.Closing;
            foreach (var (color, swatch) in swatches)
            {
                swatch.IsChecked = selected == color;
                swatch.IsEnabled = button.IsEnabled;
            }
            reset.IsEnabled = button.IsEnabled;
        };
        return button;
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

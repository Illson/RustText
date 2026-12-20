using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace RustText.Demo;

public partial class MainWindow
{
    private static (string Name, string Hex)[] ColorPresets =>
    [
        (Ui.Text("Синий"), "#75A9FF"), (Ui.Text("Голубой"), "#8DD9F5"), (Ui.Text("Бирюзовый"), "#60D4CD"), (Ui.Text("Мятный"), "#78DCB0"),
        (Ui.Text("Зелёный"), "#8AD196"), (Ui.Text("Салатовый"), "#B7D982"), (Ui.Text("Жёлтый"), "#F2DE79"), (Ui.Text("Золотой"), "#F1BF69"),
        (Ui.Text("Персиковый"), "#F6AE82"), (Ui.Text("Красный"), "#F18A83"), (Ui.Text("Розовый"), "#E88EB9"), (Ui.Text("Сиреневый"), "#BAA0F3"),
        (Ui.Text("Фиолетовый"), "#A58BF0"), (Ui.Text("Серо-синий"), "#8199B6"), (Ui.Text("Серый"), "#A5ABB6"), (Ui.Text("Белый"), "#EDF0F6")
    ];

    private sealed class WorkspaceColorPicker
    {
        private readonly TextBox _hex;
        private readonly List<(Color Shade, ToggleButton Button)> _presets = [];
        private Color _color;
        private bool _updating;

        public WorkspaceColorPicker()
        {
            _color = Color.Parse(ColorPresets[0].Hex);
            _hex = new TextBox
            {
                Text = RgbHex(_color), IsVisible = false, MaxLength = 7, Width = 110,
                PlaceholderText = "#RRGGBB", HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(_hex, "WorkspaceColorInput");
            AutomationProperties.SetName(_hex, Ui.Text("Точный цвет рамки"));
            _hex.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty && !_updating
                    && Color.TryParse(_hex.Text, out var parsed))
                    SetColor(Color.FromRgb(parsed.R, parsed.G, parsed.B), updateInput: false);
            };
            _hex.LostFocus += (_, _) =>
            {
                if (!Color.TryParse(_hex.Text, out _)) _hex.Text = RgbHex(_color);
            };

            var palette = new WrapPanel { ItemSpacing = 4, LineSpacing = 4 };
            foreach (var (name, hex) in ColorPresets)
            {
                var shade = Color.Parse(hex);
                var button = new ToggleButton
                {
                    IsChecked = _color == shade,
                    Content = new Border { Width = 18, Height = 18, CornerRadius = new(9), Background = new SolidColorBrush(shade) }
                };
                button.Classes.Add("workspace-swatch");
                AutomationProperties.SetName(button, name);
                AutomationProperties.SetAutomationId(button, $"WorkspaceColor-{hex[1..]}");
                ToolTip.SetTip(button, name);
                button.Click += (_, _) =>
                {
                    SetColor(shade);
                    _hex.IsVisible = false;
                };
                _presets.Add((shade, button));
                palette.Children.Add(button);
            }

            var custom = new Button { Content = "+", FontSize = 17 };
            custom.Classes.Add("workspace-swatch");
            AutomationProperties.SetName(custom, Ui.Text("Свой цвет"));
            AutomationProperties.SetAutomationId(custom, "WorkspaceCustomColor");
            ToolTip.SetTip(custom, Ui.Text("Свой цвет"));
            custom.Click += (_, _) =>
            {
                _hex.IsVisible = !_hex.IsVisible;
                if (!_hex.IsVisible) return;
                _hex.Text = RgbHex(_color);
                _hex.Focus();
            };
            palette.Children.Add(custom);
            View = new StackPanel { Spacing = 5, Children = { palette, _hex } };
        }

        public StackPanel View { get; }
        public Color Color => _color;
        public event Action<Color>? ColorChanged;

        private void SetColor(Color color, bool updateInput = true)
        {
            _color = color;
            if (updateInput && _hex.Text != RgbHex(color))
            {
                _updating = true;
                _hex.Text = RgbHex(color);
                _updating = false;
            }
            foreach (var (shade, button) in _presets) button.IsChecked = color == shade;
            ColorChanged?.Invoke(color);
        }
    }

    private static string RgbHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}

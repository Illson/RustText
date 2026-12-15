using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using RustText.Demo.Editor;

namespace RustText.Demo;

public partial class MainWindow
{
    private static readonly (AppTheme Theme, string Key, string Label)[] ThemeOptions =
    [
        (AppTheme.Focus, "focus", Ui.Text("Фокус")),
        (AppTheme.Neon, "neon", Ui.Text("Неон")),
        (AppTheme.ViceCity, "vice_city", "Vice City"),
        (AppTheme.Astra, "astra", "Astra"),
        (AppTheme.Saturn, "saturn", Ui.Text("Сатурн"))
    ];

    private const string FontAssets = "avares://rusttext/Assets/Fonts";
    private static readonly (string Key, string Label, FontFamily? Family)[] FontOptions =
    [
        ("default", Ui.Text("Стандартный"), null),
        ("monocraft", "Monocraft", new FontFamily(FontAssets + "#Monocraft")),
        ("jetbrains_mono", "JetBrains Mono", new FontFamily(FontAssets + "#JetBrains Mono")),
        ("monospace", "Monospace", new FontFamily("Lucida Console, Consolas, monospace"))
    ];

    private MenuItem _themeMenu = null!;
    private ToggleButton _saturnButton = null!;
    private MenuItem _fontMenu = null!;
    private MenuItem _smoothCaretMenu = null!;
    private Slider _glassSlider = null!;
    private TextBlock _glassValue = null!;
    private int? _glassMenuRevision;
    private Task _glassMenuSave = Task.CompletedTask;

    private AppTheme SelectedTheme => ThemeOptions.FirstOrDefault(option => option.Key == WorkspaceThemeKey).Theme;
    private string WorkspaceThemeKey => GetWorkspaceThemeKey(_workspaceId);
    private int SelectedFontIndex => Math.Max(0, Array.FindIndex(FontOptions, option => option.Key == Settings.EditorFont));
    private FontFamily? SelectedFont => FontOptions[SelectedFontIndex].Family;

    private string GetWorkspaceThemeKey(string workspaceId)
    {
        var saved = workspaceId == WorkspaceCatalogStore.DefaultWorkspaceId
            ? null : _workspace.Catalog?.Workspaces.FirstOrDefault(item => item.Id == workspaceId)?.Theme;
        return ThemeOptions.FirstOrDefault(option => option.Key == saved).Key
            ?? ThemeOptions.FirstOrDefault(option => option.Key == Settings.Theme).Key
            ?? ThemeOptions[0].Key;
    }

    private sealed class AppearanceChoice : MenuItem
    {
        public AppearanceChoice(string label, Action choose)
        {
            Header = label;
            ToggleType = MenuItemToggleType.Radio;
            Click += (_, _) => choose();
        }

        protected override Type StyleKeyOverride => typeof(MenuItem);
        protected override AutomationPeer OnCreateAutomationPeer() => new AppearanceChoicePeer(this);
    }

    private sealed class AppearanceChoicePeer(MenuItem owner) : MenuItemAutomationPeer(owner), IToggleProvider
    {
        ToggleState IToggleProvider.ToggleState => Owner.IsChecked ? ToggleState.On : ToggleState.Off;

        // Setting the radio mark alone skips persistence and cannot switch Saturn back to Astra.
        void IToggleProvider.Toggle() => Invoke();
    }

    private MenuItem BuildThemeMenu()
    {
        _themeMenu = new MenuItem { Header = Ui.Text("_Тема") };
        foreach (var option in ThemeOptions)
        {
            if (option.Theme == AppTheme.Saturn) continue;
            var item = new AppearanceChoice(Ui.TranslateLabel(option.Label), () => Run(() => SelectThemeAsync(option.Key)))
                { Tag = option.Theme };
            if (option.Theme == AppTheme.Astra) AddSaturnButton(item, option.Label);
            _themeMenu.Items.Add(item);
        }
        _themeMenu.Items.Add(new Separator());
        _fontMenu = new MenuItem { Header = Ui.Text("Шрифт") };
        foreach (var option in FontOptions)
        {
            var item = new AppearanceChoice(Ui.TranslateLabel(option.Label), () => Run(async () =>
            {
                try { await SaveWorkspaceSettingsAsync(settings => settings with { EditorFont = option.Key }); }
                finally { RefreshFontMenu(); }
            }));
            _fontMenu.Items.Add(item);
        }
        _fontMenu.Items.Add(new Separator());
        _fontMenu.Items.Add(FontLicenseCommand("Monocraft", "Monocraft-OFL.txt"));
        _fontMenu.Items.Add(FontLicenseCommand("JetBrains Mono", "JetBrainsMono-OFL.txt"));
        _themeMenu.Items.Add(_fontMenu);
        _smoothCaretMenu = new MenuItem { Header = Ui.Text("Плавный курсор"), ToggleType = MenuItemToggleType.CheckBox };
        _themeMenu.Items.Add(_smoothCaretMenu);
        _themeMenu.Items.Add(BuildGlassMenuItem());
        _themeMenu.PropertyChanged += (_, change) =>
        {
            if (change.Property != MenuItem.IsSubMenuOpenProperty || _themeMenu.IsSubMenuOpen) return;
            if (_glassMenuRevision is { } revision && revision == _workspace.GlassPreviewRevision
                && _workspace.GlassPreviewIntensity is { } intensity)
                _glassMenuSave = GuardAsync(() => SaveGlassMenuAsync(intensity, revision));
            _glassMenuRevision = null;
        };
        RefreshThemeMenu();
        return _themeMenu;
    }

    private void AddSaturnButton(MenuItem item, string label)
    {
        var saturn = ThemeOptions.Single(option => option.Theme == AppTheme.Saturn);
        _saturnButton = new ToggleButton
        {
            Classes = { "focus-icon" }, Width = 38, BorderThickness = new Thickness(1),
            Content = new Avalonia.Controls.Shapes.Path
            {
                Width = 24, Height = 18, Stroke = FocusTheme.Warning, StrokeThickness = 1.5,
                StrokeLineCap = PenLineCap.Round,
                Data = Geometry.Parse("M 5.5,9 A 6.5,6.5 0 1 1 18.5,9 A 6.5,6.5 0 1 1 5.5,9 Z " +
                    "M 5.5,9 C -12,22 36,3 17,4.8")
            }
        };
        var saturnLabel = Ui.TranslateLabel(saturn.Label);
        AutomationProperties.SetName(_saturnButton, saturnLabel);
        ToolTip.SetTip(_saturnButton, saturnLabel);
        void SelectSaturn()
        {
            TopMenu.Close();
            Run(() => SelectThemeAsync(saturn.Key));
        }
        _saturnButton.Click += (_, _) => SelectSaturn();
        // The menu releases capture between rows, but Astra and Saturn share one row.
        _saturnButton.PointerMoved += (_, e) =>
        {
            if (!_saturnButton.IsPressed) return;
            var point = e.GetCurrentPoint(_saturnButton);
            if (point.Properties.IsLeftButtonPressed && !new Rect(_saturnButton.Bounds.Size).Contains(point.Position))
                e.Pointer.Capture(null);
        };
        // A drag started outside the button leaves the release unhandled for the Astra row.
        item.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left
                || !new Rect(_saturnButton.Bounds.Size).Contains(e.GetPosition(_saturnButton))) return;
            e.Handled = true;
            SelectSaturn();
        };
        item.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Right && item.IsFocused) e.Handled = _saturnButton.Focus(NavigationMethod.Directional);
            else if (e.Key == Key.Left && _saturnButton.IsFocused) e.Handled = item.Focus(NavigationMethod.Directional);
        };
        AutomationProperties.SetName(item, label);
        // The radio mark belongs to the whole row. Announce which theme it represents.
        _saturnButton.IsCheckedChanged += (_, _) =>
            AutomationProperties.SetName(item, _saturnButton.IsChecked == true
                ? Ui.Format($"Выбрана тема «{Ui.TranslateLabel(saturn.Label)}». Нажмите Enter, чтобы включить {label}")
                : label);
        item.Padding = new Thickness(4, 1);
        item.Header = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Children = { new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, _saturnButton }
        };
    }

    private MenuItem FontLicenseCommand(string name, string fileName)
    {
        string Title() => Ui.Format($"Лицензия {name}");
        return Command(Ui.Format($"{Title()}…"), () => Run(() =>
        {
            using var license = new StreamReader(AssetLoader.Open(new Uri($"{FontAssets}/{fileName}")));
            var text = new SelectableTextBlock { Text = license.ReadToEnd(), TextWrapping = TextWrapping.Wrap };
            return Dialog(Title(), DialogPanel(text), 640).ShowDialog(this);
        }));
    }

    private void RefreshFontMenu()
    {
        var selected = SelectedFontIndex;
        for (var index = 0; index < FontOptions.Length; index++)
            ((MenuItem)_fontMenu.Items[index]!).IsChecked = index == selected;
    }

    private MenuItem BuildGlassMenuItem()
    {
        const string label = "Liquid Glass";
        _glassValue = new TextBlock { Width = 68, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _glassSlider = new Slider
        {
            Minimum = 0, Maximum = 100, Width = 114,
            TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1, LargeChange = 10
        };
        AutomationProperties.SetName(_glassSlider, Ui.Text("Интенсивность Liquid Glass"));
        var header = new StackPanel
        {
            Spacing = 10, Orientation = Orientation.Horizontal,
            Children = { new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, _glassSlider, _glassValue }
        };
        var item = new MenuItem { Header = header, Padding = new Thickness(9, 2) };
        AutomationProperties.SetName(item, label);
        item.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && ReferenceEquals(e.Source, item))
                e.Handled = _glassSlider.Focus();
        };
        // Let the slider finish dragging without treating its release as a menu command.
        item.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            _glassSlider.Focus(NavigationMethod.Pointer);
            e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _glassSlider.ValueChanged += (_, _) =>
        {
            var intensity = (int)_glassSlider.Value;
            if (intensity == EffectiveGlassIntensity) return;
            _workspace.GlassPreviewIntensity = intensity;
            _glassMenuRevision = ++_workspace.GlassPreviewRevision;
            ApplyWorkspaceGlass();
        };
        return item;
    }

    private async Task SaveGlassMenuAsync(int intensity, int revision)
    {
        try
        {
            await SaveWorkspaceSettingsAsync(settings => settings with { GlassIntensity = intensity });
        }
        finally
        {
            if (revision == _workspace.GlassPreviewRevision)
            {
                _workspace.GlassPreviewIntensity = null;
                ApplyWorkspaceGlass();
            }
        }
    }

    private void RefreshGlassMenu(int intensity)
    {
        _glassSlider.Value = intensity;
        _glassValue.Text = intensity == 0 ? Ui.Text("0% · Выкл.") : $"{intensity}%";
    }

    private void UpdateTitlePalmClip(object? sender, EventArgs e)
    {
        if (TitlePalm.Parent is not Visual host || TitlePalmAnchor.TranslatePoint(default, host) is not { } origin) return;
        var offset = (TranslateTransform)TitlePalm.RenderTransform!;
        offset.X = origin.X;
        offset.Y = origin.Y;
        var height = TitleBar.Bounds.Height;
        if (!_home && !ToolbarHost.IsVisible)
        {
            // Only extend into the top tab strip underneath the motif, not into the editor or a lower split.
            var center = new Point(TitlePalmAnchor.Bounds.Width / 2, height);
            foreach (var group in Groups())
            {
                var bar = group.Tabs.HeaderBar;
                if (bar is null || TitlePalmAnchor.TranslatePoint(center, bar) is not { } point
                    || Math.Abs(point.Y) > 1 || point.X < 0 || point.X >= bar.Bounds.Width)
                    continue;
                height += bar.Bounds.Height - point.Y;
                break;
            }
        }
        var clip = new Rect(0, 0, TitlePalm.Bounds.Width, height);
        if (TitlePalm.Clip?.Bounds != clip)
            TitlePalm.Clip = new RectangleGeometry(clip);
    }

    private async Task SelectThemeAsync(string key)
    {
        try
        {
            var workspaceId = _workspaceId;
            if (workspaceId == WorkspaceCatalogStore.DefaultWorkspaceId)
            {
                await SaveWorkspaceSettingsAsync(settings => settings with { Theme = key });
                return;
            }

            await _workspace.WorkspaceSwitchGate.WaitAsync(_lifetime.Token);
            try
            {
                _workspace.Catalog = await _workspace.CatalogStore.SetThemeAsync(workspaceId, key, _lifetime.Token);
                ApplyWorkspaceTheme();
            }
            finally { _workspace.WorkspaceSwitchGate.Release(); }
        }
        finally { RefreshThemeMenu(); }
    }

    private void ApplyWorkspaceTheme()
    {
        var active = _workspace.Windows.FirstOrDefault(window => window.IsActive && !window._closed) ?? this;
        FocusTheme.Apply(active.SelectedTheme);
        ApplyWorkspaceGlass();
        foreach (var window in _workspace.Windows)
        {
            window.RefreshThemeMenu();
            window.RefreshWorkspaceButton();
        }
    }

    private void SmoothCaretMenuChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != MenuItem.IsCheckedProperty) return;
        var enabled = _smoothCaretMenu.IsChecked;
        Run(async () =>
        {
            try { await SaveWorkspaceSettingsAsync(settings => settings with { SmoothCaret = enabled }); }
            finally { RefreshThemeMenu(); }
        });
    }

    private void RefreshThemeMenu()
    {
        _themeMenu.IsEnabled = _workspace.SettingsReady;
        _smoothCaretMenu.PropertyChanged -= SmoothCaretMenuChanged;
        _smoothCaretMenu.IsChecked = Settings.SmoothCaret;
        _smoothCaretMenu.PropertyChanged += SmoothCaretMenuChanged;
        SetValue(EditorCaret.SmoothProperty, Settings.SmoothCaret);
        var selected = SelectedTheme;
        var row = selected == AppTheme.Saturn ? AppTheme.Astra : selected;
        foreach (var item in _themeMenu.Items.OfType<MenuItem>())
            if (item.Tag is AppTheme theme) item.IsChecked = theme == row;
        _saturnButton.IsChecked = selected == AppTheme.Saturn;
        RefreshFontMenu();
        RefreshGlassMenu(EffectiveGlassIntensity);
    }
}

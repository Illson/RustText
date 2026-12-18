using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ThemeMenuTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task MenuPopupsUseTheCurrentPalette() => HeadlessTests.RunAsync(async _ =>
    {
        var previous = FocusTheme.Current;
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)typeof(MainWindow).GetField("_restoreFinished", Private)!.GetValue(window)!);
            var menu = window.FindControl<Menu>("TopMenu")!;
            FocusTheme.Apply(AppTheme.Neon);
            var color = FocusTheme.Panel.Color;
            var roots = menu.Items.OfType<MenuItem>().ToArray();
            foreach (var root in roots) AssertPopup(root);

            var tools = Assert.Single(roots, item => item.Classes.Contains("tools-menu"));
            tools.IsSubMenuOpen = true;
            window.UpdateLayout();
            var editor = Assert.Single(tools.Items.OfType<MenuItem>(), item => Equals(item.Header, "Редактор и просмотр"));
            AssertPopup(editor);
            editor.IsSubMenuOpen = true;
            window.UpdateLayout();
            var scale = Assert.Single(editor.Items.OfType<MenuItem>(), item => Equals(item.Header, "Масштаб текста"));
            AssertPopup(scale);
            tools.IsSubMenuOpen = false;

            var host = window.FindControl<Menu>("TopMenu")!;
            var context = new ContextMenu { Items = { new MenuItem { Header = "test" } } };
            host.ContextMenu = context;
            context.Open(host);
            window.UpdateLayout();
            Assert.Same(FocusTheme.Panel, context.Background);
            Assert.Equal(new CornerRadius(8), context.CornerRadius);
            FocusTheme.Apply(AppTheme.Saturn);
            Assert.NotEqual(color, ((SolidColorBrush)context.Background!).Color);
            foreach (var root in roots) AssertPopup(root);
            context.Close();

            static void AssertPopup(MenuItem item)
            {
                item.ApplyTemplate();
                var popup = Assert.IsType<Popup>(item.GetVisualDescendants().First(element => element is Popup));
                var border = Assert.IsType<Border>(popup.Child);
                Assert.Same(FocusTheme.Panel, border.Background);
                Assert.Equal(new CornerRadius(8), border.CornerRadius);
            }
        }
        finally
        {
            FocusTheme.Apply(previous);
            window.Close();
        }
    });

    [Fact]
    public Task LastStarStaysVisibleUntilTheEdgeReachesIt() => HeadlessTests.RunAsync(_ =>
    {
        var sky = new TitleSky();
        // The seeded tenth star is at x ≈ 368.66 DIP in the interval [360, 400).
        Assert.Equal(10, sky.VisibleStarCount(400));
        Assert.Equal(10, sky.VisibleStarCount(399));
        Assert.Equal(9, sky.VisibleStarCount(368));
        Assert.Equal(10, sky.VisibleStarCount(369));
        return Task.CompletedTask;
    });

    [Fact]
    public Task MeteorsWaitAtLeastAMinuteEvenOnStartup() => HeadlessTests.RunAsync(_ =>
    {
        var sky = new TitleSky();
        var seconds = 0;
        for (var flight = 0; flight < 3; flight++)
        {
            var previousEnd = seconds;
            while (seconds - previousEnd <= 180 && sky.AdvanceMeteor(seconds) is null) seconds++;
            Assert.InRange(seconds - previousEnd, 60, 180);
            Assert.Equal(.5, sky.AdvanceMeteor(seconds + 1));
            seconds += 2;
            Assert.Null(sky.AdvanceMeteor(seconds));
        }
        // A missed flight must not be replayed after a long gap between frames.
        Assert.Null(sky.AdvanceMeteor(seconds + 3600));
        return Task.CompletedTask;
    });

    [Fact]
    public Task ActiveSkyTracksAnimationSettingsWithoutLosingFocus() => HeadlessTests.RunAsync(async _ =>
    {
        var previousTheme = FocusTheme.Current;
        var enabled = true;
        var sky = new TitleSky(() => enabled);
        var window = new Window { Content = sky, Width = 400, Height = 60 };
        var timer = (DispatcherTimer)typeof(TitleSky).GetField("_timer", Private)!.GetValue(sky)!;
        var clock = (Stopwatch)typeof(TitleSky).GetField("_clock", Private)!.GetValue(sky)!;
        var notify = typeof(TitleSky).GetMethod("WindowMessage", Private)!
            .CreateDelegate<Win32Properties.CustomWndProcHookCallback>(sky);
        try
        {
            FocusTheme.Apply(AppTheme.Astra);
            window.Show();
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() => window.IsActive && timer.IsEnabled);
            Assert.True(clock.IsRunning);

            var handled = false;
            enabled = false;
            notify(0, 0x001A, 0x1043, 0, ref handled); // WM_SETTINGCHANGE, SPI_SETCLIENTAREAANIMATION
            Assert.False(handled);
            Assert.True(window.IsActive);
            Assert.False(timer.IsEnabled);
            Assert.False(clock.IsRunning);

            enabled = true;
            notify(0, 0x001A, 0, 0, ref handled); // Generic settings broadcast
            Assert.True(window.IsActive);
            Assert.True(timer.IsEnabled);
            Assert.True(clock.IsRunning);

            window.Content = null;
            window.UpdateLayout();
            Assert.False(timer.IsEnabled);
            Assert.False(clock.IsRunning);
        }
        finally
        {
            window.Close();
            FocusTheme.Apply(previousTheme);
        }
    });

    [Fact]
    public Task AnimatedGlassUsesWallpaperAndJoinsTheTabStripWithoutASeam() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { Theme = "astra", GlassIntensity = 80 });
        var window = await ShowWindowAsync();
        try
        {
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(window, ["Стекло"]);
            var title = window.FindControl<Border>("TitleBar")!;
            foreach (var theme in new[] { AppTheme.Astra, AppTheme.Saturn })
            {
                FocusTheme.Apply(theme);
                if (OperatingSystem.IsWindows())
                    Assert.Equal(WindowTransparencyLevel.Mica, Assert.Single(window.TransparencyLevelHint));
                window.UpdateLayout();
                var edge = FramePixels(window, new Rect(0, title.Bounds.Height - 1, title.Bounds.Width, 2));
                Assert.Equal(edge[..(edge.Length / 2)], edge[(edge.Length / 2)..]);
            }
            FocusTheme.Apply(AppTheme.Focus);
            if (OperatingSystem.IsWindows())
                Assert.Contains(WindowTransparencyLevel.AcrylicBlur, window.TransparencyLevelHint);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SpaceThemesKeepTheSkyInsideTheDraggableTitleArea() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var window = await ShowWindowAsync();
        try
        {
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(window, ["Звёздное небо"]);
            var sky = Assert.Single(window.GetVisualDescendants().OfType<TitleSky>());
            var drag = window.FindControl<Border>("TitleDragArea")!;
            var astra = Assert.Single(Options(window), item => AutomationProperties.GetName(item) == "Astra");
            Assert.DoesNotContain(Options(window), item => Equals(item.Header, "Сатурн"));
            Assert.False(sky.IsVisible);
            foreach (var (theme, key, width, color) in new[]
            {
                (AppTheme.Astra, "astra", 1080, "#071321"), (AppTheme.Saturn, "saturn", 650, "#0A171A")
            })
            {
                window.Width = width;
                var menu = await OpenThemeMenuAsync(window);
                var popup = TopLevel.GetTopLevel(astra)!;
                var saturn = Assert.Single(astra.GetVisualDescendants().OfType<ToggleButton>());
                Assert.Equal("Сатурн", AutomationProperties.GetName(saturn));
                var label = astra.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "Astra");
                var left = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), popup)!.Value;
                var right = saturn.TranslatePoint(new Point(saturn.Bounds.Width / 2, saturn.Bounds.Height / 2), popup)!.Value;
                Assert.True(right.X > left.X && Math.Abs(right.Y - left.Y) <= 1);
                var click = theme == AppTheme.Astra ? left : right;
                popup.MouseMove(click);
                popup.MouseDown(click, MouseButton.Left);
                popup.MouseUp(click, MouseButton.Left);
                await HeadlessTests.WaitForAsync(() => FocusTheme.Current == theme);
                Assert.False(menu.IsSubMenuOpen);
                Assert.True(astra.IsChecked);
                Assert.Equal(theme == AppTheme.Saturn, saturn.IsChecked);
                Assert.Equal(key, (await storage.LoadSettingsAsync()).Theme);
                var editor = WindowPixels(window).Editor;
                Assert.True(sky.IsVisible);
                Assert.True(sky.ClipToBounds);
                Assert.Equal(drag.Bounds, sky.Bounds);
                var point = sky.TranslatePoint(new Point(sky.Bounds.Width / 2, 18), window)!.Value;
                Assert.Same(drag, window.InputHitTest(point));
                Assert.Equal(Color.Parse(color), Background(window));
                if (WindowsMotionSettings.AnimationsEnabled)
                {
                    var area = new Rect(sky.TranslatePoint(default, window)!.Value, sky.Bounds.Size);
                    var first = FramePixels(window, area);
                    await HeadlessTests.WaitForAsync(() => !FramePixels(window, area).SequenceEqual(first));
                }
                Assert.Equal(editor, WindowPixels(window).Editor);
            }
            await SelectAsync(window, storage, "Фокус", "focus");
            Assert.False(sky.IsVisible);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("Неон", false)]
    [InlineData("Неон", true)]
    [InlineData("Vice City", true)]
    [InlineData("Astra", true)]
    [InlineData("Сатурн", false)]
    [InlineData("Сатурн", true)]
    public Task DraggingToAstraRowSelectsThemeUnderPointer(string from, bool releaseOnPlanet) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var storage = StorageService.OpenForTesting(profile);
            var window = await ShowWindowAsync();
            try
            {
                var menu = await OpenThemeMenuAsync(window);
                var row = Options(window).Single(item => Equals(item.Tag, AppTheme.Astra));
                var popup = TopLevel.GetTopLevel(row)!;
                var planet = Assert.Single(row.GetVisualDescendants().OfType<ToggleButton>());
                var label = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "Astra");
                Point Center(Control control) =>
                    control.TranslatePoint(control.Bounds.Center - control.Bounds.Position, popup)!.Value;
                var start = Center(from switch
                {
                    "Astra" => label,
                    "Сатурн" => planet,
                    _ => Options(window).Single(item => Equals(item.Header, from))
                });
                var end = Center(releaseOnPlanet ? planet : label);
                popup.MouseMove(start);
                popup.MouseDown(start, MouseButton.Left);
                if (from == "Сатурн" && releaseOnPlanet)
                    popup.MouseMove(Center(label), RawInputModifiers.LeftMouseButton);
                popup.MouseMove(end - new Vector(1, 0), RawInputModifiers.LeftMouseButton);
                popup.MouseMove(end, RawInputModifiers.LeftMouseButton);
                popup.MouseUp(end, MouseButton.Left);

                Assert.False(menu.IsSubMenuOpen);
                await HeadlessTests.WaitForAsync(() => FocusTheme.Current != AppTheme.Focus);
                Assert.Equal(releaseOnPlanet ? "saturn" : "astra", (await storage.LoadSettingsAsync()).Theme);
                Assert.Equal(releaseOnPlanet ? AppTheme.Saturn : AppTheme.Astra, FocusTheme.Current);
                Assert.Equal(releaseOnPlanet, planet.IsChecked);
                Assert.True(row.IsChecked);
            }
            finally { await CloseAsync(window); }
        });

    [Theory]
    [InlineData("focus")]
    [InlineData("saturn")]
    public Task AutomationToggleAppliesAndSavesAstraFromEitherRowState(string initial) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { Theme = initial });
        var window = await ShowWindowAsync();
        try
        {
            var menu = await OpenThemeMenuAsync(window);
            var row = Options(window).Single(item => Equals(item.Tag, AppTheme.Astra));
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(ControlAutomationPeer.CreatePeerForElement(row));
            Assert.Equal(initial == "saturn" ? ToggleState.On : ToggleState.Off, toggle.ToggleState);

            toggle.Toggle();

            await HeadlessTests.WaitForAsync(() => FocusTheme.Current == AppTheme.Astra);
            Assert.False(menu.IsSubMenuOpen);
            Assert.Equal("astra", (await storage.LoadSettingsAsync()).Theme);
            Assert.Equal(ToggleState.On, toggle.ToggleState);
            Assert.Equal("Astra", AutomationProperties.GetName(row));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task AutomationToggleAppliesTheSelectedEditorFont() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var window = await ShowWindowAsync();
        try
        {
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(window, ["Text"]);
            await OpenThemeMenuAsync(window);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            var fonts = Options(window).Single(item => Equals(item.Header, "Шрифт"));
            fonts.IsSubMenuOpen = true;
            var row = FontChoices(window).Single(item => Equals(item.Header, "Monocraft"));
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(ControlAutomationPeer.CreatePeerForElement(row));
            toggle.Toggle();

            await HeadlessTests.WaitForAsync(() => new Typeface(editor.FontFamily).GlyphTypeface.FamilyName == "Monocraft");
            Assert.Equal("monocraft", (await storage.LoadSettingsAsync()).EditorFont);
            Assert.Same(row, CheckedFont(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SaturnMenuAndAccessibilityFollowLanguagePreviewAndRollback() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { Theme = "saturn", Language = "ru" });
        var window = await ShowWindowAsync();
        try
        {
            var menu = ThemeMenu(window);
            var row = Options(window).Single(item => Equals(item.Tag, AppTheme.Astra));
            var planet = Assert.Single(Assert.IsType<StackPanel>(row.Header).Children.OfType<ToggleButton>());
            var originalAnnouncement = AutomationProperties.GetName(row);
            Assert.Contains("Сатурн", originalAnnouncement);
            Assert.Equal("Сатурн", AutomationProperties.GetName(planet));
            Assert.Equal("Сатурн", ToolTip.GetTip(planet));

            var settings = (Task)typeof(MainWindow).GetMethod("ShowSettingsAsync", Private)!.Invoke(window, null)!;
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible));
            var dialog = Assert.Single(window.OwnedWindows);
            var language = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(),
                box => AutomationProperties.GetAutomationId(box) == "SettingsLanguage");
            language.SelectedItem = "English";
            Assert.Equal("en", Ui.Language);
            Assert.Equal(Ui.Text("_Тема"), menu.Header);
            Assert.Equal("Saturn", AutomationProperties.GetName(planet));
            Assert.Equal("Saturn", ToolTip.GetTip(planet));
            var announcement = AutomationProperties.GetName(row);
            Assert.Contains("Saturn", announcement);
            Assert.Contains("Enter", announcement);
            Assert.Contains("Astra", announcement);
            Assert.Equal(AppTheme.Saturn, FocusTheme.Current);
            Assert.True(planet.IsChecked);
            Assert.True(row.IsChecked);

            dialog.Close();
            await settings;
            Assert.Equal("ru", Ui.Language);
            Assert.Equal("_Тема", menu.Header);
            Assert.Equal("Сатурн", AutomationProperties.GetName(planet));
            Assert.Equal("Сатурн", ToolTip.GetTip(planet));
            Assert.Equal(originalAnnouncement, AutomationProperties.GetName(row));
            var saved = await storage.LoadSettingsAsync();
            Assert.Equal("ru", saved.Language);
            Assert.Equal("saturn", saved.Theme);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Fact]
    public Task SaturnCanBeChosenFromAstraWithTheKeyboard() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var window = await ShowWindowAsync();
        try
        {
            var menu = await OpenThemeMenuAsync(window);
            var row = Options(window).Single(item => AutomationProperties.GetName(item) == "Astra");
            var button = Assert.Single(row.GetVisualDescendants().OfType<ToggleButton>());
            var popup = TopLevel.GetTopLevel(row)!;
            Assert.True(row.Focus());
            popup.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
            Assert.True(button.IsFocused);
            popup.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, "");
            Assert.True(row.IsFocused);
            popup.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
            popup.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            await HeadlessTests.WaitForAsync(() => FocusTheme.Current == AppTheme.Saturn);
            Assert.False(menu.IsSubMenuOpen);
            Assert.Equal("saturn", (await storage.LoadSettingsAsync()).Theme);

            menu = await OpenThemeMenuAsync(window);
            var rowPeer = ControlAutomationPeer.CreatePeerForElement(row)!;
            var buttonPeer = ControlAutomationPeer.CreatePeerForElement(button)!;
            var rowToggle = Assert.IsAssignableFrom<IToggleProvider>(rowPeer);
            var buttonToggle = Assert.IsAssignableFrom<IToggleProvider>(buttonPeer);
            Assert.True(row.Focus());
            Assert.Equal("Выбрана тема «Сатурн». Нажмите Enter, чтобы включить Astra", rowPeer.GetName());
            Assert.Equal(ToggleState.On, rowToggle.ToggleState);
            Assert.Equal("Сатурн", buttonPeer.GetName());
            Assert.Equal(ToggleState.On, buttonToggle.ToggleState);

            TopLevel.GetTopLevel(row)!.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            await HeadlessTests.WaitForAsync(() => FocusTheme.Current == AppTheme.Astra);
            Assert.False(menu.IsSubMenuOpen);
            Assert.Equal("astra", (await storage.LoadSettingsAsync()).Theme);

            menu = await OpenThemeMenuAsync(window);
            Assert.Equal("Astra", rowPeer.GetName());
            Assert.Equal(ToggleState.On, rowToggle.ToggleState);
            Assert.Equal(ToggleState.Off, buttonToggle.ToggleState);
            menu.IsSubMenuOpen = false;
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData("")]
    [InlineData(",\"theme\":\"future-theme\"")]
    public Task ThemeFollowsMenuAcrossWindowsAndRestarts(string themeProperty) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"),
            $"{{\"untitled_tab_limit\":17,\"open_large_files_as_log\":true{themeProperty}}}");

        var first = await ShowWindowAsync();
        MainWindow? second = null;
        try
        {
            AssertSelected(first, "Фокус");
            var focusBackground = Background(first);

            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(first, ["первый"]);
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(first, ["второй"]);
            var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(first)!;
            typeof(MainWindow).GetMethod("OpenTabWindow", Private)!.Invoke(first, [tab, null]);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());

            await SelectAsync(first, storage, "Неон", "neon");
            AssertSelected(second, "Неон");
            var neonBackground = Background(first);
            Assert.NotEqual(focusBackground, neonBackground);
            Assert.Equal(neonBackground, Background(second));

            await SelectAsync(second, storage, "Vice City", "vice_city");
            AssertSelected(first, "Vice City");
            Assert.NotEqual(neonBackground, Background(first));
            Assert.NotEqual(focusBackground, Background(first));
            Assert.Equal(Background(first), Background(second));
            var saved = await storage.LoadSettingsAsync();
            Assert.Equal(17, saved.UntitledTabLimit);
            Assert.True(saved.OpenLargeFilesAsLog);
        }
        finally
        {
            if (second is not null) await CloseAsync(second);
            await CloseAsync(first);
        }

        var reopened = await ShowWindowAsync();
        try
        {
            AssertSelected(reopened, "Vice City");
            await SelectAsync(reopened, storage, "Фокус", "focus");
        }
        finally { await CloseAsync(reopened); }
    });

    [Fact]
    public Task NamedWorkspacesRememberDifferentThemesAcrossSwitchAndRestart() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { Theme = "neon" });
        var catalog = new WorkspaceCatalogStore(profile);
        var first = await catalog.CreateAsync("Первое пространство");
        var second = await catalog.CreateAsync("Второе пространство");

        var window = await ShowWindowAsync();
        Color firstColor;
        try
        {
            await SwitchWorkspaceAsync(window, first.Id);
            AssertSelected(window, "Неон");
            var legacyColor = Background(window);
            await SelectAsync(window, "Vice City");
            firstColor = Background(window);
            Assert.NotEqual(legacyColor, firstColor);

            await SwitchWorkspaceAsync(window, second.Id);
            AssertSelected(window, "Неон");
            Assert.Equal(legacyColor, Background(window));
            await SelectAsync(window, "Фокус");
            Assert.NotEqual(firstColor, Background(window));

            await SwitchWorkspaceAsync(window, first.Id);
            AssertSelected(window, "Vice City");
            Assert.Equal(firstColor, Background(window));

            var saved = await catalog.LoadAsync();
            Assert.Equal("vice_city", saved.Workspaces.Single(workspace => workspace.Id == first.Id).Theme);
            Assert.Equal("focus", saved.Workspaces.Single(workspace => workspace.Id == second.Id).Theme);
            Assert.Equal("neon", (await storage.LoadSettingsAsync()).Theme);
        }
        finally { await CloseAsync(window); }

        var reopened = await ShowWindowAsync();
        try
        {
            AssertSelected(reopened, "Vice City");
            Assert.Equal(firstColor, Background(reopened));
            await SwitchWorkspaceAsync(reopened, second.Id);
            AssertSelected(reopened, "Фокус");
            await SwitchWorkspaceAsync(reopened, WorkspaceCatalogStore.DefaultWorkspaceId);
            AssertSelected(reopened, "Неон");
        }
        finally { await CloseAsync(reopened); }
    });

    [Theory]
    [InlineData("Monocraft", "monocraft")]
    [InlineData("JetBrains Mono", "jetbrains_mono")]
    public Task FontSelectionUpdatesOpenTabsAndPersistsAcrossRestarts(string name, string key) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"editor_font\":\"unknown\"}");
        var path = Path.Combine(profile, "sample.log");
        await File.WriteAllTextAsync(path, "INFO Привет\n[ERR] Ошибка\n");
        var first = await ShowWindowAsync();
        MainWindow? second = null;
        try
        {
            await (Task)typeof(MainWindow).GetMethod("OpenPathAsync", Private)!.Invoke(first, [path, true, null])!;
            var log = Assert.Single(first.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            var logText = LogText(log, "LogText");
            log.OpenInlineLevelFilter();
            Assert.Single(log.GetVisualDescendants().OfType<LogLevelFilterPanel>()).SetLevels(LogLevel.Error);
            var filteredText = LogText(log, "LogLevelFilterResults");
            await HeadlessTests.WaitForAsync(() => filteredText.Text?.Contains("Ошибка") == true);

            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(first, ["Aa01 Жё"]);
            var active = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(first)!;
            typeof(MainWindow).GetMethod("OpenTabWindow", Private)!.Invoke(first, [active, null]);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => ReadFlag(second, "_restoreFinished"));
            var editor = Assert.Single(second.GetVisualDescendants().OfType<TextEditor>());
            var margin = Assert.Single(editor.TextArea.LeftMargins.OfType<GroupedLineNumberMargin>());
            Assert.Equal("Стандартный", CheckedFont(first).Header);
            Assert.Equal(FocusTheme.DefaultEditorFont, editor.FontFamily);
            Assert.Equal(FocusTheme.DefaultLogFont, logText.FontFamily);
            editor.Select(0, 4);

            await SelectFontAsync(first, name);
            Assert.Equal(key, (await storage.LoadSettingsAsync()).EditorFont);
            Assert.Equal(name, CheckedFont(second).Header);
            Assert.Equal(name, new Typeface(editor.FontFamily).GlyphTypeface.FamilyName);
            Assert.Equal(editor.FontFamily, margin.GetValue(TextBlock.FontFamilyProperty));
            Assert.Equal(editor.FontFamily, logText.FontFamily);
            Assert.Equal(editor.FontFamily, filteredText.FontFamily);
            Assert.Equal("Aa01", editor.SelectedText);
        }
        finally
        {
            if (second is not null) await CloseAsync(second);
            await CloseAsync(first);
        }

        var reopened = await ShowWindowAsync();
        try
        {
            Assert.Equal(name, CheckedFont(reopened).Header);
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(reopened, ["Новое"]);
            var editor = Assert.Single(reopened.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal(name, new Typeface(editor.FontFamily).GlyphTypeface.FamilyName);
            await SelectFontAsync(reopened, "Monospace");
            Assert.Equal("Lucida Console", editor.FontFamily.Name);
            await SelectFontAsync(reopened, "Стандартный");
            Assert.Equal(FocusTheme.DefaultEditorFont, editor.FontFamily);
            AssertSelected(reopened, "Фокус");
        }
        finally { await CloseAsync(reopened); }

        static TextBox LogText(LogView log, string id) =>
            Assert.Single(log.GetVisualDescendants().OfType<TextBox>(), box => AutomationProperties.GetAutomationId(box) == id);
    });

    [Fact]
    public Task GlassInThemeMenuPreviewsAndPersistsAcrossWindowsAndRestarts() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"),
            "{\"theme\":\"vice_city\"}");
        var first = await ShowWindowAsync();
        MainWindow? second = null;
        try
        {
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(first, ["Тестовый документ"]);
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(first, ["Вторая вкладка"]);
            var active = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(first)!;
            typeof(MainWindow).GetMethod("OpenTabWindow", Private)!.Invoke(first, [active, null]);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());
            await HeadlessTests.WaitForAsync(() => ReadFlag(second, "_restoreFinished"));

            await HeadlessTests.WaitForAsync(() => second.IsVisible);
            var cursor = Assert.Single(Options(first), item => item.ToggleType == MenuItemToggleType.CheckBox);
            Assert.Equal("Плавный курсор", cursor.Header);
            Assert.True(cursor.IsChecked);
            var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(cursor)!;
            Assert.IsAssignableFrom<Avalonia.Automation.Provider.IToggleProvider>(peer).Toggle();
            await HeadlessTests.WaitForAsync(() => !cursor.IsChecked && !second.GetValue(EditorCaret.SmoothProperty));
            Assert.False((await storage.LoadSettingsAsync()).SmoothCaret);
            var editor = Assert.Single(first.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>());
            editor.TextArea.Focus();
            Assert.False(Assert.Single(editor.TextArea.TextView.Layers.OfType<EditorCaret>()).MotionEnabled);
            Assert.DoesNotContain(Options(first), item => Equals(item.Header, "Настройки тем…"));
            var off = WindowPixels(first);
            Assert.Equal(255, FocusTheme.TabBar.GradientStops[0].Color.A);
            AssertPalmsReachTabBarBottom(first);

            var (menu, slider) = await OpenGlassSliderAsync(first);
            Assert.Equal(0, slider.Value);
            var popup = TopLevel.GetTopLevel(slider)!;
            var thumb = slider.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().Single();
            var start = thumb.TranslatePoint(thumb.Bounds.Center - thumb.Bounds.Position, popup)!.Value;
            var end = start + new Vector(slider.Bounds.Width / 2, 0);
            popup.MouseMove(start);
            popup.MouseDown(start, MouseButton.Left);
            popup.MouseMove(end, RawInputModifiers.LeftMouseButton);
            popup.MouseUp(end, MouseButton.Left);
            Assert.InRange(slider.Value, 35, 75);
            Assert.True(menu.IsSubMenuOpen);
            var glassItem = Options(first).Single(item => AutomationProperties.GetName(item) == "Liquid Glass");
            Assert.True(glassItem.Focus());
            popup.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.True(slider.IsFocused, $"Focus: {popup.FocusManager?.GetFocusedElement()}.");
            var dragged = slider.Value;
            popup.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
            Assert.Equal(dragged + 1, slider.Value);
            slider.Value = 37;
            var soft = WindowPixels(first);
            Assert.NotEqual(off.Title, soft.Title);
            Assert.NotEqual(off.Tabs, soft.Tabs);
            Assert.Equal(soft.Title, soft.Tabs);
            Assert.Equal(soft, WindowPixels(second));
            Assert.True(FocusTheme.InactiveTab.Color.A < 255);
            AssertPalmsReachTabBarBottom(first);
            Assert.NotEqual(off.Status, soft.Status);
            Assert.Equal(off.Editor, soft.Editor);
            slider.Value = 100;
            var strong = WindowPixels(first);
            Assert.NotEqual(soft.Title, strong.Title);
            Assert.Equal(off.Editor, strong.Editor);
            Assert.Equal(0, (await storage.LoadSettingsAsync()).GlassIntensity);
            slider.Value = 37;
            popup.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.False(menu.IsSubMenuOpen);
            await HeadlessTests.WaitForAsync(() => GlassSetting(first) == 37);
            Assert.Equal(37, (await storage.LoadSettingsAsync()).GlassIntensity);
            Assert.Equal(soft, WindowPixels(first));
            AssertSelected(first, "Vice City");

            (menu, slider) = await OpenGlassSliderAsync(second);
            Assert.Equal(37, slider.Value);
            slider.Value = 0;
            menu.IsSubMenuOpen = false;
            await HeadlessTests.WaitForAsync(() => GlassSetting(first) == 0);
            Assert.Equal(0, (await storage.LoadSettingsAsync()).GlassIntensity);
            Assert.Equal(off, WindowPixels(first));

            (_, slider) = await OpenGlassSliderAsync(first);
            slider.Value = 37;
            Assert.Equal(soft, WindowPixels(first));
        }
        finally
        {
            if (second is not null) await CloseAsync(second);
            await CloseAsync(first);
        }

        var reopened = await ShowWindowAsync();
        try
        {
            Assert.False(reopened.GetValue(EditorCaret.SmoothProperty));
            var (menu, slider) = await OpenGlassSliderAsync(reopened);
            Assert.Equal(37, slider.Value);
            menu.IsSubMenuOpen = false;
        }
        finally
        {
            await CloseAsync(reopened);
        }
    });

    private static async Task<(MenuItem Menu, Slider Slider)> OpenGlassSliderAsync(MainWindow window)
    {
        var menu = await OpenThemeMenuAsync(window);
        var item = Assert.Single(Options(window), item => AutomationProperties.GetName(item) == "Liquid Glass");
        var slider = Assert.Single(Assert.IsType<StackPanel>(item.Header).Children.OfType<Slider>());
        return (menu, slider);
    }

    private static async Task<MenuItem> OpenThemeMenuAsync(MainWindow window)
    {
        var menu = ThemeMenu(window);
        window.UpdateLayout();
        var point = menu.TranslatePoint(new Point(menu.Bounds.Width / 2, menu.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Assert.True(menu.IsSubMenuOpen);
        var first = Options(window).First();
        await HeadlessTests.WaitForAsync(() => first.Bounds.Width > 0 && TopLevel.GetTopLevel(first) is not null);
        return menu;
    }

    private static int GlassSetting(MainWindow window) =>
        ((UserSettings)typeof(MainWindow).GetProperty("Settings", Private)!.GetValue(window)!).GlassIntensity;

    private static void AssertPalmsReachTabBarBottom(MainWindow window)
    {
        window.UpdateLayout();
        var palm = window.FindControl<Avalonia.Controls.Shapes.Path>("TitlePalm")!;
        var tabs = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border => border.Name == "TabBar");
        var origin = palm.TranslatePoint(default, window)!.Value;
        var top = tabs.TranslatePoint(default, window)!.Value.Y;
        var bottom = top + tabs.Bounds.Height;
        var ink = FocusTheme.TitleMotif.Color;
        var scale = window.RenderScaling;
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var rgb = frame.Format == PixelFormats.Rgba8888
            ? (ink.B << 16) | (ink.G << 8) | ink.R
            : (ink.R << 16) | (ink.G << 8) | ink.B;
        var row = new int[(int)(palm.Bounds.Width * scale)];
        var bytes = row.Length * 4;
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            int TrunksAt(double y)
            {
                frame.CopyPixels(new PixelRect((int)(origin.X * scale), (int)(y * scale), row.Length, 1), buffer, bytes, bytes);
                Marshal.Copy(buffer, row, 0, row.Length);
                var trunks = 0;
                var insideTrunk = false;
                foreach (var pixel in row)
                {
                    var isTrunk = (pixel & 0xffffff) == rgb;
                    if (isTrunk && !insideTrunk) trunks++;
                    insideTrunk = isTrunk;
                }
                return trunks;
            }
            for (var y = top - 1; y < bottom; y++)
                Assert.True(TrunksAt(y) == 2,
                    $"Expected two trunks at y={y} in the tab strip {top}–{bottom}.");
            Assert.Equal(0, TrunksAt(bottom + 1));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static int[] FramePixels(Window window, Rect area)
    {
        using var frame = window.CaptureRenderedFrame()!;
        var region = PixelRect.FromRect(area, window.RenderScaling);
        var pixels = new int[region.Width * region.Height];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { frame.CopyPixels(region, handle.AddrOfPinnedObject(), pixels.Length * 4, region.Width * 4); }
        finally { handle.Free(); }
        return pixels;
    }

    private static (int Title, int Tabs, int Status, int Editor) WindowPixels(MainWindow window)
    {
        window.UpdateLayout();
        var tabs = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border => border.Name == "TabBar");
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            int Read(Control control, double y)
            {
                var point = control.TranslatePoint(new Point(control.Bounds.Width * .7, y), window)!.Value;
                var x = (int)(point.X * window.RenderScaling);
                var row = (int)(point.Y * window.RenderScaling);
                frame.CopyPixels(new PixelRect(x, row, 1, 1), buffer, 4, 4);
                return Marshal.ReadInt32(buffer);
            }

            return (Read(window.FindControl<Border>("TitleBar")!, 12), Read(tabs, 12),
                Read(window.FindControl<Border>("StatusBar")!, 10), Read(window, 180));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static Task SwitchWorkspaceAsync(MainWindow window, string id) =>
        (Task)typeof(MainWindow).GetMethod("SwitchWorkspaceAsync", Private)!.Invoke(window, [id])!;

    private static async Task<MainWindow> ShowWindowAsync()
    {
        var window = new MainWindow([]);
        window.Show();
        await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_restoreFinished"));
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_closed") && !window.IsVisible);
    }

    private static async Task SelectAsync(MainWindow window, StorageService storage, string label, string key)
    {
        await SelectAsync(window, label);
        Assert.Equal(key, (await storage.LoadSettingsAsync()).Theme);
    }

    private static async Task SelectAsync(MainWindow window, string label)
    {
        Options(window).Single(item => Equals(item.Header, label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await HeadlessTests.WaitForAsync(() => Options(window).Any(item => item.IsChecked && Equals(item.Header, label)));
        AssertSelected(window, label);
    }

    private static MenuItem ThemeMenu(MainWindow window) =>
        window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, "_Тема"));

    private static IEnumerable<MenuItem> Options(MainWindow window) => ThemeMenu(window).Items.OfType<MenuItem>();

    private static IEnumerable<MenuItem> FontChoices(MainWindow window) => Options(window).Single(item => Equals(item.Header, "Шрифт"))
        .Items.OfType<MenuItem>().Where(item => item.ToggleType == MenuItemToggleType.Radio);

    private static MenuItem CheckedFont(MainWindow window) => Assert.Single(FontChoices(window), item => item.IsChecked);

    private static async Task SelectFontAsync(MainWindow window, string label)
    {
        var choice = Assert.Single(FontChoices(window), item => Equals(item.Header, label));
        choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await HeadlessTests.WaitForAsync(() => choice.IsChecked);
        Assert.Same(choice, CheckedFont(window));
    }

    private static void AssertSelected(MainWindow window, string label) =>
        Assert.Equal(label, Assert.Single(Options(window), item => item.ToggleType == MenuItemToggleType.Radio && item.IsChecked).Header);

    private static Color Background(MainWindow window) => Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color;

    private static bool ReadFlag(MainWindow window, string name) =>
        (bool)typeof(MainWindow).GetField(name, Private)!.GetValue(window)!;
}

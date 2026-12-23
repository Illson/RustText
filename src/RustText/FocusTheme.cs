using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace RustText.Demo;

internal enum AppTheme
{
    Focus,
    Neon,
    ViceCity,
    Astra,
    Saturn
}

internal static class FocusTheme
{
    private sealed record Palette(
        string Chrome,
        string Deep,
        string Editor,
        string Panel,
        string Field,
        string Border,
        string Text,
        string Muted,
        string Gutter,
        string Accent,
        string AccentHover,
        string Hover,
        string Selection,
        string Match,
        string CurrentMatch,
        string Warning,
        string Danger,
        string DangerSurface,
        string Success,
        string Link,
        string UpdateSurface,
        string UpdateBorder,
        string UpdateIconSurface,
        string UpdateText,
        string JsonKey,
        string JsonString,
        string JsonNumber,
        string JsonLiteral)
    {
        public required string MatchMarker { get; init; }
        public required string CurrentMatchMarker { get; init; }
        public string Toolbar { get; init; } = Muted;
        public string AppIconForeground { get; init; } = Warning;
        public string AppIconBackground { get; init; } = UpdateIconSurface;
        public string AppIconBorder { get; init; } = UpdateBorder;
        public string StatusBorder { get; init; } = Border;
        public string ActionBorder { get; init; } = Border;
        public string MinimapBackground { get; init; } = Hover;
        public string MinimapViewport { get; init; } = Selection;
        public string DocumentMinimapInk { get; init; } = Muted;
        public string LogMinimapInk { get; init; } = Muted;
        public string TitleMotif { get; init; } = "#00000000";
        public string TitleGlow { get; init; } = Chrome;
        public string EditorCaret { get; init; } = Accent;
        public string EditorSelection { get; init; } = Selection;
        public string EditorSelectionOutline { get; init; } = Accent;
        public string InactiveEditorSelection { get; init; } = Selection;
        public string InactiveEditorSelectionOutline { get; init; } = Muted;
    }

    private sealed class ThemeState
    {
        public event Action? Changed;
        public AppTheme? AppliedTheme { get; set; }
        public int GlassIntensity { get; set; }

        public SolidColorBrush Chrome { get; } = Brush(Focus.Chrome);
        public SolidColorBrush Deep { get; } = Brush(Focus.Deep);
        public SolidColorBrush Editor { get; } = Brush(Focus.Editor);
        public SolidColorBrush Panel { get; } = Brush(Focus.Panel);
        public SolidColorBrush Field { get; } = Brush(Focus.Field);
        public SolidColorBrush Border { get; } = Brush(Focus.Border);
        public SolidColorBrush Text { get; } = Brush(Focus.Text);
        public SolidColorBrush Muted { get; } = Brush(Focus.Muted);
        public SolidColorBrush Gutter { get; } = Brush(Focus.Gutter);
        public SolidColorBrush Accent { get; } = Brush(Focus.Accent);
        public SolidColorBrush AccentHover { get; } = Brush(Focus.AccentHover);
        public SolidColorBrush Hover { get; } = Brush(Focus.Hover);
        public SolidColorBrush Selection { get; } = Brush(Focus.Selection);
        public SolidColorBrush ControlOutline { get; } = Brush(Focus.EditorSelectionOutline);
        public SolidColorBrush EditorCaret { get; } = Brush(Focus.EditorCaret);
        public SolidColorBrush EditorSelection { get; } = Brush(Focus.EditorSelection);
        public Pen EditorSelectionOutline { get; } = new(Brush(Focus.EditorSelectionOutline), 1);
        public SolidColorBrush InactiveEditorSelection { get; } = Brush(Focus.InactiveEditorSelection);
        public Pen InactiveEditorSelectionOutline { get; } = new(Brush(Focus.InactiveEditorSelectionOutline), 1);
        public SolidColorBrush Match { get; } = Brush(Focus.Match);
        public SolidColorBrush CurrentMatch { get; } = Brush(Focus.CurrentMatch);
        public SolidColorBrush MatchMarker { get; } = Brush(Focus.MatchMarker);
        public SolidColorBrush CurrentMatchMarker { get; } = Brush(Focus.CurrentMatchMarker);
        public Pen MatchOutline { get; }
        public Pen CurrentMatchOutline { get; }
        public SolidColorBrush Warning { get; } = Brush(Focus.Warning);
        public SolidColorBrush Danger { get; } = Brush(Focus.Danger);
        public SolidColorBrush DangerSurface { get; } = Brush(Focus.DangerSurface);
        public SolidColorBrush Success { get; } = Brush(Focus.Success);
        public SolidColorBrush Link { get; } = Brush(Focus.Link);
        public SolidColorBrush UpdateSurface { get; } = Brush(Focus.UpdateSurface);
        public SolidColorBrush UpdateBorder { get; } = Brush(Focus.UpdateBorder);
        public SolidColorBrush UpdateText { get; } = Brush(Focus.UpdateText);
        public SolidColorBrush JsonKey { get; } = Brush(Focus.JsonKey);
        public SolidColorBrush JsonString { get; } = Brush(Focus.JsonString);
        public SolidColorBrush JsonNumber { get; } = Brush(Focus.JsonNumber);
        public SolidColorBrush JsonLiteral { get; } = Brush(Focus.JsonLiteral);
        public SolidColorBrush Toolbar { get; } = Brush(Focus.Toolbar);
        public SolidColorBrush AppIconForeground { get; } = Brush(Focus.AppIconForeground);
        public SolidColorBrush AppIconBackground { get; } = Brush(Focus.AppIconBackground);
        public SolidColorBrush AppIconBorder { get; } = Brush(Focus.AppIconBorder);
        public SolidColorBrush StatusBorder { get; } = Brush(Focus.StatusBorder);
        public SolidColorBrush ActionBorder { get; } = Brush(Focus.ActionBorder);
        public SolidColorBrush MinimapBackground { get; } = Brush(Focus.MinimapBackground);
        public SolidColorBrush MinimapViewport { get; } = Brush(Focus.MinimapViewport);
        public SolidColorBrush DocumentMinimapInk { get; } = Brush(Focus.DocumentMinimapInk);
        public SolidColorBrush LogMinimapInk { get; } = Brush(Focus.LogMinimapInk);
        public SolidColorBrush TitleMotif { get; } = Brush(Focus.TitleMotif);
        public LinearGradientBrush TitleBar { get; } = HeaderGradient(Focus.TitleGlow);
        public LinearGradientBrush TabBar { get; } = HeaderGradient(Focus.Chrome);
        public LinearGradientBrush StatusBar { get; } = GlassGradient(Focus.Deep);
        public SolidColorBrush GlassHighlight { get; } = new(Colors.Transparent);
        public SolidColorBrush InactiveTab { get; } = Brush(Focus.Panel);
        public SolidColorBrush ActiveTab { get; } = Brush(Focus.Editor);

        private static LinearGradientBrush HeaderGradient(string glow) => new()
        {
            StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new(Color.Parse(Focus.Chrome), 0),
                new(Color.Parse(Focus.Chrome), .42),
                new(Color.Parse(glow), .80),
                new(Color.Parse(Focus.Chrome), 1)
            }
        };

        public ThemeState()
        {
            MatchOutline = new(MatchMarker, .6);
            CurrentMatchOutline = new(CurrentMatchMarker, 1);
        }

        public void RaiseChanged() => Changed?.Invoke();

        public void Apply(Palette palette)
        {
            Set(Chrome, palette.Chrome);
            Set(Deep, palette.Deep);
            Set(Editor, palette.Editor);
            Set(Panel, palette.Panel);
            Set(Field, palette.Field);
            Set(Border, palette.Border);
            Set(Text, palette.Text);
            Set(Muted, palette.Muted);
            Set(Gutter, palette.Gutter);
            Set(Accent, palette.Accent);
            Set(AccentHover, palette.AccentHover);
            Set(Hover, palette.Hover);
            Set(Selection, palette.Selection);
            Set(ControlOutline, palette.EditorSelectionOutline);
            Set(EditorCaret, palette.EditorCaret);
            Set(EditorSelection, palette.EditorSelection);
            EditorSelectionOutline.Brush = Brush(palette.EditorSelectionOutline);
            Set(InactiveEditorSelection, palette.InactiveEditorSelection);
            InactiveEditorSelectionOutline.Brush = Brush(palette.InactiveEditorSelectionOutline);
            Set(Match, palette.Match);
            Set(CurrentMatch, palette.CurrentMatch);
            Set(MatchMarker, palette.MatchMarker);
            Set(CurrentMatchMarker, palette.CurrentMatchMarker);
            Set(Warning, palette.Warning);
            Set(Danger, palette.Danger);
            Set(DangerSurface, palette.DangerSurface);
            Set(Success, palette.Success);
            Set(Link, palette.Link);
            Set(UpdateSurface, palette.UpdateSurface);
            Set(UpdateBorder, palette.UpdateBorder);
            Set(UpdateText, palette.UpdateText);
            Set(JsonKey, palette.JsonKey);
            Set(JsonString, palette.JsonString);
            Set(JsonNumber, palette.JsonNumber);
            Set(JsonLiteral, palette.JsonLiteral);
            Set(Toolbar, palette.Toolbar);
            Set(AppIconForeground, palette.AppIconForeground);
            Set(AppIconBackground, palette.AppIconBackground);
            Set(AppIconBorder, palette.AppIconBorder);
            Set(StatusBorder, palette.StatusBorder);
            Set(ActionBorder, palette.ActionBorder);
            Set(MinimapBackground, palette.MinimapBackground);
            Set(MinimapViewport, palette.MinimapViewport);
            Set(DocumentMinimapInk, palette.DocumentMinimapInk);
            Set(LogMinimapInk, palette.LogMinimapInk);
            Set(TitleMotif, palette.TitleMotif);
            ApplyChrome(palette);
        }

        public void ApplyChrome(Palette palette)
        {
            var strength = GlassIntensity / 100d;
            var chrome = Color.Parse(palette.Chrome);
            var deep = Color.Parse(palette.Deep);
            var accent = Color.Parse(palette.Accent);
            var glow = Color.Parse(palette.TitleGlow);

            TitleBar.GradientStops[0].Color = Tint(chrome, accent, .16 * strength, strength);
            TitleBar.GradientStops[1].Color = Tint(chrome, accent, .06 * strength, strength);
            TitleBar.GradientStops[2].Color = Tint(glow, accent, .30 * strength, strength);
            TitleBar.GradientStops[3].Color = Tint(chrome, accent, .14 * strength, strength);
            for (var index = 0; index < TitleBar.GradientStops.Count; index++)
                TabBar.GradientStops[index].Color = strength > 0 ? TitleBar.GradientStops[index].Color : chrome;
            InactiveTab.Color = TranslucentTab(palette.Panel, 110 * strength);
            ActiveTab.Color = TranslucentTab(palette.Editor, 65 * strength);
            StatusBar.GradientStops[0].Color = Tint(deep, accent, .06 * strength, strength);
            StatusBar.GradientStops[1].Color = Tint(deep, accent, .17 * strength, strength);
            GlassHighlight.Color = Color.FromArgb((byte)Math.Round(100 * strength), accent.R, accent.G, accent.B);
        }

        private static Color TranslucentTab(string fill, double transparency)
        {
            var color = Color.Parse(fill);
            return Color.FromArgb((byte)Math.Round(255 - transparency), color.R, color.G, color.B);
        }

        private static LinearGradientBrush GlassGradient(string background) => new()
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops { new(Color.Parse(background), 0), new(Color.Parse(background), 1) }
        };

        private static Color Tint(Color background, Color accent, double mix, double strength) =>
            Color.FromArgb((byte)Math.Round(255 - 56 * strength),
                Interpolate(background.R, accent.R, mix),
                Interpolate(background.G, accent.G, mix),
                Interpolate(background.B, accent.B, mix));

        private static byte Interpolate(byte background, byte accent, double mix) =>
            (byte)Math.Round(background + (accent - background) * mix);
    }

    private static readonly IReadOnlyDictionary<AppTheme, Palette> Palettes = new Dictionary<AppTheme, Palette>
    {
        [AppTheme.Focus] = new(
            "#1D2227", "#181C21", "#303841", "#252C33", "#20262C", "#414B54",
            "#D8DEE9", "#A6B0BC", "#96A1AE", "#CCC6C6", "#DBD6D6", "#2C343C",
            "#444D58", "#66502A", "#533E1C", "#E5BD85", "#F0A09D", "#4A3033",
            "#B3CEB4", "#72C7E6", "#342E28", "#6B5742", "#47392C", "#F3E4D2",
            "#AEC9E1", "#BDD3AA", "#E5BD85", "#CDB9E1")
        {
            MatchMarker = "#DDA841",
            CurrentMatchMarker = "#FFD160",
            EditorCaret = "#F2F7FF",
            EditorSelection = "#344352",
            EditorSelectionOutline = "#93BFE0",
            InactiveEditorSelection = "#35404B",
            InactiveEditorSelectionOutline = "#758B9F"
        },
        [AppTheme.Neon] = new(
            "#090B15", "#070912", "#101426", "#171B2D", "#0D1120", "#33405D",
            "#E9F6FF", "#A4B4D0", "#7888AA", "#22E6FF", "#75F2FF", "#202D49",
            "#284468", "#1D4055", "#293214", "#FFD166", "#FF5C91", "#48233D",
            "#66F5C8", "#76CFFF", "#262047", "#5E4F91", "#37275D", "#F0E9FF",
            "#8CDFFF", "#82F2D2", "#FFD166", "#FF7DB8")
        {
            MatchMarker = "#56D1F0",
            CurrentMatchMarker = "#DBFA75",
            EditorCaret = "#71F2FF",
            EditorSelection = "#192D46",
            EditorSelectionOutline = "#6CDFF6",
            InactiveEditorSelection = "#1A2438",
            InactiveEditorSelectionOutline = "#6387A6"
        },
        [AppTheme.ViceCity] = new(
            "#15121E", "#120F1A", "#191524", "#221B30", "#201A2D", "#4A3659",
            "#E8DEF3", "#B9AACA", "#9886AE", "#FF62AD", "#FF91C5", "#2D233D",
            "#493052", "#264A45", "#1E3733", "#FFD08F", "#FF829C", "#3B1E32",
            "#89E0CD", "#69E0D6", "#2F213C", "#825478", "#382541", "#F5DFEC",
            "#FF83BC", "#89E0CD", "#FFD08F", "#B6A4F4")
        {
            MatchMarker = "#6ACCB2",
            CurrentMatchMarker = "#98F5D5",
            Toolbar = "#69E0D6",
            AppIconForeground = "#69E0D6",
            AppIconBackground = "#221B30",
            AppIconBorder = "#FF62AD",
            StatusBorder = "#69E0D6",
            ActionBorder = "#69E0D6",
            MinimapBackground = "#171321",
            MinimapViewport = "#70493052",
            DocumentMinimapInk = "#927AA8",
            LogMinimapInk = "#927AA8",
            TitleMotif = "#191321",
            TitleGlow = "#4F2349",
            EditorCaret = "#FF9BC8",
            EditorSelection = "#36263E",
            EditorSelectionOutline = "#EAA4CE",
            InactiveEditorSelection = "#2C2236",
            InactiveEditorSelectionOutline = "#AA7B9F"
        },
        [AppTheme.Astra] = new(
            "#050E1C", "#050D18", "#071321", "#122439", "#0A1B2F", "#2B4560",
            "#E7F2FF", "#B9D1E6", "#879FB9", "#65DBFF", "#9EEDFF", "#193247",
            "#16425A", "#25495C", "#524125", "#FFD293", "#FF958D", "#442734",
            "#86EBCA", "#74DEFF", "#122439", "#376883", "#102F42", "#E7F2FF",
            "#87CBFF", "#86EBCA", "#FFD293", "#FFA18A")
        {
            MatchMarker = "#65DBFF",
            CurrentMatchMarker = "#FFD293",
            Toolbar = "#65DBFF",
            AppIconForeground = "#65DBFF",
            AppIconBorder = "#65DBFF",
            StatusBorder = "#2D7089",
            MinimapBackground = "#081828",
            MinimapViewport = "#7016425A",
            TitleGlow = "#103458",
            EditorCaret = "#9EEDFF",
            InactiveEditorSelection = "#142D43",
            InactiveEditorSelectionOutline = "#6189A4"
        },
        [AppTheme.Saturn] = new(
            "#071113", "#061013", "#0A171A", "#17272A", "#0F1E22", "#34484B",
            "#EDEFE8", "#C2D0CB", "#90A6A4", "#F6C77C", "#FFE5A7", "#223337",
            "#453E2D", "#224640", "#544127", "#F4C980", "#FF968B", "#462B2D",
            "#8CDACB", "#84DAD4", "#332D22", "#786443", "#30291E", "#FFF0D5",
            "#F4C980", "#8CDACB", "#F5A98C", "#D4B8FF")
        {
            MatchMarker = "#8CDACB",
            CurrentMatchMarker = "#F6C77C",
            Toolbar = "#F6C77C",
            AppIconForeground = "#F6C77C",
            AppIconBorder = "#F6C77C",
            StatusBorder = "#806940",
            MinimapBackground = "#0D1D1F",
            MinimapViewport = "#70453E2D",
            TitleGlow = "#333022",
            EditorCaret = "#FFE5A7",
            InactiveEditorSelection = "#2C2C23",
            InactiveEditorSelectionOutline = "#998567"
        }
    };

    // Mutable Avalonia brushes belong to the dispatcher that created them.
    private static readonly ConditionalWeakTable<Dispatcher, ThemeState> States = new();
    private static ThemeState State => States.GetValue(Dispatcher.UIThread, _ => new ThemeState());
    private static Palette Focus => Palettes[AppTheme.Focus];

    public const double EditorFontSize = 12;
    public static AppTheme Current => State.AppliedTheme ?? AppTheme.Focus;
    public static bool HasTitleSky => Current is AppTheme.Astra or AppTheme.Saturn;
    public static readonly FontFamily DefaultEditorFont = new("Cascadia Mono, Consolas, monospace");
    public static readonly FontFamily DefaultLogFont = new("Consolas, monospace");

    public static event Action? ThemeChanged
    {
        add => State.Changed += value;
        remove => State.Changed -= value;
    }

    public static SolidColorBrush Chrome => State.Chrome;
    public static SolidColorBrush Deep => State.Deep;
    public static SolidColorBrush Editor => State.Editor;
    public static SolidColorBrush Panel => State.Panel;
    public static SolidColorBrush Field => State.Field;
    public static SolidColorBrush Border => State.Border;
    public static SolidColorBrush Text => State.Text;
    public static SolidColorBrush Muted => State.Muted;
    public static SolidColorBrush Gutter => State.Gutter;
    public static SolidColorBrush Accent => State.Accent;
    public static SolidColorBrush AccentHover => State.AccentHover;
    public static SolidColorBrush Hover => State.Hover;
    public static SolidColorBrush Selection => State.Selection;
    public static SolidColorBrush ControlOutline => State.ControlOutline;
    public static SolidColorBrush EditorCaret => State.EditorCaret;
    public static SolidColorBrush EditorSelection => State.EditorSelection;
    public static Pen EditorSelectionOutline => State.EditorSelectionOutline;
    public static SolidColorBrush InactiveEditorSelection => State.InactiveEditorSelection;
    public static Pen InactiveEditorSelectionOutline => State.InactiveEditorSelectionOutline;
    public static SolidColorBrush Match => State.Match;
    public static SolidColorBrush CurrentMatch => State.CurrentMatch;
    public static SolidColorBrush MatchMarker => State.MatchMarker;
    public static SolidColorBrush CurrentMatchMarker => State.CurrentMatchMarker;
    public static Pen MatchOutline => State.MatchOutline;
    public static Pen CurrentMatchOutline => State.CurrentMatchOutline;
    public static SolidColorBrush Warning => State.Warning;
    public static SolidColorBrush Danger => State.Danger;
    public static SolidColorBrush DangerSurface => State.DangerSurface;
    public static SolidColorBrush Success => State.Success;
    public static SolidColorBrush Link => State.Link;
    public static SolidColorBrush UpdateSurface => State.UpdateSurface;
    public static SolidColorBrush UpdateBorder => State.UpdateBorder;
    public static SolidColorBrush UpdateText => State.UpdateText;
    public static SolidColorBrush JsonKey => State.JsonKey;
    public static SolidColorBrush JsonString => State.JsonString;
    public static SolidColorBrush JsonNumber => State.JsonNumber;
    public static SolidColorBrush JsonLiteral => State.JsonLiteral;
    public static SolidColorBrush Toolbar => State.Toolbar;
    public static SolidColorBrush AppIconForeground => State.AppIconForeground;
    public static SolidColorBrush AppIconBackground => State.AppIconBackground;
    public static SolidColorBrush AppIconBorder => State.AppIconBorder;
    public static SolidColorBrush StatusBorder => State.StatusBorder;
    public static SolidColorBrush ActionBorder => State.ActionBorder;
    public static SolidColorBrush MinimapBackground => State.MinimapBackground;
    public static SolidColorBrush MinimapViewport => State.MinimapViewport;
    public static SolidColorBrush DocumentMinimapInk => State.DocumentMinimapInk;
    public static SolidColorBrush LogMinimapInk => State.LogMinimapInk;
    public static SolidColorBrush TitleMotif => State.TitleMotif;
    public static LinearGradientBrush TitleBar => State.TitleBar;
    public static LinearGradientBrush TabBar => State.TabBar;
    public static SolidColorBrush InactiveTab => State.InactiveTab;
    public static SolidColorBrush ActiveTab => State.ActiveTab;
    public static LinearGradientBrush StatusBar => State.StatusBar;
    public static SolidColorBrush GlassHighlight => State.GlassHighlight;

    public static Color AccentColor => Accent.Color;
    public static Color ChromeColor => Chrome.Color;
    public static Color FieldColor => Field.Color;
    public static Color BorderColor => Border.Color;
    public static Color TextColor => Text.Color;
    public static Color MutedColor => Muted.Color;
    public static Color PanelColor => Panel.Color;
    public static Color HoverColor => Hover.Color;
    public static Color SelectionColor => Selection.Color;

    public static void Apply(AppTheme theme)
    {
        var state = State;
        if (state.AppliedTheme == theme) return;
        var palette = Palettes.GetValueOrDefault(theme, Focus);
        state.Apply(palette);
        RefreshFluentPalette(palette);
        state.AppliedTheme = theme;
        state.RaiseChanged();
    }

    public static void ApplyGlass(int intensity)
    {
        var state = State;
        if (state.GlassIntensity == intensity) return;
        state.GlassIntensity = intensity;
        state.ApplyChrome(Palettes.GetValueOrDefault(state.AppliedTheme ?? AppTheme.Focus, Focus));
    }

    private static void RefreshFluentPalette(Palette palette)
    {
        if (Avalonia.Application.Current is not { } application)
        {
            return;
        }

        foreach (var style in application.Styles)
        {
            if (style is not FluentTheme fluentTheme ||
                !fluentTheme.Palettes.TryGetValue(Avalonia.Styling.ThemeVariant.Dark, out var resources) ||
                resources is not ColorPaletteResources colors)
            {
                continue;
            }

            colors.RegionColor = Color.Parse(palette.Chrome);
            colors.AltHigh = Color.Parse(palette.Field);
            colors.BaseHigh = Color.Parse(palette.Text);
            colors.BaseMediumHigh = Color.Parse(palette.Muted);
            colors.BaseMedium = Color.Parse(palette.Muted);
            colors.BaseLow = Color.Parse(palette.Border);
            colors.ChromeLow = Color.Parse(palette.Chrome);
            colors.ChromeMediumLow = Color.Parse(palette.Panel);
            colors.ListLow = Color.Parse(palette.Hover);
            colors.ListMedium = Color.Parse(palette.Selection);
            // Changing Accent notifies Fluent controls after the rest of the palette is ready.
            colors.Accent = Color.Parse(palette.Accent);
        }
    }

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    private static void Set(SolidColorBrush brush, string hex) => brush.Color = Color.Parse(hex);
}


// Expose the palette brush itself as a keyed resource so open popups update with the theme.
internal sealed class MenuBrushExtension
{
    public IBrush Brush { get; set; } = Brushes.Transparent;

    public IBrush ProvideValue() => Brush;
}

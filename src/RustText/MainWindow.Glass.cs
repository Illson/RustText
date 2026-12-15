using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RustText.Demo;

public partial class MainWindow
{
    private int EffectiveGlassIntensity => _workspace.GlassPreviewIntensity ?? Settings.GlassIntensity;

    private void ApplyWorkspaceGlass()
    {
        var intensity = EffectiveGlassIntensity;
        FocusTheme.ApplyGlass(intensity);
        foreach (var window in _workspace.Windows)
        {
            window.ApplyGlassToWindow(intensity);
            window.RefreshGlassMenu(intensity);
        }
    }

    private void ApplyGlassToWindow(int intensity)
    {
        var backdrop = WindowTransparencyLevel.None;
        // Mica samples the wallpaper, so video behind the animated sky cannot flash through it.
        if (intensity > 0 && OperatingSystem.IsWindows())
            backdrop = FocusTheme.HasTitleSky ? WindowTransparencyLevel.Mica : WindowTransparencyLevel.AcrylicBlur;
        if (TransparencyLevelHint.FirstOrDefault(WindowTransparencyLevel.None) == backdrop) return;
        TransparencyLevelHint = backdrop == WindowTransparencyLevel.AcrylicBlur
            ? [backdrop, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None]
            : [backdrop];
        UpdateGlassBackground();
    }

    private void GlassTransparencyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ActualTransparencyLevelProperty) UpdateGlassBackground();
    }

    private void UpdateGlassBackground()
    {
        var active = ActualTransparencyLevel != WindowTransparencyLevel.None
            && TransparencyLevelHint.Contains(ActualTransparencyLevel);
        Background = active ? Brushes.Transparent : FocusTheme.Editor;
    }
}

using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using AvaloniaEdit.Editing;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal sealed class TranslateExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Ui.Text(source);
}

internal sealed class App : Application
{
    internal UserSettings? StartupSettings { get; init; }
    private static readonly ConcurrentQueue<LaunchRequest> Pending = new();
    private static MainWindow? _window;
    private static bool _drainingRequests;

    static App() => TextArea.LoadedEvent.AddClassHandler<TextArea>(static (area, _) => EditorSelection.Attach(area));

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["TextControlBackground"] = FocusTheme.Field;
        Resources["TextControlBackgroundPointerOver"] = FocusTheme.Field;
        Resources["TextControlBackgroundFocused"] = FocusTheme.Field;
        Resources["TextControlBorderBrush"] = FocusTheme.Border;
        Resources["TextControlPlaceholderForeground"] = FocusTheme.Muted;
        // Fluent's standard button brushes capture palette colors through StaticResource.
        // Share our mutable brushes so already open buttons follow a theme change too.
        Resources["ButtonBackground"] = FocusTheme.Border;
        Resources["ButtonBackgroundPointerOver"] = FocusTheme.Hover;
        Resources["ButtonBackgroundPressed"] = FocusTheme.Selection;
        Resources["ButtonBackgroundDisabled"] = FocusTheme.Panel;
        Resources["ButtonForeground"] = FocusTheme.Text;
        Resources["ButtonForegroundPointerOver"] = FocusTheme.Text;
        Resources["ButtonForegroundPressed"] = FocusTheme.Text;
        Resources["ButtonForegroundDisabled"] = FocusTheme.Muted;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(desktop.Args ?? [], StartupSettings);
            _window = window;
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            desktop.MainWindow = window;
            TrackWindow(window);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal static void TrackWindow(MainWindow window)
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime) return;

        window.Opened += (_, _) =>
        {
            _window = window;
            DrainRequests();
        };
        window.Activated += (_, _) => _window = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
            {
                _window = window.FindOtherWindow();
                DrainRequests();
            }
        };
    }

    internal static Task ForwardAsync(LaunchRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Pending.Enqueue(request);
        Dispatcher.UIThread.Post(DrainRequests);
        return Task.CompletedTask;
    }

    private static async void DrainRequests()
    {
        if (_drainingRequests || _window is not { IsVisible: true } window)
        {
            return;
        }

        _drainingRequests = true;
        try
        {
            while (window.IsVisible && Pending.TryDequeue(out var request))
            {
                await window.ReceivePathsAsync(request.AbsolutePaths, request.Activate);
                if (!window.IsVisible && _window is { IsVisible: true } next)
                {
                    window = next;
                }
            }
        }
        finally
        {
            _drainingRequests = false;
        }
    }
}

using System.Diagnostics;
#if RUSTTEXT_STARTUP_AUDIT
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using AvaloniaEdit;
#endif

namespace RustText.Demo;

public partial class MainWindow
{
    [Conditional("RUSTTEXT_STARTUP_AUDIT")]
    private void AuditWindowOpened()
    {
#if RUSTTEXT_STARTUP_AUDIT
        if (Environment.GetEnvironmentVariable("RUSTTEXT_STARTUP_AUDIT") != "1") return;
        var expectLog = Environment.GetEnvironmentVariable("RUSTTEXT_STARTUP_AUDIT_EXPECT") == "log";
        StartupAudit.Mark("window-opened");
        StartupAudit.Detail("platform-graphics", AvaloniaLocator.Current.GetService<IPlatformGraphics>()?.GetType().FullName);
        StartupAudit.Detail("platform-render-interface", AvaloniaLocator.Current.GetService<IPlatformRenderInterface>()?.GetType().FullName);
        StartupAudit.Detail("skia-gpu-service", "unavailable: ISkiaGpu is internal in the pinned Avalonia.Skia build");
        StartupAudit.Detail("window-platform-impl", PlatformImpl?.GetType().FullName);
        StartupAudit.Detail("configured-rendering-modes", string.Join(",", new Win32PlatformOptions().RenderingMode));
        StartupAudit.Detail("configured-composition-modes", string.Join(",", new Win32PlatformOptions().CompositionMode));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        var begun = Stopwatch.GetTimestamp();
        var lastTick = begun;
        var maxGap = 0L;
        var tickCount = 0L;
        timer.Tick += (_, _) =>
        {
            try
            {
                var now = Stopwatch.GetTimestamp();
                maxGap = Math.Max(maxGap, now - lastTick);
                lastTick = now;
                tickCount++;
                if (_closed || _closing) { timer.Stop(); return; }
                if (Stopwatch.GetElapsedTime(begun) > TimeSpan.FromSeconds(30))
                    throw new TimeoutException("readiness probe timed out");
                if (_startupPaths.Length == 0 && _restoreFinished && _tabs.Count == 0)
                {
                    StartupAudit.Mark("home-ready-before-test-command");
                    NewTab();
                }
                var tab = ActiveTab;
                if (tab is null || tab.Loading) return;
                if (tab.Editor is { IsEnabled: true, IsVisible: true } editor)
                {
                    if (expectLog)
                        throw new InvalidOperationException("fixture unexpectedly opened in an editor instead of the log viewer");
                    var view = editor.TextArea.TextView;
                    if (!view.VisualLinesValid || view.VisualLines.Count == 0 || view.Bounds.Width <= 0 || view.Bounds.Height <= 0) return;
                    if (editor.IsReadOnly) throw new InvalidOperationException("expected editable document");
                    timer.Stop();
                    StartupAudit.Mark("ui-heartbeat-max-gap-ticks", maxGap);
                    StartupAudit.Mark("ui-heartbeat-ticks", tickCount);
                    AuditInput(editor);
                }
                else if (tab.Log is { } log && log.InitialPageLoad.IsCompletedSuccessfully)
                {
                    if (!expectLog)
                        throw new InvalidOperationException("fixture unexpectedly opened as a log instead of an editor");
                    if (!log.AuditFirstPageReady()) return;
                    timer.Stop();
                    StartupAudit.Mark("ui-heartbeat-max-gap-ticks", maxGap);
                    StartupAudit.Mark("ui-heartbeat-ticks", tickCount);
                    StartupAudit.Mark("log-page-readable");
                    AuditAddMarker();
                    AuditAfterCapture(log.AuditRestoreSelection);
                }
            }
            catch (Exception error)
            {
                timer.Stop();
                StartupAudit.Detail("readiness-error", error.GetType().Name + ": " + error.Message);
                StartupAudit.Mark("readiness-failed");
            }
        };
        timer.Start();
#endif
    }

#if RUSTTEXT_STARTUP_AUDIT
    private void AuditInput(TextEditor editor)
    {
        var document = editor.Document;
        var length = document.TextLength;
        var prefix = document.GetText(0, Math.Min(64, length));
        if (length > 0 && (!prefix.StartsWith("BEGIN_SENTINEL", StringComparison.Ordinal)
            || !document.GetText(Math.Max(0, length - 64), Math.Min(64, length)).Contains("END_SENTINEL", StringComparison.Ordinal)))
            throw new InvalidOperationException("document fixture sentinels are missing");
        var caret = editor.CaretOffset;
        const string inserted = "AUDIT_READY_7F2A";
        editor.TextArea.Focus();
        editor.CaretOffset = 0;
        editor.SelectionLength = 0;
        StartupAudit.Mark("input-probe-dispatched", length);
        editor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = inserted });
        if (document.TextLength != length + inserted.Length || document.GetText(0, inserted.Length) != inserted)
            throw new InvalidOperationException("routed TextInput was not accepted");
        StartupAudit.Mark("input-probe-accepted", document.TextLength);
        AuditAddMarker();
        AuditAfterCapture(() =>
        {
            editor.Undo();
            if (document.TextLength != length || document.GetText(0, prefix.Length) != prefix)
                throw new InvalidOperationException("probe Undo did not restore source");
            editor.CaretOffset = caret;
        });
    }

    private void AuditAfterCapture(Action restore)
    {
        var acknowledgement = Environment.GetEnvironmentVariable("RUSTTEXT_STARTUP_AUDIT_ACK");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        var begun = Stopwatch.GetTimestamp();
        timer.Tick += (_, _) =>
        {
            var acknowledged = File.Exists(acknowledgement);
            if (!acknowledged && Stopwatch.GetElapsedTime(begun) < TimeSpan.FromSeconds(7)) return;
            timer.Stop();
            try
            {
                restore();
                if (!acknowledged) throw new TimeoutException("raster acknowledgement timed out");
                StartupAudit.Mark("input-probe-restored");
            }
            catch (Exception error)
            {
                StartupAudit.Detail("readiness-error", error.GetType().Name + ": " + error.Message);
                StartupAudit.Mark("readiness-failed");
            }
        };
        timer.Start();
    }

    private void AuditAddMarker()
    {
        if (Content is not Grid grid) throw new InvalidOperationException("unexpected root panel");
        var marker = new AuditMarker
        {
            Width = 16, Height = 16, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, IsHitTestVisible = false,
            Margin = new Thickness(2), ZIndex = int.MaxValue
        };
        Grid.SetRowSpan(marker, Math.Max(1, grid.RowDefinitions.Count));
        Grid.SetColumnSpan(marker, Math.Max(1, grid.ColumnDefinitions.Count));
        grid.Children.Add(marker);
        StartupAudit.Mark("ready-marker-added", 0x31cf7a);
    }

    private sealed class AuditMarker : Control
    {
        private int _reported;
        public override void Render(DrawingContext context)
        {
            context.FillRectangle(new SolidColorBrush(Color.FromRgb(0x31, 0xcf, 0x7a)), Bounds.WithX(0).WithY(0));
            if (Interlocked.Exchange(ref _reported, 1) == 0)
                StartupAudit.Mark("ready-draw-submitted", 0x31cf7a);
        }
    }
#endif
}

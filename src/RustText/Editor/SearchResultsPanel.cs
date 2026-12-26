using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RustText.Demo.Editor;

internal sealed class SearchResultsPanel : StackPanel
{
    private const double Minimum = 32;
    private readonly Control _results;
    private readonly StackPanel _header;
    private readonly Func<double> _availableHeight;
    private readonly Func<double> _defaultHeight;

    public SearchResultsPanel(Control commands, Control results,
        Func<double> availableHeight, Func<double> defaultHeight)
    {
        _results = results;
        _availableHeight = availableHeight;
        _defaultHeight = defaultHeight;
        var handle = new Border
        {
            Height = 7,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Child = new Border
            {
                Width = 48, Height = 3, CornerRadius = new CornerRadius(2),
                Background = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center,
            },
            [!IsVisibleProperty] = results[!IsVisibleProperty],
        };
        AutomationProperties.SetAutomationId(handle, "SearchResultsResize");
        var hint = Ui.Text("Перетащите границу, чтобы изменить высоту списка. Двойной щелчок вернёт автоматическую высоту.");
        AutomationProperties.SetName(handle, hint);
        ToolTip.SetTip(handle, hint);
        _header = new StackPanel { Spacing = 2, Children = { handle, commands } };
        _header.SizeChanged += (_, _) => UpdateHeight();
        Spacing = 2;
        Children.Add(_header);
        Children.Add(results);

        double origin = 0;
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2)
            {
                results.Height = double.NaN;
                UpdateHeight();
            }
            else
            {
                origin = results.Bounds.Height + e.GetPosition(null).Y;
                e.Pointer.Capture(handle);
            }
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured != handle) return;
            results.Height = Math.Clamp(origin - e.GetPosition(null).Y, Minimum, Maximum);
            UpdateHeight();
            e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (e.Pointer.Captured != handle) return;
            e.Pointer.Capture(null);
            e.Handled = true;
        };
    }

    private double Maximum => Math.Max(Minimum, _availableHeight() - _header.Bounds.Height - Spacing);

    // Keep the user's choice while a smaller window temporarily limits the list.
    public void UpdateHeight() => _results.MaxHeight = double.IsNaN(_results.Height)
        ? Math.Min(_defaultHeight(), Maximum) : Maximum;
}

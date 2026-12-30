using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RustText.Demo.Editor;

internal sealed class SearchResultsPanel : Grid
{
    private const double Minimum = 32;
    internal const double MinimumCommandHeight = 26;
    private const double HandleHeight = 7;
    private readonly Control _results;
    private readonly Control _commands;
    private readonly Func<double>? _commandBudget;
    private readonly StackPanel _header;
    private readonly Border _handle;
    private readonly Func<double> _availableHeight;
    private readonly Func<double> _defaultHeight;
    private bool _sideBySide;

    public SearchResultsPanel(Control commands, Control results,
        Func<double> availableHeight, Func<double> defaultHeight, Func<double>? commandBudget = null)
    {
        _commands = commands;
        _commandBudget = commandBudget;
        _results = results;
        _availableHeight = availableHeight;
        _defaultHeight = defaultHeight;
        var handle = _handle = new Border
        {
            Height = HandleHeight,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Child = new Border
            {
                Width = 48, Height = 3, CornerRadius = new CornerRadius(2),
                Background = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center,
            },
            IsVisible = results.IsVisible,
        };
        results.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            UpdateColumns();
            UpdateHeight();
        };
        AutomationProperties.SetAutomationId(handle, "SearchResultsResize");
        var hint = Ui.Text("Перетащите границу, чтобы изменить высоту списка. Двойной щелчок вернёт автоматическую высоту.");
        AutomationProperties.SetName(handle, hint);
        ToolTip.SetTip(handle, hint);
        _header = new StackPanel { Spacing = 2, Children = { handle, commands } };
        _header.SizeChanged += (_, _) => UpdateHeight();
        RowDefinitions = new RowDefinitions("Auto,Auto");
        ColumnDefinitions = new ColumnDefinitions("2*,*");
        RowSpacing = 2;
        SetColumnSpan(_header, 2);
        SetColumnSpan(results, 2);
        SetRow(results, 1);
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

    private double Maximum => Math.Max(Minimum, _availableHeight() - _header.Bounds.Height - RowSpacing);

    // At very small pane heights, a command row and a result can share the same row.
    public void SetSideBySide(bool sideBySide, bool balanceColumns, double minimumCommandWidth = 0)
    {
        // The command scroller also needs room for its vertical scrollbar.
        // Global Replace also has a footer with history and navigation commands.
        var weight = _commandBudget is not null ? 4 : balanceColumns ? 1.25 : 2;
        ColumnDefinitions[0].MinWidth = minimumCommandWidth;
        ColumnDefinitions[0].Width = new GridLength(weight, GridUnitType.Star);
        if (_sideBySide == sideBySide) return;
        _sideBySide = sideBySide;
        UpdateColumns();
        SetColumnSpan(_results, sideBySide ? 1 : 2);
        SetColumn(_results, sideBySide ? 1 : 0);
        SetRow(_results, sideBySide ? 0 : 1);
        RowDefinitions[0].Height = sideBySide ? GridLength.Star : GridLength.Auto;
    }

    private void UpdateColumns()
    {
        _handle.IsVisible = _results.IsVisible && !_sideBySide;
        SetColumnSpan(_header, _sideBySide && _results.IsVisible ? 1 : 2);
        RowSpacing = _results.IsVisible && !_sideBySide ? 2 : 0;
    }

    internal bool AtMinimumHeight => _commands.MaxHeight < Minimum;

    // Keep the user's choice while a smaller window temporarily limits the list.
    public void UpdateHeight()
    {
        // When the list already shows a single hit, scroll commands instead of clipping the editor.
        if (_commandBudget is not null)
        {
            const double commandRow = MinimumCommandHeight;
            var budget = _commandBudget();
            // If even a single query row, grip and hit would clip text, share a row
            // just as in the log viewer. Keep the global hit at its usable minimum.
            const double minimumGrip = 3;
            SetSideBySide(_results.IsVisible && budget < Minimum + minimumGrip + commandRow, balanceColumns: false);
            if (_sideBySide)
            {
                _commands.MaxHeight = Math.Max(commandRow, budget);
                // A single hit also fits in a command row. Use the extra list padding
                // only when the workspace has room for it.
                _results.MaxHeight = Math.Clamp(budget, commandRow, Minimum);
                return;
            }
            var tight = budget < Minimum + HandleHeight + commandRow + 4;
            // Give up the grip's transparent insets before clipping the last text line.
            _handle.Height = Math.Clamp(budget - Minimum - commandRow, minimumGrip, HandleHeight);
            _header.Spacing = RowSpacing = _results.IsVisible && !tight ? 2 : 0;
            var reserved = _results.IsVisible ? Minimum + RowSpacing + _handle.Height + _header.Spacing : 0;
            _commands.MaxHeight = Math.Max(commandRow, budget - reserved);
        }
        _results.MaxHeight = _sideBySide ? Math.Max(0, _availableHeight())
            : double.IsNaN(_results.Height) ? Math.Min(_defaultHeight(), Maximum) : Maximum;
    }
}

using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;

namespace RustText.Demo;

public partial class MainWindow
{
    private Action<WorkTab?>? _refreshToolbar;

    private void ApplyToolbarVisibility()
    {
        ToolbarHost.IsVisible = Settings.ShowToolbar;
        if (ToolbarHost.IsVisible) ToolbarHost.Child ??= BuildToolbar();
        _refreshToolbar?.Invoke(ToolbarHost.IsVisible ? ActiveTab : null);
    }

    private void RefreshToolbar(WorkTab? tab)
    {
        if (ToolbarHost.IsVisible) _refreshToolbar?.Invoke(tab);
    }

    private StackPanel BuildToolbar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        Control? surface = null;
        UndoStack? history = null;
        row.GettingFocus += (_, e) =>
        {
            if (e.NavigationMethod == NavigationMethod.Pointer && surface?.IsKeyboardFocusWithin == true)
                e.TryCancel();
        };

        AddButton("New", Ui.Text("Новая вкладка"), "M 3,1 H 9 L 13,5 V 15 H 3 Z M 9,1 V 5 H 13 M 5.5,10 H 10.5 M 8,7.5 V 12.5",
            () => NewTab(), "Ctrl+N");
        AddButton("Open", Ui.Text("Открыть…"), "M 1,13 V 3 H 6 L 8,5 H 14 V 7 M 1,13 L 4,7 H 15 L 12,13 Z",
            () => Run(() => OpenDialogAsync()), "Ctrl+O");
        var save = AddButton("Save", Ui.Text("Сохранить"), "M 2,1.5 H 11 L 14,4.5 V 14.5 H 2 Z M 5,1.5 V 6 H 11 V 1.5 M 5,14.5 V 9 H 11 V 14.5",
            () => Run(() => SaveAsync()), "Ctrl+S");
        var saveAs = AddButton("SaveAs", Ui.Text("Сохранить как…"), "M 11,8 V 4 L 8,1 H 1.5 V 13 H 6 M 4,1 V 5 H 8 V 1 M 4,13 V 8 H 7 M 7,14.5 L 8,11.5 L 12.5,7 L 15,9.5 L 10.5,14 Z",
            () => Run(() => SaveAsync(true)), "Ctrl+Shift+S");
        var close = AddButton("Close", Ui.Text("Закрыть вкладку"), "M 2,3 H 14 V 13 H 2 Z M 6,6 L 10,10 M 10,6 L 6,10",
            () => Run(CloseFromToolbarAsync), "Ctrl+W");
        AddDivider();
        var cut = AddButton("Cut", Ui.Text("Вырезать выделение"), "M 2.5,3.5 A 2,2 0 1 1 6.5,3.5 A 2,2 0 1 1 2.5,3.5 M 2.5,12.5 A 2,2 0 1 1 6.5,12.5 A 2,2 0 1 1 2.5,12.5 M 6,5 L 14,14 M 6,11 L 14,2",
            () => UseEditor(CutSelection), "Ctrl+X");
        var copy = AddButton("Copy", Ui.Text("Копировать"), "M 5.5,1.5 H 14 V 11 H 5.5 Z M 3,5 H 2 V 14.5 H 11 V 13",
            CopySelection, "Ctrl+C");
        var paste = AddButton("Paste", Ui.Text("Вставить"), "M 5,3 H 3 V 14.5 H 13 V 3 H 11 M 5,1.5 H 11 V 5 H 5 Z M 5.5,8 H 10.5 M 5.5,11 H 10.5",
            () => UseEditor(text => text.Paste()), "Ctrl+V");
        AddDivider();
        var undo = AddButton("Undo", Ui.Text("Отменить действие"), "M 6,2.5 L 2,6 L 6,9.5 M 2,6 H 9.5 A 4,4 0 0 1 9.5,14 H 7",
            () => UseEditor(text => text.Undo()), "Ctrl+Z");
        var redo = AddButton("Redo", Ui.Text("Повторить действие"), "M 10,2.5 L 14,6 L 10,9.5 M 14,6 H 6.5 A 4,4 0 0 0 6.5,14 H 9",
            () => UseEditor(text => text.Redo()), "Ctrl+Y");
        AddDivider();
        const string magnifier = "M 1.5,6.5 A 5,5 0 1 1 11.5,6.5 A 5,5 0 1 1 1.5,6.5 M 10,10 L 14.5,14.5";
        var find = AddButton("Find", Ui.Text("Найти"), magnifier, () => OpenSearchPanel(), "Ctrl+F");
        var replace = AddButton("Replace", Ui.Text("Заменить"), "M 2,5 H 13 L 10,2 M 13,5 L 10,8 M 14,11 H 3 L 6,8 M 3,11 L 6,14",
            () => OpenSearchPanel(true), "Ctrl+H");
        AddDivider();
        AddButton("ZoomIn", Ui.Text("Увеличить текст"), magnifier + " M 4,6.5 H 9 M 6.5,4 V 9",
            () => ResizeText(1), "Ctrl++");
        AddButton("ZoomOut", Ui.Text("Уменьшить текст"), magnifier + " M 4,6.5 H 9", () => ResizeText(-1), "Ctrl+-");
        var wrap = new ToggleButton { BorderThickness = new Thickness(1) };
        AddIcon(wrap, "WordWrap", Ui.Text("Перенос строк"), "M 2,2 H 14 M 2,6 H 11.5 A 2.5,2.5 0 0 1 11.5,11 H 7 M 9.5,8.5 L 7,11 L 9.5,13.5 M 2,11 H 4");
        wrap.Bind(ToggleButton.IsCheckedProperty, _wordWrapMenu.GetObservable(MenuItem.IsCheckedProperty, value => (bool?)value));
        wrap.Click += (_, _) => ToggleWrap();
        AddDivider();
        var splitAcross = AddButton("SplitAcross", SplitAcrossLabel, "M 1.5,2.5 H 14.5 V 13.5 H 1.5 Z M 8,2.5 V 13.5",
            () => SplitGroup(_active, Orientation.Horizontal));
        var splitBelow = AddButton("SplitBelow", SplitBelowLabel, "M 1.5,2.5 H 14.5 V 13.5 H 1.5 Z M 1.5,8 H 14.5",
            () => SplitGroup(_active, Orientation.Vertical));

        _refreshToolbar = Refresh;
        Closed += (_, _) => Refresh(null);
        return row;

        void Refresh(WorkTab? tab)
        {
            Control? next = ToolbarEditor(tab);
            next ??= tab?.Log?.VisibleLogText;
            if (next != surface)
            {
                if (surface is not null) surface.PropertyChanged -= SurfaceChanged;
                if (surface is TextEditor previousEditor) previousEditor.TextArea.SelectionChanged -= EditingStateChanged;
                if (surface is TextBox previousLog) previousLog.ClearValue(TextBox.ClearSelectionOnLostFocusProperty);
                surface = next;
                if (surface is not null) surface.PropertyChanged += SurfaceChanged;
                if (surface is TextEditor editor) editor.TextArea.SelectionChanged += EditingStateChanged;
                if (surface is TextBox log)
                {
                    // Keep the log selection available when the Copy button has keyboard focus.
                    log.ClearSelectionOnLostFocus = false;
                }
                ObserveHistory();
            }
            saveAs.IsEnabled = tab?.Editor is not null;
            save.IsEnabled = saveAs.IsEnabled || tab?.Log is { IsReadOnly: false };
            close.IsEnabled = tab is { CheckingSession: false };
            find.IsEnabled = tab?.IsTool != true;
            replace.IsEnabled = tab?.Editor is not null;
            splitAcross.IsEnabled = splitBelow.IsEnabled = !_home;
            UpdateEditingButtons();
        }

        void SurfaceChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == TextEditor.DocumentProperty) ObserveHistory();
            if (change.Property == TextEditor.DocumentProperty || change.Property == TextEditor.IsReadOnlyProperty
                || change.Property == IsVisibleProperty || change.Property == IsEffectivelyEnabledProperty
                || change.Property == TextBox.CanCopyProperty)
                UpdateEditingButtons();
        }

        void ObserveHistory()
        {
            if (history is not null) history.PropertyChanged -= HistoryChanged;
            history = (surface as TextEditor)?.Document?.UndoStack;
            if (history is not null) history.PropertyChanged += HistoryChanged;
        }

        void HistoryChanged(object? sender, PropertyChangedEventArgs args) => UpdateEditingButtons();
        void EditingStateChanged(object? sender, EventArgs args) => UpdateEditingButtons();

        void UpdateEditingButtons()
        {
            var editor = surface as TextEditor;
            var available = surface is { IsVisible: true, IsEffectivelyEnabled: true };
            var writable = available && editor is { IsReadOnly: false };
            copy.IsEnabled = available && (editor?.TextArea.Selection.IsEmpty == false || surface is TextBox { CanCopy: true });
            cut.IsEnabled = writable && copy.IsEnabled;
            paste.IsEnabled = writable;
            undo.IsEnabled = writable && history?.CanUndo == true;
            redo.IsEnabled = writable && history?.CanRedo == true;
        }

        async Task CloseFromToolbarAsync()
        {
            if (ActiveTab is not { } tab) return;
            var focused = FocusManager?.GetFocusedElement();
            await CloseTabAsync(tab);
            if (_tabs.ContainsKey(tab.Id) || ActiveTab is not { } next) return;

            QueueTabFocus(next, focused, () =>
            {
                if (ToolbarEditor(next)?.TextArea is { IsEffectivelyVisible: true } area) return area;
                if (next.Log?.VisibleLogText is { IsEffectivelyVisible: true } log) return log;
                return next.Item;
            });
        }

        void CopySelection()
        {
            if (surface is TextBox { CanCopy: true, IsVisible: true, IsEffectivelyEnabled: true } log
                && ReferenceEquals(log, ActiveTab?.Log?.VisibleLogText))
            {
                log.Focus();
                log.Copy();
            }
            else
            {
                UseEditor(text => text.Copy(), allowReadOnly: true);
            }
        }

        void UseEditor(Action<TextEditor> action, bool allowReadOnly = false)
        {
            if (_closing || _workspaceSwitchPending || ActiveTab is not { Closing: false, Loading: false } tab
                || ToolbarEditor(tab) is not { IsVisible: true, IsEffectivelyEnabled: true } text
                || text.IsReadOnly && !allowReadOnly) return;
            text.TextArea.Focus();
            action(text);
        }

        static void CutSelection(TextEditor text)
        {
            if (!text.TextArea.Selection.IsEmpty) text.Cut();
        }

        Button AddButton(string id, string label, string path, Action action, string? shortcut = null)
        {
            var button = new Button();
            AddIcon(button, id, label, path, shortcut);
            button.Click += (_, _) => action();
            return button;
        }

        void AddIcon(Button button, string id, string label, string path, string? shortcut = null)
        {
            button.Classes.Add("focus-icon");
            button.Width = 28;
            button.Height = 26;
            button.Content = new Avalonia.Controls.Shapes.Path
            {
                Width = 16, Height = 16, Data = Geometry.Parse(path),
                Stroke = FocusTheme.Toolbar, StrokeThickness = 1.35,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
            };
            AutomationProperties.SetAutomationId(button, "Toolbar" + id);
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, shortcut is null ? label : Ui.Format($"{label} ({shortcut})"));
            ToolTip.SetShowOnDisabled(button, true);
            row.Children.Add(button);
        }

        void AddDivider() => row.Children.Add(new Border
        {
            Width = 1, Height = 16, Margin = new Thickness(3, 0), Background = FocusTheme.Border,
            VerticalAlignment = VerticalAlignment.Center
        });
    }

    private static TextEditor? ToolbarEditor(WorkTab? tab) =>
        tab?.EditorLogFilter?.VisibleEditor ?? tab?.Editor ?? tab?.ConsoleText?.Editor ?? tab?.Log?.VisiblePageEditor;
}

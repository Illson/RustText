using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace RustText.Demo;

internal sealed partial class ShellTab
{
    private void ShowHistory()
    {
        if (_disposed || !_historyButton.IsEnabled || _historyPanel != null) return;
        _historyPanel = new HistoryPanel(this);
        // Tab navigation alone cannot prevent a global shortcut from focusing the covered command field.
        _session.IsEnabled = false;
        Children.Add(_historyPanel);
        _historyPanel.Search.Focus();
    }

    private void SuppressHistoryDoubleClick(object? sender, PointerPressedEventArgs e)
    {
        RemoveHandler(PointerPressedEvent, SuppressHistoryDoubleClick);
        if (e.ClickCount > 1) e.Handled = true;
    }

    internal TextBox? HistorySearch => _historyPanel?.Search;

    internal void FocusHistorySearch() => HistorySearch?.Focus();

    internal void RevealOutput() => _historyPanel?.Close(focusOutput: true);

    private sealed class HistoryPanel : Grid
    {
        private readonly ShellTab _shell;
        private Button? _enterAction;
        private readonly TextBox _search = new()
        {
            Name = "ShellHistorySearch", PlaceholderText = Ui.Text("Поиск"), MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 4)
        };
        private readonly TextBlock _count = new()
        {
            Foreground = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0)
        };
        private readonly ListBox _list = new()
        {
            Name = "ShellHistoryList", Classes = { "shell-history" }, Background = FocusTheme.Panel, BorderThickness = new Thickness(0),
            [ScrollViewer.HorizontalScrollBarVisibilityProperty] = ScrollBarVisibility.Disabled
        };
        private readonly SelectableTextBlock _text = new()
        {
            Name = "ShellHistoryText", TextWrapping = TextWrapping.Wrap, Foreground = FocusTheme.Text
        };
        private readonly ScrollViewer _viewer = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        private readonly TextBlock _notice = new()
        {
            Margin = new Thickness(12, 6), IsVisible = false, TextWrapping = TextWrapping.Wrap
        };
        private readonly Button _copy = ActionButton("ShellHistoryCopy", Ui.Text("Копировать"), "focus-quiet",
            "M5,5 H14 V15 H5 Z M2,11 V1 H11");
        private readonly Button _insert = ActionButton("ShellHistoryInsert", Ui.Text("Вставить"), "focus-outline",
            "M14,3 V10 H2 M6,6 L2,10 L6,14");
        private readonly Button _run = ActionButton("ShellHistoryRun", Ui.Text("Выполнить"), "focus-primary", PlayIcon);

        public HistoryPanel(ShellTab shell)
        {
            _shell = shell;
            Name = "ShellHistoryPanel";
            Background = FocusTheme.Panel;
            RowDefinitions = new RowDefinitions("Auto,*,Auto");
            KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
            var title = new TextBlock
            {
                Text = Ui.Text("История команд"), FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 14, 0)
            };
            var close = ActionButton("ShellHistoryClose", Ui.Text("Закрыть"), "focus-quiet", "M3,3 L13,13 M3,13 L13,3");
            close.Classes.Add("shell-compact");
            ToolTip.SetTip(close, Ui.Combine(Ui.Text("Закрыть"), "   Esc"));
            close.Click += (_, _) => Close();
            _search.InnerLeftContent = new Avalonia.Controls.Shapes.Path
            {
                Width = 16, Height = 16, Stroke = FocusTheme.Muted, StrokeThickness = 1.4,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0),
                Data = Geometry.Parse("M11,11 L15,15 M12,7 A5,5 0 1 1 2,7 A5,5 0 1 1 12,7")
            };
            _search.InnerRightContent = _count;
            AutomationProperties.SetName(_search, _search.PlaceholderText!);
            AutomationProperties.SetName(_list, title.Text);
            var actions = new WrapPanel
            {
                ItemSpacing = 6, LineSpacing = 4,
                Children = { _copy, _insert, _run, close }
            };
            // Only a pointer release that closed history can expose the terminal to the second click.
            actions.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                if (shell._historyPanel is null && e.InitialPressMouseButton == MouseButton.Left)
                    shell.AddHandler(PointerPressedEvent, shell.SuppressHistoryDoubleClick, RoutingStrategies.Tunnel);
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            Children.Add(new DockPanel { Margin = new Thickness(10, 7), Children = { title, actions, _search } });

            // Filter by the original index so duplicate commands keep their place when recalled.
            _list.ItemTemplate = new FuncDataTemplate<int>((index, _) => CreateRow(index));
            SetAppearance(shell._input.FontFamily, shell._input.FontSize);
            _viewer.Content = _text;
            var detail = new Border
            {
                Background = FocusTheme.Field, Child = _viewer, Padding = new Thickness(14, 10),
                BorderBrush = FocusTheme.Border
            };
            var body = new Grid { Children = { _list, detail } };
            SetRow(body, 1);
            Children.Add(body);

            SetRow(_notice, 2);
            Children.Add(_notice);

            SizeChanged += (_, e) =>
            {
                var width = e.NewSize.Width;
                title.IsVisible = width >= 840;
                _copy.Classes.Set("shell-compact", width < 670);
                _insert.Classes.Set("shell-compact", width < 550);
                _run.Classes.Set("shell-compact", width < 440);
                _count.IsVisible = width >= 360;
                var narrow = width < 320;
                DockPanel.SetDock(actions, narrow ? Dock.Bottom : Dock.Right);
                actions.Margin = narrow ? new Thickness(0, 4, 0, 0) : new Thickness(8, 0, 0, 0);
                var stacked = width < 620 && e.NewSize.Height >= 260;
                if (body.ColumnDefinitions.Count == (stacked ? 1 : 2)) return;
                body.ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "2*,3*");
                body.RowDefinitions = new RowDefinitions(stacked ? "2*,3*" : "*");
                SetColumn(detail, stacked ? 0 : 1);
                SetRow(detail, stacked ? 1 : 0);
                detail.BorderThickness = stacked ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
            };
            _search.TextChanging += (_, _) => Filter();
            _list.SelectionChanged += (_, _) =>
            {
                _notice.IsVisible = false;
                _text.Text = SelectedCommand;
                _viewer.Offset = default;
                UpdateActions();
            };
            _copy.Click += async (_, _) => await CopyAsync();
            _insert.Click += (_, _) => Insert();
            _run.Click += (_, _) =>
            {
                if (!_run.IsEnabled || !_shell.CanReplayHistory || SelectedCommand is not { } command) return;
                Close();
                _shell.SubmitInput(record: true, historyCommand: command);
            };
            AddHandler(KeyDownEvent, OnHistoryKey, RoutingStrategies.Tunnel);
            AddHandler(KeyUpEvent, OnHistoryKey, RoutingStrategies.Tunnel);
            Filter();
        }

        private DockPanel CreateRow(int index)
        {
            var command = _shell._history[index].Trim();
            var newline = command.AsSpan().IndexOfAny('\r', '\n');
            var number = new TextBlock
            {
                Text = (index + 1).ToString(), Foreground = FocusTheme.Muted, FontSize = 12, Width = 24,
                VerticalAlignment = VerticalAlignment.Center
            };
            var row = new DockPanel { Children = { number } };
            if (newline >= 0)
            {
                var lines = new TextBlock
                {
                    Text = Ui.Format($"{1 + command.AsSpan().Count('\n')} стр."), Foreground = FocusTheme.Muted,
                    FontSize = 12, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(lines, Dock.Right);
                row.Children.Add(lines);
            }
            row.Children.Add(new TextBlock
            {
                Text = Truncate(newline < 0 ? command : command[..newline], 160),
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            });
            return row;
        }

        public TextBox Search => _search;

        public void SetAppearance(FontFamily font, double size)
        {
            _list.FontFamily = _text.FontFamily = font;
            _list.FontSize = Math.Min(14, size);
            _text.FontSize = size;
        }

        private string? SelectedCommand => _list.SelectedItem is int index ? _shell._history[index] : null;

        public void Refresh(int shift)
        {
            // If the selected command was evicted, never silently arm a different command.
            _enterAction = null;
            // Replacing ItemsSource removes the focused row. The filter also handles arrows and Enter.
            if (_list.IsKeyboardFocusWithin) _search.Focus();
            Filter(shift >= 0 && _list.SelectedItem is int selected ? selected + shift : -1);
        }

        private void Filter(int? keepIndex = null)
        {
            var query = _search.Text ?? "";
            var history = _shell._history;
            var matches = Enumerable.Range(0, history.Count)
                .Where(i => history[i].Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            _notice.IsVisible = false;
            _list.SelectedIndex = -1;
            _list.ItemsSource = matches;
            if (matches.Length > 0) _list.SelectedIndex = keepIndex is { } index ? Array.IndexOf(matches, index) : 0;
            _count.Text = query.Length == 0 ? history.Count.ToString() : $"{matches.Length} / {history.Count}";
            if (matches.Length == 0) ShowNotice(Ui.Text("Совпадений нет"), FocusTheme.Muted);
            UpdateActions();
        }

        private void ShowNotice(string message, IBrush color)
        {
            _notice.Text = message;
            _notice.Foreground = color;
            _notice.IsVisible = true;
        }

        public void UpdateActions()
        {
            var canCopy = _list.SelectedIndex >= 0;
            var canInsert = canCopy && _shell._send.IsEnabled;
            var canRun = canInsert && _shell.CanReplayHistory;
            if ((_copy.IsFocused && !canCopy) || (_insert.IsFocused && !canInsert) || (_run.IsFocused && !canRun))
                _search.Focus();
            _copy.IsEnabled = canCopy;
            _insert.IsEnabled = canInsert;
            _run.IsEnabled = canRun;
        }

        private async Task CopyAsync()
        {
            if (SelectedCommand is not { } command) return;
            var copied = false;
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(command);
                    copied = true;
                }
            }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
            if (command != SelectedCommand) return;
            if (copied) ShowNotice(Ui.Text("Скопировано"), FocusTheme.Success);
            else ShowNotice(Ui.Text("Не удалось записать в буфер обмена"), FocusTheme.Warning);
        }

        // A mouse click can close the panel and move focus before Enter is released.
        // Observe the release on the window even if the user switches tabs.
        private static void IgnoreEnterRepeats(Window window)
        {
            window.AddHandler(KeyDownEvent, SuppressRepeat, RoutingStrategies.Tunnel);
            window.AddHandler(KeyUpEvent, OnRelease, RoutingStrategies.Tunnel, handledEventsToo: true);
            window.Deactivated += Stop;

            static void SuppressRepeat(object? sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) e.Handled = true;
            }

            void OnRelease(object? sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) Stop(sender, e);
            }

            void Stop(object? sender, EventArgs e)
            {
                window.RemoveHandler(KeyDownEvent, SuppressRepeat);
                window.RemoveHandler(KeyUpEvent, OnRelease);
                window.Deactivated -= Stop;
            }
        }

        private void OnHistoryKey(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (e.RoutedEvent == KeyDownEvent && TopLevel.GetTopLevel(this) is Window window)
                    IgnoreEnterRepeats(window);
                var action = _search.IsFocused || _list.IsKeyboardFocusWithin ? _insert : e.Source as Button;
                if (e.KeyModifiers != KeyModifiers.None) _enterAction = null;
                else if (e.RoutedEvent == KeyDownEvent) _enterAction = action;
                else
                {
                    var pressed = _enterAction;
                    _enterAction = null;
                    if (pressed == action && action is { IsEffectivelyEnabled: true })
                        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                return;
            }
            if (e.RoutedEvent != KeyDownEvent || e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Escape) Close();
            else if (e.Key is Key.Up or Key.Down && _search.IsFocused && _list.ItemCount > 0)
            {
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _list.ItemCount - 1);
                _list.ScrollIntoView(_list.SelectedIndex);
            }
            else return;
            e.Handled = true;
        }

        private void Insert()
        {
            if (!_insert.IsEnabled || _list.SelectedItem is not int index) return;
            _shell.RecallCommand(index);
            Close();
        }

        public void Close(bool focusOutput = false)
        {
            _shell.Children.Remove(this);
            _shell._historyPanel = null;
            _shell._session.IsEnabled = true;
            if (focusOutput) _shell.Output.TextArea.Focus();
            else if (_shell._sessionEnded) _shell._historyButton.Focus();
            else _shell.FocusInput();
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal enum ShellKind { Cmd, PowerShell }

internal sealed class ShellTab : Grid, IDisposable
{
    private const int OutputLimit = 250_000;
    private readonly ShellKind _shell;
    private readonly StorageService _storage;
    private readonly Process _process;
    private readonly Button _runElevated = new() { Content = Ui.Text("От администратора"), Classes = { "focus-quiet" } };
    private readonly Button _sendWithoutHistory = new() { Content = Ui.Text("Без истории"), Classes = { "focus-outline" } };
    private readonly Button _send = new() { Content = "▶   Enter", Classes = { "focus-primary" } };
    private readonly Button _historyButton = new() { Content = Ui.Combine(Ui.Text("Вся история"), "  ▾"), Classes = { "focus-quiet" } };
    private readonly ToggleButton _wrap = new()
    {
        Content = Ui.Text("Перенос строк"), Classes = { "search-option" },
        FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 3)
    };
    private readonly TextBlock _lineCount = new() { Foreground = FocusTheme.Muted, FontSize = 12 };
    private readonly TextBlock _shellName = new() { FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _elapsed = new()
    {
        Name = "ShellElapsed", IsVisible = false, FontFamily = FocusTheme.DefaultLogFont,
        FontSize = 13, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ProgressBar _activity = new()
    {
        Height = 2, VerticalAlignment = VerticalAlignment.Bottom, IsVisible = false,
        IsHitTestVisible = false, Foreground = FocusTheme.Accent, Background = Brushes.Transparent
    };
    private readonly Stopwatch _duration = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly ShellActivityReader? _activityReader;
    private bool _running;
    private readonly Border _sessionLight = new()
    {
        Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = FocusTheme.Success
    };
    private readonly TextEditor _output = new()
    {
        IsReadOnly = true, Document = new(), Background = FocusTheme.Editor, Foreground = FocusTheme.Text,
        Margin = new Thickness(12, 6, 6, 4)
    };
    private readonly TextBox _input = new()
    {
        PlaceholderText = Ui.Text("Введите команды и нажмите Enter"),
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Padding = new Thickness(9, 7),
        MinHeight = 36,
        MaxHeight = 180,
        VerticalContentAlignment = VerticalAlignment.Top,
        [ScrollViewer.VerticalScrollBarVisibilityProperty] = ScrollBarVisibility.Auto
    };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Queue<(string Text, bool Record)> _pendingInput = new();
    private List<string> _history;
    private int _historyIndex = -1;
    private string? _historyDraft;
    private bool? _globalWrap;
    private bool _sending;
    private bool _elevating;
    private bool _sessionEnded;
    private bool _disposed;

    public ShellTab(ShellKind shell, string workingDirectory, double fontSize, StorageService storage, List<string> history,
        bool wordWrap = false, FontFamily? font = null)
    {
        _shell = shell;
        _storage = storage;
        _history = history;
        RowDefinitions = new RowDefinitions("Auto,*,Auto");
        Background = FocusTheme.Editor;
        SetAppearance(fontSize, wordWrap, font);
        SelectionAutoScroll.Attach(_output.TextArea);
        _output.AddHandler(ScrollViewer.ScrollChangedEvent, OnOutputScrollChanged);
        _output.Options.AllowScrollBelowDocument = false;
        _output.Document.UndoStack.SizeLimit = 0;
        AutomationProperties.SetName(_output, Ui.Text("Текст консоли"));
        AutomationProperties.SetName(_input, _input.PlaceholderText!);
        Children.Add(CreateHeader());
        SetRow(_output, 1);
        Children.Add(_output);
        var composer = CreateComposer();
        SetRow(composer, 2);
        Children.Add(composer);
        SizeChanged += (_, e) =>
        {
            _input.MaxHeight = Math.Clamp(e.NewSize.Height * 0.4, 48, 260);
            UpdateShellName();
        };

        _timer.Tick += (_, _) => ShowActivity();
        _activityReader = shell == ShellKind.PowerShell ? new ShellActivityReader() : null;
        _process = Start(shell, workingDirectory, _activityReader?.Prefix);
        _input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        _input.TextChanged += (_, _) =>
        {
            var count = 1 + _input.Text.AsSpan().Count('\n');
            _lineCount.Text = count > 1 ? Ui.Format($"{count} стр.") : "";
            UpdateInputButtons();
        };
        _send.Click += (_, _) => SubmitInput(record: true);
        _sendWithoutHistory.Click += (_, _) => SubmitInput(record: false);
        _runElevated.Click += RunElevated;
        UpdateInputButtons();
        _ = ObserveAsync();
    }

    internal TextEditor Output => _output;
    internal bool IsFollowingOutput => _output.SelectionLength == 0
        && _output.VerticalOffset >= _output.ExtentHeight - _output.ViewportHeight - 1;

    internal void SetAppearance(double fontSize, bool wrap, FontFamily? font)
    {
        _output.FontFamily = _input.FontFamily = font ?? FocusTheme.DefaultLogFont;
        _output.FontSize = _input.FontSize = fontSize;
        if (wrap == _globalWrap) return;
        _globalWrap = wrap;
        SetWrap(wrap);
    }

    private void SetWrap(bool enabled)
    {
        _wrap.IsChecked = enabled;
        _output.WordWrap = enabled;
        _output.HorizontalScrollBarVisibility = enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private Grid CreateHeader()
    {
        var history = new MenuFlyout();
        history.Opening += (_, _) => PopulateHistory(history);
        _historyButton.Flyout = history;
        ToolTip.SetTip(_historyButton, Ui.Combine(Ui.Text("Вся история"), "   Ctrl+↑ / Ctrl+↓"));
        _wrap.Click += (_, _) => SetWrap(_wrap.IsChecked == true);
        ToolTip.SetTip(_wrap, Ui.Text("Переносить длинные строки"));
        var end = new Button { Content = Ui.Combine("↓  ", Ui.Text("Конец")), Classes = { "focus-quiet" } };
        end.Click += (_, _) =>
        {
            _output.Select(_output.Document.TextLength, 0);
            _output.ScrollToEnd();
        };
        var actions = new WrapPanel
        {
            ItemSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _historyButton, _wrap, end }
        };
        _shellName.Text = _shell == ShellKind.Cmd ? "CMD" : "PowerShell";
        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(4, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center, MinWidth = 92,
            Children = { _sessionLight, _shellName, _elapsed }
        };
        DockPanel.SetDock(title, Dock.Left);
        var header = new Border
        {
            Background = FocusTheme.Panel, BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 4),
            Child = new DockPanel { Children = { title, actions } }
        };
        return new Grid { Children = { header, _activity } };
    }

    private void UpdateShellName() => _shellName.IsVisible = !_elapsed.IsVisible || Bounds.Width >= 620;

    private void SetRunning(bool running)
    {
        _running = running;
        UpdateActivity();
    }

    private void UpdateActivity()
    {
        if (!_disposed && (_running || _elevating))
        {
            if (_duration.IsRunning) return;
            _duration.Restart();
            _timer.Start();
            return;
        }

        _timer.Stop();
        _duration.Reset();
        _elapsed.IsVisible = _activity.IsVisible = _activity.IsIndeterminate = false;
        _sessionLight.Background = _sessionEnded ? FocusTheme.Muted : FocusTheme.Success;
        UpdateShellName();
    }

    private void ShowActivity()
    {
        // Delay the first paint so quick commands don't flash the indicator.
        if (!_duration.IsRunning) return;
        var elapsed = _duration.Elapsed;
        _elapsed.Text = elapsed.TotalHours < 1 ? $"{elapsed:mm\\:ss}" : $"{(int)elapsed.TotalHours}:{elapsed:mm\\:ss}";
        if (_elapsed.IsVisible) return;
        _sessionLight.Background = FocusTheme.Warning;
        _elapsed.IsVisible = _activity.IsVisible = _activity.IsIndeterminate = true;
        UpdateShellName();
    }

    private Border CreateComposer()
    {
        _input.InnerLeftContent = new TextBlock
        {
            Text = "❯", Foreground = FocusTheme.Accent, Margin = new Thickness(10, 7, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(_send, _input.PlaceholderText!);
        ToolTip.SetTip(_send, _input.PlaceholderText);
        ToolTip.SetTip(_sendWithoutHistory, Ui.Text("Отправить ответ или команду без записи в историю (Ctrl+Enter)"));
        ToolTip.SetTip(_runElevated, Ui.Text("Выполнить одну команду в отдельном процессе с подтверждением UAC"));
        _sendWithoutHistory.ContentTemplate = new FuncDataTemplate<string>((text, _) => new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Children =
            {
                new TextBlock { Text = text },
                new TextBlock { Text = "Ctrl+Enter", Foreground = FocusTheme.Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center }
            }
        });
        var shortcut = new TextBlock { Text = "Shift+Enter  ↵", Foreground = FocusTheme.Muted, FontSize = 12 };
        var hints = new WrapPanel
        {
            ItemSpacing = 10, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true,
            Children = { shortcut, _lineCount }
        };
        hints.SizeChanged += (_, e) => shortcut.IsVisible = e.NewSize.Width >= 88;
        var actions = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 6, LineSpacing = 4,
            Children = { _runElevated, _sendWithoutHistory, _send }
        };
        DockPanel.SetDock(actions, Dock.Right);
        return new Border
        {
            Background = FocusTheme.Panel, BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8),
            Child = new StackPanel
            {
                Spacing = 6, Children = { _input, new DockPanel { Children = { actions, hints } } }
            }
        };
    }

    private void PopulateHistory(MenuFlyout menu)
    {
        menu.Items.Clear();
        for (var i = 0; i < _history.Count; i++)
        {
            var index = i;
            var command = _history[i];
            const int limit = 160;
            var preview = command.Length <= limit ? command
                : command[..(char.IsHighSurrogate(command[limit - 1]) ? limit - 1 : limit)] + "…";
            var item = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = preview.Trim().ReplaceLineEndings(" ↵ "), TextTrimming = TextTrimming.CharacterEllipsis,
                    FontFamily = _input.FontFamily, MaxWidth = Math.Min(540, Bounds.Width * 0.75)
                }
            };
            item.Click += (_, _) =>
            {
                RecallCommand(index);
                _input.Focus();
            };
            menu.Items.Add(item);
        }
    }

    internal static string GetExecutablePath(ShellKind shell) => shell == ShellKind.Cmd
        ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
        : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private static Process Start(ShellKind shell, string workingDirectory, string? activityPrefix)
    {
        var codePage = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        var encoding = shell == ShellKind.Cmd && codePage != Encoding.UTF8.CodePage
            ? CodePagesEncodingProvider.Instance.GetEncoding(codePage)!
            : new UTF8Encoding(false);
        var info = new ProcessStartInfo
        {
            FileName = GetExecutablePath(shell),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        };
        if (shell == ShellKind.Cmd)
        {
            // A portable copy can be renamed. An external host (e.g. headless tests) uses the apphost.
            info.FileName = Assembly.GetEntryAssembly() == typeof(Program).Assembly
                ? Environment.ProcessPath ?? throw new IOException(Ui.Text("Путь RustText недоступен."))
                : Path.Combine(AppContext.BaseDirectory, "rusttext.exe");
            if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
            info.WindowStyle = ProcessWindowStyle.Hidden;
            info.ArgumentList.Add(CmdInputHost.Argument);
            info.ArgumentList.Add(encoding.CodePage.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            var script = $$"""
                [Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $OutputEncoding = [Console]::OutputEncoding
                # Keep activity signals in UTF-8 even if a command changes Console.OutputEncoding.
                $rustTextActivity = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $OutputEncoding)
                $rustTextActivity.AutoFlush = $true
                $ProgressPreference = "SilentlyContinue"
                while ($true) {
                    [Console]::Write("PS $($ExecutionContext.SessionState.Path.CurrentLocation)> ")
                    $rustTextCommand = [Console]::ReadLine()
                    if ($null -eq $rustTextCommand) { break }
                    if ($rustTextCommand.Length -gt 0 -and $rustTextCommand[0] -eq [char]0) {
                        $rustTextCommand = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($rustTextCommand.Substring(1)))
                    }
                    if ($rustTextCommand.Trim().Length -eq 0) { continue }
                    $rustTextActivity.Write('{{activityPrefix}}B')
                    try { Invoke-Expression $rustTextCommand | Out-Default }
                    catch { [Console]::Error.WriteLine($_.ToString()) }
                    finally { $rustTextActivity.Write('{{activityPrefix}}E') }
                }
                """;
            string[] args = ["-NoLogo", "-NoProfile", "-OutputFormat", "Text", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script))];
            foreach (var arg in args) info.ArgumentList.Add(arg);
        }
        return Process.Start(info) ?? throw new InvalidOperationException(Ui.Text("Не удалось запустить оболочку."));
    }

    public void FocusInput() => _input.Focus();

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down
            && (e.KeyModifiers == KeyModifiers.Control
                || e.KeyModifiers == KeyModifiers.None && IsSingleLine(_input.Text) && _input.GetLineCount() <= 1))
        {
            if (_sending || _history.Count == 0) return;
            e.Handled = true;
            var index = Math.Clamp(_historyIndex + (e.Key == Key.Up ? 1 : -1), -1, _history.Count - 1);
            if (index != _historyIndex) RecallCommand(index);
            return;
        }
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && IsHistoryPreview)
        {
            e.Handled = true;
            RecallCommand(-1);
            return;
        }
        if (e.Key != Key.Enter || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Control)) return;
        e.Handled = true;
        SubmitInput(record: e.KeyModifiers == KeyModifiers.None);
    }

    private void SubmitInput(bool record)
    {
        if (_elevating || _disposed || _sessionEnded) return;
        var text = (_input.Text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        _pendingInput.Enqueue((text, record));
        _input.Text = "";
        _historyIndex = -1;
        _historyDraft = null;
        _input.Focus();
        if (!_sending) _ = SendPendingInputAsync();
    }

    private async Task SendPendingInputAsync()
    {
        _sending = true;
        UpdateInputButtons();
        var token = _lifetime.Token;
        try
        {
            while (!_disposed && !_sessionEnded && _pendingInput.TryDequeue(out var input))
            {
                if (input.Record && input.Text.Length <= StorageService.MaxShellHistoryEntryLength
                    && !string.IsNullOrWhiteSpace(input.Text))
                {
                    try { _history = await _storage.RecordShellCommandAsync(_shell, input.Text, token); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                    {
                        if (!_disposed) AppendNotice(Ui.Format($"Не удалось сохранить историю терминала. {error.Message}"));
                    }
                }
                if (_disposed) return;
                if (_sessionEnded)
                {
                    AppendNotice(Ui.Text("Сеанс завершился до отправки ввода."));
                    return;
                }
                var payload = input.Text.EndsWith('\n') ? input.Text : input.Text + Environment.NewLine;
                Append(input.Record ? payload : Environment.NewLine);
                // PowerShell reads one line per script. Leave single-line answers to stdin readers unchanged.
                if (_shell == ShellKind.PowerShell && (payload[0] == '\0' || payload.AsSpan(..^1).Contains('\n')))
                    payload = "\0" + Convert.ToBase64String(Encoding.UTF8.GetBytes(input.Text)) + Environment.NewLine;
                await _process.StandardInput.WriteAsync(payload.AsMemory(), token);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (!_disposed) AppendNotice(Ui.Format($"Не удалось отправить команду. {error.Message}"));
        }
        finally
        {
            if (!_disposed && _pendingInput.Count > 0) AppendNotice(Ui.Text("Не удалось отправить оставшийся ввод."));
            _pendingInput.Clear();
            _sending = false;
            if (!_disposed) UpdateInputButtons();
        }
    }

    private bool IsHistoryPreview => _historyIndex >= 0 && _input.Text == _history[_historyIndex];

    private void RecallCommand(int index)
    {
        if (!IsHistoryPreview) _historyDraft = _input.Text;
        _historyIndex = index;
        _input.Text = index == -1 ? _historyDraft : _history[index];
        _input.CaretIndex = _input.Text?.Length ?? 0;
    }

    private static bool IsSingleLine(string? text) => text.AsSpan().IndexOfAny('\r', '\n') < 0;

    private async void RunElevated(object? sender, RoutedEventArgs e) =>
        await RunElevatedAsync(ElevatedShellCommand.RunAsync);

    internal async Task RunElevatedAsync(Func<ShellKind, string, Func<string, Task>, CancellationToken, Task<int?>> run)
    {
        if (_disposed || _sending || _elevating || _sessionEnded
            || _input.Text is not { } command || string.IsNullOrWhiteSpace(command) || !IsSingleLine(command)) return;

        _elevating = true;
        UpdateActivity();
        _input.IsEnabled = false;
        UpdateInputButtons();
        var token = _lifetime.Token;
        try
        {
            Append(Ui.Format($"{Environment.NewLine}[Администратор] {command}{Environment.NewLine}"));
            var exitCode = await run(_shell, command, text => AppendOnUiThreadAsync(text, token), token);
            if (_disposed) return;

            if (exitCode is { } code)
            {
                _input.Text = "";
                _historyIndex = -1;
                _historyDraft = null;
                AppendNotice(Ui.Format($"Команда от администратора завершена · код {code}"));
            }
            else
            {
                AppendNotice(Ui.Text("Запуск от имени администратора отменён."));
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException
            or Win32Exception or ArgumentException or OperationCanceledException or TimeoutException)
        {
            if (!_disposed) AppendNotice(Ui.Format($"Ошибка запуска от имени администратора. {error.Message}"));
        }
        finally
        {
            _elevating = false;
            if (!_disposed)
            {
                UpdateActivity();
                _input.IsEnabled = !_sessionEnded;
                UpdateInputButtons();
            }
        }
    }

    private void UpdateInputButtons()
    {
        _send.IsEnabled = _sendWithoutHistory.IsEnabled = !_sessionEnded && !_elevating;
        _historyButton.IsEnabled = _send.IsEnabled && !_sending && _history.Count > 0;
        _runElevated.IsEnabled = _sendWithoutHistory.IsEnabled && !_sending
            && !string.IsNullOrWhiteSpace(_input.Text) && IsSingleLine(_input.Text);
        _runElevated.Opacity = _runElevated.IsEnabled ? 1 : 0.6;
    }

    private async Task ObserveAsync()
    {
        var token = _lifetime.Token;
        try
        {
            await Task.WhenAll(ReadAsync(_process.StandardOutput, token, _activityReader), ReadAsync(_process.StandardError, token),
                _process.WaitForExitAsync(token));
            if (!_disposed) AppendNotice(Ui.Format($"Сеанс завершён · код {_process.ExitCode}"));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (!_disposed) AppendNotice(Ui.Format($"Ошибка сеанса. {error.Message}"));
        }
        finally
        {
            _sessionEnded = true;
            if (!_disposed)
            {
                SetRunning(false);
                _input.IsEnabled = false;
                UpdateInputButtons();
            }
        }
    }

    private async Task ReadAsync(StreamReader reader, CancellationToken token, ShellActivityReader? activity = null)
    {
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            await AppendOnUiThreadAsync(new string(buffer, 0, count), token, activity);
        }
        if (activity?.Finish() is { Length: > 0 } tail) await AppendOnUiThreadAsync(tail, token);
    }

    private async Task AppendOnUiThreadAsync(string text, CancellationToken token, ShellActivityReader? activity = null)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (activity != null) text = activity.Read(text, SetRunning);
            if (text.Length != 0) Append(text);
        }, DispatcherPriority.Background, token);
    }

    private void AppendNotice(string message)
    {
        var document = _output.Document;
        var needsLineBreak = document.TextLength > 0 && document.GetCharAt(document.TextLength - 1) is not ('\r' or '\n');
        var prefix = needsLineBreak ? Environment.NewLine : "";
        Append(Ui.Format($"{prefix}[Терминал] {message}{Environment.NewLine}"));
    }

    private void OnOutputScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // Wrapped rows and a growing input box can change the bottom after the text was appended.
        if (e.Source is not ScrollViewer scroll || _output.SelectionLength != 0
            || e.OffsetDelta.Y < 0 || (e.ExtentDelta.Y == 0 && e.ViewportDelta.Y == 0)) return;
        var bottom = scroll.Extent.Height - scroll.Viewport.Height;
        var oldBottom = bottom - e.ExtentDelta.Y + e.ViewportDelta.Y;
        if (scroll.Offset.Y >= oldBottom - 1 && scroll.Offset.Y < bottom - 1)
            scroll.Offset = new Vector(scroll.Offset.X, bottom);
    }

    private void Append(string text)
    {
        var document = _output.Document;
        var excess = document.TextLength + text.Length - OutputLimit;
        var view = _output.TextArea.TextView;
        var scroll = excess > 0 && !IsFollowingOutput ? view.FindAncestorOfType<ScrollViewer>() : null;
        // For a partial first line, trim whole wrapped rows from the existing layout.
        // Otherwise many short writes shift the text without ever moving the scrollbar.
        if (scroll is { Offset.Y: > 0 } && _output.WordWrap && view.VisualLinesValid
            && view.GetVisualLine(1) is { } line && excess < line.FirstDocumentLine.Length)
        {
            var row = line.GetTextLine(line.GetVisualColumn(excess - 1), false);
            var end = line.GetTextLineVisualStartColumn(row) + row.Length;
            var height = line.GetTextLineVisualYPosition(row, VisualYPosition.LineBottom);
            scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y - height));
            document.Remove(0, line.GetRelativeOffset(end));
            document.Insert(document.TextLength, text);
            return;
        }

        document.Insert(document.TextLength, text);
        if (excess <= 0) return;
        var firstKept = document.GetLineByOffset(excess);
        var remove = firstKept.Offset == 0 ? excess : firstKept.Offset;
        if (scroll is { Offset.Y: > 0 })
        {
            var height = view.GetVisualTopByDocumentLine(firstKept.LineNumber);
            scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y - height));
        }
        document.Remove(0, remove);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UpdateActivity();
        _pendingInput.Clear();
        _lifetime.Cancel();
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException)
        {
            Debug.WriteLine(error);
        }
        finally
        {
            _process.Dispose();
            _lifetime.Dispose();
        }
    }
}

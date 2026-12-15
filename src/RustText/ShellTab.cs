using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal enum ShellKind { Cmd, PowerShell }

internal sealed class ShellTab : Grid, IDisposable
{
    private const int OutputLimit = 250_000;
    private readonly ShellKind _shell;
    private readonly StorageService _storage;
    private readonly Process _process;
    private readonly Button _runElevated = new() { Content = Ui.Text("От администратора"), IsEnabled = false };
    private readonly Button _sendWithoutHistory = new() { Content = Ui.Text("Без истории") };
    private readonly TextEditor _output = new() { IsReadOnly = true, Document = new() };
    private readonly TextBox _input = new()
    {
        PlaceholderText = Ui.Text("Введите команды и нажмите Enter"),
        AcceptsReturn = true,
        MaxHeight = 120,
        [ScrollViewer.VerticalScrollBarVisibilityProperty] = ScrollBarVisibility.Auto
    };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Queue<(string Text, bool Record)> _pendingInput = new();
    private List<string> _history;
    private int _historyIndex = -1;
    private string? _historyDraft;
    private bool _sending;
    private bool _elevating;
    private bool _sessionEnded;
    private bool _disposed;

    public ShellTab(ShellKind shell, string workingDirectory, double fontSize, StorageService storage, List<string> history)
    {
        _shell = shell;
        _storage = storage;
        _history = history;
        RowDefinitions = new RowDefinitions("*,Auto");
        Margin = new Thickness(8);
        RowSpacing = 6;
        _output.FontFamily = _input.FontFamily = new FontFamily("Consolas");
        _output.FontSize = _input.FontSize = fontSize;
        _output.Document.UndoStack.SizeLimit = 0;
        Children.Add(_output);
        var commandRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        commandRow.Children.Add(_input);
        commandRow.Children.Add(_sendWithoutHistory);
        commandRow.Children.Add(_runElevated);
        SetColumn(_sendWithoutHistory, 1);
        SetColumn(_runElevated, 2);
        SetRow(commandRow, 1);
        Children.Add(commandRow);
        ToolTip.SetTip(_sendWithoutHistory, Ui.Text("Отправить ответ или команду без записи в историю (Ctrl+Enter)"));
        ToolTip.SetTip(_runElevated, Ui.Text("Выполнить одну команду в отдельном процессе с подтверждением UAC"));

        _process = Start(shell, workingDirectory);
        _input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        _input.TextChanged += (_, _) => UpdateInputButtons();
        _sendWithoutHistory.Click += (_, _) =>
        {
            SubmitInput(record: false);
            _input.Focus();
        };
        _runElevated.Click += RunElevated;
        _ = ObserveAsync();
    }

    internal static string GetExecutablePath(ShellKind shell) => shell == ShellKind.Cmd
        ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
        : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    internal static Process Start(ShellKind shell, string workingDirectory)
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
            const string script = """
                [Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $OutputEncoding = [Console]::OutputEncoding
                $ProgressPreference = "SilentlyContinue"
                while ($true) {
                    [Console]::Write("PS $($ExecutionContext.SessionState.Path.CurrentLocation)> ")
                    $rustTextCommand = [Console]::ReadLine()
                    if ($null -eq $rustTextCommand) { break }
                    if ($rustTextCommand.Length -gt 0 -and $rustTextCommand[0] -eq [char]0) {
                        $rustTextCommand = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($rustTextCommand.Substring(1)))
                    }
                    if ($rustTextCommand.Trim().Length -eq 0) { continue }
                    try { Invoke-Expression $rustTextCommand | Out-Default }
                    catch { [Console]::Error.WriteLine($_.ToString()) }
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
                || e.KeyModifiers == KeyModifiers.None && IsSingleLine(_input.Text)))
        {
            if (_sending || _history.Count == 0) return;
            e.Handled = true;
            RecallCommand(e.Key == Key.Up ? 1 : -1);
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

    private void RecallCommand(int step)
    {
        var index = Math.Clamp(_historyIndex + step, -1, _history.Count - 1);
        if (index == _historyIndex) return;
        if (_historyIndex == -1) _historyDraft = _input.Text;
        _historyIndex = index;
        _input.Text = index == -1 ? _historyDraft : _history[index];
        _input.CaretIndex = _input.Text?.Length ?? 0;
    }

    private static bool IsSingleLine(string? text) => text.AsSpan().IndexOfAny('\r', '\n') < 0;

    private async void RunElevated(object? sender, RoutedEventArgs e)
    {
        if (_disposed || _sending || _elevating || _sessionEnded
            || _input.Text is not { } command || string.IsNullOrWhiteSpace(command) || !IsSingleLine(command)) return;

        _elevating = true;
        _input.IsEnabled = false;
        UpdateInputButtons();
        var token = _lifetime.Token;
        try
        {
            Append(Ui.Format($"{Environment.NewLine}[Администратор] {command}{Environment.NewLine}"));
            var exitCode = await ElevatedShellCommand.RunAsync(_shell, command, text => AppendOnUiThreadAsync(text, token), token);
            if (_disposed) return;

            if (exitCode is { } code)
            {
                _input.Text = "";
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
                _input.IsEnabled = !_sessionEnded;
                UpdateInputButtons();
            }
        }
    }

    private void UpdateInputButtons()
    {
        _sendWithoutHistory.IsEnabled = !_sessionEnded && !_elevating;
        _runElevated.IsEnabled = _sendWithoutHistory.IsEnabled && !_sending
            && !string.IsNullOrWhiteSpace(_input.Text) && IsSingleLine(_input.Text);
    }

    private async Task ObserveAsync()
    {
        var token = _lifetime.Token;
        try
        {
            await Task.WhenAll(ReadAsync(_process.StandardOutput, token), ReadAsync(_process.StandardError, token),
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
                _input.IsEnabled = false;
                UpdateInputButtons();
            }
        }
    }

    private async Task ReadAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            await AppendOnUiThreadAsync(new string(buffer, 0, count), token);
        }
    }

    private async Task AppendOnUiThreadAsync(string text, CancellationToken token)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!_disposed) Append(text);
        }, DispatcherPriority.Background, token);
    }

    private void AppendNotice(string message)
    {
        var document = _output.Document;
        var needsLineBreak = document.TextLength > 0 && document.GetCharAt(document.TextLength - 1) is not ('\r' or '\n');
        var prefix = needsLineBreak ? Environment.NewLine : "";
        Append(Ui.Format($"{prefix}[Терминал] {message}{Environment.NewLine}"));
    }

    private void Append(string text)
    {
        var document = _output.Document;
        document.Insert(document.TextLength, text);
        var excess = document.TextLength - OutputLimit;
        if (excess > 0)
        {
            var remove = document.GetLineByOffset(excess).Offset;
            if (remove == 0) remove = excess;
            document.Remove(0, remove);
        }
        _output.ScrollToLine(document.LineCount);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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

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
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal enum ShellKind { Cmd, PowerShell }

internal sealed partial class ShellTab : Grid, IDisposable
{
    private const int OutputLimit = 250_000;
    private readonly ShellKind _shell;
    private readonly StorageService _storage;
    private readonly Process _process;
    private readonly Button _runElevated = ActionButton("ShellElevate", Ui.Text("От администратора"), "focus-quiet",
        "M8,1 L14,3 V7 Q14,12 8,15 Q2,12 2,7 V3 Z M8,1 V15 M2,7 H14");
    private readonly Button _sendWithoutHistory = ActionButton("ShellPrivate", Ui.Text("Без истории"), "focus-outline",
        "M2,2 L14,14 M6,3.8 Q11,2 15,8 L13,11 M10,12 Q5,14 1,8 L3,5 M6,6 A3,3 0 0 0 10,10");
    private readonly Button _send = ActionButton("ShellSend", Ui.Text("Выполнить"), "focus-primary", PlayIcon);
    private readonly Button _historyButton = ActionButton("ShellHistory", Ui.Text("История команд"), "focus-quiet",
        "M1,2 V6 H5 M1,6 A7,7 0 1 1 2,12 M8,4 V8 L11,10");
    private HistoryPanel? _historyPanel;
    private readonly Grid _session = new() { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
    private readonly ToggleButton _wrap = new()
    {
        Content = Ui.Text("Перенос строк"), Classes = { "search-option" },
        FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 3)
    };
    private readonly TextBlock _lineCount = new() { Foreground = FocusTheme.Muted, FontSize = 12 };
    private readonly Button _lastCommand = new()
    {
        Name = "ShellLastCommand", Classes = { "focus-quiet" }, IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(6, 2), MinHeight = 0, ClipToBounds = true
    };
    private readonly TextBlock _preview = new()
    {
        Name = "ShellCommandPreview", Foreground = FocusTheme.Muted, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly SelectableTextBlock _commandText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CommandColorizer _commands;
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
    private readonly ShellActivityReader _activityReader = new();
    private bool _running;
    private bool _initialCmdPrompt = true;
    private string? _cmdBanner;
    private string _cmdOutputTail = "";
    private bool _ambiguousCmdPrompt;
    private long _unconfirmedLines;

    private bool CanReplayHistory => !_running && !_ambiguousCmdPrompt && _unconfirmedLines == 0;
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
        Padding = new Thickness(9, 8),
        CornerRadius = new CornerRadius(5),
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
    private string? _recalledText;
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
        Children.Add(_session);
        Background = FocusTheme.Editor;
        SetAppearance(fontSize, wordWrap, font);
        _commands = new CommandColorizer(_output.Document);
        _output.TextArea.TextView.LineTransformers.Add(_commands);
        SelectionAutoScroll.Attach(_output.TextArea);
        _output.AddHandler(ScrollViewer.ScrollChangedEvent, OnOutputScrollChanged);
        _output.Options.AllowScrollBelowDocument = false;
        _output.Document.UndoStack.SizeLimit = 0;
        AutomationProperties.SetName(_output, Ui.Text("Текст консоли"));
        AutomationProperties.SetName(_input, _input.PlaceholderText!);
        var header = CreateHeader();
        _session.Children.Add(header);
        SetRow(_output, 1);
        _session.Children.Add(_output);
        var composer = CreateComposer(header);
        SetRow(composer, 2);
        _session.Children.Add(composer);
        SizeChanged += (_, _) => UpdateShellName();

        _timer.Tick += (_, _) => ShowActivity();
        _process = Start(shell, workingDirectory, _activityReader.Prefix);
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
        _storage.ShellHistorySaved += OnShellHistorySaved;
        UpdateInputButtons();
        _ = ObserveAsync();
    }

    internal TextEditor Output => _output;
    internal bool IsFollowingOutput => _output.SelectionLength == 0
        && _output.VerticalOffset >= _output.ExtentHeight - _output.ViewportHeight - 1;

    internal void SetAppearance(double fontSize, bool wrap, FontFamily? font)
    {
        _preview.FontFamily = _commandText.FontFamily = _output.FontFamily = _input.FontFamily = font ?? FocusTheme.DefaultLogFont;
        _preview.FontSize = Math.Min(14, fontSize);
        _commandText.FontSize = _output.FontSize = _input.FontSize = fontSize;
        _historyPanel?.SetAppearance(_input.FontFamily, fontSize);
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
            Children = { _wrap, end }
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
        _historyPanel?.UpdateActions();
        UpdateActivity();
    }

    private void CheckCmdBanner(string text)
    {
        // A nested interactive CMD inherits PROMPT and writes to the same stdout. Once
        // another shell starts, its prompts cannot safely acknowledge the parent's input.
        // Match the actual localized startup banner, even across pipe reads.
        if (_ambiguousCmdPrompt) return;
        var output = _cmdOutputTail + text;
        if (_cmdBanner is null)
        {
            var first = output.IndexOf('\n');
            var end = first < 0 ? -1 : output.IndexOf('\n', first + 1);
            if (end < 0)
            {
                if (output.Length < 4096) _cmdOutputTail = output;
                else _ambiguousCmdPrompt = true;
                return;
            }
            _cmdBanner = output[..(end + 1)];
            output = output[_cmdBanner.Length..];
        }

        if (output.Contains(_cmdBanner, StringComparison.Ordinal))
        {
            _ambiguousCmdPrompt = true;
            _historyPanel?.UpdateActions();
        }
        _cmdOutputTail = output.Length < _cmdBanner.Length ? output : output[^_cmdBanner.Length..];
    }

    private void OnInputProcessed()
    {
        // The first CMD prompt can arrive after the user has already queued input.
        if (_shell == ShellKind.Cmd && _initialCmdPrompt)
        {
            _initialCmdPrompt = false;
            if (_cmdBanner is null) _ambiguousCmdPrompt = true;
            return;
        }
        if (_unconfirmedLines > 0) _unconfirmedLines--;
        if (_unconfirmedLines == 0) _historyPanel?.UpdateActions();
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

    private const string PlayIcon = "M4,2 L14,8 L4,14 Z";

    private static Button ActionButton(string name, string label, string style, string icon)
    {
        var button = new Button
        {
            Name = name, Content = label, Classes = { style }, Padding = new Thickness(9, 4), MinHeight = 30,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            ContentTemplate = new FuncDataTemplate<string>((text, _) => new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 7,
                Children =
                {
                    new Avalonia.Controls.Shapes.Path
                    {
                        Width = 16, Height = 16, Data = Geometry.Parse(icon),
                        Stroke = style == "focus-quiet" ? FocusTheme.Link : FocusTheme.Text,
                        Fill = icon == PlayIcon ? FocusTheme.Text : null,
                        StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock { Classes = { "shell-label" }, Text = text, VerticalAlignment = VerticalAlignment.Center }
                }
            })
        };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        return button;
    }

    private ScrollViewer CreateComposer(Control header)
    {
        var divider = new Border { Width = 1, Height = 16, Margin = new Thickness(0, 0, 12, 0), Background = FocusTheme.Border };
        _lastCommand.Content = new DockPanel { Children = { divider, _preview } };
        var viewer = new ScrollViewer
        {
            Content = _commandText, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var flyout = new Flyout { Content = viewer, Placement = PlacementMode.Top };
        flyout.Opening += (_, _) =>
        {
            viewer.MaxWidth = Math.Clamp(Bounds.Width - 48, 180, 900);
            viewer.MaxHeight = Math.Clamp(Bounds.Height * 0.6, 100, 500);
            viewer.Offset = default;
        };
        _lastCommand.Flyout = flyout;
        _input.InnerLeftContent = new TextBlock
        {
            Text = "❯", Foreground = FocusTheme.Link, Margin = new Thickness(12, 8, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        var shortcut = new TextBlock
        {
            Text = Ui.Combine(Ui.Text("Новая строка"), "  Shift+Enter"), Foreground = FocusTheme.Muted, FontSize = 12
        };
        _input.InnerRightContent = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 9, 10, 0), Spacing = 12, Children = { _lineCount, shortcut }
        };
        _historyButton.Click += (_, _) => ShowHistory();
        _historyButton.Foreground = FocusTheme.Text;
        ToolTip.SetTip(_historyButton, Ui.Combine(Ui.Text("История команд"), "   Ctrl+↑ / Ctrl+↓"));
        ToolTip.SetTip(_send, Ui.Combine(Ui.Text("Выполнить"), "   Enter"));
        ToolTip.SetTip(_sendWithoutHistory, Ui.Text("Отправить ответ или команду без записи в историю (Ctrl+Enter)"));
        ToolTip.SetTip(_runElevated, Ui.Text("Выполнить весь ввод в отдельном процессе с подтверждением UAC"));
        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"), ColumnSpacing = 5,
            Children = { _historyButton, _lastCommand, _runElevated, _sendWithoutHistory, _send }
        };
        for (var i = 0; i < toolbar.Children.Count; i++) SetColumn(toolbar.Children[i], i);
        var content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"), Children = { _input, toolbar }
        };
        SetRow(toolbar, 1);
        var frame = new Border
        {
            Background = FocusTheme.Panel, BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = content
        };
        var composer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = frame
        };

        void ArrangeComposer()
        {
            var compact = Bounds.Height < 200;
            _input.MaxHeight = compact ? 40 : Math.Clamp(Bounds.Height * 0.4, 48, 260);
            frame.Padding = compact ? new Thickness(8, 3) : new Thickness(10, 8);
            content.RowSpacing = compact ? 2 : 6;
            shortcut.IsVisible = Bounds.Width >= 700;
            _runElevated.Classes.Set("shell-compact", Bounds.Width < 840);
            _sendWithoutHistory.Classes.Set("shell-compact", Bounds.Width < 650);
            _historyButton.Classes.Set("shell-compact", Bounds.Width < 510);
            _send.Classes.Set("shell-compact", Bounds.Width < 370);
            // Reserve a row of output while keeping the composer scrollable in small panes.
            var view = _output.TextArea.TextView;
            var reserved = Math.Ceiling(view.DefaultLineHeight) + _output.Margin.Top + _output.Margin.Bottom + 1;
            composer.MaxHeight = compact ? Math.Max(0, Bounds.Height - header.Bounds.Height - reserved) : double.PositiveInfinity;
        }

        header.SizeChanged += (_, _) => ArrangeComposer();
        SizeChanged += (_, _) => ArrangeComposer();
        return composer;
    }

    private static string Truncate(string text, int limit) => text.Length <= limit ? text
        : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";

    private static string Preview(string command) => Truncate(command.Trim(), 160).ReplaceLineEndings(" ↵ ");

    private void ShowLastCommand(string command, string? label = null)
    {
        _preview.Text = Preview(label ?? command);
        _commandText.Text = Truncate(command, StorageService.MaxShellHistoryEntryLength);
        AutomationProperties.SetName(_lastCommand, _preview.Text);
        _lastCommand.IsVisible = true;
    }

    internal static string GetExecutablePath(ShellKind shell) => shell == ShellKind.Cmd
        ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
        : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private static Process Start(ShellKind shell, string workingDirectory, string activityPrefix)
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
            // CMD expands $E to ESC only when rendering its command prompt, not during set /p.
            info.Environment.TryGetValue("PROMPT", out var prompt);
            info.Environment["PROMPT"] = (string.IsNullOrEmpty(prompt) ? "$P$G" : prompt) + "$E" + activityPrefix[1..] + "R";
            info.ArgumentList.Add(CmdInputHost.Argument);
            info.ArgumentList.Add(encoding.CodePage.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            var script = $$"""
                [Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $OutputEncoding = [Console]::OutputEncoding
                # Keep activity signals in UTF-8 even if a command changes Console.OutputEncoding.
                New-Variable -Name rustTextActivity -Option Constant -Value (
                    [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $OutputEncoding))
                $rustTextActivity.AutoFlush = $true
                # A line can be a command or a reply read inside a script. Count both, but acknowledge
                # them only when the host reaches its next prompt. Unobserved reads never enable replay.
                class RustTextInput : System.IO.StreamReader {
                    [long] $Lines
                    RustTextInput() : base([Console]::OpenStandardInput(), [Console]::InputEncoding, $false) {}
                    [string] ReadLine() {
                        $line = ([IO.StreamReader]$this).ReadLine()
                        if ($null -eq $line) { return [System.Management.Automation.Language.NullString]::Value }
                        $this.Lines++
                        return $line
                    }
                }
                New-Variable -Name rustTextInput -Option Constant -Value ([RustTextInput]::new())
                [Console]::SetIn($rustTextInput)
                $ProgressPreference = "SilentlyContinue"
                # Show error messages without source excerpts, which can contain private input.
                # Leave the streams separate so native stderr still works with ErrorActionPreference=Stop.
                & {
                    $message = {
                        if ($_.Exception -is [Management.Automation.ParseException]) {
                            foreach ($problem in $_.Exception.Errors) {
                                'PowerShell: {0} ({1}:{2})' -f $problem.ErrorId,
                                    $problem.Extent.StartLineNumber, $problem.Extent.StartColumnNumber
                            }
                        } else { $_.ToString() }
                    }
                    $builder = [Management.Automation.CustomControl]::Create($true).StartEntry()
                    $view = $builder.AddScriptBlockExpressionBinding($message.ToString()).EndEntry().EndControl()
                    $definition = [Management.Automation.ExtendedTypeDefinition]::new(
                        [Management.Automation.ErrorRecord].FullName)
                    $definition.FormatViewDefinition.Add(
                        [Management.Automation.FormatViewDefinition]::new('RustTextErrorRecord', $view))
                    $formats = [runspace]::DefaultRunspace.InitialSessionState.Formats
                    $original = @($formats)
                    $formats.Clear()
                    $formats.Add([Management.Automation.Runspaces.SessionStateFormatEntry]::new($definition))
                    foreach ($entry in $original) { $formats.Add($entry) }
                    Update-FormatData
                }
                function Invoke-RustTextCommand { Invoke-Expression $rustTextCommand }
                while ($true) {
                    [Console]::Write("PS $($ExecutionContext.SessionState.Path.CurrentLocation)> ")
                    while ($rustTextInput.Lines -gt 0) {
                        $rustTextInput.Lines--
                        $rustTextActivity.Write('{{activityPrefix}}R')
                    }
                    $rustTextCommand = [Console]::ReadLine()
                    if ($null -eq $rustTextCommand) { break }
                    if ($rustTextCommand.Length -gt 0 -and $rustTextCommand[0] -eq [char]0) {
                        $rustTextCommand = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($rustTextCommand.Substring(1)))
                    }
                    if ($rustTextCommand.Trim().Length -eq 0) { continue }
                    $rustTextActivity.Write('{{activityPrefix}}B')
                    try { . Invoke-RustTextCommand | Out-Default }
                    catch { $_ | Out-Default }
                    finally { $rustTextActivity.Write('{{activityPrefix}}E') }
                }
                """;
            // Windows PowerShell serializes Write-Host and errors as CLIXML with -EncodedCommand.
            string[] args = ["-NoLogo", "-NoProfile", "-OutputFormat", "Text", "-Command", script];
            foreach (var arg in args) info.ArgumentList.Add(arg);
        }
        return Process.Start(info) ?? throw new InvalidOperationException(Ui.Text("Не удалось запустить оболочку."));
    }

    public void FocusInput() => _input.Focus();

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down
            && (e.KeyModifiers == KeyModifiers.Control
                || e.KeyModifiers == KeyModifiers.None
                    && (IsHistoryPreview || IsSingleLine(_input.Text) && _input.GetLineCount() <= 1)))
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

    private void SubmitInput(bool record, string? historyCommand = null)
    {
        if (_historyPanel is not null || _elevating || _disposed || _sessionEnded) return;
        var text = (historyCommand ?? _input.Text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        _pendingInput.Enqueue((text, record));
        if (record && !string.IsNullOrWhiteSpace(text)) ShowLastCommand(text);
        if (historyCommand is null)
        {
            _input.Text = "";
            _historyIndex = -1;
            _historyDraft = null;
        }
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
                    try { await _storage.RecordShellCommandAsync(_shell, input.Text, token, this); }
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
                if (input.Record && !string.IsNullOrWhiteSpace(input.Text)) AppendCommand(payload);
                else Append(Environment.NewLine);
                // PowerShell reads one line per script. Leave single-line answers to stdin readers unchanged.
                if (_shell == ShellKind.PowerShell && (payload[0] == '\0' || payload.AsSpan(..^1).Contains('\n')))
                    payload = "\0" + Convert.ToBase64String(Encoding.UTF8.GetBytes(input.Text)) + Environment.NewLine;
                // Each CMD line or encoded PowerShell block needs its own acknowledgement.
                // A prompt for an earlier submission must not release a later command.
                _unconfirmedLines += payload.AsSpan().Count('\n');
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

    private bool IsHistoryPreview => _historyIndex >= 0 && _input.Text == _recalledText;

    internal void SetInitialHistory(List<string> history)
    {
        // A save in another tab may have delivered a newer, always nonempty list while the file was read.
        if (_history.Count != 0) return;
        _history = history;
        UpdateInputButtons();
    }

    private void OnShellHistorySaved(ShellKind shell, List<string> updated, object? source)
    {
        if (shell != _shell) return;
        // Storage publishes in write order, potentially from a background thread.
        Dispatcher.Post(() =>
        {
            if (_disposed) return;
            var shift = IsHistoryPreview || _historyPanel is not null ? HistoryShift(updated) : 0;
            if (IsHistoryPreview)
            {
                if (shift >= 0 && _historyIndex + shift < updated.Count) _historyIndex += shift;
                else if (ReferenceEquals(source, this)) RecallCommand(-1);
                // A different tab must never replace text the user could be about to submit.
                else _historyIndex = updated.Count;
            }
            else _historyIndex = -1;
            _history = updated;
            _historyPanel?.Refresh(shift);
            UpdateInputButtons();
        });
    }

    private int HistoryShift(List<string> updated)
    {
        // Match the retained suffix so duplicate commands keep their original positions.
        for (var shift = Math.Max(0, updated.Count - _history.Count); shift < updated.Count; shift++)
        {
            if (updated[shift] == _history[0] && updated.Skip(shift).SequenceEqual(_history.Take(updated.Count - shift)))
                return shift;
        }
        return -1;
    }

    private void RecallCommand(int index)
    {
        if (!IsHistoryPreview) _historyDraft = _input.Text;
        _historyIndex = index;
        _recalledText = index == -1 ? null : _history[index];
        _input.Text = _recalledText ?? _historyDraft;
        _input.CaretIndex = _input.Text?.Length ?? 0;
    }

    private static bool IsSingleLine(string? text) => text.AsSpan().IndexOfAny('\r', '\n') < 0;

    private async void RunElevated(object? sender, RoutedEventArgs e) =>
        await RunElevatedAsync(ElevatedShellCommand.RunAsync);

    internal async Task RunElevatedAsync(Func<ShellKind, string, Func<string, Task>, CancellationToken, Task<int?>> run)
    {
        if (_historyPanel is not null || _disposed || _sending || _elevating || _sessionEnded
            || _input.Text is not { } command || string.IsNullOrWhiteSpace(command)) return;

        _elevating = true;
        UpdateActivity();
        _input.IsEnabled = false;
        UpdateInputButtons();
        var token = _lifetime.Token;
        try
        {
            var display = Ui.Format($"{Environment.NewLine}[Администратор] {command}{Environment.NewLine}").Trim('\r', '\n');
            ShowLastCommand(command, display);
            AppendCommand(display + Environment.NewLine);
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
        _historyButton.IsEnabled = !_elevating && !_sending && _history.Count > 0;
        _historyPanel?.UpdateActions();
        _runElevated.IsEnabled = _sendWithoutHistory.IsEnabled && !_sending
            && !string.IsNullOrWhiteSpace(_input.Text);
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
            if (activity != null)
            {
                if (_shell == ShellKind.Cmd) CheckCmdBanner(text);
                text = activity.Read(text, SetRunning, OnInputProcessed);
            }
            if (text.Length != 0) Append(text);
        }, DispatcherPriority.Background, token);
    }

    private void AppendCommand(string text)
    {
        // Start at the left edge even when a long prompt fills the entire viewport.
        var document = _output.Document;
        var needsLineBreak = document.GetLineByNumber(document.LineCount).Length > 0;
        // Trim once for the whole echo while the wrapped rows still describe the document.
        Append(needsLineBreak ? Environment.NewLine + text : text);
        _commands.Mark(document.TextLength, text);
    }

    private sealed class CommandColorizer(TextDocument document) : DocumentColorizingTransformer
    {
        // Track the actual echo, never infer a command from a prompt in arbitrary program output.
        private readonly TextSegmentCollection<TextSegment> _ranges = new(document);

        public void Mark(int end, string text)
        {
            while (_ranges.FirstSegment is { Length: 0 } removed) _ranges.Remove(removed);
            var visible = text.AsSpan(Math.Max(0, text.Length - end));
            var length = visible.TrimEnd("\r\n").Length;
            if (length > 0) _ranges.Add(new TextSegment { StartOffset = end - visible.Length, Length = length });
        }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0) return;
            foreach (var range in _ranges.FindOverlappingSegments(line.Offset, line.Length))
            {
                var start = Math.Max(line.Offset, range.StartOffset);
                var end = Math.Min(line.EndOffset, range.EndOffset);
                if (start < end)
                    ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(FocusTheme.Link));
            }
        }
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
        _storage.ShellHistorySaved -= OnShellHistorySaved;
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

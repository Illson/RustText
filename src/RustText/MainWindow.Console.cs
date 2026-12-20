using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AvaloniaEdit;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private async Task OpenShellAsync(ShellKind shell)
    {
        if (_closing || _closed || _workspaceSwitchPending) return;
        if (!_restoreFinished)
        {
            SetStatus(Ui.Text("Дождитесь открытия рабочего пространства."));
            return;
        }
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException(Ui.Text("Терминал доступен в Windows."));

        var session = SessionStorage;
        var folder = ActiveTab?.Path is { } path ? Path.GetDirectoryName(path) : null;
        if (!Directory.Exists(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var terminal = new ShellTab(shell, folder!, _fontSize, _storage, [], _wordWrap, SelectedFont);
        string? historyError = null;
        try { terminal.SetInitialHistory(await _storage.LoadShellHistoryAsync(shell, _lifetime.Token)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            historyError = Ui.Format($"Не удалось прочитать историю терминала. {error.Message}");
        }
        catch
        {
            terminal.Dispose();
            throw;
        }
        if (_closing || _closed || _workspaceSwitchPending || !ReferenceEquals(session, SessionStorage))
        {
            terminal.Dispose();
            return;
        }

        var tab = AddTab(select: false);
        tab.Shell = terminal;
        TrackOutputChanges(tab, terminal.Output, terminal.Highlights);
        tab.IsTransient = true;
        tab.CustomTitle = shell == ShellKind.Cmd ? "CMD" : "PowerShell";
        tab.Item.Content = terminal;
        UpdateTab(tab);
        Select(tab);
        if (historyError is not null) SetStatus(historyError);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ActiveTab, tab) && !PanelHost.IsKeyboardFocusWithin) terminal.FocusInput();
        });
    }

    private async Task OpenConsoleAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            SetStatus(Ui.Text("Подключение к консоли доступно в Windows."));
            return;
        }
        var input = await PromptAsync(Ui.Text("Подключиться к консоли"), Ui.Text("Имя процесса или PID в классической консоли Windows"));
        if (string.IsNullOrWhiteSpace(input)) return;
        var query = input.Trim();
        int processId;
        if (!int.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out processId))
        {
            var name = query.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? query[..^4] : query;
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length == 0) throw new InvalidOperationException(Ui.Text("Процесс с этим именем не найден."));
                if (processes.Length == 1) processId = processes[0].Id;
                else
                {
                    var ids = processes.Select(process => process.Id).Order().ToArray();
                    var shown = string.Join(", ", ids.Take(12)) + (ids.Length > 12 ? "…" : "");
                    var pid = await PromptAsync(Ui.Text("Выбрать процесс"), Ui.Format($"Укажите PID процесса {name}. Найдены {shown}."));
                    if (pid is null) return;
                    if (!int.TryParse(pid.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out processId)
                        || !ids.Contains(processId))
                        throw new InvalidOperationException(Ui.Text("Введите PID одного из найденных процессов."));
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        if (processId <= 0 || processId == Environment.ProcessId)
            throw new InvalidOperationException(Ui.Text("Укажите PID консольной программы."));
        using var target = Process.GetProcessById(processId);
        var title = $"{target.ProcessName} ({processId})";
        var storage = SessionStorage;
        SetStatus(Ui.Format($"Подключение к консоли {title}…"));
        var capture = await ConsoleCapture.ConnectAsync(processId, title, _lifetime.Token);
        if (_closing || _closed || _workspaceSwitchPending || !ReferenceEquals(storage, SessionStorage))
        {
            capture.Dispose();
            return;
        }

        var tab = AddConsoleTab(capture);
        var error = await capture.Completion;
        if (!ReferenceEquals(tab.Console, capture) || capture.IsDisposed) return;
        ReportConsoleDisconnected(tab, error);
    }

    private static void ReportConsoleDisconnected(WorkTab tab, Exception? error)
    {
        tab.ConsoleDisconnectStatus = error is null
            ? Ui.Text("Подключённый процесс завершил работу.")
            : Ui.Format($"Подключение к консоли завершено с ошибкой. {error.Message}");
        tab.Log?.ReportConsoleDisconnected(tab.ConsoleDisconnectStatus);
        tab.ConsoleText?.ReportDisconnected(tab.ConsoleDisconnectStatus);
    }

    private WorkTab AddConsoleTab(ConsoleCapture capture)
    {
        var tab = AddTab(select: false);
        tab.CustomTitle = capture.Title;
        tab.Console = capture;
        try
        {
            AttachLog(tab, capture.Path, TextEncodingKind.Utf8, new LogTabState(FollowEnd: true, WordWrap: true), console: capture);
            Select(tab);
            return tab;
        }
        catch
        {
            RemoveTab(tab);
            throw;
        }
    }

    private void TrackOutputChanges(WorkTab tab, TextEditor editor, SearchHighlights highlights)
    {
        editor.Document.Changed += (_, change) =>
        {
            tab.Revision++;
            // An old version keeps the changes, including output trimmed from the console.
            if (_searchSnapshot?.Version.BelongsToSameDocumentAs(editor.Document.Version) == true)
                _searchSnapshot = null;
            // Appending can change a lookahead or the word boundary at the old end.
            if (_searchFocus is { } focus && ReferenceEquals(focus.Tab, tab)
                && (change.RemovalLength > 0 || _regexOption.IsChecked == true
                    || (_wordOption.IsChecked == true && focus.Hit.Offset + focus.Hit.Length == change.Offset)))
            {
                _searchFocus = null;
                highlights.Current = null;
            }
        };
    }

    private void ToggleConsoleLogMode(WorkTab tab, ConsoleCapture capture)
    {
        if (tab.Log is { } log)
        {
            var view = new ConsoleTextView(capture.Path, _fontSize, log.WordWrap, SelectedFont);
            TrackOutputChanges(tab, view.Editor, view.Highlights);
            if (tab.ConsoleDisconnectStatus is { } status) view.ReportDisconnected(status);
            log.Close();
            tab.Log = null;
            tab.OpeningPage = false;
            tab.Item.Content = view;
            UpdateTab(tab);
            if (ReferenceEquals(tab, ActiveTab)) view.Editor.Focus();
        }
        else if (tab.ConsoleText is { } view)
        {
            AttachLog(tab, capture.Path, TextEncodingKind.Utf8, new LogTabState(FollowEnd: true, WordWrap: view.Editor.WordWrap),
                console: capture);
            view.Dispose();
            if (tab.ConsoleDisconnectStatus is { } status) tab.Log!.ReportConsoleDisconnected(status);
        }
        tab.Revision++;
        ForgetSearchTab(tab);
        if (PanelHost.IsVisible) ScheduleSearch();
    }
}

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit.Editing;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private async Task ShowStatisticsAsync()
    {
        var statistics = _storage.Statistics;
        await ReadCommittedSettingsAsync(_lifetime.Token);
        var available = await statistics.FlushAsync(loadForDisplay: true);
        if (_closed || _closing) return;
        var existing = _workspace.Windows.SelectMany(window => window.OwnedWindows)
            .FirstOrDefault(window => window.Name == "UsageStatistics");
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        var collect = new CheckBox
        {
            Content = Ui.Text("Собирать статистику на этом устройстве"),
            IsChecked = Settings.CollectStatistics
        };
        var rows = new StackPanel { Spacing = 5 };
        var warning = MutedText(Ui.Text("Не удалось прочитать или сохранить статистику."));
        warning.IsVisible = !available;
        var body = DialogPanel(collect,
            MutedText(Ui.Text("Только счётчики в профиле RustText. Текст, имена и пути не записываются. Данные никуда не отправляются.")),
            rows, warning);
        var dialog = Dialog(Ui.Text("Статистика"), body, 480);
        dialog.Name = "UsageStatistics";
        var close = FocusButton(Button(Ui.Text("Закрыть"), () => dialog.Close()), primary: true);
        close.IsCancel = true;
        var reset = FocusButton(new Button { Content = Ui.Text("Сбросить") });
        reset.Click += (_, _) => Run(ResetAsync);
        body.Children.Add(Row(close, reset));
        dialog.Closing += (_, e) =>
        {
            if (!collect.IsEnabled || !reset.IsEnabled) e.Cancel = true;
        };
        collect.IsCheckedChanged += (_, _) =>
        {
            if (collect.IsEnabled) Run(ToggleAsync);
        };
        Refresh();
        await dialog.ShowDialog(this);

        async Task ToggleAsync()
        {
            collect.IsEnabled = false;
            try
            {
                var enabled = collect.IsChecked == true;
                await SaveWorkspaceSettingsAsync(settings => settings with { CollectStatistics = enabled });
                if (available) warning.IsVisible = false;
            }
            catch (Exception error) when (IsUserError(error))
            {
                warning.Text = Ui.Text("Не удалось изменить настройку статистики.");
                warning.IsVisible = true;
            }
            finally
            {
                collect.IsChecked = Settings.CollectStatistics;
                collect.IsEnabled = true;
            }
        }

        async Task ResetAsync()
        {
            var panel = DialogPanel(MutedText(Ui.Text("Счётчики во всех окнах будут обнулены. Отменить это действие нельзя.")));
            var confirm = Dialog(Ui.Text("Сбросить статистику?"), panel);
            var cancel = FocusButton(Button(Ui.Text("Отмена"), () => confirm.Close()));
            cancel.IsCancel = true;
            panel.Children.Add(Row(cancel, FocusButton(Button(Ui.Text("Сбросить"), () => confirm.Close(true)))));
            if (!await confirm.ShowDialog<bool>(dialog)) return;
            reset.IsEnabled = false;
            try
            {
                await statistics.ClearAsync();
                available = true;
                warning.IsVisible = false;
                Refresh();
            }
            catch (Exception error) when (IsUserError(error))
            {
                warning.Text = Ui.Text("Не удалось сбросить статистику.");
                warning.IsVisible = true;
            }
            finally { reset.IsEnabled = true; }
        }

        void Refresh()
        {
            var t = statistics.Totals;
            rows.Children.Clear();
            Add(Ui.Text("Набрано символов"), t.TypedCharacters, nameof(t.TypedCharacters));
            Add(Ui.Text("Скопировано символов"), t.CopiedCharacters, nameof(t.CopiedCharacters));
            Add(Ui.Text("Вставлено символов"), t.PastedCharacters, nameof(t.PastedCharacters));
            Add(Ui.Text("Копирований и вырезаний"), t.Copies, nameof(t.Copies));
            rows.Children.Add(new Separator());
            Add(Ui.Text("Открыто файлов"), (decimal)t.TextFiles + t.LogFiles + t.JsonFiles + t.MarkdownFiles + t.XmlFiles + t.OtherFiles, "OpenedFiles");
            Add("TXT", t.TextFiles);
            Add("LOG", t.LogFiles);
            Add("JSON / JSONC / JSONL / NDJSON", t.JsonFiles);
            Add("Markdown", t.MarkdownFiles);
            Add("XML", t.XmlFiles);
            Add(Ui.Text("Другие типы"), t.OtherFiles);
        }

        void Add(string label, decimal count, string? name = null)
        {
            if (name is null && count == 0) return;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            var value = new TextBlock { Name = name, Text = count.ToString("N0"), FontWeight = FontWeight.SemiBold };
            Grid.SetColumn(value, 1);
            row.Children.Add(name is null ? MutedText(label) : new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(value);
            rows.Children.Add(row);
        }
    }

    private async Task CountOpenedFileAsync(WorkTab tab)
    {
        if (tab.Path is not { } path || tab.IsTransient || EncryptedTabFile.HasExtension(path)) return;
        if (tab.Log is { } log)
        {
            // A second Recent command or a window transfer can replace the reader before its first page.
            tab.PendingLogOpenCount = true;
            try { await log.InitialPageLoad; }
            finally
            {
                if (ReferenceEquals(tab.Log, log)) tab.PendingLogOpenCount = false;
            }
            if (!ReferenceEquals(tab.Log, log) || log.CurrentOffset is null) return;
        }
        else if (tab.Editor is null) return;
        // The first page may finish while its workspace is hidden in this window.
        if (!_closed && Settings.CollectStatistics && FindTabWorkspace(tab) is not null)
            _storage.Statistics.Opened(Path.GetExtension(path));
    }

    private static void CountLogCopy(object? sender, RoutedEventArgs e)
    {
        if (sender is LogView log && e.Source is TextBox text && ReferenceEquals(text, log.VisibleLogText)
            && TopLevel.GetTopLevel(log) is MainWindow window && window.Settings.CollectStatistics
            && ReferenceEquals(window.ActiveTab?.Log, log))
            window._storage.Statistics.Copied(Math.Abs(text.SelectionEnd - text.SelectionStart));
    }

    internal static Func<Action<int>?> TrackEditorStatistics(TextArea area)
    {
        area.TextEntering += (_, e) =>
        {
            // Paste uses PerformTextInput without a routed source. Count input once, not document changes.
            if (e.Source is not null && e.Text is { Length: > 0 } text && !area.IsReadOnly)
                Collector()?.Typed(text.Length);
        };
        area.TextCopied += (_, e) => Collector()?.Copied(e.Text.Length);
        return CapturePasteCounter;

        UsageStatistics? Collector() => TopLevel.GetTopLevel(area) is MainWindow window
            && window.Settings.CollectStatistics && window.ActiveTab is { IsTransient: false } tab
            && ReferenceEquals(ToolbarEditor(tab)?.TextArea, area)
                ? window._storage.Statistics : null;

        Action<int>? CapturePasteCounter()
        {
            if (TopLevel.GetTopLevel(area) is not MainWindow window || window._closed || !window.Settings.CollectStatistics) return null;

            // A queued paste can finish with the original page detached from the visual tree.
            var log = area.FindAncestorOfType<LogView>();
            bool OwnsEditor(WorkTab tab) => log is null
                ? ReferenceEquals(tab.Editor?.TextArea, area) : ReferenceEquals(tab.Log, log);
            var owner = window._tabs.Values.FirstOrDefault(OwnsEditor);
            if (owner is null || owner.IsTransient) return null;
            return length =>
            {
                if (!window._closed && window.Settings.CollectStatistics && !owner.IsTransient
                    && window.FindTabWorkspace(owner) is not null && OwnsEditor(owner))
                    window._storage.Statistics.Pasted(length);
            };
        }
    }
}
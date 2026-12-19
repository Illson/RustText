using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using RustText.Demo.Editor;

namespace RustText.Demo;

public partial class MainWindow
{
    private void RecordSearch(WorkTab tab, SearchOptions options, Guid series, bool allTabs = false)
    {
        if (tab.Closing) return;
        var path = allTabs ? null : tab.Path;
        Guid? draftId = !allTabs && path is null ? tab.SearchDraftId : null;
        Run(async () =>
        {
            try
            {
                await _storage.RecordSearchAsync(new(path, options.Pattern, options.IsRegex, options.MatchCase, options.WholeWord,
                    draftId, series) { OriginTabId = tab.SearchDraftId }, CancellationToken.None);
            }
            catch (Exception error) when (IsUserError(error))
            {
                SetStatus(Ui.Format($"Не удалось записать историю поиска. {error.Message}"));
            }
        });
    }

    private async Task ShowSearchHistoryAsync(WorkTab? tab, TextBox input, ToggleButton regex, ToggleButton matchCase,
        ToggleButton word, Action startNewSeries)
    {
        var path = tab?.Path is { } file ? Path.GetFullPath(file) : null;
        Guid? draftId = tab is { Path: null } ? tab.SearchDraftId : null;
        var history = await _storage.LoadSearchHistoryAsync(_lifetime.Token);
        var currentFile = new CheckBox
        {
            Content = Ui.Text(tab is { Path: null } ? "Только текущая вкладка" : "Только текущий файл"),
            IsEnabled = tab is not null
        };
        var list = new ListBox { MinHeight = 120, MaxHeight = 340 };
        var empty = new TextBlock { Text = Ui.Text("История пуста"), Foreground = FocusTheme.Muted };
        var body = DialogPanel(currentFile, list, empty);
        var dialog = Dialog(Ui.Text("История поиска"), body, 570);
        var use = FocusButton(Button(Ui.Text("Подставить запрос"), UseSelection), primary: true);
        use.IsDefault = true;
        use.IsEnabled = false;
        list.SelectionChanged += (_, _) => use.IsEnabled = list.SelectedItem is ListBoxItem;
        list.DoubleTapped += (_, _) => UseSelection();
        currentFile.IsCheckedChanged += (_, _) => Refresh();
        var close = FocusButton(Button(Ui.Text("Закрыть"), () => dialog.Close()));
        close.IsCancel = true;
        body.Children.Add(Row(use, close));
        Refresh();
        await dialog.ShowDialog(this);

        void Refresh()
        {
            list.SelectedItem = null;
            use.IsEnabled = false;
            list.Items.Clear();
            foreach (var entry in history)
            {
                if (currentFile.IsChecked == true && !entry.IsFor(path, draftId))
                    continue;
                var text = new TextBlock { Text = entry.Pattern, TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
                var source = new TextBlock
                {
                    Text = entry.Path ?? Ui.Text(entry.DraftId.HasValue ? "Безымянная вкладка" : "Общий поиск"), Foreground = FocusTheme.Muted,
                    TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12
                };
                var item = new ListBoxItem { Tag = entry, Content = new StackPanel { Children = { text, source } } };
                ToolTip.SetTip(item, entry.Path ?? entry.Pattern);
                list.Items.Add(item);
            }
            empty.IsVisible = list.Items.Count == 0;
            list.IsVisible = !empty.IsVisible;
        }

        void UseSelection()
        {
            if (list.SelectedItem is not ListBoxItem { Tag: SearchHistoryEntry entry }) return;
            startNewSeries();
            regex.IsChecked = entry.IsRegex;
            matchCase.IsChecked = entry.MatchCase;
            word.IsChecked = entry.WholeWord;
            input.Text = entry.Pattern;
            dialog.Close();
            input.Focus();
        }
    }
}

using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private Task ShowSettingsAsync() => ShowSettingsPageAsync(openUpdates: false);

    private async Task ShowSettingsPageAsync(bool openUpdates)
    {
        if (!_workspace.SettingsReady) await ReadCommittedSettingsAsync(_lifetime.Token);
        _workspace.Catalog ??= await _workspace.CatalogStore.LoadAsync(_lifetime.Token);
        if (_workspace.SettingsDialog is { } existing)
        {
            if (openUpdates) existing.SelectUpdates();
            existing.Dialog.Activate();
            return;
        }
        var initial = Settings with { WordWrap = _wordWrap, FontSize = _fontSize };
        var language = SettingsControl(new ComboBox
        {
            ItemsSource = Ui.Languages.Select(item => item.Name).Prepend(Ui.Text("Как в Windows")).ToArray(),
            SelectedIndex = 1 + Array.FindIndex(Ui.Languages, item => item.Code == initial.Language)
        }, "SettingsLanguage");
        var limit = SettingsInput(initial.UntitledTabLimit, "SettingsDraftTitleLimit");
        var fileVersions = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Сохранять версии файлов"),
            IsChecked = initial.FileVersionsEnabled
        }, "SettingsFileVersions");
        var perFile = SettingsInput(initial.VersionFileLimitBytes / (1024 * 1024), "SettingsVersionFileLimit");
        var total = SettingsInput(initial.VersionTotalLimitBytes / (1024 * 1024), "SettingsVersionTotalLimit");
        var draftOnRefreshLabel = Ui.Text("Создавать вкладку черновика при обновлении файла с диска");
        var draftOnRefresh = SettingsControl(new CheckBox
        {
            Content = new TextBlock { Text = draftOnRefreshLabel, TextWrapping = TextWrapping.Wrap },
            IsChecked = initial.CreateDraftOnExternalRefresh
        }, "SettingsDraftOnExternalRefresh");
        AutomationProperties.SetName(draftOnRefresh, draftOnRefreshLabel);
        ToolTip.SetTip(draftOnRefresh, Ui.Text("Включено: несохранённые правки переносятся в соседнюю вкладку-черновик,\nа вкладка файла показывает актуальный текст с диска.\nВыключено: вкладка не разделяется. В редакторе обновление применяется\nв этой же вкладке как отменяемое действие: Ctrl+Z возвращает\nнесохранённые правки, Ctrl+Y повторяет обновление.\nНезавершённая правка страницы лога остаётся до сохранения или отмены.\nЕсли обновлённый файл перестаёт помещаться в редактор, правки сохраняются в черновике."));
        var draftLines = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Показывать число строк у вкладок без имени"),
            IsChecked = initial.ShowDraftLineCount
        }, "SettingsShowDraftLines");
        var updateLabel = UpdateService.IsWindowsServer
            ? Ui.Text("Устанавливать обновления автоматически")
            : Ui.Text("Проверять обновления при запуске и каждый час");
        var autoUpdate = SettingsControl(new CheckBox
        {
            Content = new TextBlock { Text = updateLabel, TextWrapping = TextWrapping.Wrap },
            IsChecked = initial.AutoCheckUpdates
        }, "SettingsAutoUpdates");
        AutomationProperties.SetName(autoUpdate, updateLabel);
        var useMirror = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Использовать зеркало обновлений Keep2Space"),
            IsChecked = initial.UseUpdateMirror
        }, "SettingsUseUpdateMirror");
        var wordWrap = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Переносить длинные строки"),
            IsChecked = _wordWrap
        }, "SettingsWordWrap");
        var showToolbar = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Показывать панель инструментов"),
            IsChecked = initial.ShowToolbar
        }, "SettingsShowToolbar");
        var showWhitespace = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Показывать пробелы и табуляцию"),
            IsChecked = initial.ShowWhitespace
        }, "SettingsShowWhitespace");
        var selectionOnly = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Только в выделенном тексте"),
            Margin = new Thickness(24, 0, 0, 0),
            IsChecked = initial.WhitespaceOnlyInSelection,
            IsEnabled = initial.ShowWhitespace
        }, "SettingsWhitespaceOnlyInSelection");
        showWhitespace.IsCheckedChanged += (_, _) => selectionOnly.IsEnabled = showWhitespace.IsChecked == true;
        var fontSize = SettingsInput(_fontSize, "SettingsFontSize");
        var maxTabRows = SettingsInput(Math.Max(UserSettings.MinimumTabRows, initial.MaxTabRows), "SettingsMaxTabRows");
        var unlimitedTabRows = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Безлимит"),
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = initial.MaxTabRows == 0
        }, "SettingsUnlimitedTabRows");
        AutomationProperties.SetName(unlimitedTabRows, Ui.Text("Без ограничения числа рядов вкладок"));
        maxTabRows.IsEnabled = unlimitedTabRows.IsChecked != true;
        unlimitedTabRows.IsCheckedChanged += (_, _) => maxTabRows.IsEnabled = unlimitedTabRows.IsChecked != true;
        var closeTabOnDoubleClick = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Закрывать вкладку двойным щелчком"),
            IsChecked = initial.CloseTabOnDoubleClick
        }, "SettingsCloseTabOnDoubleClick");
        var showTabSplitButtons = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Показывать кнопки разделения рядом с вкладками"),
            IsChecked = initial.ShowTabSplitButtons
        }, "SettingsShowTabSplitButtons");
        var startupMode = SettingsControl(new ComboBox
        {
            ItemsSource = new[] { Ui.Text("Последнее пространство"), Ui.Text("Выбранное пространство"), Ui.Text("Пустое окно") },
            SelectedIndex = initial.WorkspaceStartupMode switch
            {
                WorkspaceStartupMode.Specific => 1,
                WorkspaceStartupMode.Empty => 2,
                _ => 0
            }
        }, "SettingsWorkspaceStartupMode");
        var workspaces = _workspace.Catalog.Workspaces;
        var startupWorkspace = SettingsControl(new ComboBox
        {
            ItemsSource = workspaces,
            ItemTemplate = new FuncDataTemplate<WorkspaceEntry>((entry, _) => new TextBlock
            {
                Text = entry is null ? null : WorkspaceChoiceLabel(entry),
                FontWeight = entry?.Id == WorkspaceCatalogStore.DefaultWorkspaceId ? FontWeight.SemiBold : FontWeight.Normal
            }),
            SelectedItem = workspaces.FirstOrDefault(item => item.Id == initial.StartupWorkspaceId)
                ?? workspaces.FirstOrDefault(item => item.Id == _workspaceId)
                ?? workspaces.FirstOrDefault(),
            IsEnabled = startupMode.SelectedIndex == 1
        }, "SettingsStartupWorkspace");
        var initialStartupWorkspace = startupWorkspace.SelectedItem as WorkspaceEntry;
        startupMode.SelectionChanged += (_, _) => startupWorkspace.IsEnabled = startupMode.SelectedIndex == 1;
        var workspaceHistory = SettingsInput(initial.WorkspaceHistoryLimit < 0
            ? UserSettings.DefaultWorkspaceHistoryLimit : initial.WorkspaceHistoryLimit, "SettingsWorkspaceHistoryLimit");
        var unlimitedWorkspaceHistory = SettingsControl(new CheckBox
        {
            Content = Ui.Text("Безлимит"),
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = initial.WorkspaceHistoryLimit < 0
        }, "SettingsUnlimitedWorkspaceHistory");
        AutomationProperties.SetName(unlimitedWorkspaceHistory, Ui.Text("Хранить удалённые пространства без ограничения"));
        workspaceHistory.IsEnabled = unlimitedWorkspaceHistory.IsChecked != true;
        unlimitedWorkspaceHistory.IsCheckedChanged += (_, _) => workspaceHistory.IsEnabled = unlimitedWorkspaceHistory.IsChecked != true;
        var largeFiles = SettingsControl(new ComboBox
        {
            ItemsSource = new[] { Ui.Text("Спрашивать"), Ui.Text("Открывать как лог"), Ui.Text("Открывать в редакторе") },
            SelectedIndex = initial.OpenLargeFilesAsLog switch { true => 1, false => 2, null => 0 }
        }, "SettingsLargeFiles");

        var archiveAfter = new DurationSetting(Ui.Text("Архивировать закрытые черновики через"), "DraftArchiveAfter",
            initial.ArchiveClosedDraftAfterMinutes,
            [(Ui.Text("1 час"), 60, 1, 1), (Ui.Text("5 часов"), 300, 5, 1), (Ui.Text("1 день"), 1440, 1, 2),
                (Ui.Text("7 дней"), 10_080, 7, 2), (Ui.Text("Никогда"), 0, 0, 0)],
            [Ui.Text("минут"), Ui.Text("часов"), Ui.Text("дней")], [1, 60, 1440], 525_600);
        var archiveRetention = new DurationSetting(Ui.Text("Хранить архивные черновики"), "DraftArchiveRetention",
            initial.ArchivedDraftRetentionDays,
            [(Ui.Text("1 день"), 1, 1, 0), (Ui.Text("7 дней"), 7, 7, 0), (Ui.Text("30 дней"), 30, 30, 0),
                (Ui.Text("1 год"), 365, 1, 3), (Ui.Text("Безлимит"), 0, 0, 0)],
            [Ui.Text("дней"), Ui.Text("недель"), Ui.Text("месяцев"), Ui.Text("лет")], [1, 7, 30, 365], 3650);

        var editor = SettingsPage(Ui.Text("Редактор"), SettingsRow(Ui.Text("Язык интерфейса"), language),
            showToolbar, wordWrap, showWhitespace, selectionOnly, SettingsRow(Ui.Text("Размер текста (8–48 px)"), fontSize));
        var rowLimitFields = SettingsRow(Ui.Text("Максимум рядов вкладок"), maxTabRows);
        rowLimitFields.ColumnDefinitions = new ColumnDefinitions("*,78,Auto");
        Grid.SetColumn(unlimitedTabRows, 2);
        rowLimitFields.Children.Add(unlimitedTabRows);
        var tabs = SettingsPage(Ui.Text("Вкладки"), rowLimitFields, closeTabOnDoubleClick, showTabSplitButtons);
        var files = SettingsPage(Ui.Text("Файлы и версии"), SettingsRow(Ui.Text("Файлы больше 100 МиБ"), largeFiles),
            fileVersions,
            SettingsRow(Ui.Text("Лимит снимка файла, МиБ"), perFile), SettingsRow(Ui.Text("Общий лимит снимков, МиБ"), total));
        var removedExclusions = new HashSet<string>(FilePathIdentity.Comparer);
        if (initial.VersionExcludedPaths is { Length: > 0 } excluded)
        {
            var title = Ui.Text("Файлы без версий");
            var paths = SettingsControl(new ListBox { MaxHeight = 120 }, "SettingsVersionExclusions");
            AutomationProperties.SetName(paths, title);
            ScrollViewer.SetHorizontalScrollBarVisibility(paths, ScrollBarVisibility.Auto);
            foreach (var path in excluded) paths.Items.Add(path);
            var remove = FocusButton(Button(Ui.Text("Убрать из исключений"), () =>
            {
                if (paths.SelectedItem is not string path) return;
                removedExclusions.Add(path);
                paths.Items.Remove(path);
            }));
            remove.IsEnabled = false;
            paths.SelectionChanged += (_, _) => remove.IsEnabled = paths.SelectedItem is string;
            files.Children.Add(new TextBlock { Text = title });
            files.Children.Add(paths);
            files.Children.Add(remove);
        }
        var workspaceHistoryFields = SettingsRow(Ui.Text("Сколько удалённых пространств хранить"), workspaceHistory);
        workspaceHistoryFields.ColumnDefinitions = new ColumnDefinitions("*,78,Auto");
        Grid.SetColumn(unlimitedWorkspaceHistory, 2);
        workspaceHistoryFields.Children.Add(unlimitedWorkspaceHistory);
        var workspace = SettingsPage(Ui.Text("Рабочие пространства"), SettingsRow(Ui.Text("Открывать при запуске"), startupMode),
            SettingsRow(Ui.Text("Стартовое пространство"), startupWorkspace),
            workspaceHistoryFields, new TextBlock
            {
                Text = Ui.Combine(Ui.Text("Удалённые пространства можно восстановить через «Управление…». Лимит применяется при удалении. "),
                    Ui.Format($"0 — при следующем удалении очистится вся история. Максимальный лимит — {UserSettings.MaximumWorkspaceHistoryLimit}.")),
                TextWrapping = TextWrapping.Wrap,
                Foreground = FocusTheme.Muted
            });
        var drafts = SettingsPage(Ui.Text("Черновики и архив"), draftOnRefresh, draftLines,
            SettingsRow(Ui.Text("Символов в заголовке пустой вкладки (1–200)"), limit),
            archiveAfter.Fields, archiveRetention.Fields,
            new TextBlock
            {
                Text = Ui.Text("Открытые вкладки не архивируются. Для старых записей срок начинается после первого сохранения новой версии."),
                TextWrapping = TextWrapping.Wrap,
                Foreground = FocusTheme.Muted
            });
        var updates = BuildUpdateSettings(autoUpdate, useMirror);

        var sections = new ListBox { SelectionMode = SelectionMode.AlwaysSelected, Background = Brushes.Transparent };
        AutomationProperties.SetName(sections, Ui.Text("Разделы настроек"));
        var sectionPages = new (string Title, string Id, Control Page)[]
        {
            (Ui.Text("Редактор"), "SettingsSectionEditor", editor),
            (Ui.Text("Вкладки"), "SettingsSectionTabs", tabs),
            (Ui.Text("Файлы и версии"), "SettingsSectionFilesVersions", files),
            (Ui.Text("Рабочие пространства"), "SettingsSectionWorkspaces", workspace),
            (Ui.Text("Черновики и архив"), "SettingsSectionDraftArchive", drafts),
            (Ui.Text("Обновления"), "SettingsSectionUpdates", updates)
        };
        foreach (var (title, id, _) in sectionPages)
        {
            var item = SettingsControl(new ListBoxItem { Content = title }, id);
            item.Classes.Add("settings-section");
            sections.Items.Add(item);
        }

        var pageScroller = new ScrollViewer
        {
            Content = editor,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        sections.SelectionChanged += (_, _) =>
        {
            if (sections.SelectedIndex < 0) return;
            pageScroller.Content = sectionPages[sections.SelectedIndex].Page;
            pageScroller.Offset = default;
        };
        var updatesIndex = Array.FindIndex(sectionPages, section => section.Page == updates);
        sections.SelectedIndex = openUpdates ? updatesIndex : 0;

        var sidebar = new Border
        {
            Background = FocusTheme.Chrome,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(8, 12),
            Child = sections
        };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("192,*") };
        body.Children.Add(sidebar);
        Grid.SetColumn(pageScroller, 1);
        body.Children.Add(pageScroller);

        var warning = new TextBlock
        {
            Foreground = FocusTheme.Danger,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        footer.Children.Add(warning);
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        layout.Children.Add(body);
        var footerBar = new Border
        {
            Background = FocusTheme.Chrome,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10),
            Child = footer
        };
        Grid.SetRow(footerBar, 1);
        layout.Children.Add(footerBar);

        var dialog = SettingsControl(Dialog(Ui.Text("Настройки"), layout, 690, scrollContent: false), "SettingsDialog");
        if (OperatingSystem.IsWindows())
        {
            var associations = SettingsControl(FocusButton(Button(Ui.Text("Настроить открытие файлов в Windows…"),
                () => Run(() => RegisterAssociationsAsync(dialog)))), "SettingsFileAssociations");
            files.Children.Add(associations);
        }
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.MinWidth = 570;
        dialog.MinHeight = 340;
        dialog.Height = 454;
        var save = SettingsControl(FocusButton(Button(Ui.Text("Сохранить"), Save), primary: true), "SettingsSave");
        save.IsDefault = true;
        var cancel = SettingsControl(Button(Ui.Text("Отмена"), () => dialog.Close()), "SettingsCancel");
        cancel.Classes.Add("focus-outline");
        cancel.IsCancel = true;
        var actions = Row(cancel, save);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);
        dialog.Opened += (_, _) => sections.Focus();

        string? SelectedLanguage() => language.SelectedIndex > 0 ? Ui.Languages[language.SelectedIndex - 1].Code : null;

        void PreviewLanguage(object? sender, SelectionChangedEventArgs args)
        {
            if (language.SelectedIndex < 0 || !ApplyLanguage(SelectedLanguage())) return;
            language.SelectionChanged -= PreviewLanguage;
            TranslateOptions(language);
            language.SelectionChanged += PreviewLanguage;
            TranslateOptions(startupMode);
            TranslateOptions(largeFiles);
            archiveAfter.TranslateOptions();
            archiveRetention.TranslateOptions();
        }

        var originalLanguage = Ui.Language;
        var saved = false;
        var previous = Settings;
        _workspace.SettingsDialog = (dialog, updates, () => sections.SelectedIndex = updatesIndex);
        language.SelectionChanged += PreviewLanguage;
        try
        {
            if (await dialog.ShowDialog<UserSettings?>(this) is not { } edited) return;
            await SaveWorkspaceSettingsAsync(current => Merge(current, edited));
            saved = true;
        }
        finally
        {
            _workspace.SettingsDialog = null;
            if (!saved) ApplyLanguage(originalLanguage);
        }

        if (originalLanguage != Ui.Language) RefreshFileAssociationLanguage();

        UserSettings Merge(UserSettings current, UserSettings edited)
        {
            previous = current;
            var exclusions = current.VersionExcludedPaths;
            if (removedExclusions.Count > 0 && exclusions is not null)
            {
                exclusions = exclusions.Where(path => !removedExclusions.Contains(path)).ToArray();
                if (exclusions.Length == 0) exclusions = null;
            }
            return current with
            {
                Language = Changed(initial.Language, edited.Language, current.Language),
                UntitledTabLimit = Changed(initial.UntitledTabLimit, edited.UntitledTabLimit, current.UntitledTabLimit),
                VersionFileLimitBytes = Changed(initial.VersionFileLimitBytes, edited.VersionFileLimitBytes, current.VersionFileLimitBytes),
                VersionTotalLimitBytes = Changed(initial.VersionTotalLimitBytes, edited.VersionTotalLimitBytes, current.VersionTotalLimitBytes),
                FileVersionsEnabled = Changed(initial.FileVersionsEnabled, edited.FileVersionsEnabled, current.FileVersionsEnabled),
                VersionExcludedPaths = exclusions,
                ShowDraftLineCount = Changed(initial.ShowDraftLineCount, edited.ShowDraftLineCount, current.ShowDraftLineCount),
                CreateDraftOnExternalRefresh = Changed(initial.CreateDraftOnExternalRefresh, edited.CreateDraftOnExternalRefresh,
                    current.CreateDraftOnExternalRefresh),
                MaxTabRows = Changed(initial.MaxTabRows, edited.MaxTabRows, current.MaxTabRows),
                CloseTabOnDoubleClick = Changed(initial.CloseTabOnDoubleClick, edited.CloseTabOnDoubleClick, current.CloseTabOnDoubleClick),
                ShowTabSplitButtons = Changed(initial.ShowTabSplitButtons, edited.ShowTabSplitButtons, current.ShowTabSplitButtons),
                AutoCheckUpdates = Changed(initial.AutoCheckUpdates, edited.AutoCheckUpdates, current.AutoCheckUpdates),
                AutoCheckUpdatesChoiceMade = true,
                UseUpdateMirror = Changed(initial.UseUpdateMirror, edited.UseUpdateMirror, current.UseUpdateMirror),
                OpenLargeFilesAsLog = Changed(initial.OpenLargeFilesAsLog, edited.OpenLargeFilesAsLog, current.OpenLargeFilesAsLog),
                ShowToolbar = Changed(initial.ShowToolbar, edited.ShowToolbar, current.ShowToolbar),
                ShowWhitespace = Changed(initial.ShowWhitespace, edited.ShowWhitespace, current.ShowWhitespace),
                WhitespaceOnlyInSelection = Changed(initial.WhitespaceOnlyInSelection, edited.WhitespaceOnlyInSelection,
                    current.WhitespaceOnlyInSelection),
                WordWrap = Changed(initial.WordWrap, edited.WordWrap, current.WordWrap),
                FontSize = Changed(initial.FontSize, edited.FontSize, current.FontSize),
                WorkspaceStartupMode = Changed(initial.WorkspaceStartupMode, edited.WorkspaceStartupMode, current.WorkspaceStartupMode),
                StartupWorkspaceId = Changed(initial.StartupWorkspaceId, edited.StartupWorkspaceId, current.StartupWorkspaceId),
                WorkspaceHistoryLimit = Changed(initial.WorkspaceHistoryLimit, edited.WorkspaceHistoryLimit, current.WorkspaceHistoryLimit),
                ArchiveClosedDraftAfterMinutes = Changed(initial.ArchiveClosedDraftAfterMinutes, edited.ArchiveClosedDraftAfterMinutes,
                    current.ArchiveClosedDraftAfterMinutes),
                ArchivedDraftRetentionDays = Changed(initial.ArchivedDraftRetentionDays, edited.ArchivedDraftRetentionDays,
                    current.ArchivedDraftRetentionDays)
            };
        }

        if (!Settings.UseUpdateMirror && _workspace.KnownUpdate?.FromMirror == true)
        {
            _workspace.LastUpdateCheck = null;
            PresentUpdate(null);
        }
        var turnedOn = !previous.AutoCheckUpdates && Settings.AutoCheckUpdates;
        SynchronizeAutomaticUpdateTimer(runImmediately: turnedOn, forceImmediateCheck: turnedOn);
        foreach (var window in _workspace.Windows)
        {
            window._wordWrap = Settings.WordWrap ?? window._wordWrap;
            window._fontSize = Settings.FontSize ?? window._fontSize;
            window.ApplyTextAppearance();
        }
        if (Settings.ArchiveClosedDraftAfterMinutes != previous.ArchiveClosedDraftAfterMinutes
            || Settings.ArchivedDraftRetentionDays != previous.ArchivedDraftRetentionDays)
            await ArchiveClosedDraftsAsync();

        void Save()
        {
            if (!double.TryParse(fontSize.Text, CultureInfo.CurrentCulture, out var parsedFontSize) || parsedFontSize is not (>= 8 and <= 48))
            {
                ShowInvalid(editor, fontSize, Ui.Text("Введите размер текста от 8 до 48 px."));
                return;
            }
            var tabRowLimit = 0;
            if (unlimitedTabRows.IsChecked != true
                && (!int.TryParse(maxTabRows.Text, out tabRowLimit) || tabRowLimit < UserSettings.MinimumTabRows))
            {
                ShowInvalid(tabs, maxTabRows, Ui.Format($"Введите целое число рядов от {UserSettings.MinimumTabRows}."));
                return;
            }
            if (!int.TryParse(perFile.Text, out var fileLimit) || fileLimit is not (>= 0 and <= 64))
            {
                ShowInvalid(files, perFile, Ui.Text("Введите целый лимит снимка от 0 до 64 МиБ."));
                return;
            }
            if (!long.TryParse(total.Text, out var totalLimit) || totalLimit is not (>= 0 and <= 1024))
            {
                ShowInvalid(files, total, Ui.Text("Введите целый общий лимит от 0 до 1024 МиБ."));
                return;
            }

            var historyLimit = -1;
            if (unlimitedWorkspaceHistory.IsChecked != true
                && (!int.TryParse(workspaceHistory.Text, out historyLimit)
                    || historyLimit is not (>= 0 and <= UserSettings.MaximumWorkspaceHistoryLimit)))
            {
                ShowInvalid(workspace, workspaceHistory,
                    Ui.Format($"Укажите число пространств от 0 до {UserSettings.MaximumWorkspaceHistoryLimit} или включите «Безлимит»."));
                return;
            }
            if (!int.TryParse(limit.Text, out var length) || length is not (>= 1 and <= 200))
            {
                ShowInvalid(drafts, limit, Ui.Text("Введите число символов от 1 до 200."));
                return;
            }
            if (!archiveAfter.TryRead(out var archiveMinutes))
            {
                ShowInvalid(drafts, archiveAfter.Count, Ui.Text("Укажите срок до архивации от 0 до 365 дней."));
                return;
            }
            if (!archiveRetention.TryRead(out var retentionDays))
            {
                ShowInvalid(drafts, archiveRetention.Count, Ui.Text("Укажите срок хранения от 0 до 3650 дней."));
                return;
            }

            var startup = startupMode.SelectedIndex switch
            {
                1 => WorkspaceStartupMode.Specific,
                2 => WorkspaceStartupMode.Empty,
                _ => WorkspaceStartupMode.LastUsed
            };
            var selectedWorkspace = startupWorkspace.SelectedItem as WorkspaceEntry;
            var startupWorkspaceId = startup == WorkspaceStartupMode.Specific || selectedWorkspace != initialStartupWorkspace
                ? selectedWorkspace?.Id : initial.StartupWorkspaceId;
            dialog.Close(initial with
            {
                Language = SelectedLanguage(),
                UntitledTabLimit = length,
                VersionFileLimitBytes = fileLimit * 1024 * 1024,
                VersionTotalLimitBytes = totalLimit * 1024 * 1024,
                FileVersionsEnabled = fileVersions.IsChecked == true,
                ShowDraftLineCount = draftLines.IsChecked == true,
                CreateDraftOnExternalRefresh = draftOnRefresh.IsChecked == true,
                MaxTabRows = tabRowLimit,
                CloseTabOnDoubleClick = closeTabOnDoubleClick.IsChecked == true,
                ShowTabSplitButtons = showTabSplitButtons.IsChecked == true,
                AutoCheckUpdates = autoUpdate.IsChecked == true,
                UseUpdateMirror = useMirror.IsChecked == true,
                OpenLargeFilesAsLog = largeFiles.SelectedIndex switch { 1 => true, 2 => false, _ => null },
                ShowToolbar = showToolbar.IsChecked == true,
                ShowWhitespace = showWhitespace.IsChecked == true,
                WhitespaceOnlyInSelection = selectionOnly.IsChecked == true,
                WordWrap = wordWrap.IsChecked == true,
                FontSize = parsedFontSize,
                WorkspaceStartupMode = startup,
                StartupWorkspaceId = startupWorkspaceId,
                WorkspaceHistoryLimit = historyLimit,
                ArchiveClosedDraftAfterMinutes = archiveMinutes,
                ArchivedDraftRetentionDays = retentionDays
            });
        }

        void ShowInvalid(Control page, Control field, string message)
        {
            sections.SelectedIndex = Array.FindIndex(sectionPages, section => section.Page == page);
            warning.Text = message;
            warning.IsVisible = true;
            field.Focus();
            field.BringIntoView();
        }

        static T Changed<T>(T before, T after, T current) =>
            EqualityComparer<T>.Default.Equals(before, after) ? current : after;
    }

    private static void RefreshFileAssociationLanguage() =>
        FileAssociations.TryRegisterOnStartup(Environment.ProcessPath, Environment.GetEnvironmentVariable("RUSTTEXT_PROFILE_DIR"));

    private bool ApplyLanguage(string? language)
    {
        if (!Ui.Initialize(language)) return false;
        ((App)Application.Current!).RefreshLabels();
        foreach (var window in _workspace.Windows)
        {
            if (window._workspaceLoadWarning is { } warning) window._workspaceLoadWarning = Ui.TranslateLabel(warning);
            foreach (var tab in window.LoadedWorkspaceTabs())
            {
                if (tab.CustomTitle is { } title && tab.IsTool) tab.CustomTitle = Ui.TranslateLabel(title);
                if (tab.DiskStatus is { } status) tab.DiskStatus = Ui.TranslateLabel(status);
                window.UpdateTabHeader(tab);
            }
            window.RefreshSearchResultTitles();
            if (window.ActiveTab is { } active) window.SetCaption(active.Label.Text);
            window.RefreshWorkspaceButton();
            window.RefreshHistoryMenusLocal();
            if (window._home) window._refreshHome?.Invoke();
        }
        return true;
    }

    private static void TranslateOptions(ComboBox box)
    {
        var selected = box.SelectedIndex;
        box.ItemsSource = box.Items.Cast<string>().Select(Ui.TranslateLabel).ToArray();
        box.SelectedIndex = selected;
    }

    private static T SettingsControl<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private static TextBox SettingsInput<T>(T value, string id) where T : IFormattable =>
        SettingsControl(new TextBox { Text = value.ToString(null, CultureInfo.CurrentCulture) }, id);

    private static StackPanel SettingsPage(string title, params Control[] fields)
    {
        var heading = new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        return DialogPanel([heading, .. fields]);
    }

    private static Grid SettingsRow(string label, Control field)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,178"), ColumnSpacing = 12 };
        row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        field.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(field, label);
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }

    private sealed class DurationSetting
    {
        private readonly ComboBox _preset;
        private readonly ComboBox _unit;
        private readonly (string Label, int Value, int Count, int Unit)[] _presets;
        private readonly int[] _multipliers;
        private readonly int _maximum;

        public DurationSetting(string label, string id, int value,
            (string Label, int Value, int Count, int Unit)[] presets, string[] units, int[] multipliers, int maximum)
        {
            _presets = presets;
            _multipliers = multipliers;
            _maximum = maximum;
            var selected = Array.FindIndex(presets, preset => preset.Value == value);
            _preset = SettingsControl(new ComboBox
            {
                ItemsSource = presets.Select(preset => preset.Label).Append(Ui.Text("Вручную")).ToArray(),
                SelectedIndex = selected >= 0 ? selected : presets.Length
            }, id + "Preset");
            Count = SettingsInput(selected >= 0 ? presets[selected].Count : value, id + "Count");
            Count.Width = 71;
            _unit = SettingsControl(new ComboBox
            {
                ItemsSource = units,
                SelectedIndex = selected >= 0 ? presets[selected].Unit : 0,
                Width = 100
            }, id + "Unit");
            AutomationProperties.SetName(Count, Ui.Combine(label, Ui.Text(" — число")));
            AutomationProperties.SetName(_unit, Ui.Combine(label, Ui.Text(" — единица времени")));

            var manual = Row(Count, _unit);
            manual.HorizontalAlignment = HorizontalAlignment.Right;
            manual.IsVisible = selected < 0;
            _preset.SelectionChanged += (_, _) => manual.IsVisible = _preset.SelectedIndex == presets.Length;
            Fields = new StackPanel { Spacing = 8, Children = { SettingsRow(label, _preset), manual } };
        }

        public TextBox Count { get; }
        public Control Fields { get; }

        public void TranslateOptions()
        {
            MainWindow.TranslateOptions(_preset);
            MainWindow.TranslateOptions(_unit);
        }

        public bool TryRead(out int value)
        {
            var selected = _preset.SelectedIndex;
            if (selected >= 0 && selected < _presets.Length)
            {
                value = _presets[selected].Value;
                return true;
            }

            value = 0;
            if (!int.TryParse(Count.Text, NumberStyles.None, CultureInfo.CurrentCulture, out var count)
                || _unit.SelectedIndex < 0 || count > _maximum / _multipliers[_unit.SelectedIndex])
                return false;

            value = count * _multipliers[_unit.SelectedIndex];
            return true;
        }
    }
}

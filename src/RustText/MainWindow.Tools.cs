using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private MenuItem _wordWrapMenu = null!;

    private void BuildMenus()
    {
        _recentMenu = new MenuItem { Header = Ui.Text("Недавние файлы") };
        _closedFilesMenu = new MenuItem { Header = Ui.Text("Закрытые файлы") };
        var draftsMenu = _closedDraftsMenu = new MenuItem { Header = Ui.Text("Призрачные вкладки") };
        ResetClosedDraftsMenu(draftsMenu);
        draftsMenu.PropertyChanged += (_, change) =>
        {
            if (change.Property != MenuItem.IsSubMenuOpenProperty) return;
            if (draftsMenu.IsSubMenuOpen) PopulateClosedDraftsMenu(draftsMenu);
            else ResetClosedDraftsMenu(draftsMenu);
        };
        _showArchivedDrafts = Command(Ui.Text("Показывать архивные записи"), () => Run(async () =>
        {
            try { await SaveWorkspaceSettingsAsync(settings => settings with { ShowArchivedDrafts = !settings.ShowArchivedDrafts }); }
            finally { RefreshHistoryMenus(); }
        }));
        _showArchivedDrafts.ToggleType = MenuItemToggleType.CheckBox;
        _wordWrapMenu = Command(Ui.Text("Перенос строк"), ToggleWrap);
        _wordWrapMenu.ToggleType = MenuItemToggleType.CheckBox;
        _wordWrapMenu.IsChecked = _wordWrap;
        TopMenu.Items.Add(MenuGroup(Ui.Text("_Файл"),
            Command(Ui.Text("Новая вкладка   Ctrl+N"), () => NewTab()),
            Command(Ui.Text("Новое окно"), () => Run(() => OpenWorkspaceWindowAsync(_workspaceId))),
            Command(Ui.Text("Открыть…   Ctrl+O"), () => Run(() => OpenDialogAsync())),
            Command(Ui.Text("Открыть как лог…"), () => Run(() => OpenDialogAsync(asLog: true))),
            Command(Ui.Text("Открыть в Windows-1251…"), () => Run(() => OpenDialogAsync(encoding: TextEncodingKind.Windows1251))),
            Command(Ui.Text("Открыть лог в Windows-1251…"), () => Run(() => OpenDialogAsync(true, TextEncodingKind.Windows1251))),
            MenuGroup(Ui.Text("Перечитать в кодировке"),
                Command(Ui.Text("Автоопределение"), () => ReloadActive(null)),
                Command("UTF-8", () => ReloadActive(TextEncodingKind.Utf8)),
                Command("UTF-16 LE", () => ReloadActive(TextEncodingKind.Utf16LittleEndian)),
                Command("UTF-16 BE", () => ReloadActive(TextEncodingKind.Utf16BigEndian)),
                Command("Windows-1251", () => ReloadActive(TextEncodingKind.Windows1251))),
            new Separator(),
            Command(Ui.Text("Сохранить   Ctrl+S"), () => Run(() => SaveAsync())),
            Command(Ui.Text("Сохранить как…   Ctrl+Shift+S"), () => Run(() => SaveAsync(true))),
            Command(Ui.Text("Закрыть вкладку   Ctrl+W"), CloseActive),
            Command(Ui.Text("Восстановить вкладку   Ctrl+Shift+T"), () => Run(RestoreLastClosedAsync)),
            _recentMenu,
            _closedFilesMenu,
            new Separator(),
            Command(Ui.Text("Выход"), Close)));
        var tools = MenuGroup(Ui.Text("_Инструменты"),
            MenuGroup(Ui.Text("Терминал"),
                Command("CMD", () => Run(() => OpenShellAsync(ShellKind.Cmd))),
                Command("PowerShell", () => Run(() => OpenShellAsync(ShellKind.PowerShell))),
                Command(Ui.Text("Подключиться к консоли…"), () => Run(OpenConsoleAsync))),
            MenuGroup(Ui.Text("Редактор и просмотр"),
                Command(Ui.Text("Перейти к строке…   Ctrl+G"), () => Run(GoToLineAsync)),
                _wordWrapMenu,
                MenuGroup(Ui.Text("Масштаб текста"),
                    Command(Ui.Text("Увеличить"), () => ResizeText(1)),
                    Command(Ui.Text("Уменьшить"), () => ResizeText(-1)),
                    Command(Ui.Text("Сбросить"), () => ResizeText(FocusTheme.EditorFontSize - _fontSize)))),
            MenuGroup(Ui.Text("Форматирование и данные"),
                Command(Ui.Text("Форматировать JSON   Ctrl+Shift+J"), () => Run(FormatJsonAsync)),
                Command(Ui.Text("Включить проверку JSON"), EnableJson),
                Command(Ui.Text("Перемешать строки"), () => Run(() => FormatLinesAsync(removeDuplicates: false))),
                Command(Ui.Text("Удалить дубликаты"), () => Run(() => FormatLinesAsync(removeDuplicates: true))),
                new Separator(),
                Command(Ui.Text("Генератор строк…"), ShowGenerator),
                Command(Ui.Text("Сравнить списки…"), ShowListComparison)),
            MenuGroup(Ui.Text("Шифрование"),
                Command(Ui.Text("Зашифровать копию вкладки…"), () => Run(EncryptActiveTabAsync)),
                Command(Ui.Text("Расшифровать файл…"), () => Run(DecryptTabFileAsync))),
            MenuGroup(Ui.Text("История и черновики"),
                Command(Ui.Text("Версии файла…"), () => Run(ShowVersionsAsync)),
                new Separator(),
                _closedDraftsMenu,
                _showArchivedDrafts,
                Command(Ui.Text("Архив черновиков…"), () => Run(ShowDraftArchiveAsync))),
            new Separator(),
            MenuGroup(Ui.Text("Удалить с диска"),
                Command(Ui.Text("Выбрать файл…"), () => Run(() => RecycleFromPickerAsync(folder: false))),
                Command(Ui.Text("Выбрать папку…"), () => Run(() => RecycleFromPickerAsync(folder: true)))),
            Command(Ui.Text("Поиск процессов"), ShowProcessFinder),
            Command(Ui.Text("Прокси-чекер…"), ShowProxyChecker),
            Command(Ui.Text("Статистика…"), () => Run(ShowStatisticsAsync)),
            new Separator(),
            MenuGroup(Ui.Text("Обновления"),
                Command(Ui.Combine($"RustText {CurrentUpdateVersion}  ·  ", Ui.Text("Настройки…")),
                    () => Run(() => ShowSettingsPageAsync(openUpdates: true))),
                new Separator(),
                Command(Ui.Text("Проверить обновления…"), () => Run(() => CheckUpdatesAsync(manual: true))),
                Command(Ui.Text("История выпусков…"), () => Run(ShowReleaseHistoryAsync)),
                Command(Ui.Text("Скачать вручную с GitHub"), () => Run(() => OpenReleasePageAsync(this, UpdateService.LatestReleasePage)))),
            Command(Ui.Text("Настройки…"), () => Run(ShowSettingsAsync)));
        tools.Classes.Add("tools-menu");
        TopMenu.Items.Add(tools);
        TopMenu.Items.Add(MenuGroup(Ui.Text("_Поиск"),
            Command(Ui.Text("Найти   Ctrl+F"), () => OpenSearchPanel()),
            Command(Ui.Text("Заменить   Ctrl+H"), () => OpenSearchPanel(true)),
            Command(Ui.Text("Следующее совпадение   F3"), () => NavigateFromSearchMenu(false)),
            Command(Ui.Text("Предыдущее совпадение   Shift+F3"), () => NavigateFromSearchMenu(true))));
        TopMenu.Items.Add(BuildThemeMenu());
    }

    private void NavigateFromSearchMenu(bool backward)
    {
        // Enter raises Click before the popup releases focus. Track focus on the editor
        // so closing the menu cannot cancel the jump, but moving to another control can.
        TopMenu.Close();
        ActiveTab?.SearchEditor?.TextArea.Focus();
        Run(() => NavigateSearchAsync(backward));
    }

    private void OnWorkspaceKey(object? sender, KeyEventArgs e)
    {
        if (IsModifierKey(e.Key)) return;

        // Resolve the input owner in this handler, before a shortcut reads or changes it.
        // A separate tunnel handler can run after F3 or reactivate the old tab after Ctrl+Shift+T.
        _focus.RecordKeyboardInput(e.Key);
        if (e.Handled) return;
        HandleWindowShortcut(e);
        // A window shortcut can be rejected without choosing a new destination.
        // Count only keys actually passed on to the focused control as its input.
        if (!e.Handled) _focus.ResolveDocumentInput(e.Key);
    }

    private void HandleWindowShortcut(KeyEventArgs e)
    {
        if (e.Key == Key.F4 && e.KeyModifiers == KeyModifiers.Alt)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key == Key.Escape && CancelTabDrag())
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F3)
        {
            Run(() => NavigateSearchAsync(e.KeyModifiers.HasFlag(KeyModifiers.Shift)));
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && PanelHost.IsVisible)
        {
            if (ActiveTab?.Editor is { IsKeyboardFocusWithin: true } editor
                && MultiCaretEditing.Count(editor.TextArea) > 1) return;
            CloseSearchPanel();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && ActiveTab?.Log?.CloseSearch() == true)
        {
            e.Handled = true;
            return;
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.N: NewTab(); break;
            case Key.O: Run(() => OpenDialogAsync()); break;
            case Key.S: Run(() => SaveAsync(shift)); break;
            case Key.W: CloseActive(); break;
            case Key.T when shift: Run(RestoreLastClosedAsync); break;
            case Key.F: OpenSearchPanel(); break;
            case Key.H: OpenSearchPanel(true); break;
            case Key.G: Run(GoToLineAsync); break;
            case Key.J when shift: Run(FormatJsonAsync); break;
            case Key.OemPlus or Key.Add: ResizeText(1); break;
            case Key.OemMinus or Key.Subtract: ResizeText(-1); break;
            case Key.D0: ResizeText(FocusTheme.EditorFontSize - _fontSize); break;
            default: return;
        }

        e.Handled = true;
    }

    private void OnWorkspacePointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta != default) _focus.Navigate();
        if (ScrollTabDrag(e))
        {
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers != KeyModifiers.Control || e.Delta.Y == 0
            || e.Source is not Visual source)
        {
            return;
        }

        if (_home) return;
        if (!Groups().Select(SelectedIn).Any(tab =>
            (tab?.Editor is not null || tab?.Log is not null || tab?.ConsoleText is not null || tab?.Shell is not null)
            && tab.Item.Content is Visual content && (content == source || content.IsVisualAncestorOf(source)))) return;

        e.Handled = true;
        ResizeText(Math.Sign(e.Delta.Y));
    }

    private static Action? CaptureEditorZoomAnchor(TextEditor editor)
    {
        var view = editor.TextArea.TextView;
        var y = view.VerticalOffset;
        if (!view.VisualLinesValid || view.FindAncestorOfType<ScrollViewer>() is not { } scroll || scroll.Offset == default
            || view.GetPositionFloor(new Point(0, y)) is not { } anchor) return null;

        var columns = scroll.Offset.X / view.WideSpaceWidth;
        var clipped = (y - view.GetVisualPosition(anchor, VisualYPosition.LineTop).Y) / view.DefaultLineHeight;
        return () => scroll.SetCurrentValue(ScrollViewer.OffsetProperty,
            new Vector(columns * view.WideSpaceWidth, view.GetVisualPosition(anchor, VisualYPosition.LineTop).Y + clipped * view.DefaultLineHeight));
    }

    private void ReloadActive(TextEncodingKind? encoding)
    {
        if (ActiveTab is { } tab)
        {
            Run(() => ReloadAsync(tab, encoding));
        }
    }

    private void CloseActive()
    {
        if (ActiveTab is { } tab)
        {
            Run(() => CloseTabAsync(tab));
        }
    }

    private void ToggleWrap()
    {
        var enabled = !_wordWrap;
        foreach (var window in _workspace.Windows)
        {
            window._wordWrap = enabled;
            window.ApplyTextAppearance();
        }
        Run(() => SaveWorkspaceSettingsAsync(settings => settings with { WordWrap = enabled }));
    }

    private void ResizeText(double delta)
    {
        var size = Math.Clamp(_fontSize + delta, 8, 48);
        if (size == _fontSize) return;
        foreach (var window in _workspace.Windows)
        {
            window._fontSize = size;
            window.ApplyTextAppearance(applyWrap: false, preserveScroll: true);
        }
        Run(() => SaveWorkspaceSettingsAsync(settings => settings with { FontSize = size }));
    }

    private void ApplyTextAppearance(bool applyWrap = true, bool preserveScroll = false)
    {
        SetValue(WhitespaceMarkers.ModeProperty, !Settings.ShowWhitespace ? WhitespaceMode.Hidden
            : Settings.WhitespaceOnlyInSelection ? WhitespaceMode.Selection : WhitespaceMode.All);
        Action? restore = null;
        if (IsVisible && !_home)
        {
            foreach (var tab in Groups().Select(SelectedIn).OfType<WorkTab>())
            {
                if (tab.MarkdownPreview is { } preview)
                {
                    restore += preview.CaptureZoomAnchor(_fontSize);
                    continue;
                }
                if (!preserveScroll) continue;
                if (tab.Shell is { IsFollowingOutput: true } shell)
                {
                    restore += shell.Output.ScrollToEnd;
                    continue;
                }
                var editor = tab.EditorLogFilter?.VisibleEditor ?? tab.Editor ?? tab.ConsoleText?.Editor
                    ?? tab.Shell?.Output ?? tab.Log?.VisiblePageEditor;
                restore += editor is not null ? CaptureEditorZoomAnchor(editor) : tab.Log?.CaptureZoomAnchor();
            }
        }

        var font = SelectedFont;
        var editorFont = font ?? FocusTheme.DefaultEditorFont;
        _wordWrapMenu.IsChecked = _wordWrap;
        foreach (var tab in _tabs.Values)
        {
            if (tab.Editor is { } editor) ApplyEditorAppearance(editor);
            tab.MarkdownPreview?.SetZoom(_fontSize);
            if (tab.EditorLogFilter is { IsFiltering: true } filter) ApplyEditorAppearance(filter.VisibleEditor);
            tab.EditorLogFilter?.UpdateGutters();

            tab.Log?.SetFont(font, _fontSize);
            tab.Shell?.SetAppearance(_fontSize, _wordWrap, font);
            if (applyWrap && tab.Log is { } log) log.WordWrap = _wordWrap;
            if (tab.ConsoleText is { } console)
                console.SetAppearance(_fontSize, applyWrap ? _wordWrap : console.Editor.WordWrap, font);
        }
        if (PanelHost.IsVisible) _searchPanel.UpdateHeight();
        if (restore is not null)
        {
            UpdateLayout();
            restore();
        }

        void ApplyEditorAppearance(TextEditor editor)
        {
            if (applyWrap)
            {
                editor.WordWrap = _wordWrap;
                editor.HorizontalScrollBarVisibility = _wordWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            }
            editor.FontFamily = editorFont;
            if (editor.FontSize == _fontSize) return;
            editor.FontSize = _fontSize;
            // An unwrapped line can still have the inherited size from before the zoom.
            editor.TextArea.TextView.Redraw();
        }
    }

    private void EnableJson()
    {
        if (ActiveTab is { } tab)
        {
            tab.JsonDisabled = false;
            tab.JsonValidationRequested = true;
            ScheduleJsonValidation(tab);
        }
    }

    private async Task FormatJsonAsync()
    {
        if (ActiveTab is not { Editor: { IsReadOnly: false } editor } tab)
        {
            return;
        }

        MultiCaretEditing.CollapseToPrimary(editor.TextArea);
        var start = editor.SelectionLength > 0 ? editor.SelectionStart : 0;
        var length = editor.SelectionLength > 0 ? editor.SelectionLength : editor.Document.TextLength;
        var revision = tab.Revision;
        var document = editor.Text;
        var input = document.Substring(start, length);
        var path = tab.Path;
        var token = _lifetime.Token;
        var formatted = await Task.Run(() => TextOperations.FormatJson(input, path, document, token), token);
        if (revision != tab.Revision)
        {
            throw new InvalidOperationException(Ui.Text("Текст изменился во время форматирования."));
        }

        if (editor.IsReadOnly || !ReferenceEquals(tab.Editor, editor)) return;
        editor.Document.Replace(start, length, formatted);
        SelectText(tab, start, 0);
    }

    private async Task FormatLinesAsync(bool removeDuplicates)
    {
        if (_closing || ActiveTab is not { Closing: false, Loading: false, Editor: { IsReadOnly: false, IsEnabled: true } editor } tab)
        {
            SetStatus(removeDuplicates
                ? Ui.Text("Удаление дубликатов доступно в обычном редакторе.")
                : Ui.Text("Перемешивание строк доступно в обычном редакторе."));
            return;
        }

        var selection = editor.TextArea.Selection;
        if (tab.MultiCaret?.IsActive == true || selection is RectangleSelection)
        {
            SetStatus(Ui.Text("Оставьте одно выделение или снимите его."));
            return;
        }

        var document = editor.Document;
        var hasSelection = editor.SelectionLength > 0;
        var start = hasSelection ? editor.SelectionStart : 0;
        var end = hasSelection ? start + editor.SelectionLength : document.TextLength;
        if (start == end) return;

        var first = document.GetLineByOffset(start);
        var last = document.GetLineByOffset(end - 1);
        if (first == last) return;
        start = first.Offset;
        end = last.Offset + last.TotalLength;
        var length = end - start;
        var snapshot = document.CreateSnapshot(start, length);
        var firstLineIndex = first.LineNumber - 1;
        var followedByLf = end < document.TextLength && document.GetCharAt(end) == '\n';
        var revision = tab.Revision;
        var format = tab.Format;
        var token = _lifetime.Token;
        var (formatted, endings) = await Task.Run(() => removeDuplicates
            ? TextOperations.TryRemoveDuplicateLines(snapshot.Text, format.MixedEndings, firstLineIndex, followedByLf, token)
            : (TextOperations.TryShuffleLines(snapshot.Text, token), null), token);
        token.ThrowIfCancellationRequested();
        if (_closing || tab.Closing || tab.Loading || !ReferenceEquals(tab, ActiveTab)
            || !ReferenceEquals(editor, tab.Editor) || !ReferenceEquals(document, editor.Document)
            || editor.IsReadOnly || !editor.IsEnabled) return;
        if (tab.Revision != revision || tab.Format != format || !Equals(selection, editor.TextArea.Selection))
            throw new InvalidOperationException(Ui.Text("Текст, формат файла или выделение изменились во время обработки строк."));
        if (formatted is null)
        {
            SetStatus(removeDuplicates ? Ui.Text("Дубликаты строк не найдены.") : Ui.Text("Для перемешивания нужны хотя бы две разные непустые строки."));
            return;
        }

        var caret = editor.CaretOffset;
        if (endings is null) document.Replace(start, length, formatted);
        else DocumentFormatHistory.For(document, format).Replace(start, length, formatted, format with { MixedEndings = endings });
        SelectText(tab, hasSelection ? start : caret, hasSelection ? formatted.Length : 0);
    }

    private async Task GoToLineAsync()
    {
        if (ActiveTab is not { Editor: { } editor } tab)
        {
            return;
        }

        var limit = editor.Document.LineCount;
        var input = await PromptAsync(Ui.Text("Перейти к строке"), Ui.Format($"Номер от 1 до {LineNumbers.Format(limit)}"), LineNumbers.Format(editor.TextArea.Caret.Line));
        if (input is null)
        {
            return;
        }

        if (!int.TryParse(input, NumberStyles.Integer | NumberStyles.AllowThousands, LineNumbers.FormatInfo, out var line)
            || line < 1 || line > limit)
        {
            throw new ArgumentException(Ui.Format($"Укажите строку от 1 до {LineNumbers.Format(limit)}."));
        }

        SelectText(tab, editor.Document.GetLineByNumber(line).Offset, 0);
    }

    private bool ActivateOpenTool(string title)
    {
        var tool = OwnedWindows.FirstOrDefault(window => window.Title == title);
        tool?.Activate();
        return tool is not null;
    }

    private string OpenToolResult(string text, StorageService destination, bool select = true)
    {
        if (_closing || _workspaceSwitchPending || destination != SessionStorage)
            return Ui.Text("Окно закрывается или рабочее пространство сменилось. Повторите команду в нужном окне.");

        AddUntitledTab(text, select);
        return Ui.Text("Результат открыт в новой вкладке.");
    }

    private void ShowGenerator()
    {
        var title = Ui.Text("Генератор строк");
        if (_closing || ActivateOpenTool(title)) return;

        var heading = new TextBlock
        {
            Text = Ui.Text("Шаблон"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(16, 14, 16, 8)
        };
        var template = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            ClearSelectionOnLostFocus = false, IsInactiveSelectionHighlightEnabled = true,
            FontFamily = SelectedFont ?? FocusTheme.DefaultEditorFont, FontSize = 14,
            Padding = new Thickness(10), Margin = new Thickness(16, 0),
            [ScrollViewer.HorizontalScrollBarVisibilityProperty] = ScrollBarVisibility.Disabled,
            [ScrollViewer.VerticalScrollBarVisibilityProperty] = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(template, heading.Text);

        StackPanel Example(string token, string description)
        {
            var insert = new Button
            {
                Classes = { "focus-outline" },
                // A plain button caption would interpret the first underscore as an access key.
                Content = new TextBlock { Text = token, FontFamily = FocusTheme.DefaultEditorFont }
            };
            AutomationProperties.SetName(insert, token);
            AutomationProperties.SetHelpText(insert, description);
            insert.Click += (_, _) =>
            {
                template.Focus();
                template.SelectedText = token;
            };
            return Row(insert, new TextBlock
            {
                Text = description, Foreground = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center
            });
        }

        var examples = new WrapPanel
        {
            ItemSpacing = 24, LineSpacing = 6,
            Children =
            {
                Example("{int_from_1}", Ui.Text("Счётчик от 1")),
                Example("{guid}", Ui.Text("Новый GUID")),
                Example("{rand_string_8}", Ui.Text("8 случайных символов"))
            }
        };

        CancellationTokenSource? source = null;
        var closeOwnerWhenIdle = false;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        status.Bind(IsVisibleProperty, status.GetObservable(TextBlock.TextProperty, text => !string.IsNullOrEmpty(text)));
        var progress = new ProgressBar { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        var cancel = FocusButton(Button(Ui.Text("Отменить"), () => source?.Cancel()));
        DockPanel.SetDock(cancel, Dock.Right);
        var busy = new DockPanel { IsVisible = false, Children = { cancel, progress } };
        var hints = new StackPanel
        {
            Margin = new Thickness(16, 12, 16, 8), Spacing = 8,
            Children =
            {
                new TextBlock { Text = Ui.Text("Вставить в шаблон"), FontWeight = FontWeight.SemiBold },
                examples, busy, new ScrollViewer { Content = status, MaxHeight = 52 }
            }
        };

        var countLabel = new TextBlock { Text = Ui.Text("Количество строк"), VerticalAlignment = VerticalAlignment.Center };
        var count = new TextBox { Text = "1000", PlaceholderText = countLabel.Text, Width = 144 };
        AutomationProperties.SetName(count, countLabel.Text);
        var generate = FocusButton(new Button { Content = Ui.Text("В новую вкладку") }, primary: true);
        var file = FocusButton(new Button { Content = Ui.Text("В файл…") });
        var actions = Row(file, generate);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = new Border
        {
            Background = FocusTheme.Chrome, BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 12),
            Child = new DockPanel { Children = { Row(countLabel, count), actions } }
        };

        var body = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            Children = { heading, template, hints, footer }
        };
        Grid.SetRow(template, 1);
        Grid.SetRow(hints, 2);
        Grid.SetRow(footer, 3);
        var dialog = Dialog(title, body, scrollContent: false);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.MaxWidth = dialog.MaxHeight = double.PositiveInfinity;
        dialog.MinWidth = 620;
        dialog.MinHeight = 360;
        dialog.Width = 880;
        dialog.Height = 500;
        dialog.Opened += (_, _) => template.Focus();
        generate.Click += (_, _) => Generate(false);
        file.Click += (_, _) => Generate(true);
        dialog.Closing += (_, e) =>
        {
            if (source is not null)
            {
                e.Cancel = true;
                if (e.CloseReason == WindowCloseReason.OwnerWindowClosing) closeOwnerWhenIdle = true;
                source.Cancel();
            }
        };

        async void Generate(bool export)
        {
            if (source is not null || _closing)
            {
                return;
            }

            source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            try
            {
                var token = source.Token;
                if (!long.TryParse(count.Text, out var rows))
                {
                    throw new ArgumentException(Ui.Text("Укажите целое количество строк."));
                }

                var generator = new LineGenerator(template.Text ?? "", rows);
                generate.IsEnabled = file.IsEnabled = false;
                status.Text = null;
                busy.IsVisible = true;
                progress.Value = 0;
                var reporter = new Progress<double>(value => progress.Value = value);
                if (export)
                {
                    using var selected = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = Ui.Text("Сохранить сгенерированные строки"),
                        SuggestedFileName = Ui.Text("строки.txt"),
                        FileTypeChoices = [TextFiles]
                    });
                    if (selected?.TryGetLocalPath() is { } path)
                    {
                        EncryptedTabFile.EnsurePlaintextTarget(path);
                        var expectedStamp = File.Exists(path) ? await DocumentFiles.GetStampAsync(path, token) : null;
                        await Task.Run(() => generator.GenerateFileAsync(path, expectedStamp, reporter, token), token);
                        status.Text = Ui.Format($"Сохранено · {path}");
                    }
                }
                else
                {
                    var destination = SessionStorage;
                    var text = await Task.Run(() => generator.GenerateTextAsync(reporter, token), token);
                    token.ThrowIfCancellationRequested();
                    status.Text = OpenToolResult(text, destination, select: dialog.IsActive);
                }
            }
            catch (OperationCanceledException)
            {
                status.Text = Ui.Text("Генерация отменена.");
            }
            catch (OutOfMemoryException) when (!export)
            {
                status.Text = Ui.Text("Недостаточно памяти для открытия результата во вкладке. Выберите «В файл…».");
            }
            catch (Exception error) when (IsUserError(error))
            {
                status.Text = Ui.TranslateLabel(error.Message);
            }
            finally
            {
                source.Dispose();
                source = null;
                busy.IsVisible = false;
                generate.IsEnabled = file.IsEnabled = true;
                if (closeOwnerWhenIdle)
                {
                    closeOwnerWhenIdle = false;
                    Close();
                }
            }
        }

        dialog.Show(this);
    }

    private void ShowListComparison()
    {
        var title = Ui.Text("Сравнение списков");
        if (_closing || ActivateOpenTool(title)) return;

        var left = new TextBox { AcceptsReturn = true, MinHeight = 130, PlaceholderText = Ui.Text("Левый список") };
        var right = new TextBox { AcceptsReturn = true, MinHeight = 130, PlaceholderText = Ui.Text("Правый список") };
        var inputs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        inputs.Children.Add(left);
        Grid.SetColumn(right, 1);
        inputs.Children.Add(right);

        var results = new TabControl { MinHeight = 160 };
        var tabs = new (string Label, TextBox Text)[]
        {
            (Ui.Text("Общие строки"), new TextBox { AcceptsReturn = true, IsReadOnly = true }),
            (Ui.Text("Только слева"), new TextBox { AcceptsReturn = true, IsReadOnly = true }),
            (Ui.Text("Только справа"), new TextBox { AcceptsReturn = true, IsReadOnly = true })
        };
        foreach (var tab in tabs)
        {
            results.Items.Add(new TabItem { Header = tab.Label, Content = tab.Text });
        }

        results.SelectedIndex = 0;
        string? SelectedResult() => tabs[Math.Max(0, results.SelectedIndex)].Text.Text;
        var compare = FocusButton(new Button { Content = Ui.Text("Сравнить") }, primary: true);
        var copy = FocusButton(Button(Ui.Text("Скопировать результат"), () => Run(() => CopyTextAsync(SelectedResult()))));
        var open = FocusButton(Button(Ui.Text("Открыть во вкладке"), () => SetStatus(OpenToolResult(SelectedResult() ?? "", SessionStorage))), primary: true);
        copy.IsEnabled = open.IsEnabled = false;
        var dialog = Dialog(title, DialogPanel(inputs, compare, results, Row(copy, open)), 740);
        CancellationTokenSource? activeComparison = null;
        dialog.Closed += (_, _) => activeComparison?.Cancel();
        compare.Click += (_, _) => Run(async () =>
        {
            if (activeComparison is not null || _closing) return;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            activeComparison = source;
            var token = source.Token;
            var a = left.Text ?? "";
            var b = right.Text ?? "";
            results.IsEnabled = copy.IsEnabled = open.IsEnabled = false;
            compare.IsEnabled = false;
            left.IsReadOnly = right.IsReadOnly = true;
            try
            {
                var comparison = await Task.Run(() => TextOperations.CompareLists(a, b, token), token);
                token.ThrowIfCancellationRequested();
                tabs[0].Text.Text = comparison.Common;
                tabs[1].Text.Text = comparison.LeftOnly;
                tabs[2].Text.Text = comparison.RightOnly;
                results.IsEnabled = copy.IsEnabled = open.IsEnabled = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                activeComparison = null;
                left.IsReadOnly = right.IsReadOnly = false;
                compare.IsEnabled = true;
            }
        });
        dialog.Show(this);
    }

    private async Task<UserSettings> ReadCommittedSettingsAsync(CancellationToken token)
    {
        await _workspace.SettingsGate.WaitAsync(token);
        try { return await ReadSettingsUnderGateAsync(token); }
        finally { _workspace.SettingsGate.Release(); }
    }

    private async Task<UserSettings> ReadSettingsUnderGateAsync(CancellationToken token)
    {
        if (!_workspace.SettingsReady)
        {
            _workspace.Settings = await _storage.LoadSettingsAsync(token);
            _workspace.SettingsReady = true;
            ApplyWorkspaceTheme();
        }
        return Settings;
    }

    private async Task SaveWorkspaceSettingsAsync(Func<UserSettings, UserSettings> update)
    {
        await _workspace.SettingsGate.WaitAsync(_lifetime.Token);
        try
        {
            var previous = await ReadSettingsUnderGateAsync(_lifetime.Token);
            var settings = update(previous);
            if (settings == previous) return;

            await _storage.SaveSettingsAsync(settings, _lifetime.Token);
            _workspace.Settings = settings;
            if (settings.MaxTabRows != previous.MaxTabRows || settings.ShowTabSplitButtons != previous.ShowTabSplitButtons)
                foreach (var window in _workspace.Windows) window.ApplyTabHeaderSettings();
            if (settings.ShowToolbar != previous.ShowToolbar)
                foreach (var window in _workspace.Windows) window.ApplyToolbarVisibility();
            if (settings.UntitledTabLimit != previous.UntitledTabLimit
                || settings.ShowDraftLineCount != previous.ShowDraftLineCount)
            {
                foreach (var window in _workspace.Windows)
                {
                    foreach (var tab in window.LoadedWorkspaceTabs()) window.UpdateTab(tab);
                    window.RefreshHistoryMenusLocal();
                    if (window._home) window._refreshHome?.Invoke();
                }
            }
            if (settings.Theme != previous.Theme)
                ApplyWorkspaceTheme();
            else if (settings.GlassIntensity != previous.GlassIntensity)
                ApplyWorkspaceGlass();
            if (settings.EditorFont != previous.EditorFont)
            {
                foreach (var window in _workspace.Windows)
                {
                    window.ApplyTextAppearance(applyWrap: false, preserveScroll: true);
                    window.RefreshFontMenu();
                }
            }
            if (settings.SmoothCaret != previous.SmoothCaret)
                foreach (var window in _workspace.Windows) window.RefreshThemeMenu();
        }
        finally { _workspace.SettingsGate.Release(); }
    }

    private async Task<string?> PromptAsync(string title, string description, string initial = "")
    {
        var input = new TextBox { Text = initial, MinWidth = 160 };
        var body = DialogPanel(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap }, input);
        var dialog = Dialog(title, body);
        body.Children.Add(Row(FocusButton(Button("OK", () => dialog.Close(input.Text ?? "")), primary: true),
            FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close()))));
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                dialog.Close(input.Text ?? "");
            }
        };
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return await dialog.ShowDialog<string?>(this);
    }

    private static StackPanel DialogPanel(params Control[] children)
    {
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(18) };
        foreach (var child in children)
        {
            body.Children.Add(child);
        }

        return body;
    }

    private static Button FocusButton(Button button, bool primary = false)
    {
        button.Classes.Add(primary ? "focus-primary" : "focus-quiet");
        return button;
    }

    private static Button FocusIcon(Button button)
    {
        button.Classes.Add("focus-icon");
        return button;
    }

    internal static Window Dialog(string title, Control body, double width = 430, bool scrollContent = true)
    {
        var dialog = new Window
        {
            Title = title,
            Width = Math.Clamp(width, 360, 760),
            MinWidth = 360,
            MaxWidth = 760,
            MinHeight = 190,
            MaxHeight = 720,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = FocusTheme.Panel,
            Foreground = FocusTheme.Text,
            Content = new Border
            {
                Background = FocusTheme.Panel,
                Child = scrollContent ? new ScrollViewer { Content = body } : body
            },
            CanResize = true
        };
        DialogWindowChrome.Apply(dialog);
        return dialog;
    }
}

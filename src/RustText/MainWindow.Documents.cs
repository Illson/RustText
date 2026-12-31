using System.Collections.Immutable;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private const long LargeFilePromptBytes = 100L * 1024 * 1024;
    private const int BackgroundDocumentLength = 1024 * 1024;
    internal StartupDocument? Startup { get; init; }
    private static FilePickerFileType TextFiles => new(Ui.Text("Текст и логи"))
    {
        Patterns = ["*.txt", "*.log", "*.json", "*.jsonc", "*.jsonl", "*.ndjson", "*.xml", .. MarkdownFormat.Extensions.Select(ext => "*" + ext)]
    };
    private static FilePickerFileType OpenableFiles => new(Ui.Text("Текст, логи и зашифрованные файлы"))
    {
        Patterns = [.. TextFiles.Patterns!, "*" + EncryptedTabFile.Extension]
    };
    private bool _confirmingTabClose;

    private void NewTab(string text = "") => AddUntitledTab(text, select: true);

    private void AddUntitledTab(string text, bool select)
    {
        var focusEditor = select ? CaptureEditorFocusRequest() : null;
        var document = new TextDocument(text);
        document.UndoStack.MarkAsOriginalFile();
        var tab = AddTab(select: false);
        try
        {
            AttachEditor(tab, document, resetDirtyState: true);
            if (text.Length > 0)
            {
                tab.RestoredDirty = tab.Dirty = true;
                UpdateTab(tab);
            }
            TrackDetachedDraft(tab);
            if (select) Select(tab);
        }
        catch
        {
            RemoveTab(tab);
            throw;
        }
        focusEditor?.Invoke(tab);
    }

    private async Task OpenDialogAsync(bool asLog = false, TextEncodingKind? encoding = null)
    {
        var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = asLog ? Ui.Text("Открыть как лог") : Ui.Text("Открыть файлы"),
            AllowMultiple = true,
            FileTypeFilter = [OpenableFiles, EncryptedTabFiles, FilePickerFileTypes.All]
        });
        var paths = new List<string>();
        foreach (var item in items)
        {
            using (item)
            {
                if (item.TryGetLocalPath() is { } path)
                {
                    paths.Add(path);
                }
            }
        }

        await OpenPathsAsync(paths, asLog, encoding);
    }

    private async Task OpenPathsAsync(IEnumerable<string> paths, bool? asLog = null, TextEncodingKind? encoding = null)
    {
        // Mode detection or a prompt for the first file can suspend the whole command.
        var collectAtStart = Settings.CollectStatistics;
        var pending = new List<OpenRequest>();
        WorkTab? last = null;
        foreach (var path in paths)
        {
            try
            {
                if (await PrepareOpenAsync(path, asLog, encoding) is not { } request) continue;
                last = request.Tab;
                if (request.IsNew || encoding is not null) pending.Add(request);
            }
            catch (Exception error) when (IsUserError(error)) { SetStatus(error.Message); }
        }
        if (last is null) return;
        var focusEditor = CaptureEditorFocusRequest();
        Select(last);
        if (last.Editor is not null && (encoding is null || last.Dirty))
            focusEditor(last);
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        foreach (var request in pending)
            await GuardAsync(() => LoadOpenRequestAsync(request, encoding, collectAtStart,
                ReferenceEquals(request.Tab, last) ? focusEditor : null));
    }

    private Task<WorkTab?> OpenPathAsync(string path, bool asLog = false, TextEncodingKind? encoding = null) =>
        OpenSinglePathAsync(path, asLog, encoding, editPages: false);

    private Task<WorkTab?> OpenSinglePathAsync(string path, bool asLog, TextEncodingKind? encoding, bool editPages) =>
        OpenSinglePathCoreAsync(path, asLog, encoding, editPages, initializeEditor: null);

    private async Task<WorkTab?> OpenSinglePathCoreAsync(string path, bool asLog, TextEncodingKind? encoding, bool editPages,
        Action<WorkTab>? initializeEditor, LogTabState? initialLog = null)
    {
        var collectAtStart = Settings.CollectStatistics;
        if (await PrepareOpenAsync(path, asLog, encoding, editPages) is not { } request) return null;
        var focusEditor = CaptureEditorFocusRequest();
        Select(request.Tab);
        await LoadOpenRequestAsync(request, encoding, collectAtStart, tab =>
        {
            initializeEditor?.Invoke(tab);
            focusEditor(tab);
        }, initialLog);
        return request.Tab;
    }

    private async Task<OpenRequest?> PrepareOpenAsync(string path, bool? asLog, TextEncodingKind? encoding, bool editPages = false)
    {
        if (_closed || _closing) return null;
        var fullPath = Path.GetFullPath(path);
        if (EncryptedTabFile.HasExtension(fullPath))
        {
            await DecryptTabPathAsync(fullPath);
            return null;
        }
        var file = new FileInfo(fullPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException(Ui.Format($"Файл не найден. {fullPath}"), fullPath);
        }

        var openAsLog = asLog ?? (file.Length <= LargeFilePromptBytes && await ShouldOpenAsLogAsync(fullPath, encoding));
        if (_closed || _closing) return null;
        var mode = editPages ? FileOpenMode.PagedEditor : openAsLog ? FileOpenMode.Log : FileOpenMode.Editor;
        if (mode == FileOpenMode.Editor)
        {
            var existingEditor = _tabs.Values.FirstOrDefault(tab =>
                tab.Recovery is null && tab.Deferred?.DraftOffset is null && SamePath(tab.Path, fullPath) && !tab.OpensAsLog);
            if (existingEditor is not null) return new(existingEditor, false, mode);

            if (file.Length > LargeFilePromptBytes)
            {
                var useLog = Settings.OpenLargeFilesAsLog ?? await ChooseLargeFileModeAsync(file);
                if (useLog is null || _closed || _closing) return null;
                mode = useLog == true ? FileOpenMode.Log : FileOpenMode.PagedEditor;
            }
            else if (file.Length > DocumentFiles.MaximumDocumentBytes)
            {
                mode = FileOpenMode.PagedEditor;
            }
        }

        var existing = _tabs.Values.FirstOrDefault(tab =>
            tab.Recovery is null && tab.Deferred?.DraftOffset is null
            && SamePath(tab.Path, fullPath) && tab.OpensAsLog == (mode == FileOpenMode.Log));
        if (existing is not null)
        {
            return new(existing, false, mode);
        }

        var tab = AddTab(select: false);
        tab.Path = fullPath;
        tab.Encoding = encoding ?? TextEncodingKind.Utf8;
        tab.AutoDetectEncoding = encoding is null;
        tab.PendingFileOpenMode = mode;
        tab.Loading = true;
        tab.Item.Content = new TextBlock { Text = Ui.Text("Ожидание загрузки…"), Margin = new Thickness(18) };
        UpdateTab(tab);
        return new(tab, true, mode);
    }

    private async Task<bool> ShouldOpenAsLogAsync(string path, TextEncodingKind? encoding)
    {
        if (LogLevels.IsLogPath(path)) return true;
        if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase)) return false;
        if (_tabs.Values.Any(tab => tab.OpensAsLog && tab.Recovery is null && SamePath(tab.Path, path))
            || _recent.Any(entry => entry.ViewAsLog && entry.Log?.EditPages != true && SamePath(entry.Path, path))) return true;

        var token = _lifetime.Token;
        return await Task.Run(() => LogLevels.HasLogRecords(path, encoding, token), token);
    }

    private async Task<bool?> ChooseLargeFileModeAsync(FileInfo file)
    {
        var remember = new CheckBox { Content = Ui.Text("Запомнить выбор") };
        var body = DialogPanel(
            new TextBlock { Text = Ui.Format($"{file.Name} · {file.Length / (1024d * 1024d):0.##} МиБ"), TextWrapping = TextWrapping.Wrap },
            new TextBlock
            {
                Text = Ui.Text("Для просмотра и поиска рекомендуем режим лога. В редакторе файл можно менять по страницам."),
                TextWrapping = TextWrapping.Wrap
            }, remember);
        var dialog = Dialog(Ui.Text("Открытие большого файла"), body, 530);
        var cancel = FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close()));
        cancel.IsCancel = true;
        body.Children.Add(Row(
            FocusButton(Button(Ui.Text("Открыть как лог"), () => dialog.Close(true)), primary: true),
            FocusButton(Button(Ui.Text("Открыть в редакторе"), () => dialog.Close(false))), cancel));

        var useLog = await dialog.ShowDialog<bool?>(this);
        if (useLog is not null && remember.IsChecked == true)
            await SaveWorkspaceSettingsAsync(settings => settings with { OpenLargeFilesAsLog = useLog });
        return useLog;
    }

    private async Task LoadOpenRequestAsync(OpenRequest request, TextEncodingKind? encoding, bool collectAtStart,
        Action<WorkTab>? onEditorReady, LogTabState? initialLog = null)
    {
        var tab = request.Tab;
        if (_closed || !_tabs.TryGetValue(tab.Id, out var current) || !ReferenceEquals(tab, current)) return;
        if (!request.IsNew)
        {
            if (initialLog is not null && tab.Log is { HasPendingEdit: false } log && tab.Recovery is null
                && !tab.Loading && !tab.Dirty && !tab.Saving && !tab.Closing)
            {
                var editPages = log.EditsPagesByDefault;
                tab.AutoDetectEncoding = encoding is null;
                AttachLog(tab, tab.Path!, encoding, initialLog with { WordWrap = _wordWrap, EditPages = editPages });
                if (editPages) FocusPagedEditorAfterLoad(tab, tab.Log!);
            }
            else if (encoding is not null && !tab.Loading && !tab.Dirty && tab.Log?.HasPendingEdit != true)
                await ReloadAsync(tab, encoding);
            onEditorReady?.Invoke(tab);
            return;
        }
        try
        {
            if (request.Mode != FileOpenMode.Editor)
            {
                var state = initialLog ?? new LogTabState(encoding, AutoRefresh: tab.AutoRefresh);
                AttachLog(tab, tab.Path!, encoding, state with { WordWrap = _wordWrap, EditPages = request.Mode == FileOpenMode.PagedEditor });
                if (request.Mode == FileOpenMode.PagedEditor && ReferenceEquals(tab, ActiveTab))
                    FocusPagedEditorAfterLoad(tab, tab.Log!);
            }
            else
            {
                await LoadFileAsync(tab, encoding);
                onEditorReady?.Invoke(tab);
            }
        }
        catch
        {
            if (_tabs.TryGetValue(tab.Id, out current) && ReferenceEquals(tab, current)) RemoveTab(tab);
            throw;
        }
        finally
        {
            tab.PendingFileOpenMode = null;
            tab.Loading = false;
        }
        if (collectAtStart) Run(() => CountOpenedFileAsync(tab));
        if (await RecordRecentAsync(tab) is { } warning && !_closed) SetStatus(warning);
    }

    private enum FileOpenMode { Editor, PagedEditor, Log }

    private sealed record OpenRequest(WorkTab Tab, bool IsNew, FileOpenMode Mode);

    private async Task LoadFileAsync(WorkTab tab, TextEncodingKind? encoding = null)
    {
        var path = tab.Path ?? throw new InvalidOperationException(Ui.Text("У вкладки нет пути."));
        if (encoding.HasValue && TrySharePendingEditor(tab, encoding.Value)) return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        tab.Loading = true;
        tab.LoadCancellation = source;
        tab.Item.Content = LoadingSurface(source, Ui.Text("Чтение файла…"));
        UpdateTab(tab);
        try
        {
            var (file, prepared, evidence) = await ReadEditorFileAsync(path, encoding, source.Token);
            await AttachOpenedEditorAsync(tab, file, encoding, source.Token, prepared, evidence);
        }
        finally
        {
            tab.Loading = false;
            tab.LoadCancellation = null;
        }
    }

    private RecentFileEntry? EditorHistory(string path) => _workspace.PendingSaves.GetValueOrDefault(path)?.Entry
        ?? _recent.FirstOrDefault(item => SamePath(path, item.Path));

    private async Task<(OpenedFileText File, TextDocument? Prepared, EditorReadEvidence? Evidence)> ReadEditorFileAsync(
        string path, TextEncodingKind? encoding, CancellationToken token, EditorRestoreInput? input = null)
    {
        var check = CheckEditorHistory(path);
        if (input?.File is null && encoding is null && !check.Observe
            && (input is null || check.Previous is null)
            && Startup is { } startup && await startup.TakeAsync(path, token) is { } ready)
            return (ready.File, ready.Document, null);

        using var local = input is null ? new EditorRestoreInput() : null;
        var reader = input ?? local!;
        var loaded = await reader.ReadAsync(path, encoding, check, token).ConfigureAwait(false);
        return (loaded, null, reader.Evidence);
    }

    private async Task AttachOpenedEditorAsync(WorkTab tab, OpenedFileText loaded,
        TextEncodingKind? readEncoding, CancellationToken token, TextDocument? prepared, EditorReadEvidence? evidence)
    {
        token.ThrowIfCancellationRequested();
        var path = tab.Path!;
        var previousLog = tab.Log;
        var other = FindPeer();
        if (prepared is null && (loaded.Length >= BackgroundDocumentLength ||
            loaded.Stamp.Length >= OpenedFileText.StreamingThresholdBytes))
        {
            // A matching shared model needs no rebuild, but the block read still needs validation.
            if (other?.Stamp?.Sha256 == loaded.Stamp.Sha256)
            {
                if (loaded.Stamp.Length >= OpenedFileText.StreamingThresholdBytes || other.Stamp != loaded.Stamp)
                    await VerifyAsync();
                if (!ReferenceEquals(tab.Log, previousLog)) return;
                if (TryShareCurrentEditor()) return;
            }
            prepared = await loaded.BuildDocumentAsync(Thread.CurrentThread, token);
            await VerifyAsync();
        }
        else if (other is not null && other.Stamp != loaded.Stamp && !HasPendingFileWork(other))
        {
            // A peer may have refreshed while this open was waiting for the UI thread.
            await VerifyAsync();
        }
        // A peer may have changed or become dirty while the model was being built.
        if (!ReferenceEquals(tab.Log, previousLog)) return;
        if (TryShareCurrentEditor()) return;
        var snapshot = prepared ?? new TextDocument(loaded.Text);
        if (FindPeer() is { } peer)
        {
            foreach (var (owner, view) in DocumentViews(peer))
                if (CanShareDecodedText(view, loaded.Format, loaded.MatchesAutoDetection))
                    owner.ReplaceDiskView(view, snapshot, loaded.Stamp, loaded.Format, view.ReadEncoding, null);
        }
        AttachDiskSnapshot(tab, snapshot, loaded.Stamp, loaded.Format, readEncoding);
        tab.EditorEvidence = evidence;

        WorkTab? FindPeer() => FindSharedFileEditor(tab, loaded.Format.Encoding, loaded.MatchesAutoDetection, loaded.Stamp);

        bool TryShareCurrentEditor()
        {
            if (FindPeer() is not { } shared || !CanReuseEditor(shared, loaded.Stamp, readEncoding)) return false;
            ShareFileEditor(tab, shared);
            if (tab.Stamp == loaded.Stamp)
            {
                tab.DecodedSnapshot = (loaded.Stamp, readEncoding);
                tab.EditorEvidence = evidence;
            }
            return true;
        }

        async Task VerifyAsync()
        {
            token.ThrowIfCancellationRequested();
            if (!await loaded.MatchesFileAsync(path, token))
                throw new IOException(Ui.Text("Файл изменился во время чтения."));
            token.ThrowIfCancellationRequested();
        }
    }

    private bool TrySharePendingEditor(WorkTab tab, TextEncodingKind encoding)
    {
        // Until the bytes have been read we cannot tell whether automatic detection still agrees.
        if (FindSharedFileEditor(tab, encoding, allowAutoDetected: false) is not { } other || !HasPendingFileWork(other))
            return false;
        ShareFileEditor(tab, other);
        return true;
    }

    private bool HasPendingFileWork(WorkTab tab) =>
        DocumentViews(tab).Any(view => view.Tab.Dirty || view.Tab.Saving || view.Tab.Loading);

    private bool CanReuseEditor(WorkTab other, FileStamp stamp, TextEncodingKind? readEncoding)
    {
        if (other.Stamp == stamp || HasPendingFileWork(other)) return true;
        // FindSharedFileEditor already matched the decoder. Identical bytes can read back with
        // different line endings after saving a single line, a uniform map or adjacent CR and LF.
        if (other.Stamp is not { } previous || previous.Length != stamp.Length || previous.Sha256 != stamp.Sha256)
            return false;

        // A timestamp-only change must not discard undo/redo. Each view retains its own decoding mode.
        foreach (var (_, peer) in DocumentViews(other))
        {
            var decoded = peer.DecodedSnapshot;
            peer.Stamp = stamp;
            if (peer.ReadEncoding == readEncoding || peer.ReadEncoding == other.Encoding ||
                decoded is { } prior && prior.Stamp.Sha256 == stamp.Sha256 && prior.Encoding == peer.ReadEncoding)
                peer.DecodedSnapshot = (stamp, peer.ReadEncoding);
        }
        return true;
    }

    private void AttachDiskSnapshot(WorkTab tab, TextDocument document, FileStamp stamp, EditorFileFormat format,
        TextEncodingKind? readEncoding)
    {
        // Replacing an editor does not supersede another reader's choice in Recent.
        if (tab.NewerDisk is not { AfterSave: false }) tab.NewerDisk = null;
        tab.Stamp = stamp;
        tab.DiskStatus = null;
        tab.DiskEncoding = format.Encoding;
        tab.Format = format;
        var history = DocumentFormatHistory.For(document, tab.Format);
        if (history.IsSaved is null) history.MarkSaved(history.Current);
        document.UndoStack.MarkAsOriginalFile();
        AttachEditor(tab, document, resetDirtyState: true);
        tab.DecodedSnapshot = (stamp, readEncoding);
    }

    private void AttachEditor(WorkTab tab, string text)
    {
        var document = new TextDocument(text);
        document.UndoStack.MarkAsOriginalFile();
        AttachEditor(tab, document, resetDirtyState: true);
    }

    private void AttachEditor(WorkTab tab, TextDocument document)
    {
        AttachEditor(tab, document, resetDirtyState: false);
    }

    private void AttachEditor(WorkTab tab, TextDocument document, bool resetDirtyState)
    {
        EnsureIdleUnloadTimer();
        // Reuse the scroll viewer: ShowAsync keeps its range until the new page is laid out.
        var previewOffset = tab.DeferredMarkdownOffset;
        var preview = tab.MarkdownPreview;
        // Keep listening across a replacement. WatchEditorFile below reconciles path and settings.
        var replacedView = DetachEditor(tab, keepFileWatch: true) is not null || tab.Log is not null;
        tab.Log?.Close();
        tab.Log = null;
        tab.Recovery = null;
        tab.OpeningPage = false;
        tab.PendingLogOpenCount = false;
        tab.LastWorked = DateTimeOffset.Now;
        var editor = new DocumentEditor
        {
            FontFamily = SelectedFont ?? FocusTheme.DefaultEditorFont,
            FontSize = _fontSize,
            Background = FocusTheme.Editor,
            Foreground = FocusTheme.Text,
            LineNumbersForeground = FocusTheme.Gutter,
            LineNumbersMargin = new Thickness(8, 0, 12, 0),
            WordWrap = _wordWrap,
            ShowLineNumbers = true,
            HorizontalScrollBarVisibility = _wordWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            // Font changes remeasure the height tree for every line of the attached document.
            Document = document
        };
        editor.NumberMargin = GroupedLineNumberMargin.ReplaceExisting(editor);
        // A restored selection is formatted before TextArea.Loaded.
        EditorSelection.Attach(editor.TextArea);
        SelectionAutoScroll.Attach(editor.TextArea);
        EditorCaret.Attach(editor.TextArea);
        var collector = TrackEditorStatistics(editor.TextArea);
        editor.Options.ShowBoxForControlCharacters = true;
        var jsonColorizer = new JsonColorizer();
        editor.TextArea.TextView.LineTransformers.Add(jsonColorizer);
        var logLevels = new LogLevelColorizer();
        editor.TextArea.TextView.LineTransformers.Add(logLevels);
        editor.TextArea.TextView.BackgroundRenderers.Add(logLevels);
        tab.Editor = editor;
        SetSyntax(tab);
        var jsonFolding = new JsonFolding(editor, jsonColorizer);
        tab.JsonFolding = jsonFolding;
        if (resetDirtyState)
        {
            tab.RestoredDirty = false;
            tab.Dirty = false;
        }
        tab.Highlights = new SearchHighlights(editor);
        editor.TextArea.TextView.BackgroundRenderers.Add(tab.Highlights);
        var formatHistory = DocumentFormatHistory.For(document, tab.Format);
        tab.Format = formatHistory.Current;
        void FormatChanged(EditorFileFormat format) => tab.Format = format;
        formatHistory.Changed += FormatChanged;
        tab.JsonErrorMarker = new JsonErrorMarker(editor.TextArea.TextView);
        editor.TextArea.TextView.BackgroundRenderers.Add(tab.JsonErrorMarker);
        var undoStack = document.UndoStack;
        var multiCaret = new MultiCaretEditing(editor.TextArea,
            edits => edits.Sum(edit => (long)edit.Text.Length - edit.Range.Length) <= TextOperations.MaximumEditorCharacters, SetStatus);
        tab.MultiCaret = multiCaret;
        var unbindJsonBrackets = JsonBracketCompletion.Bind(editor.TextArea, jsonColorizer, () => tab.Path is null);

        var warning = new TextBlock
        {
            Foreground = FocusTheme.Danger,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
        };
        var jump = Button(Ui.Text("Перейти к ошибке"), () =>
        {
            if (tab.JsonError is { } error)
            {
                SelectText(tab, error.Offset, 0);
            }
        });
        var disable = Button(Ui.Text("Отключить проверку"), () =>
        {
            tab.JsonValidationRequested = false;
            tab.JsonDisabled = true;
            ScheduleJsonValidation(tab);
        });
        jump.Classes.Add("focus-outline");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(warning);
        actions.Children.Add(jump);
        actions.Children.Add(disable);
        var banner = new Border
        {
            Background = FocusTheme.DangerSurface,
            Padding = new Thickness(10, 5),
            IsVisible = false,
            Child = actions
        };
        tab.JsonBanner = banner;
        tab.JsonMessage = warning;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        var notices = new StackPanel { Children = { banner } };
        notices.SizeChanged += (_, _) => { if (PanelHost.IsVisible) _searchPanel.UpdateHeight(); };
        Grid.SetColumnSpan(notices, 2);
        grid.Children.Add(notices);
        Control? slowNotice = null;
        editor.SlowHighlighting = visible =>
        {
            if (slowNotice is not null) notices.Children.Remove(slowNotice);
            slowNotice = null;
            if (!visible || !ReferenceEquals(tab.Editor, editor)) return;
            slowNotice = SlowHighlightingNotice(
                wait: () =>
                {
                    editor.SlowHighlighting?.Invoke(false);
                    editor.TextArea.Focus();
                },
                skip: () =>
                {
                    if (!ReferenceEquals(tab.Editor, editor)) return;
                    tab.SyntaxHighlightingDisabled = true;
                    editor.SyntaxHighlighting = null;
                    editor.TextArea.Focus();
                });
            notices.Children.Add(slowNotice);
        };
        Grid.SetRow(editor, 2);
        grid.Children.Add(editor);
        var minimap = new DocumentMinimap(editor);
        var minimapDock = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        minimapDock.Children.Add(minimap);
        var verticalScrollBar = new ViewportScrollBar();
        editor.InitialScrollBar = verticalScrollBar;
        Grid.SetColumn(verticalScrollBar, 1);
        minimapDock.Children.Add(verticalScrollBar);
        void AttachViewportScrollBar()
        {
            verticalScrollBar.SetOwner(editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault());
        }
        EventHandler<TemplateAppliedEventArgs> templateApplied = (_, _) => AttachViewportScrollBar();
        EventHandler<VisualTreeAttachmentEventArgs> attached = (_, _) => AttachViewportScrollBar();
        EventHandler<VisualTreeAttachmentEventArgs> detached = (_, _) => verticalScrollBar.SetOwner(null);
        editor.TemplateApplied += templateApplied;
        editor.AttachedToVisualTree += attached;
        editor.DetachedFromVisualTree += detached;
        Grid.SetRow(minimapDock, 2);
        Grid.SetColumn(minimapDock, 1);
        grid.Children.Add(minimapDock);
        grid.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged && editor.IsVisible && tab.EditorLogFilter is null)
                minimapDock.IsVisible = e.NewSize.Width >= DocumentEditor.MinimumWidthWithMinimap;
        };
        tab.Item.Content = grid;
        void UpdateDirtyState()
        {
            if (!ReferenceEquals(tab.Editor, editor)) return;
            var original = tab.Path is not null ? formatHistory.IsSaved ?? undoStack.IsOriginalFile : undoStack.IsOriginalFile;
            var dirty = tab.RestoredDirty || !original;
            if (dirty == tab.Dirty) return;
            tab.Dirty = dirty;
            UpdateTab(tab);
        }
        formatHistory.SavedStateChanged += UpdateDirtyState;
        System.ComponentModel.PropertyChangedEventHandler undoHandler = (_, e) =>
        {
            if (e.PropertyName == nameof(undoStack.IsOriginalFile)) UpdateDirtyState();
        };
        undoStack.PropertyChanged += undoHandler;
        EventHandler textChangedHandler = (_, _) =>
        {
            tab.Revision++;
            tab.ExternalDraftSource = null;
            tab.LastWorked = DateTimeOffset.Now;
            if (MarkdownFormat.DetectByContent(Path.GetExtension(tab.Path))) SetSyntax(tab);
            if (tab.MarkdownPreview is { } preview) Run(() => preview.ShowAsync(document, tab.Format));
            UpdateTab(tab);
            ScheduleJsonValidation(tab, updateFolding: true);
            if (PanelHost.IsVisible && (ReferenceEquals(tab, ActiveTab) || _allTabs.IsChecked == true))
            {
                ScheduleSearch();
            }
        };
        editor.TextChanged += textChangedHandler;
        EventHandler caretHandler = (_, _) =>
        {
            if (ReferenceEquals(tab, ActiveTab))
            {
                tab.EditorNavigationVersion++;
                // A selection made after opening is newer than the initial Recent position.
                if (tab.Path is not null && !tab.Loading && !tab.Closing) tab.LastWorked = DateTimeOffset.Now;
                UpdateEditorPosition(tab, editor);
            }
        };
        editor.TextArea.Caret.PositionChanged += caretHandler;
        editor.TextArea.SelectionChanged += caretHandler;
        bool CanEditClipboard() => !_closing && !tab.Closing && !tab.Loading
            && ReferenceEquals(tab.Editor, editor) && ReferenceEquals(tab, ActiveTab);
        var unbindPaste = EditorClipboard.BindPaste(editor, CanEditClipboard, text =>
        {
            var normalized = NormalizePaste(editor, text);
            return multiCaret.IsActive ? multiCaret.Paste(normalized) : EditorClipboard.PasteText(editor, normalized);
        }, Run, collector);
        void CutLineKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.X || e.KeyModifiers != KeyModifiers.Control
                || editor.IsReadOnly || !editor.IsEnabled || !editor.TextArea.Selection.IsEmpty)
            {
                return;
            }

            e.Handled = true;
            if (MultiCaretEditing.Count(editor.TextArea) > 1)
            {
                return;
            }

            Run(() => EditorClipboard.CutLineAsync(editor, CanEditClipboard));
        }
        editor.TextArea.AddHandler(KeyDownEvent, CutLineKeyDown, RoutingStrategies.Tunnel);

        // AvaloniaEdit caches the formatted colors of the visible text.
        Action redrawForTheme = editor.TextArea.TextView.Redraw;
        FocusTheme.ThemeChanged += redrawForTheme;
        tab.EditorSubscriptions =
        [
            () => FocusTheme.ThemeChanged -= redrawForTheme,
            () => formatHistory.Changed -= FormatChanged,
            () => formatHistory.SavedStateChanged -= UpdateDirtyState,
            () => undoStack.PropertyChanged -= undoHandler,
            () => editor.TextChanged -= textChangedHandler,
            () => editor.TextArea.Caret.PositionChanged -= caretHandler,
            () => editor.TextArea.SelectionChanged -= caretHandler,
            unbindPaste,
            unbindJsonBrackets,
            () => editor.TextArea.TextView.LineTransformers.Remove(jsonColorizer),
            () => editor.TextArea.RemoveHandler(KeyDownEvent, CutLineKeyDown),
            () => editor.TemplateApplied -= templateApplied,
            () => editor.AttachedToVisualTree -= attached,
            () => editor.DetachedFromVisualTree -= detached,
            () => verticalScrollBar.SetOwner(null),
            multiCaret.Dispose
        ];
        tab.Minimap = minimap;
        tab.MinimapDock = minimapDock;
        if (tab.MarkdownButton is not null && (preview is not null || previewOffset.HasValue))
            ShowMarkdownPreview(tab, preview, previewOffset);
        WatchEditorFile(tab);
        UpdateTab(tab);
        ScheduleJsonValidation(tab, updateFolding: true);
        RefreshSearchAfterAttach(tab, replacedView);
    }

    private static Control SlowHighlightingNotice(Action wait, Action skip)
    {
        var message = new TextBlock
        {
            Text = Ui.Text("Подсветка синтаксиса занимает больше 3 секунд."),
            Foreground = FocusTheme.Text,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        var buttons = new WrapPanel
        {
            ItemSpacing = 8, LineSpacing = 5,
            Children =
            {
                FocusButton(Button(Ui.Text("Подождать"), wait)),
                FocusButton(Button(Ui.Text("Открыть без подсветки"), skip), primary: true)
            }
        };
        return new Border
        {
            Background = FocusTheme.Panel,
            Padding = new Thickness(10, 8),
            Child = new StackPanel { Spacing = 6, Children = { message, buttons } }
        };
    }

    private void ShowEditorLevelFilter(WorkTab tab)
    {
        if (tab.Editor is not { Parent: Grid grid } editor || tab.EditorLogFilter is not null) return;
        ShowMarkdownSource(tab);
        void UpdatePosition()
        {
            if (ReferenceEquals(tab, ActiveTab)) UpdateEditorPosition(tab, editor);
        }
        var filter = new EditorLogFilter(grid, editor, tab.MinimapDock, () => CloseEditorLevelFilter(tab), () =>
        {
            UpdatePosition();
            RefreshSearchForLevelFilter(tab);
        });
        filter.TextPositionChanged += UpdatePosition;
        filter.SearchChromeSizeChanged += _searchPanel.UpdateHeight;
        tab.EditorLogFilter = filter;
        _searchPanel.UpdateHeight();
        UpdateLayout();
        filter.PanelControl.Focus();
    }

    private void CloseEditorLevelFilter(WorkTab tab)
    {
        if (tab.EditorLogFilter is not { } filter) return;
        tab.EditorLogFilter = null;
        filter.Dispose();
        _searchPanel.UpdateHeight();
        if (filter.IsFiltering) RefreshSearchForLevelFilter(tab);
        if (ReferenceEquals(tab, ActiveTab) && tab.Editor is { } editor) UpdateEditorPosition(tab, editor);
        if (!_closing && ReferenceEquals(tab, ActiveTab)) tab.Editor?.Focus();
    }

    private static string NormalizePaste(TextEditor editor, string text)
    {
        if (text.Contains('\r'))
        {
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        }
        if (editor.Options.ConvertTabsToSpaces && text.Contains('\t'))
        {
            text = text.Replace("\t", new string(' ', Math.Max(1, editor.Options.IndentationSize)), StringComparison.Ordinal);
        }
        return text;
    }

    private async Task PersistRecoveredPageAsync(WorkTab tab, string text)
    {
        var (tabs, storage) = FindTabWorkspace(tab)
            ?? throw new InvalidOperationException(Ui.Text("Рабочее пространство черновика закрыто."));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        tab.LoadCancellation = source;
        tab.Loading = true;
        tab.Item.Content = LoadingSurface(source, Ui.Text("Сохраняю черновик…"));
        try
        {
            await _workspace.SaveGate.WaitAsync(source.Token);
            try
            {
                if (!ReferenceEquals(FindTabWorkspace(tab)?.Tabs, tabs)) return;
                using var reader = new StringReader(text);
                var saved = CaptureTab(tab) with { UntitledName = ReadUntitledTitle(reader), DraftOffset = 0 };
                saved = await storage.SaveClosedDraftAsync(saved, text, source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(FindTabWorkspace(tab)?.Tabs, tabs)) return;
                tab.Dirty = tab.RestoredDirty = true;
                tab.Revision++;
                AttachPagedDraftEditor(tab, saved, storage.GetDraftPath(saved)!);
            }
            finally { _workspace.SaveGate.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (ReferenceEquals(FindTabWorkspace(tab)?.Tabs, tabs))
            {
                AttachEditor(tab, text);
                tab.RestoredDirty = tab.Dirty = true;
                UpdateTab(tab);
            }
            throw;
        }
        finally
        {
            tab.Loading = false;
            if (ReferenceEquals(tab.LoadCancellation, source)) tab.LoadCancellation = null;
        }
    }

    private static bool IsOversizedEditorText(string text)
    {
        if (text.Length > TextOperations.MaximumEditorCharacters)
        {
            return true;
        }

        var lineLength = 0;
        foreach (var character in text)
        {
            if (character is '\r' or '\n') lineLength = 0;
            else if (++lineLength > OpenedFileText.MaxEditorLineLength) return true;
        }
        return false;
    }

    private string ReadUntitledTitle(TextReader reader)
    {
        var buffer = new char[1600];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = reader.Read(buffer, count, buffer.Length - count);
            if (read == 0) break;
            var newline = buffer.AsSpan(count, read).IndexOfAny('\r', '\n');
            count += newline >= 0 ? newline : read;
            if (newline >= 0) break;
        }
        return LimitUntitledName(new string(buffer, 0, count).Trim());
    }

    private AvaloniaEdit.Document.TextDocument? DetachEditor(WorkTab tab, bool keepFileWatch = false)
    {
        if (!keepFileWatch)
        {
            tab.FileWatch?.Dispose();
            tab.FileWatch = null;
        }
        tab.DecodedSnapshot = null;
        // An idle unload or mode switch preserves the draft. Only an edit invalidates its source.
        CloseEditorLevelFilter(tab);
        tab.DeferredMarkdownOffset = null;
        SetMarkdownAvailable(tab, false);
        if (tab.Editor is not { } editor)
        {
            return null;
        }

        tab.JsonCancellation?.Cancel();
        tab.JsonCancellation = null;
        tab.JsonFolding?.Dispose();
        tab.JsonFolding = null;
        foreach (var unsubscribe in tab.EditorSubscriptions)
        {
            unsubscribe();
        }
        tab.EditorSubscriptions = [];
        if (tab.Highlights is { } highlights)
        {
            editor.TextArea.TextView.BackgroundRenderers.Remove(highlights);
        }
        tab.Highlights = null;
        if (tab.JsonErrorMarker is { } errorMarker)
        {
            editor.TextArea.TextView.BackgroundRenderers.Remove(errorMarker);
            tab.JsonErrorMarker = null;
        }
        tab.Minimap?.Dispose();
        tab.Minimap = null;
        tab.MinimapDock = null;
        var document = editor.Document;
        editor.SyntaxHighlighting = null;
        editor.Document = new TextDocument();
        tab.Editor = null;
        tab.MultiCaret = null;
        tab.JsonBanner = null;
        tab.JsonMessage = null;
        return document;
    }

    private void AttachLog(
        WorkTab tab,
        string path,
        TextEncodingKind? encoding = null,
        LogTabState? state = null,
        string? draftName = null,
        long? draftLineCount = null,
        bool preserveEditorChanges = false,
        ConsoleCapture? console = null,
        LogView.SavedPage? savedPage = null,
        LogReadPreference? originalLogRead = null)
    {
        var log = new LogView(path, encoding, state ?? new LogTabState(AutoRefresh: tab.AutoRefresh),
            draftName, draftLineCount, console, savedPage,
            recordSearch: (options, series) => RecordSearch(tab, options, series),
            showSearchHistory: (input, regex, matchCase, word, startNewSeries) =>
                Run(() => ShowSearchHistoryAsync(tab, input, regex, matchCase, word, startNewSeries)))
        {
            WordWrap = state?.WordWrap ?? _wordWrap,
            OriginalLogRead = originalLogRead,
            CanRestorePageFocus = view => !_closing && !_closed && !tab.Closing && ReferenceEquals(ActiveTab?.Log, view),
            WindowNavigationVersion = () => _navigationVersion,
            PreserveExternalPageEdit = text => PreservePageDraft(tab, text),
            AllowPreserveExternalPageEdit = () => Settings.CreateDraftOnExternalRefresh,
            CanOfferProtectedPageSave = CanOfferProtectedSave,
            SaveProtectedPage = ConfirmElevatedPageSaveAsync,
            RecordSavedPageAsync = draftName is null && console is null ? () => RecordRecentAsync(tab, afterSave: true) : null
        };
        var replacedEditor = tab.Editor is not null;
        var restoreFocus = tab.Editor?.IsKeyboardFocusWithin == true || tab.MarkdownPreview?.IsKeyboardFocusWithin == true;
        tab.Log?.Close();
        if (preserveEditorChanges)
        {
            PreserveEditorDraft(tab, CaptureTab(tab));
            tab.RestoredDirty = tab.Dirty = false;
            tab.DiskStatus = null;
            tab.Revision++;
        }
        else _ = DetachEditor(tab);
        log.SetFont(SelectedFont, _fontSize);
        tab.Log = log;
        if (console is not null) tab.IsTransient = true;
        else log.AddHandler(TextBox.CopyingToClipboardEvent, CountLogCopy);
        if (_closing || tab.Closing) log.SetWindowCloseInputBlocked(true);
        if (draftName is null)
        {
            tab.NewerDisk = null;
            tab.Encoding = log.DetectedEncoding;
            if (encoding is not null) tab.DiskEncoding = encoding;
        }
        tab.OpeningPage = !log.InitialPageLoad.IsCompleted;
        if (tab.OpeningPage)
        {
            Run(async () =>
            {
                try { await log.InitialPageLoad; }
                finally { if (ReferenceEquals(tab.Log, log)) tab.OpeningPage = false; }
            });
        }
        log.StatusChanged += status =>
        {
            if (ReferenceEquals(tab, ActiveTab) && ReferenceEquals(tab.Log, log))
            {
                SetStatus(status.Length == 0 ? tab.Path : status);
            }
        };
        log.TextPositionChanged += () =>
        {
            if (tab.Path is null && ReferenceEquals(tab.Log, log)) UpdateDraftLineCount(tab);
            if (ReferenceEquals(tab, ActiveTab) && ReferenceEquals(tab.Log, log))
            {
                RefreshToolbar(tab);
                UpdateLogPosition(tab);
            }
        };
        log.SearchLevelsChanged += () =>
        {
            if (ReferenceEquals(tab.Log, log)) RefreshSearchForLevelFilter(tab);
        };
        log.SearchNavigationRequested += () =>
        {
            if (ReferenceEquals(tab.Log, log)) _navigationVersion++;
        };
        tab.Item.Content = log;
        UpdateTab(tab);
        if (tab.PendingLogOpenCount) Run(() => CountOpenedFileAsync(tab));
        if (replacedEditor) RefreshSearchAfterAttach(tab, replacedEditor: true);
        if (restoreFocus) QueueEditorFocus(tab, null);
    }

    private async Task ReloadAsync(WorkTab tab, TextEncodingKind? encoding = null)
    {
        if (tab.Path is not { } path || tab.Saving || tab.Closing)
        {
            return;
        }

        if (tab.Dirty)
        {
            throw new InvalidOperationException(Ui.Text("Сначала сохраните изменения."));
        }

        if (tab.Log is { } log)
        {
            if (log.HasPendingEdit) throw new IOException(Ui.Text("Сохраните или отмените правки страницы."));
            if (tab.Recovery is null)
            {
                tab.AutoDetectEncoding = encoding is null;
                AttachLog(tab, path, encoding, log.CaptureState() with { Encoding = encoding });
            }
            return;
        }

        if (tab.Editor is { } editor)
        {
            using var input = new EditorRestoreInput();
            var read = input.ReadAsync(path, encoding, CheckEditorHistory(path), _lifetime.Token, useBlocks: true);
            if (await ApplyEditorReloadAsync(tab, editor, read, autoDetectEncoding: encoding is null))
                tab.EditorEvidence = input.Evidence;
        }
    }

    private Task<bool> ApplyEditorReloadAsync(WorkTab tab, TextEditor editor, Task<OpenedFileText> read,
        bool autoDetectEncoding) => ApplyEditorReadAsync(tab, editor, read, autoDetectEncoding, restore: null);

    private async Task<bool> ApplyEditorReadAsync(WorkTab tab, TextEditor editor, Task<OpenedFileText> read,
        bool autoDetectEncoding, (SessionTab Saved, long NavigationVersion)? restore)
    {
        var revision = tab.Revision;
        var recentVersion = tab.RecentVersion;
        var path = tab.Path;
        var loaded = await read;
        if (path is null || !CanApply()) return false;
        // Restoring a bookmark is not a request to discard undo on identical bytes.
        var keepDocument = restore is not null && tab.Encoding == loaded.Format.Encoding
            && tab.Stamp?.Sha256 == loaded.Stamp.Sha256;
        var prepared = !keepDocument && loaded.Length >= BackgroundDocumentLength
            ? await loaded.BuildDocumentAsync(Thread.CurrentThread, _lifetime.Token) : null;
        var matches = await loaded.MatchesFileAsync(path, _lifetime.Token);
        if (!CanApply()) return false;
        if (tab.Dirty || tab.Revision != revision)
        {
            if (ReferenceEquals(tab, ActiveTab))
            {
                SetStatus(Ui.Text("Перечитывание отменено: документ изменён."));
            }
            return false;
        }

        if (!matches) throw new IOException(Ui.Text("Файл изменился во время чтения."));
        // Replacement restores the live view and can itself raise caret events.
        // Decide before reattaching whether the closed bookmark is still current.
        var bookmark = restore?.NavigationVersion == tab.EditorNavigationVersion ? restore?.Saved : null;
        if (keepDocument)
        {
            if (!CanReuseEditor(tab, loaded.Stamp, autoDetectEncoding ? null : loaded.Format.Encoding)) return false;
            tab.DiskEncoding = loaded.Format.Encoding;
        }
        else
        {
            ReplaceEditorFromDisk(tab, editor, prepared ?? new TextDocument(loaded.Text), loaded.Stamp, loaded.Format,
                autoDetectEncoding ? null : loaded.Format.Encoding, loaded.MatchesAutoDetection);
        }
        // Only an explicit reload that is still the latest choice can reclaim the entry on close.
        if (restore is null && recentVersion == tab.RecentVersion) tab.NewerDisk = null;
        tab.AutoDetectEncoding = autoDetectEncoding;
        if (tab.Stamp == loaded.Stamp) tab.DecodedSnapshot = (loaded.Stamp, tab.ReadEncoding);
        foreach (var (_, view) in DocumentViews(tab))
        {
            // A read already in flight belongs to the old editor and will be ignored.
            if (view.FileWatch is { Pending: not null } watch) watch.Schedule(force: true);
        }

        if (bookmark is not null) RestoreEditorView(tab, bookmark);
        return true;

        bool CanApply() => !_closed && !tab.Closing && _tabs.TryGetValue(tab.Id, out var current)
            && ReferenceEquals(tab, current) && ReferenceEquals(tab.Editor, editor) && SamePath(tab.Path, path)
            && !DocumentViews(tab).Any(view => view.Tab.Saving);
    }

    // A forced decoder can still accept the file after its BOM changes or disappears.
    private static bool CanShareDecodedText(WorkTab tab, EditorFileFormat format, bool matchesAutoDetection) =>
        tab.ReadEncoding is { } requested ? requested == format.Encoding : matchesAutoDetection;

    private void ReplaceEditorFromDisk(WorkTab tab, TextEditor editor, TextDocument snapshot, FileStamp stamp,
        EditorFileFormat format, TextEncodingKind? readEncoding, bool matchesAutoDetection, bool autoRefresh = false,
        bool draftPreserved = false)
    {
        var original = DocumentViews(tab);
        if (autoRefresh && !Settings.CreateDraftOnExternalRefresh
            && (tab.Dirty || HasUndoableLocalEdit(tab, editor)))
        {
            var refreshViews = original.Length > 1
                ? original.Where(view => ReferenceEquals(view.Tab, tab)
                    || CanShareDecodedText(view.Tab, format, matchesAutoDetection)).ToArray()
                : original;
            var savedViews = refreshViews.Select(view =>
                (view.Owner, view.Tab, State: view.Owner.CaptureTab(view.Tab, includeEndings: false))).ToArray();
            // The refresh notice promises Ctrl+Z, which requires an editable view.
            foreach (var (owner, viewTab, _) in savedViews)
            {
                if (viewTab.MarkdownPreview is null) continue;
                owner.ShowMarkdownSource(viewTab);
                // Closing the old window can already have cleared focus in the new one.
                owner.QueueTabFocus(viewTab, null, () => viewTab.Editor?.TextArea);
            }
            var hadFocus = editor.IsKeyboardFocusWithin;
            if (refreshViews.Length != original.Length)
            {
                var replacement = new TextDocument(editor.Document.CreateSnapshot());
                foreach (var (owner, viewTab, _) in savedViews) owner.AttachEditor(viewTab, replacement);
                editor = tab.Editor!;
            }
            ApplyUndoableDiskRefresh(tab, editor, savedViews, snapshot, stamp, format, readEncoding, hadFocus);
            return;
        }
        var views = original;
        if (original.Length > 1)
        {
            views = !autoRefresh && format.Encoding != tab.Encoding
                ? [(this, tab)]
                : original.Where(view => ReferenceEquals(view.Tab, tab)
                    || CanShareDecodedText(view.Tab, format, matchesAutoDetection)).ToArray();
        }
        string? diskStatus = null;
        WorkTab? createdDraft = null;
        if (autoRefresh && tab.Dirty)
        {
            // Incompatible decoders refresh independently. Reuse a draft only while
            // both it and the exact shared revision it preserved are still unchanged.
            if (!draftPreserved)
            {
                var split = views.Length != original.Length;
                var document = split ? new TextDocument(editor.Document.CreateSnapshot()) : editor.Document;
                var draft = AddExternalDraft(tab, document);
                if (split) draft.ExternalDraftSource = new(editor.Document.Version);
                RestoreEditorView(draft, CaptureTab(tab, includeEndings: false));
                createdDraft = draft;
            }
            diskStatus = ExternalDraftStatus;
        }
        // Views can split after a BOM change even when their effective encoding stays the same.
        if (FindSharedFileEditor(tab, format.Encoding, matchesAutoDetection, stamp, replacing: editor.Document) is { } other)
        {
            if (CanReuseEditor(other, stamp, readEncoding))
            {
                foreach (var (owner, peer) in views)
                {
                    owner.ReplaceEditorView(peer, () => owner.ShareFileEditor(peer, other), diskStatus);
                    if (peer.Stamp != stamp) peer.FileWatch?.Schedule(force: true);
                    else peer.DecodedSnapshot = (stamp, peer.ReadEncoding);
                }
                if (createdDraft is not null) AnnounceDraftTransfer(tab, createdDraft);
                return;
            }

            // A clean shared document may be stale even with all file watchers disabled.
            views = [.. views, .. DocumentViews(other).Where(view =>
                CanShareDecodedText(view.Tab, format, matchesAutoDetection))];
        }
        foreach (var (owner, viewTab) in views)
            owner.ReplaceDiskView(viewTab, snapshot, stamp, format,
                ReferenceEquals(viewTab, tab) ? readEncoding : viewTab.ReadEncoding, diskStatus);
        if (createdDraft is not null) AnnounceDraftTransfer(tab, createdDraft);
    }

    private static bool HasUndoableLocalEdit(WorkTab tab, TextEditor editor) =>
        DocumentFormatHistory.For(editor.Document, tab.Format).HasUndoableLocalEdit
        && editor.Document.UndoStack.CanUndo;

    private void ApplyUndoableDiskRefresh(WorkTab tab, TextEditor editor,
        (MainWindow Owner, WorkTab Tab, SessionTab State)[] savedViews, TextDocument snapshot, FileStamp stamp,
        EditorFileFormat format, TextEncodingKind? readEncoding, bool hadFocus)
    {
        var document = editor.Document;
        var history = DocumentFormatHistory.For(document, tab.Format);
        foreach (var view in savedViews) view.Tab.RestoredDirty = false;
        tab.Revision++;
        history.Restore(snapshot.CreateSnapshot(0, snapshot.TextLength), format);
        history.MarkSaved(format);
        history.HasUndoableLocalEdit = true;
        foreach (var (owner, viewTab, state) in savedViews)
        {
            viewTab.Stamp = stamp;
            viewTab.DiskEncoding = format.Encoding;
            viewTab.Format = history.Current;
            viewTab.DecodedSnapshot = (stamp, ReferenceEquals(viewTab, tab) ? readEncoding : viewTab.ReadEncoding);
            viewTab.DiskStatus = ExternalUndoStatus;
            viewTab.RestoredDirty = false;
            RestoreEditorView(viewTab, state);
            owner.UpdateTab(viewTab);
            owner.RefreshSearchAfterAttach(viewTab, replacedEditor: true);
        }
        if (ReferenceEquals(tab, ActiveTab) && hadFocus) editor.Focus();
        AnnounceUndoableRefresh(tab);
    }

    private void ReplaceDiskView(WorkTab tab, TextDocument snapshot, FileStamp stamp, EditorFileFormat format,
        TextEncodingKind? readEncoding, string? diskStatus) =>
        ReplaceEditorView(tab, () => AttachDiskSnapshot(tab, snapshot, stamp, format, readEncoding), diskStatus);

    private void ReplaceEditorView(WorkTab tab, Action replace, string? diskStatus)
    {
        var view = CaptureTab(tab, includeEndings: false);
        var hadFocus = tab.Editor?.IsKeyboardFocusWithin == true;
        var previewFocused = tab.MarkdownPreview?.IsKeyboardFocusWithin == true;
        tab.Revision++;
        replace();
        if (diskStatus is not null) tab.DiskStatus = diskStatus;
        RestoreEditorView(tab, view);
        if (!ReferenceEquals(tab, ActiveTab)) return;
        if (previewFocused) QueueEditorFocus(tab, null);
        else if (hadFocus) tab.Editor?.Focus();
        if (tab.DiskStatus is null) SetStatus(Ui.Text("Файл перечитан."));
        else UpdateStatus(tab);
    }

    private async Task SaveAsync(bool saveAs = false)
    {
        if (ActiveTab is not { } tab || tab.Saving || tab.Closing)
        {
            return;
        }
        if (tab.Log is { IsReadOnly: false } log && !saveAs)
        {
            await log.SavePageEditAsync();
            return;
        }
        if (tab.Editor is not { } editor || DocumentViews(tab).Any(view => view.Tab.Saving)) return;
        tab.Saving = true;
        try { await SaveEditorAsync(tab, editor, saveAs); }
        finally { tab.Saving = false; }
    }

    private async Task SaveEditorAsync(WorkTab tab, TextEditor editor, bool saveAs)
    {
        var path = tab.Path;
        FileStamp? expected = tab.Stamp;
        if (saveAs || path is null)
        {
            using var item = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Ui.Text("Сохранить документ"),
                SuggestedFileName = path is null ? Ui.Text("текст.txt") : Path.GetFileName(path),
                FileTypeChoices = [TextFiles, FilePickerFileTypes.All]
            });
            var target = item?.TryGetLocalPath();
            if (target is null)
            {
                return;
            }

            EncryptedTabFile.EnsurePlaintextTarget(target);
            if (!SamePath(path, target) || expected is null)
            {
                expected = File.Exists(target) ? await DocumentFiles.GetStampAsync(target, _lifetime.Token) : null;
            }
            path = target;
        }
        else EncryptedTabFile.EnsurePlaintextTarget(path);

        path = Path.GetFullPath(path);
        var changedPath = !SamePath(tab.Path, path);
        if (changedPath && FileViews(path).Any(view => !ReferenceEquals(view.Tab, tab)))
        {
            throw new IOException(Ui.Text("Этот файл уже открыт в другой вкладке."));
        }

        // The file picker and the stamp check both yield. A detached editor has an empty document.
        if (!ReferenceEquals(tab.Editor, editor)) return;
        var savedText = editor.Document.CreateSnapshot(0, editor.Document.TextLength);
        var revision = tab.Revision;
        var format = tab.Format;
        TextEncodingKind? diskEncoding = changedPath ? null : tab.DiskEncoding ?? tab.Encoding;
        var iconPosition = expected is null ? null : await DesktopIconPosition.CaptureAsync(path, _lifetime.Token);
        var preSaveVersionWarning = expected is null ? null : await CaptureVersionAsync(path, diskEncoding, expected);
        FileStamp stamp;
        SavedFileRevision? savedRevision = null;
        void CaptureStage(string staged, FileStamp candidate)
        {
            try { savedRevision = LogView.CaptureSavedRevision(staged, candidate); }
            catch (Exception error) when (IsUserError(error)) { /* Optional evidence, not a failed save. */ }
        }

        var validUtf8 = false;
        try
        {
            if (savedText.TextLength >= 64 * 1024)
            {
                using var reader = savedText.CreateReader();
                (stamp, validUtf8) = await DocumentFiles.SaveSnapshotAsync(path, reader, format.Encoding, format.Ending,
                    expected, format.MixedEndings, _lifetime.Token, CaptureStage);
            }
            else
            {
                var bytes = DocumentFiles.Encode(savedText.Text, format.Encoding, format.Ending,
                    format.MixedEndings?.ToImmutableArray() ?? default);
                stamp = await DocumentFiles.SaveBytesAsync(path, bytes, expected, _lifetime.Token, captureStage: CaptureStage);
            }
        }
        catch (Exception error) when (DocumentFiles.IsWriteAccessDenied(error)
            && savedText.TextLength <= DocumentFiles.MaximumDocumentBytes && CanOfferProtectedSave(path))
        {
            if (DocumentFiles.IsReadOnlyFile(path)) throw DocumentFiles.ReadOnlyFileError();
            var elevated = await ConfirmElevatedSaveAsync(tab, path, savedText, format, expected, revision);
            if (elevated is null) return;
            (stamp, savedRevision) = elevated.Value;
        }
        var views = DocumentViews(tab);
        if (changedPath)
        {
            tab.JsonValidationRequested = false;
            tab.SyntaxHighlightingDisabled = false;
        }
        if (changedPath && views.Length > 1)
        {
            // Save As gives this view a distinct file identity. Keep the old views and their undo state.
            var previous = CaptureTab(tab);
            var copy = new TextDocument(editor.Document.CreateSnapshot());
            tab.Path = path;
            AttachEditor(tab, copy);
            RestoreEditorView(tab, previous);
            editor = tab.Editor!;
        }
        tab.Path = path;
        tab.DraftOriginName = null;
        SetSyntax(tab);
        if (changedPath)
        {
            ScheduleJsonValidation(tab, updateFolding: true);
        }
        tab.Stamp = stamp;
        WatchEditorFile(tab);
        if (iconPosition is not null)
        {
            _ = iconPosition.RestoreAsync(path, stamp);
        }
        tab.LastWorked = DateTimeOffset.Now;
        var savedViews = changedPath ? [(this, tab)] : views;
        var history = DocumentFormatHistory.For(editor.Document, tab.Format);
        var textIsCurrent = tab.Revision == revision;
        history.MarkSaved(savedText, format, textIsCurrent);
        history.HasUndoableLocalEdit = false;
        foreach (var (owner, savedTab) in savedViews)
        {
            savedTab.Stamp = stamp;
            savedTab.EditorEvidence = new(stamp, savedRevision);
            savedTab.DiskEncoding = format.Encoding;
            // Strict UTF-8 output without NUL can be verified by hash on our own watcher event.
            if (validUtf8) savedTab.DecodedSnapshot = (stamp, savedTab.ReadEncoding);
            savedTab.DiskStatus = null;
            savedTab.RestoredDirty = false;
            savedTab.Dirty = history.IsSaved != true;
            owner.UpdateTab(savedTab);
        }
        if (textIsCurrent) editor.Document.UndoStack.MarkAsOriginalFile();
        var recentWarning = await RecordRecentAsync(tab, afterSave: true, savedRevision: savedRevision);
        var postSaveVersionWarning = await CaptureVersionAsync(path, format.Encoding, stamp);
        var versionWarning = preSaveVersionWarning ?? postSaveVersionWarning;
        var status = Ui.Format($"Сохранено · {path}");
        // The language may have changed in another window while the writes were in progress.
        if (versionWarning is not null)
            status = Ui.Combine(status, Ui.Format($". Версию не удалось записать: {Ui.TranslateLabel(versionWarning)}"));
        if (recentWarning is not null) status = Ui.Combine(status, ". ", Ui.TranslateLabel(recentWarning));
        SetStatus(status);
    }

    private async Task<bool> ResolvePendingPageAsync(WorkTab tab)
    {
        if (tab.Log is not { HasPendingEdit: true } log) return true;
        if (log.IsWritingPage) return false;
        if (tab.Recovery is null)
        {
            var body = DialogPanel(new TextBlock { Text = Ui.Format($"Сохранить изменения страницы в файле «{Path.GetFileName(tab.Path)}»?") });
            var dialog = Dialog(Ui.Text("Изменения страницы"), body);
            var cancel = FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close()));
            cancel.IsCancel = true;
            body.Children.Add(Row(cancel, Button(Ui.Text("Без сохранения"), () => dialog.Close(false)),
                Button(Ui.Text("Сохранить"), () => dialog.Close(true))));
            var save = await dialog.ShowDialog<bool?>(this);
            if (save is null) return false;
            if (save == false)
            {
                log.DiscardPageEdits();
                return true;
            }
        }
        await log.SavePageEditAsync();
        return tab.Log?.HasPendingEdit != true;
    }

    private async Task ToggleLogModeAsync(WorkTab tab)
    {
        if (_closing || _workspaceSwitchPending || tab.Saving || tab.Closing || tab.Loading || tab.CheckingSession) return;
        if (tab.Console is { } capture)
        {
            ToggleConsoleLogMode(tab, capture);
            return;
        }
        if (tab.Deferred is not null) await ActivateDeferredAsync(tab);
        if (tab.Deferred is not null || !_tabs.ContainsKey(tab.Id) || tab.Loading) return;
        tab.Loading = true;
        var editor = tab.Editor;
        var storage = SessionStorage;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        tab.LoadCancellation = source;
        try
        {
            if (editor is not null)
            {
                if (tab.Path is { } path && !tab.Dirty)
                {
                    var encoding = tab.ReadEncoding;
                    AttachLog(tab, path, encoding, new LogTabState(encoding, WordWrap: _wordWrap, AutoRefresh: tab.AutoRefresh));
                }
                else
                {
                    var snapshot = editor.Document.CreateSnapshot();
                    var revision = tab.Revision;
                    var saved = CaptureTab(tab) with { DraftLogMode = true, DraftOffset = 0 };
                    await _workspace.SaveGate.WaitAsync(source.Token);
                    try
                    {
                        saved = await storage.SaveClosedDraftAsync(saved, snapshot.CreateReader, source.Token);
                        source.Token.ThrowIfCancellationRequested();
                        if (!IsCurrent() || !ReferenceEquals(tab.Editor, editor)) return;
                        if (revision != tab.Revision)
                        {
                            SetStatus(Ui.Text("Текст изменился во время переключения. Повторите команду."));
                            return;
                        }
                        AttachPagedDraftEditor(tab, saved, storage.GetDraftPath(saved)!);
                    }
                    finally { _workspace.SaveGate.Release(); }
                }
            }
            else if (tab.Log is { } previous)
            {
                await previous.InitialPageLoad;
                if (!IsCurrent() || !await ResolvePendingPageAsync(tab) || !IsCurrent()) return;
                var log = tab.Log!;
                if (tab.Recovery is { } recovery)
                {
                    // Very large streamed drafts can also switch between reading and editing by page.
                    if (log.FileLength > DocumentFiles.MaximumDocumentBytes)
                    {
                        AttachPagedDraftEditor(tab, recovery with { DraftLogMode = log.EditsPagesByDefault, DraftOffset = log.CurrentOffset },
                            storage.GetDraftPath(recovery)!, focus: true);
                    }
                    else
                    {
                        var text = await storage.LoadDraftAsync(recovery, source.Token, fullEditor: true) ?? "";
                        if (!IsCurrent() || !ReferenceEquals(tab.Log, log)) return;
                        AttachEditor(tab, text);
                        tab.RestoredDirty = tab.Dirty = text.Length != 0 || tab.Path is not null;
                        RestoreEditorView(tab, recovery);
                    }
                }
                else if (tab.Path is { } path)
                {
                    if (log.EditsPagesByDefault || new FileInfo(path).Length > DocumentFiles.MaximumDocumentBytes)
                    {
                        var encoding = tab.ReadEncoding;
                        AttachLog(tab, path, encoding, log.CaptureState() with { Encoding = encoding, EditPages = !log.EditsPagesByDefault },
                            originalLogRead: log.OriginalLogRead);
                    }
                    else
                    {
                        if (!log.TryBeginModeSwitch()) return;
                        try
                        {
                            var encoding = tab.ReadEncoding;
                            using var input = new EditorRestoreInput();
                            var loaded = await input.ReadAsync(path, encoding, CheckEditorHistory(path), source.Token);
                            if (!IsCurrent() || !ReferenceEquals(tab.Log, log)) return;
                            await AttachOpenedEditorAsync(tab, loaded, encoding, source.Token, prepared: null, evidence: input.Evidence);
                        }
                        finally
                        {
                            if (ReferenceEquals(tab.Log, log)) log.EndModeSwitch();
                        }
                    }
                }
            }
            if (!IsCurrent()) return;
            UpdateTab(tab);
            if (ReferenceEquals(tab, ActiveTab)) tab.Editor?.Focus();
            await SaveSessionAsync();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(tab.LoadCancellation, source)) tab.LoadCancellation = null;
            tab.Loading = false;
        }

        bool IsCurrent() => !_closing && !_closed && !tab.Closing && _tabs.ContainsKey(tab.Id)
            && ReferenceEquals(SessionStorage, storage) && !source.IsCancellationRequested;
    }

    private Task CloseTabAsync(WorkTab tab) => _closingTabBatch ? Task.CompletedTask : TryCloseTabAsync(tab);

    private async Task<bool> TryCloseTabAsync(WorkTab tab)
    {
        if (_closing || _closed || _workspaceSwitchPending || !IsOpenTab(tab)
            || _confirmingTabClose || tab.Closing || tab.CheckingSession)
        {
            return false;
        }

        // A restoring draft can become dirty while the close waits to record its history.
        if (tab is { Loading: true, Deferred.DraftRef: not null })
        {
            SetStatus(Ui.Text("Дождитесь восстановления черновика и повторите закрытие."));
            return false;
        }

        if (tab.Saving || tab.Log?.IsWritingPage == true)
        {
            Select(tab);
            SetStatus(Ui.Text("Завершите сохранение или отмените правки страницы перед закрытием."));
            return false;
        }

        tab.Closing = true;
        var editor = tab.Editor;
        var focusNeighbor = ReferenceEquals(tab, ActiveTab)
            && (editor?.TextArea.IsKeyboardFocusWithin == true || tab.MarkdownPreview?.IsKeyboardFocusWithin == true
                || tab.Log?.VisiblePageEditor?.TextArea.IsKeyboardFocusWithin == true)
            ? CaptureEditorFocusRequest() : null;
        var editorWasEnabled = editor?.IsEnabled == true;
        if (editor is not null) editor.IsEnabled = false;
        tab.Log?.SetWindowCloseInputBlocked(true);
        try
        {
            if (!await ResolvePendingPageAsync(tab)) return false;
            if (tab is { Dirty: true, Path: { } path, Recovery: null })
            {
                var body = DialogPanel(new TextBlock
                {
                    Text = Ui.Format($"Вкладка «{Path.GetFileName(path)}» содержит несохранённый текст."),
                    TextWrapping = TextWrapping.Wrap
                });
                var dialog = Dialog(Ui.Text("Закрыть без сохранения?"), body);
                var cancel = FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close(false)));
                cancel.IsCancel = true;
                var discard = Button(Ui.Text("Закрыть"), () => dialog.Close(true));
                discard.Classes.Add("focus-danger");
                body.Children.Add(Row(cancel, discard));
                _confirmingTabClose = true;
                try
                {
                    if (!await dialog.ShowDialog<bool>(this))
                    {
                        return false;
                    }
                }
                finally
                {
                    _confirmingTabClose = false;
                }
            }

            if (!IsOpenTab(tab) || _closing || _closed) return false;

            var closed = await RememberClosedAsync(tab);
            var recentWarning = await RecordRecentAsync(tab, closed: closed);
            if (!IsOpenTab(tab) || _closing || _closed) return false;

            var tabs = tab.Group.Tabs;
            var wasActive = ReferenceEquals(tab, ActiveTab);
            if (ReferenceEquals(tabs.SelectedItem, tab.Item) && tabs.Items.Count > 1)
            {
                var index = tabs.SelectedIndex;
                tabs.SelectedIndex = index > 0 ? index - 1 : 1;
            }

            RemoveTab(tab);
            if (wasActive && ActiveTab is { } next) focusNeighbor?.Invoke(next);
            if (_tabs.Count == 0)
            {
                await ShowHomeAsync();
            }
            if (recentWarning is not null) SetStatus(recentWarning);
            return true;
        }
        finally
        {
            tab.Closing = false;
            if (!_closing)
            {
                tab.Log?.SetWindowCloseInputBlocked(false);
                if (ReferenceEquals(tab.Editor, editor) && editor is not null)
                    editor.IsEnabled = editorWasEnabled;
            }
        }
    }

    private void RemoveTab(WorkTab tab, Dictionary<long, WorkTab>? tabs = null)
    {
        tabs ??= _tabs;
        ForgetSearchTab(tab);
        tab.JsonCancellation?.Cancel();
        ReleaseTabContents(tab);
        tabs.Remove(tab.Id);
        tab.Group.Tabs.Items.Remove(tab.Item);
        if (ReferenceEquals(tabs, _tabs) && ReferenceEquals(_active, tab.Group) && SelectedIn(_active) is { } next)
        {
            ActivateTab(next);
        }
    }

    private static bool HasDocumentFocus(WorkTab tab) =>
        ToolbarEditor(tab)?.IsKeyboardFocusWithin == true || tab.Log?.VisibleLogText.IsFocused == true
        || tab.MarkdownPreview?.IsKeyboardFocusWithin == true;

    private void Select(WorkTab tab)
    {
        // A visible peer can retain focus even if Tab reached its search without activating it.
        var focused = FocusManager?.GetFocusedElement();
        var moveFocus = !tab.Group.View.IsKeyboardFocusWithin &&
            ((ActiveTab is { } previous && HasDocumentFocus(previous))
             || (focused as Visual)?.FindAncestorOfType<LogView>()?.HasLocalNavigationFocus == true);
        if (_home)
        {
            ShowGroups();
        }

        _active = tab.Group;
        tab.Group.Tabs.SelectedItem = tab.Item;
        ActivateTab(tab);
        if (moveFocus && focused is not null)
            QueueTabFocus(tab, focused, () => tab.MarkdownPreview ?? (Control?)ToolbarEditor(tab)?.TextArea ?? tab.Log?.VisibleLogText);
    }

    private Action<WorkTab> CaptureEditorFocusRequest()
    {
        var previouslyFocused = FocusManager?.GetFocusedElement();
        return tab => QueueEditorFocus(tab, previouslyFocused);
    }

    private void QueueEditorFocus(WorkTab tab, IInputElement? previouslyFocused)
    {
        if (tab.Editor is { } editor)
            QueueTabFocus(tab, previouslyFocused, () => ReferenceEquals(tab.Editor, editor)
                ? (Control?)tab.MarkdownPreview ?? editor.TextArea : null);
        else if (tab.Log is { EditsPagesByDefault: true } log)
            Run(async () =>
            {
                await log.InitialPageLoad;
                QueueTabFocus(tab, previouslyFocused, () => ReferenceEquals(tab.Log, log) ? log.VisiblePageEditor?.TextArea : null);
            });
    }

    private void QueueTabFocus(WorkTab tab, IInputElement? previouslyFocused, Func<Control?> focusTarget)
    {
        // Let the selected tab's content attach before moving focus.
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || _closed || !IsActive || tab.Closing || !ReferenceEquals(tab, ActiveTab)) return;
            var focused = FocusManager?.GetFocusedElement();
            // Async loading must not take focus back from a control the user moved to.
            if ((focused is null || ReferenceEquals(focused, this)
                || ReferenceEquals(focused, previouslyFocused) || ReferenceEquals(focused, tab.Item))
                && focusTarget() is { IsEffectivelyVisible: true } target)
                target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void SelectText(WorkTab tab, int offset, int count, bool focusEditor = true, TextEditor? searchEditor = null)
    {
        ShowMarkdownSource(tab);
        if (searchEditor is null && tab.EditorLogFilter?.IsFiltering == true) CloseEditorLevelFilter(tab);
        if (focusEditor)
        {
            Select(tab);
            // Only explicit navigation should uncover a match behind command history.
            if (searchEditor is not null) tab.Shell?.RevealOutput();
        }
        if ((searchEditor ?? tab.SearchEditor) is not { } editor)
        {
            return;
        }

        offset = Math.Clamp(offset, 0, editor.Document.TextLength);
        count = Math.Clamp(count, 0, editor.Document.TextLength - offset);
        if (ReferenceEquals(tab.Editor, editor)) tab.JsonFolding?.Reveal(offset);
        editor.Select(offset, count);
        if (searchEditor is null)
            editor.ScrollToLine(editor.Document.GetLineByOffset(offset).LineNumber);
        else ScrollToSearchHit(editor, offset);
        if (!focusEditor) return;
        if (tab.Shell is not null) editor.TextArea.Focus();
        else editor.Focus();
    }

    private static void ScrollToSearchHit(TextEditor editor, int offset)
    {
        // Reveal both ends. Scrolling only to the caret can hide the match on Shift+F3.
        var location = editor.Document.GetLocation(offset);
        editor.ScrollTo(location.Line, location.Column);
        editor.TextArea.TextView.EnsureVisualLines();
        editor.TextArea.Caret.BringCaretToView();
    }

    private static Control LoadingSurface(CancellationTokenSource source, string message)
    {
        var content = new StackPanel { Margin = new Thickness(18), Spacing = 8 };
        content.Children.Add(new TextBlock { Text = message });
        content.Children.Add(Button(Ui.Text("Отменить загрузку"), source.Cancel));
        return content;
    }

    private void UpdateTab(WorkTab tab)
    {
        UpdateTabHeader(tab);
        if (ReferenceEquals(tab, ActiveTab)) UpdateStatus(tab);
    }

    private void UpdateTabHeader(WorkTab tab)
    {
        var title = tab.CustomTitle ?? (tab.Path is { } path ? Path.GetFileName(path) : DisplayUntitledName(UntitledName(tab)));
        UpdateDraftLineCount(tab);
        tab.Label.Text = title;
        var draftFromFile = tab.DraftOriginName is not null;
        tab.Item.Classes.Set("draft-tab", draftFromFile);
        tab.Label.FontWeight = draftFromFile ? FontWeight.SemiBold : FontWeight.Normal;
        tab.RefreshHeaderMark();
        tab.PinMark.IsVisible = tab.IsPinned;
        AutomationProperties.SetName(tab.Item, title + (tab.IsPinned ? Ui.Text(", закреплено") : "") + (tab.Dirty ? Ui.Text(", изменено") : ""));
        ToolTip.SetTip(tab.Label, tab.Path ?? title);
    }

    private void UpdateDraftLineCount(WorkTab tab)
    {
        var count = tab.Editor?.Document.LineCount ?? tab.Log?.DisplayLineCount ?? tab.Deferred?.LineCount;
        tab.LineCountLabel.IsVisible = Settings.ShowDraftLineCount && tab.Path is null && count.HasValue;
        if (tab.LineCountLabel.IsVisible)
            tab.LineCountLabel.Text = Ui.Format($"{LineNumbers.Format(count!.Value)} стр.");
    }

    private async Task RenameTabAsync(WorkTab tab)
    {
        var name = await PromptAsync(Ui.Text("Переименовать вкладку"), Ui.Text("Название вкладки. Оставьте поле пустым для автоматического названия."),
            tab.CustomTitle ?? tab.Label.Text ?? "");
        if (name is null || _closing || !_tabs.ContainsKey(tab.Id)) return;
        // Confirming the suggested title makes it user text, even when it still references a UI label.
        tab.CustomTitle = string.IsNullOrWhiteSpace(name) ? null : new string(name.AsSpan().Trim());
        if (tab.Deferred is { } pending) tab.Deferred = pending with { CustomTitle = tab.CustomTitle };
        if (tab.Recovery is { } recovery) tab.Recovery = recovery with { CustomTitle = tab.CustomTitle };
        UpdateTab(tab);
        await SaveSessionAsync();
    }

    private string UntitledName(WorkTab tab)
    {
        if (tab.Editor?.Document is not { } document || document.TextLength == 0)
        {
            return (tab.Deferred ?? tab.Recovery)?.UntitledName ?? string.Empty;
        }

        var line = document.GetLineByNumber(1);
        return LimitUntitledName(document.GetText(line.Offset, Math.Min(line.Length, 1600)).Trim());
    }

    // Keep an empty first line distinct from user text that equals the translated placeholder.
    private static string DisplayUntitledName(string name) => name.Length == 0 ? Ui.Text("Без имени") : name;

    private string LimitUntitledName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var builder = new StringBuilder();
        foreach (var rune in raw.EnumerateRunes().Take(Settings.UntitledTabLimit))
        {
            builder.Append(rune);
        }

        return builder.ToString();
    }

    private void UpdateStatus(WorkTab tab)
    {
        RefreshToolbar(tab);
        SetCaption(tab.Label.Text);
        if (tab.Editor is { } editor)
        {
            var status = tab.Dirty ? Ui.Text("Изменено") : Ui.Text("Сохранено");
            var file = tab.Path ?? Ui.Text("Без имени");
            SetStatus(tab.DiskStatus is { } disk ? Ui.Format($"{status} · {file} · {disk}") : Ui.Format($"{status} · {file}"));
            UpdateEditorPosition(tab, editor);
        }
        else
        {
            SetStatus(tab.Log?.StatusText is { Length: > 0 } message ? message : tab.Path);
            UpdateLogPosition(tab);
        }
    }

    private void UpdateEditorPosition(WorkTab tab, TextEditor editor)
    {
        var filter = tab.EditorLogFilter;
        var area = (filter?.VisibleEditor ?? editor).TextArea;
        var line = area.Caret.Line;
        if (filter?.SourceLines is { } source && line > 0 && line <= source.Count) line = source[line - 1];
        var count = MultiCaretEditing.Count(area);
        var carets = count > 1 ? Ui.Format($" · Курсоры: {LineNumbers.Format(count)}") : "";
        var position = FormatCaretStatus(line, area.Selection.Length, MultiCaretEditing.SelectedLineCount(area));
        FormatText.Text = Ui.Format($"{position} · Стлб. {LineNumbers.Format(area.Caret.Column)} · {EncodingName(tab.Encoding)} · {tab.Format.Ending}{carets}");
    }

    private void UpdateLogPosition(WorkTab tab)
    {
        var mode = tab.Log is { EditsPagesByDefault: true }
            ? tab.Recovery is null ? Ui.Text("Редактор по страницам") : Ui.Text("Редактирование черновика")
            : tab.IsLog ? Ui.Text("Просмотр лога") : "";
        FormatText.Text = tab.Log?.TextPosition is { } position
            ? Ui.Format($"{FormatCaretStatus(position.Line, position.Selected, position.SelectedLines, position.IsPageLine)} · {mode}")
            : mode;
    }

    private static string FormatCaretStatus(long line, int selected, int selectedLines, bool isPageLine = false)
    {
        var position = Ui.Format($"Строка {LineNumbers.Format(line)}{(isPageLine ? Ui.Text(" на странице") : "")} · Выделено {LineNumbers.Format(selected)} симв.");
        return selectedLines == 0 ? position : Ui.Combine(position, Ui.Format($", строк: {LineNumbers.Format(selectedLines)}"));
    }

    private void SetSyntax(WorkTab tab)
    {
        var editor = tab.Editor!;
        var path = tab.Path;
        var view = editor.TextArea.TextView;
        var colorizer = view.LineTransformers.OfType<JsonColorizer>().Single();
        var extension = Path.GetExtension(path);
        if (MarkdownFormat.DetectByContent(extension))
            extension = MarkdownFormat.LooksLikeMarkdown(editor.Document) ? ".md" : null;
        var markdown = MarkdownFormat.IsExtension(extension);
        SetMarkdownAvailable(tab, markdown);
        var enabled = !markdown && JsonColorizer.Applies(path, editor.Document);
        editor.SyntaxHighlighting = enabled || extension is null || tab.SyntaxHighlightingDisabled
            ? null : ScriptHighlighting.ForExtension(extension);

        var changed = colorizer.SetMode(view, enabled, enabled && !TextOperations.IsJsonLinesPath(path));
        var levels = view.LineTransformers.OfType<LogLevelColorizer>().Single();
        var logFile = LogLevels.IsLogPath(path);
        view.SyntaxColorsOnWrap |= editor.SyntaxHighlighting is not null || logFile;
        if (changed || levels.Enabled != logFile)
        {
            levels.Enabled = logFile;
            view.Redraw();
        }
    }

    private static string EncodingName(TextEncodingKind value) => value switch
    {
        TextEncodingKind.Utf8Bom => "UTF-8 BOM",
        TextEncodingKind.Utf16LittleEndian => "UTF-16 LE",
        TextEncodingKind.Utf16BigEndian => "UTF-16 BE",
        TextEncodingKind.Windows1251 => "Windows-1251",
        _ => "UTF-8"
    };

    private bool SamePath(string? left, string? right) => FilePathIdentity.Comparer.Equals(left, right);

    private void ScheduleJsonValidation(WorkTab tab, bool updateFolding = false)
    {
        var work = updateFolding ? tab.JsonFolding?.Schedule(tab.Path) : null;
        var validation = StartJsonValidation(tab, work?.Text);
        if (work is { } shared) _ = JsonBuffer.ReleaseAfterAnalysisAsync(shared.Text, shared.Folding, validation);
    }

    private Task StartJsonValidation(WorkTab tab, Task<JsonBuffer>? sharedTextTask)
    {
        tab.JsonCancellation?.Cancel();
        tab.JsonError = null;
        tab.JsonErrorMarker?.SetOffset(null);
        if (tab.JsonBanner is not { } banner || tab.Editor is not { } editor)
        {
            return Task.CompletedTask;
        }

        banner.IsVisible = false;
        if (tab.JsonDisabled || _closed)
        {
            return Task.CompletedTask;
        }

        if (!tab.JsonValidationRequested && (tab.MarkdownButton is not null || !ShouldCheckJson(editor.Document, tab.Path)))
        {
            return Task.CompletedTask;
        }

        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        tab.JsonCancellation = source;
        return ValidateJsonAsync(tab, editor, source, sharedTextTask);
    }

    private async Task ValidateJsonAsync(WorkTab tab, TextEditor editor, CancellationTokenSource source,
        Task<JsonBuffer>? sharedTextTask)
    {
        try
        {
            await Task.Delay(270, source.Token);
            var path = tab.Path;
            var requested = tab.JsonValidationRequested;
            if (!requested && LogLevels.IsLogPath(path) && !MightBeJsonLogLinesPrefix(editor.Document))
            {
                return;
            }

            var text = await (sharedTextTask ?? JsonBuffer.ReadAsync(editor.Document, source.Token));
            var problem = await Task.Run(() =>
            {
                using var owned = sharedTextTask is null ? text : null;
                source.Token.ThrowIfCancellationRequested();
                return requested || TextOperations.LooksLikeJson(text.Memory, path)
                    ? TextOperations.ValidateJson(text.Memory, path, source.Token)
                    : null;
            });
            if (!source.IsCancellationRequested && ReferenceEquals(tab.Editor, editor) && problem is not null)
            {
                tab.JsonError = problem;
                tab.JsonErrorMarker?.SetOffset(problem.Offset);
                tab.JsonMessage!.Text = Ui.Format($"Ошибка JSON · строка {problem.Line}, столбец {problem.Column}");
                ToolTip.SetTip(tab.JsonMessage, problem.Message);
                tab.JsonBanner!.IsVisible = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidDataException)
        {
        }
        finally
        {
            if (ReferenceEquals(tab.JsonCancellation, source))
            {
                tab.JsonCancellation = null;
            }

            source.Dispose();
        }
    }

    private static bool ShouldCheckJson(TextDocument document, string? path)
    {
        if (path is not null)
            return TextOperations.IsJsonPath(path) || LogLevels.IsLogPath(path) && MightBeJsonLogLinesPrefix(document);

        // A comment or long whitespace prefix is inconclusive. Check the complete text on the worker.
        var end = Math.Min(document.TextLength, 64);
        for (var i = 0; i < end; i++)
        {
            var c = document.GetCharAt(i);
            if (c == '\uFEFF' || char.IsWhiteSpace(c)) continue;
            if (c != '/') return c is '{' or '[';

            var prefix = document.GetTextAsMemory(i, end - i).Span;
            var content = JsonLexing.SkipTrivia(prefix);
            return content is ['{' or '[', ..]
                || document.TextLength > end && (content.IsEmpty || prefix is ['/']);
        }
        return document.TextLength > end;
    }

    private static bool MightBeJsonLogLinesPrefix(TextDocument document)
    {
        var lines = document.Lines;
        if (lines.Count < 2 || lines[0].Length == 0 || lines[1].Length == 0) return false;

        const int prefixLimit = 256;
        var first = lines[0];
        var second = lines[1];
        var firstPrefix = document.GetText(first.Offset, Math.Min(first.Length, prefixLimit));
        var secondPrefix = document.GetText(second.Offset, Math.Min(second.Length, prefixLimit));
        return TextOperations.IsJsonContainerPrefix(firstPrefix) && TextOperations.IsJsonContainerPrefix(secondPrefix);
    }

    private sealed class WorkTab(long id, Group group)
    {
        public long Id { get; } = id;
        public Guid SearchDraftId { get; set; } = Guid.NewGuid();
        public long? LocalArchiveOriginId { get; set; }
        public Group Group { get; set; } = group;
        public TabItem Item { get; } = new();
        public ProxyCheckerView? ProxyChecker => Item.Content as ProxyCheckerView;
        public ProcessFinderView? ProcessFinder => Item.Content as ProcessFinderView;
        public bool IsTool => ProxyChecker is not null || ProcessFinder is not null;
        public string? CustomTitle { get; set; }
        public bool IsPinned
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                if (Deferred is { } pending) Deferred = pending with { IsPinned = value };
                if (Recovery is { } recovered) Recovery = recovered with { IsPinned = value };
            }
        }
        public TextBlock LineCountLabel { get; } = new()
        {
            FontSize = 11, Foreground = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = false
        };
        public TextBlock Label { get; set; } = null!;
        public Control DirtyMark { get; set; } = null!;
        public Control PinMark { get; set; } = null!;
        public Control DraftMark { get; set; } = null!;
        // shortcut: the marker lives only until restart; persist it if restored drafts need the same link.
        public string? DraftOriginName { get; set; }
        public TextBlock LoadMark { get; set; } = null!;
        public Control HeaderMarks { get; set; } = null!;
        public string? Path { get; set; }
        public ConsoleCapture? Console { get; set; }
        public ConsoleTextView? ConsoleText => Item.Content as ConsoleTextView;
        public string? ConsoleDisconnectStatus { get; set; }
        public TextEditor? Editor { get; set; }
        public Button? MarkdownButton { get; set; }
        public MarkdownPreview? MarkdownPreview { get; set; }
        public double? DeferredMarkdownOffset { get; set; }
        public long RecentVersion { get; set; }
        public PendingRecentWrite? PendingRecent { get; set; }
        public DiskNotice? NewerDisk { get; set; }
        public bool PendingLogOpenCount { get; set; }
        public bool IsMarkdownPreview => MarkdownPreview is not null || DeferredMarkdownOffset.HasValue;
        public Action? RestoreMarkdownSourceScroll { get; set; }
        public TextEditor? SearchEditor => EditorLogFilter is { } filter
            ? filter.SearchEditor : Editor ?? ConsoleText?.Editor ?? Shell?.Output;
        public SearchHighlights? SearchHighlights => EditorLogFilter?.Highlights ?? Highlights ?? ConsoleText?.Highlights ?? Shell?.Highlights;
        public EditorLogFilter? EditorLogFilter { get; set; }
        public MultiCaretEditing? MultiCaret { get; set; }
        public LogView? Log { get; set; }
        public ShellTab? Shell { get; set; }
        public bool IsTransient { get; set; }
        public bool IsLog => PendingFileOpenMode is FileOpenMode.PagedEditor or FileOpenMode.Log
            || Log is not null || Deferred?.Log is not null || Deferred?.LogOffset is not null;
        public bool OpensAsLog => IsLog && !(Log?.EditsPagesByDefault
            ?? Deferred?.Log?.EditPages ?? PendingFileOpenMode == FileOpenMode.PagedEditor);
        public FileOpenMode? PendingFileOpenMode { get; set; }
        public SessionTab? Deferred { get => field; set { field = WithCurrentPinState(value); RefreshHeaderMark(); } }
        public SessionTab? Recovery { get => field; set => field = WithCurrentPinState(value); }

        private SessionTab? WithCurrentPinState(SessionTab? saved) =>
            saved is not null && saved.IsPinned != IsPinned ? saved with { IsPinned = IsPinned } : saved;

        public EditorFileFormat Format { get; set; } = new(TextEncodingKind.Utf8,
            OperatingSystem.IsWindows() ? LineEndingKind.CrLf : LineEndingKind.Lf);
        public TextEncodingKind Encoding { get => Format.Encoding; set => Format = Format with { Encoding = value }; }
        public bool AutoDetectEncoding { get; set; } = true;
        public TextEncodingKind? DiskEncoding { get; set; }
        public TextEncodingKind? ReadEncoding => AutoDetectEncoding ? null : DiskEncoding ?? Encoding;
        public FileStamp? Stamp
        {
            get;
            set
            {
                field = value;
                // Saves and restored checkpoints can provide a stamp without decoding the file.
                DecodedSnapshot = null;
            }
        }
        public (FileStamp Stamp, TextEncodingKind? Encoding)? DecodedSnapshot { get; set; }
        public EditorReadEvidence? EditorEvidence { get; set; }
        public WeakReference<ITextSourceVersion>? ExternalDraftSource { get; set; }
        public string? DiskStatus { get; set; }
        public bool Dirty { get; set; }
        public bool RestoredDirty { get; set; }
        private TaskCompletionSource? _loadFinished;
        public Task WaitForLoadAsync() => Loading
            ? (_loadFinished ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            : Task.CompletedTask;

        public bool Loading
        {
            get => field;
            set
            {
                field = value;
                RefreshHeaderMark();
                if (!value && _loadFinished is { } finished)
                {
                    _loadFinished = null;
                    finished.SetResult();
                }
            }
        }
        public bool CheckingSession { get => field; set { field = value; RefreshHeaderMark(); } }
        public bool OpeningPage { get => field; set { field = value; RefreshHeaderMark(); } }
        public bool Closing { get; set; }
        public bool Saving { get; set; }
        public bool AutoRefresh { get; set; } = true;
        public EditorFileWatch? FileWatch { get; set; }
        public bool JsonDisabled { get; set; }
        public bool JsonValidationRequested { get; set; }
        public bool SyntaxHighlightingDisabled { get; set; }
        public JsonFolding? JsonFolding { get; set; }
        public JsonErrorMarker? JsonErrorMarker { get; set; }
        public long Revision { get; set; }
        public long EditorNavigationVersion { get; set; }
        public DateTimeOffset LastWorked { get; set; } = DateTimeOffset.Now;
        public SearchHighlights? Highlights { get; set; }
        public DocumentMinimap? Minimap { get; set; }
        public Control? MinimapDock { get; set; }
        public List<Action> EditorSubscriptions { get; set; } = [];
        public JsonProblem? JsonError { get; set; }
        public Border? JsonBanner { get; set; }
        public TextBlock? JsonMessage { get; set; }
        public CancellationTokenSource? JsonCancellation { get; set; }
        public CancellationTokenSource? LoadCancellation { get; set; }

        public void RefreshHeaderMark()
        {
            var loading = Loading || CheckingSession || OpeningPage;
            var waiting = Deferred is not null;
            var draftFromFile = DraftOriginName is not null;
            LoadMark.IsVisible = loading || waiting;
            LoadMark.Text = loading ? "↻" : "◷";
            DraftMark.IsVisible = draftFromFile && !LoadMark.IsVisible;
            DirtyMark.Opacity = !LoadMark.IsVisible && !draftFromFile && Dirty ? 1 : 0;
            var status = loading ? Ui.Text("Загрузка вкладки") : waiting ? Ui.Text("Загрузится при выборе")
                : draftFromFile ? Ui.Text("Черновик") : null;
            AutomationProperties.SetName(LoadMark, status);
            AutomationProperties.SetName(DraftMark, status);
            ToolTip.SetTip(HeaderMarks, status);
        }
    }
}

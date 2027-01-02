using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Automation;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    private TextEditor? _pageEditor;
    private double _pageLineSpacing;
    private SelectionAutoScroll? _pageSelection;
    private GroupedLineNumberMargin? _pageLineNumbers;
    private Action? _unbindPagePaste;
    private bool _editedPageChanged;
    private int _originalPageLines;
    private readonly TextBlock _readModeLabel = new()
    {
        FontSize = 11,
        Foreground = FocusTheme.Muted,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _editPageButton = new() { Content = Ui.Text("Редактировать") };
    private readonly Button _savePageButton = new() { Content = Ui.Text("Сохранить страницу") };
    private readonly Button _cancelPageButton = new() { Content = Ui.Text("Отменить") };
    private PageEdit? _pageEdit;
    private CancellationTokenSource? _pageWrite;
    private bool _reloadingSavedPage;
    private bool? _pageEditorEnabledBeforeWindowClose;
    private bool _windowCloseInputBlocked;

    internal readonly record struct SavedPage(long Offset, int ByteCount, long CaretOffset);
    internal Func<string, string, SavedPage, Func<DraftFocus?>, CancellationToken, Task>? CommitDraftPage { get; set; }
    internal Func<Task<string?>>? RecordSavedPageAsync { get; init; }
    internal enum FocusReason { Edit, Replacement, Field, Draft }
    internal Func<LogView, FocusReason, Func<bool>>? CaptureFocus { get; init; }
    internal Action<Control> ApplyPageFocus { get; init; } = static target => target.Focus();
    internal Func<string, bool>? CanOfferProtectedPageSave { get; init; }
    internal Func<string, Func<CancellationToken, Task<ElevatedDocumentSave.Request>>, CancellationToken, Task<bool>>?
        SaveProtectedPage { get; init; }
    internal Action<string>? PreserveExternalPageEdit { get; init; }
    internal Func<bool>? AllowPreserveExternalPageEdit { get; init; }
    public bool HasPendingEdit => IsWritingPage || _editedPageChanged;
    internal bool IsWritingPage => _pageWrite is not null;
    internal TextEditor? VisiblePageEditor => _pageEditor is { IsEffectivelyVisible: true } editor ? editor : null;

    internal void SetWindowCloseInputBlocked(bool blocked)
    {
        if (blocked)
        {
            if (_windowCloseInputBlocked) return;
            _windowCloseInputBlocked = true;
            if (_pageEditor is { } editor)
            {
                _pageEditorEnabledBeforeWindowClose = editor.IsEnabled;
                editor.IsEnabled = false;
            }
            return;
        }

        if (!_windowCloseInputBlocked) return;
        _windowCloseInputBlocked = false;
        if (_pageEditor is not { } pageEditor) return;
        var wasEnabled = _pageEditorEnabledBeforeWindowClose ?? (!_busy && _pageEdit is not null && _pageWrite is null);
        _pageEditorEnabledBeforeWindowClose = null;
        pageEditor.IsEnabled = wasEnabled;
    }

    internal long? DisplayLineCount => KnownLineCount is { } total
        ? Math.Max(0, total + (_pageEdit is null ? 0 : EditedRowCount() - _originalPageLines))
        : null;

    private int EditedRowCount()
    {
        var document = _pageEditor!.Document;
        var endsWithText = _pageEdit!.To == _pageEdit.Stamp.Length && document.TextLength > 0
            && document.GetCharAt(document.TextLength - 1) is not ('\r' or '\n');
        return document.LineCount - 1 + (endsWithText ? 1 : 0);
    }

    internal void DiscardPageEdits()
    {
        if (_pageEdit is { } edit && !IsWritingPage) SetPageText(edit.Original, _pageEditor!.CaretOffset);
    }
    private bool PageNavigationBlocked => HasPendingEdit;
    private bool EditLoadedPages => EditsPagesByDefault || _pageEdit is not null;

    private WrapPanel BuildPageModeControls()
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6 };
        SetButtonStyle(_editPageButton, "focus-quiet");
        SetButtonStyle(_savePageButton, "focus-primary");
        SetButtonStyle(_cancelPageButton, "focus-quiet");
        ToolTip.SetTip(_editPageButton, Ui.Text("Открыть текущую страницу для правок"));
        _editPageButton.Click += async (_, _) => await TogglePageEditAsync();
        _savePageButton.Click += async (_, _) => await SavePageEditAsync();
        _cancelPageButton.Click += async (_, _) =>
        {
            if (_pageWrite is { } write) write.Cancel();
            else if (EditsPagesByDefault && _pageEdit is not null)
            {
                DiscardPageEdits();
                SetStatus(PageEditHint);
            }
            else await EndPageEditAsync();
        };
        panel.Children.Add(_readModeLabel);
        panel.Children.Add(_editPageButton);
        panel.Children.Add(_savePageButton);
        panel.Children.Add(_cancelPageButton);
        return panel;
    }

    private void SetCompactPageModeControls(WrapPanel panel, bool compact)
    {
        if (compact == (panel.Children[0] == _cancelPageButton)) return;
        _readModeLabel.IsVisible = !compact;
        // Keep Cancel and Stop in the first row of the scroller when the other commands wrap.
        panel.Children.Move(panel.Children.IndexOf(_cancelPageButton), compact ? 0 : panel.Children.Count - 1);
    }

    private async Task TogglePageEditAsync()
    {
        if (_closed || _windowCloseInputBlocked || _busy || IsConsole || EditsPagesByDefault || _page is not { } page) return;
        if (_pageEdit is not null)
        {
            if (HasPendingEdit) SetStatus(Ui.Text("Сохраните или отмените правки страницы."));
            else await EndPageEditAsync();
            return;
        }

        if (_levelFilterViewport?.IsVisible == true) CloseInlineLevelFilter();
        // Keyboard Edit can activate a peer, but not after a newer selection in the window.
        var focus = PageFocus(FocusReason.Edit);
        _busy = true;
        RefreshButtons();
        try
        {
            var reader = _reader;
            var stamp = _fileStamp;
            var token = _closing.Token;
            var edit = await Task.Run(() => ReadPageEdit(page, reader, stamp, token), token);
            if (_closed || _windowCloseInputBlocked) return;
            // Hiding a refocused search would clear its focus before the editor checks for a new target.
            if (!_searchPanel.IsKeyboardFocusWithin) _searchPanel.IsVisible = false;
            BeginPageEdit(edit);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Disabling Edit clears focus. Respect any new target chosen while the page was loading.
                if (ReferenceEquals(_pageEdit, edit) && focus()) ApplyPageFocus(PageInput);
            }, Avalonia.Threading.DispatcherPriority.Loaded);
            SetStatus(PageEditHint);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            if (!_closed) SetStatus(FormatPageEditOpenError(error));
        }
        finally
        {
            _busy = false;
            if (!_closed) RefreshButtons();
        }
    }

    internal static string FormatPageEditOpenError(Exception error) =>
        Ui.Format($"Не удалось открыть страницу для правок. {Ui.TranslateLabel(error.Message)}");

    private static string PageEditHint => Ui.Text("Ctrl+S сохраняет изменения страницы. Перед переходом сохраните или отмените правки.");

    private static LogPage ReadSavedPage(LogDataReader reader, long offset, SavedPage saved,
        long endOffset, CancellationToken token)
    {
        if (saved.ByteCount == 0) return reader.ReadPage(offset, cancellationToken: token, endOffset: endOffset);

        var bytes = Math.Clamp(saved.ByteCount, 4, LogDataReader.MaximumPageBytes);
        var frame = Math.Min(bytes, LogDataReader.DefaultFrameBytes);
        var page = reader.ReadPage(offset, LogDataReader.MaximumPageSize, frame, bytes, token, endOffset);
        if (page.NextOffset >= saved.CaretOffset) return page;

        var start = Math.Max(offset, reader.GetPreviousPageOffset(Math.Min(saved.CaretOffset, endOffset), token));
        return reader.ReadPage(start, LogDataReader.MaximumPageSize, frame, bytes, token, endOffset);
    }

    private PageEdit ReadPageEdit(LogPage page, LogDataReader reader, FileStamp expected, CancellationToken token,
        long? caretOffset = null)
    {
        var from = page.Rows.Count == 0
            ? Math.Min(expected.Length, Math.Max(reader.PreambleLength, page.StartOffset))
            : page.Rows[0].StartOffset;
        var to = Math.Max(from, page.NextOffset);
        var encoding = DocumentFiles.GetEncoding(reader.Encoding);
        using var source = LogDataReader.Open(_path);
        if (ReadFileStamp(_path, source) != expected) throw ChangedSincePageRead();
        source.Position = from;
        var bytes = new byte[checked((int)(to - from))];
        source.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        if (ReadFileStamp(_path, source) != expected) throw ChangedSincePageRead();
        var caret = caretOffset is { } at ? encoding.GetCharCount(bytes.AsSpan(0, (int)(Math.Clamp(at, from, to) - from))) : 0;
        return new(from, to, encoding.GetString(bytes), encoding, expected, caret);
    }

    private void BeginPageEdit(PageEdit edit, bool caretAtEnd = false)
    {
        StopFollowingEnd();
        _pageEditor ??= CreatePageEditor();
        if (_windowCloseInputBlocked)
        {
            _pageEditorEnabledBeforeWindowClose ??= true;
            _pageEditor.IsEnabled = false;
        }
        else
        {
            _pageEditor.IsEnabled = true;
        }
        _pageEdit = edit;
        _pageLineNumbers!.FirstLineNumber = _displaySourceLineNumbers.FirstOrDefault();
        var filtering = _levelFilterViewport?.IsVisible == true;
        _lineGutterScrollViewer.IsVisible = filtering;
        // The viewer can gain focus while the page is loading. Hiding it clears that focus.
        var viewerFocus = _logText.IsFocused ? PageFocus(FocusReason.Replacement) : null;
        _logText.IsVisible = false;
        _pageEditor.IsVisible = !filtering;
        _pageEditor.IsReadOnly = false;
        SetPageText(edit.Original, caretAtEnd ? edit.Original.Length : edit.Caret);
        if (viewerFocus?.Invoke() == true) ApplyPageFocus(_pageEditor.TextArea);
    }

    private TextEditor CreatePageEditor()
    {
        var editor = new TextEditor
        {
            FontFamily = _logText.FontFamily, FontSize = _logText.FontSize,
            Background = _logText.Background, Foreground = _logText.Foreground,
            WordWrap = _wordWrap, IsVisible = false,
            ShowLineNumbers = true, LineNumbersForeground = _lineGutterText.Foreground,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
        };
        _pageLineNumbers = GroupedLineNumberMargin.ReplaceExisting(editor);
        _pageLineSpacing = editor.Options.LineHeightFactor;
        editor.Options.AllowScrollBelowDocument = false;
        _pageSelection = new(editor.TextArea, () => _logScrollViewer);
        EditorCaret.Attach(editor.TextArea);
        var collector = MainWindow.TrackEditorStatistics(editor.TextArea);
        var levels = new LogLevelColorizer { Enabled = !_isDraft && (!EditsPagesByDefault || LogLevels.IsLogPath(_path)) };
        editor.TextArea.TextView.LineTransformers.Add(levels);
        editor.TextArea.TextView.BackgroundRenderers.Add(levels);
        editor.TextChanged += (_, _) =>
        {
            if (_pageEdit is not { } edit || _closed) return;
            var changed = editor.Document.TextLength != edit.Original.Length || editor.Text != edit.Original;
            if (changed != _editedPageChanged)
            {
                _editedPageChanged = changed;
                RefreshButtons();
            }
            UpdateDisplayedLineCount();
            TextPositionChanged?.Invoke();
        };
        editor.TextArea.Caret.PositionChanged += (_, _) => TextPositionChanged?.Invoke();
        editor.TextArea.SelectionChanged += (_, _) => TextPositionChanged?.Invoke();
        editor.TextArea.AddHandler(KeyDownEvent, OnLogKeyDown, RoutingStrategies.Tunnel);
        _unbindPagePaste = EditorClipboard.BindPaste(editor, () => !_closed && _pageEdit is not null && !IsWritingPage,
            text => EditorClipboard.PasteInput(editor.TextArea, text), RunPageClipboard, collector);

        editor.SizeChanged += (_, _) => _updateSearchLayout?.Invoke();
        editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) _updateSearchLayout?.Invoke();
        };
        editor.LayoutUpdated += OnLogTextLayoutUpdated;
        AutomationProperties.SetAutomationId(editor, "LogPageEditor");
        Grid.SetColumn(editor, 1);
        ((Grid)_logText.Parent!).Children.Add(editor);
        return editor;
    }

    private void SetPageText(string text, int caret)
    {
        var editor = _pageEditor!;
        editor.Document = new TextDocument(text);
        _originalPageLines = EditedRowCount();
        _editedPageChanged = false;
        RestorePageCaret(caret);
        RefreshButtons();
        UpdateDisplayedLineCount();
        TextPositionChanged?.Invoke();
    }

    // A peer can already be selected while its keyboard focus is still queued for Loaded.
    private Func<bool> PageFocus(FocusReason reason)
    {
        var allowed = CaptureFocus?.Invoke(this, reason);
        return () => !_closed && !_windowCloseInputBlocked
            && (reason == FocusReason.Draft || VisiblePageEditor?.TextArea is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
            && (allowed?.Invoke() ?? (TopLevel.GetTopLevel(this) is Window { IsActive: true } window
                && (reason == FocusReason.Draft ? IsKeyboardFocusWithin
                    : reason == FocusReason.Field || window.FocusManager?.GetFocusedElement() is null)));
    }

    private Control PageInput => _pageEdit is not null && SearchLevels == LogLevel.All
        ? _pageEditor!.TextArea : VisibleLogText;

    internal void FocusPageEditor() => PageInput.Focus();

    private async void RunPageClipboard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            if (!_closed) SetStatus(Ui.Format($"Буфер обмена недоступен. {error.Message}"));
        }
    }

    private void RestorePageCaret(int caret)
    {
        if (_pageEdit is null || _closed) return;
        _pageEditor!.Select(Math.Clamp(caret, 0, _pageEditor.Document.TextLength), 0);
    }

    // A draft commit replaces the entire LogView, including its local input fields.
    // Keep only transient input, not a control from the old visual tree or a file bookmark.
    internal readonly record struct DraftFocus(SearchOptions? Query = null, string? Percent = null,
        int Start = 0, int End = 0, bool? SubmitOnTick = null)
    {
        public TextBox? RestoreField(LogView view)
        {
            if (Query is null && Percent is null) return null;
            var field = Query is null ? view._percentBox : view._searchBox;
            field.Text = Query?.Pattern ?? Percent;
            field.SelectionStart = Start;
            field.SelectionEnd = End;
            if (Query is { } query)
            {
                view._regexBox.IsChecked = query.IsRegex;
                view._caseBox.IsChecked = query.MatchCase;
                view._wholeWordBox.IsChecked = query.WholeWord;
                view._searchPanel.IsVisible = true;
                view._searchPanel.UpdateLayout();
                // Restore only a pending request. The tick checks the new reader's size for automatic searches.
                if (SubmitOnTick is { } submitted)
                {
                    view._submitOnTick = submitted;
                    view._searchDebounce.Start();
                }
            }
            return field;
        }
    }

    public async Task SavePageEditAsync()
    {
        if (_closed || _busy || _pageWrite is not null || _pageEdit is not { } edit || _pageEditor is not { } editor) return;
        var text = editor.Text;
        if (text == edit.Original)
        {
            if (!EditsPagesByDefault) await EndPageEditAsync();
            return;
        }

        var caret = editor.CaretOffset;
        // Ctrl+S from an idle local query normally returns to the page. A new
        // query or a new focus target chosen during the save takes precedence.
        var navigation = _searchNavigationRevision;
        var fieldFocus = _searchBox.IsFocused || _isDraft && _percentBox.IsFocused ? PageFocus(FocusReason.Field) : null;
        bool ReturnFromQuery() => _searchBox.IsFocused && _searchNavigationRevision == navigation
            && fieldFocus?.Invoke() == true;
        using var write = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _pageWrite = write;
        // Only requests made during this save may follow the page to its new reader.
        StopSearch();
        _searchCancellation = null; // A late cancellation must not overwrite the save status.
        editor.IsReadOnly = true;
        RefreshButtons();
        SetStatus(Ui.Text("Сохранение страницы…"));
        var temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_path)!, $".rusttext-page-{Guid.NewGuid():N}.pending");
        SavedPage? committedInPlace = null;
        string? recentWarning = null;
        try
        {
            string? hash;
            SavedPage saved;
            try
            {
                (hash, saved) = await Task.Run(() => StageEditedPage(edit, text, caret, temporary, write.Token), write.Token);
            }
            catch (Exception error) when (!_isDraft && !IsConsole && SaveProtectedPage is not null
                && DocumentFiles.IsWriteAccessDenied(error) && CanOfferProtectedPageSave?.Invoke(_path) == true)
            {
                if (DocumentFiles.IsReadOnlyFile(_path)) throw DocumentFiles.ReadOnlyFileError();
                var replacement = EncodeEditedPage(edit, text, caret, out saved);
                if (!await SaveProtectedPage(_path, token => Task.Run(
                    () => PrepareProtectedPageAsync(edit, replacement, token), token), write.Token))
                {
                    SetStatus(Ui.Text("Сохранение страницы отменено."));
                    return;
                }
                hash = null;
            }
            if (_isDraft)
            {
                write.Token.ThrowIfCancellationRequested();
                var publish = CommitDraftPage ?? throw new IOException(Ui.Text("Черновик недоступен для сохранения."));
                // Resolve the current owner after the session gate, immediately before the swap.
                DraftFocus? TransferFocus()
                {
                    if (!PageFocus(FocusReason.Draft)()) return null;
                    if (_searchBox.IsFocused && !ReturnFromQuery())
                        return new(Query: new(_searchBox.Text ?? "", _regexBox.IsChecked == true, _caseBox.IsChecked == true,
                            _wholeWordBox.IsChecked == true), Start: _searchBox.SelectionStart, End: _searchBox.SelectionEnd,
                            SubmitOnTick: _searchDebounce.IsEnabled ? _submitOnTick : null);
                    if (_percentBox.IsFocused && fieldFocus?.Invoke() != true)
                        return new(Percent: _percentBox.Text ?? "", Start: _percentBox.SelectionStart, End: _percentBox.SelectionEnd);
                    return new DraftFocus();
                }
                await publish(temporary, hash!, saved, TransferFocus, write.Token);
            }
            else
            {
                if (_closed) return;
                committedInPlace = saved;
                ResetFileHandle();
                // Publish the new bookmark while the write still owns the tab. The
                // toolbar, Ctrl+S and the close prompt all commit through this path.
                if (!_closed && RecordSavedPageAsync is { } record) recentWarning = await record();
            }
        }
        catch (OperationCanceledException) when (write.IsCancellationRequested)
        {
            if (!_closed) SetStatus(Ui.Text("Сохранение страницы отменено."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EncoderFallbackException
            or System.ComponentModel.Win32Exception)
        {
            if (!_closed) SetStatus(Ui.Format($"Не удалось сохранить страницу. {Ui.TranslateLabel(error.Message)}"));
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            _pageWrite = null;
            if (committedInPlace is null) StopSearch();
            if (!_closed)
            {
                editor.IsReadOnly = false;
                RefreshButtons();
            }
        }

        if (committedInPlace is { } page && !_closed)
        {
            // Carry the current owner across the swap, not the intent from the start of the write.
            var transfer = editor.IsKeyboardFocusWithin ? PageFocus(FocusReason.Replacement) : null;
            _reloadingSavedPage = true;
            try { await EndPageEditAsync(EditsPagesByDefault ? page : null); }
            finally { _reloadingSavedPage = false; }
            if (_closed) return;
            if (EditsPagesByDefault && (transfer?.Invoke() == true || ReturnFromQuery())) ApplyPageFocus(PageInput);
            StartIndexIfNeeded();
            LoadMinimapSamples();
            var status = Ui.Text("Страница сохранена.");
            SetStatus(recentWarning is null ? status : Ui.Combine(status, " ", Ui.TranslateLabel(recentWarning)));
        }
    }

    private static byte[] EncodeEditedPage(PageEdit edit, string text, int caret, out SavedPage saved)
    {
        var replacement = edit.Encoding.GetBytes(text);
        if (caret > 0 && caret < text.Length && char.IsSurrogatePair(text[caret - 1], text[caret])) caret--;
        saved = new SavedPage(edit.From, replacement.Length, edit.From + edit.Encoding.GetByteCount(text.AsSpan(0, caret)));
        return replacement;
    }

    private async Task<ElevatedDocumentSave.Request> PrepareProtectedPageAsync(PageEdit edit, byte[] replacement,
        CancellationToken token)
    {
        await using var source = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (ReadFileStamp(_path, source) != edit.Stamp) throw ChangedSincePageRead();
        source.Position = edit.From;
        var original = new byte[checked((int)(edit.To - edit.From))];
        await source.ReadExactlyAsync(original, token).ConfigureAwait(false);
        if (!original.AsSpan().SequenceEqual(edit.Encoding.GetBytes(edit.Original))) throw ChangedSincePageRead();
        var expected = await RustText.Demo.FileStamp.CaptureAsync(source, token).ConfigureAwait(false);
        if (ReadFileStamp(_path, source) != edit.Stamp) throw ChangedSincePageRead();
        return new(_path, expected, replacement, new(edit.From, edit.To));
    }

    private (string? Hash, SavedPage Page) StageEditedPage(PageEdit edit, string text, int caret, string temporary,
        CancellationToken token)
    {
        var replacement = EncodeEditedPage(edit, text, caret, out var saved);
        using var source = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            1024 * 1024, FileOptions.SequentialScan);
        if (ReadFileStamp(_path, source) != edit.Stamp) throw ChangedSincePageRead();
        source.Position = edit.From;
        var originalBytes = new byte[checked((int)(edit.To - edit.From))];
        source.ReadExactly(originalBytes);
        if (!originalBytes.AsSpan().SequenceEqual(edit.Encoding.GetBytes(edit.Original))) throw ChangedSincePageRead();
        source.Position = 0;
        using var digest = _isDraft ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024))
        {
            var buffer = new byte[1024 * 1024];
            CopyRange(edit.From);
            Write(replacement);
            source.Position = edit.To;
            CopyRange(edit.Stamp.Length - edit.To);
            output.Flush(flushToDisk: true);

            void CopyRange(long remaining)
            {
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(remaining, buffer.Length);
                    source.ReadExactly(buffer.AsSpan(0, count));
                    Write(buffer.AsSpan(0, count));
                    remaining -= count;
                }
            }

            void Write(ReadOnlySpan<byte> data)
            {
                output.Write(data);
                digest?.AppendData(data);
            }
        }

        token.ThrowIfCancellationRequested();
        if (digest is not null)
        {
            if (ReadFileStamp(_path, source) != edit.Stamp) throw ChangedSincePageRead();
            return (Convert.ToHexString(digest.GetHashAndReset()), saved);
        }

        using var publishLock = DocumentFiles.AcquireSaveLock(_path);
        if (ReadFileStamp(_path, source) != edit.Stamp) throw ChangedSincePageRead();
        token.ThrowIfCancellationRequested();
        DocumentFiles.PublishReplacement(temporary, _path, backup => ReadFileStamp(backup, source) == edit.Stamp);
        return (null, saved);
    }

    private async Task EndPageEditAsync(SavedPage? savedPage = null)
    {
        if (_closed || _pageEdit is not { } edit) return;
        ClearPageEdit();
        await LoadPageAsync(edit.From, saveHistory: false, position: EditsPagesByDefault ? PagePosition.Preserve : PagePosition.Start,
            savedPage: savedPage);
        RefreshButtons();
    }

    private bool ExitPageEditForExternalRefresh()
    {
        if (_pageEdit is not { } edit) return false;
        var text = _pageEditor!.Text;
        var modified = text != edit.Original;
        if (modified) PreserveExternalPageEdit!(text);
        ClearPageEdit();
        return modified;
    }

    private void ClearPageEdit()
    {
        _pageEdit = null;
        _editedPageChanged = false;
        if (_pageEditor is { } editor)
        {
            editor.IsVisible = false;
            editor.Document = new TextDocument();
        }
        _logText.IsVisible = _levelFilterViewport?.IsVisible != true;
        _lineGutterScrollViewer.IsVisible = true;
    }

    private void UpdatePageModeControls()
    {
        var editing = _pageEdit is not null;
        var saving = _pageWrite is not null;
        _readModeLabel.Text = _isDraft && EditLoadedPages ? Ui.Text("РЕДАКТИРОВАНИЕ ЧЕРНОВИКА")
            : EditLoadedPages ? Ui.Text("РЕДАКТИРОВАНИЕ") : Ui.Text("ТОЛЬКО ЧТЕНИЕ");
        var endLabel = EditLoadedPages ? Ui.Text("В конец файла") : Ui.Text("Конец — следить за новыми строками");
        AutomationProperties.SetName(_endButton, endLabel);
        ToolTip.SetTip(_endButton, endLabel);
        _editPageButton.IsVisible = !EditsPagesByDefault && !IsConsole;
        _editPageButton.Content = editing ? Ui.Text("Только чтение") : Ui.Text("Редактировать");
        _editPageButton.IsEnabled = !_closed && !_busy && !saving && _page is not null;
        _savePageButton.IsVisible = editing && !saving;
        _savePageButton.IsEnabled = !_busy && HasPendingEdit;
        _cancelPageButton.IsVisible = editing;
        _cancelPageButton.IsEnabled = saving || !_busy && (!EditsPagesByDefault || HasPendingEdit);
        _cancelPageButton.Content = saving ? Ui.Text("Остановить сохранение") : Ui.Text("Отменить");
    }

    private static IOException ChangedSincePageRead() => new(Ui.Text("Файл изменился на диске. Обновите страницу перед сохранением."));

    private sealed record PageEdit(long From, long To, string Original, Encoding Encoding, FileStamp Stamp, int Caret);
}

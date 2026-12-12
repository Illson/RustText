using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RustText.Demo;

public partial class MainWindow
{
    private static MenuItem HistoryCommand(string label, string title, string? path, Action open,
        Func<CancellationToken, Task<string>> readPreview)
    {
        var item = Command(label, open);
        AttachHistoryPreview(item, title, path, readPreview);
        return item;
    }

    private static Task<string> ReadRecentPreviewAsync(RecentFileEntry entry, CancellationToken token) =>
        Task.Run(() => ReadHistoryFilePreviewAsync(entry.Path, RecentReadEncoding(entry), token,
            isPaged: entry.ViewAsLog || entry.Log?.EditPages == true), token);

    private Task<string> ReadClosedPreviewAsync(StorageService storage, long tabId, CancellationToken token)
    {
        // Checkpoint rotation updates the history on the UI thread without rebuilding its rows.
        var tab = _workspace.GetClosedTabs(storage).Find(item => item.Id == tabId) ?? throw new FileNotFoundException();
        return Task.Run(() =>
        {
            if (storage.GetDraftPath(tab) is { } draft)
                return ReadHistoryFilePreviewAsync(draft, TextEncodingKind.Utf8, token, isDraft: true);

            if (tab.Path is not { } path) throw new FileNotFoundException();
            var isPaged = tab.Log is not null || tab.LogOffset is not null;
            var encoding = isPaged ? SavedLogReadEncoding(tab) : SavedReadEncoding(tab);
            return ReadHistoryFilePreviewAsync(path, encoding, token, isPaged);
        }, token);
    }

    private static Task<string> ReadArchivedPreviewAsync(StorageService storage, DraftArchiveEntry entry, CancellationToken token) =>
        Task.Run(() => storage.DraftArchive.ReadPreviewAsync(entry, token), token);

    private static async Task<string> ReadHistoryFilePreviewAsync(string path, TextEncodingKind? encoding,
        CancellationToken token, bool isPaged = false, bool isDraft = false)
    {
        if (EncryptedTabFile.HasExtension(path)) throw new InvalidDataException(Ui.Text("Файл зашифрован."));
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var strict = isDraft || (!isPaged && stream.Length <= DocumentFiles.MaximumDocumentBytes);
        return await DocumentFiles.ReadPreviewAsync(stream, encoding, token, strict).ConfigureAwait(false);
    }

    private static void AttachHistoryPreview(Control control, string title, string? path,
        Func<CancellationToken, Task<string>> readPreview)
    {
        ToolTip.SetTip(control, path ?? title);
        ToolTip.SetBetweenShowDelay(control, -1);
        ToolTip.SetHorizontalOffset(control, 10);
        if (control is MenuItem)
        {
            ToolTip.SetPlacement(control, PlacementMode.RightEdgeAlignedTop);
            ToolTip.SetVerticalOffset(control, 0);
        }

        TextBlock? body = null;
        CancellationTokenSource? pending = null;
        ToolTip.AddToolTipOpeningHandler(control, (_, _) =>
        {
            body ??= CreateCard();
            body.Text = Ui.Text("Загрузка…");
            _ = LoadAsync(body);
        });
        control.PropertyChanged += (_, change) =>
        {
            if (change.Property != ToolTip.IsOpenProperty || ToolTip.GetIsOpen(control)) return;
            pending?.Cancel();
            if (body is not null) body.Text = null;
        };

        TextBlock CreateCard()
        {
            var preview = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 12, Foreground = FocusTheme.Text, MaxLines = 8, TextTrimming = TextTrimming.CharacterEllipsis
            };
            var card = new StackPanel { MinWidth = 180, MaxWidth = 420, Spacing = 5 };
            card.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (path is not null)
                card.Children.Add(new TextBlock { Text = path, FontSize = 11, Foreground = FocusTheme.Muted, TextTrimming = TextTrimming.CharacterEllipsis });
            card.Children.Add(new Border { Background = FocusTheme.Editor, Padding = new Thickness(8, 6), Child = preview });
            ToolTip.SetTip(control, card);
            return preview;
        }

        async Task LoadAsync(TextBlock target)
        {
            using var request = new CancellationTokenSource();
            pending = request;
            var token = request.Token;
            string text;
            try { text = await readPreview(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (IsUserError(error) || error is NotSupportedException) { text = Ui.Text("Содержимое недоступно."); }
            finally { if (ReferenceEquals(pending, request)) pending = null; }

            if (!token.IsCancellationRequested) target.Text = text.Length == 0 ? Ui.Text("Пустой документ.") : text;
        }
    }
}

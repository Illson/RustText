using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    internal Func<ElevatedDocumentSave.Request, CancellationToken, Task<FileStamp?>> SaveWithUac { get; init; } =
        ElevatedDocumentSave.SaveAsync;
    internal Func<bool> CanRequestUac { get; init; } =
        static () => OperatingSystem.IsWindows() && !WindowsElevation.IsAdministrator();

    private bool CanOfferProtectedSave(string path) => CanRequestUac() && ElevatedDocumentSave.LocalFullPath(path) is not null;

    private async Task<bool> ConfirmProtectedSaveAsync(string path)
    {
        var body = DialogPanel(new TextBlock
        {
            Text = Ui.Text("Недостаточно прав для записи. Сохранить этот файл от имени администратора?"),
            TextWrapping = TextWrapping.Wrap
        }, new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap });
        var dialog = Dialog(Ui.Text("Сохранение защищённого файла"), body, 540);
        body.Children.Add(Row(
            FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close(false))),
            FocusButton(Button(Ui.Text("Сохранить от имени администратора"), () => dialog.Close(true)), primary: true)));
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task<(FileStamp Stamp, SavedFileRevision? Revision)?> ConfirmElevatedSaveAsync(WorkTab tab,
        string path, ITextSource snapshot, EditorFileFormat format, FileStamp? expected, long revision)
    {
        if (!await ConfirmProtectedSaveAsync(path) || !IsOpenTab(tab) || tab.Revision != revision) return null;

        var token = _lifetime.Token;
        var payload = await Task.Run(() => DocumentFiles.Encode(snapshot.Text, format.Encoding, format.Ending,
            format.MixedEndings?.ToImmutableArray() ?? default), token);
        if (!IsOpenTab(tab) || tab.Revision != revision) return null;
        var result = await SaveWithUac(new(path, expected, payload), token);
        if (result is null)
        {
            SetStatus(Ui.Text("Сохранение от имени администратора отменено. Правки остались во вкладке."));
            return null;
        }

        // The helper returns a stamp, not a handle. Never borrow the ID of an unrelated
        // replacement just because it has the same length and last-write time.
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (await DocumentFiles.MatchesSnapshotAsync(file, payload, result.LastWriteUtc, token).ConfigureAwait(false))
                return (result, LogView.CaptureSavedRevision(file, result));
        }
        catch (Exception error) when (IsUserError(error) || error is OperationCanceledException)
        {
            // Publication succeeded even if verification is unavailable.
        }
        return (result, null);
    }

    private async Task<bool> ConfirmElevatedPageSaveAsync(string path,
        Func<CancellationToken, Task<ElevatedDocumentSave.Request>> prepare, CancellationToken token)
    {
        if (!await ConfirmProtectedSaveAsync(path)) return false;
        token.ThrowIfCancellationRequested();
        var request = await prepare(token);
        return await SaveWithUac(request, token) is not null;
    }
}

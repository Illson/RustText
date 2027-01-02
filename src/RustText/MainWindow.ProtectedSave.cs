using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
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

    private async Task<FileStamp?> ConfirmElevatedSaveAsync(WorkTab tab, string path, ITextSource snapshot,
        EditorFileFormat format, FileStamp? expected, long revision)
    {
        if (!await ConfirmProtectedSaveAsync(path) || !IsOpenTab(tab) || tab.Revision != revision) return null;

        var token = _lifetime.Token;
        var payload = await Task.Run(() => DocumentFiles.Encode(snapshot.Text, format.Encoding, format.Ending,
            format.MixedEndings?.ToImmutableArray() ?? default), token);
        if (!IsOpenTab(tab) || tab.Revision != revision) return null;
        if (!SamePath(tab.Path, path)) EnsureSaveTargetAvailable(path);
        var result = await SaveWithUac(new(path, expected, payload), token);
        if (result is null) SetStatus(Ui.Text("Сохранение от имени администратора отменено. Правки остались во вкладке."));
        return result;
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

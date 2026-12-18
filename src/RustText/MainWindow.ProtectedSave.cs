using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    internal Func<string, FileStamp, byte[], CancellationToken, Task<FileStamp?>> SaveWithUac { get; init; } =
        ElevatedDocumentSave.SaveAsync;

    private async Task<FileStamp?> ConfirmElevatedSaveAsync(WorkTab tab, string path, ITextSource snapshot,
        EditorFileFormat format, FileStamp expected, long revision)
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
        if (!await dialog.ShowDialog<bool>(this)) return null;
        if (!IsOpenTab(tab) || tab.Revision != revision) return null;

        var token = _lifetime.Token;
        var payload = await Task.Run(() => DocumentFiles.Encode(snapshot.Text, format.Encoding, format.Ending,
            format.MixedEndings?.ToImmutableArray() ?? default), token);
        if (!IsOpenTab(tab) || tab.Revision != revision) return null;
        var result = await SaveWithUac(path, expected, payload, token);
        if (result is null) SetStatus(Ui.Text("Сохранение от имени администратора отменено. Правки остались во вкладке."));
        return result;
    }
}

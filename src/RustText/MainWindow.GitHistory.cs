using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private async Task ShowGitHistoryAsync(WorkTab tab)
    {
        if (tab.Path is not { } path) return;
        var status = new TextBlock { Text = Ui.Text("Чтение локальной истории Git…"), TextWrapping = TextWrapping.Wrap };
        var preview = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, MinHeight = 250, MaxHeight = 460,
            FontFamily = SelectedFont ?? FontFamily.Default, IsVisible = false
        };
        var body = DialogPanel(new TextBlock { Text = path, TextTrimming = TextTrimming.CharacterEllipsis }, status, preview);
        var dialog = Dialog(Ui.Text("История Git файла"), body, 840);
        body.Children.Add(Row(FocusButton(Button(Ui.Text("Закрыть"), () => dialog.Close()))));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        dialog.Closed += (_, _) => source.Cancel();
        var show = dialog.ShowDialog(this);
        try
        {
            var text = await Task.Run(() => GitFileHistory.ReadAsync(path, source.Token), source.Token);
            if (!source.IsCancellationRequested)
            {
                preview.Text = text;
                preview.IsVisible = text.Length > 0;
                status.IsVisible = !preview.IsVisible;
                status.Text = Ui.Text("Для этого файла нет коммитов.");
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            status.Text = error.Message;
        }
        await show;
    }
}

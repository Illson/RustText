using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace RustText.Demo;

public partial class MainWindow
{
    private bool CanAnnounceTransfer(WorkTab source) => !_closing && !_closed && !_home
        && _tabs.TryGetValue(source.Id, out var current) && ReferenceEquals(current, source);

    private void AnnounceDraftTransfer(WorkTab source, WorkTab draft)
    {
        if (!CanAnnounceTransfer(source)) return;
        source.Group.Tabs.ShowDraftTransfer(source.Item, draft.Item);
        ShowTransferNotice(source.Group, Ui.Text("Черновик"), ExternalDraftStatus,
            Ui.Text("Открыть в редакторе"), () => OpenDraftFromTransfer(draft));
    }

    private void AnnounceUndoableRefresh(WorkTab tab)
    {
        if (!CanAnnounceTransfer(tab)) return;
        ShowTransferNotice(tab.Group, Ui.Text("Файл перечитан."), ExternalUndoStatus);
    }

    private void ShowTransferNotice(Group group, string title, string detail, string? actionLabel = null, Action? action = null)
    {
        group.TransferNotice?.Dismiss();
        var notice = new DraftTransferNotice(title, detail, actionLabel, action)
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(12, 46, 12, 0),
            ZIndex = 20
        };
        group.TransferNotice = notice;
        group.View.Children.Add(notice);
        Dispatcher.UIThread.Post(notice.Show, DispatcherPriority.Loaded);
    }

    private void OpenDraftFromTransfer(WorkTab draft)
    {
        if (_closing || _closed || draft.Closing || draft.Saving
            || !_tabs.TryGetValue(draft.Id, out var current) || !ReferenceEquals(current, draft)) return;
        Select(draft);
        QueueEditorFocus(draft, FocusManager?.GetFocusedElement());
    }
}

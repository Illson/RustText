using Avalonia.Threading;

namespace RustText.Demo;

public partial class MainWindow
{
    private void ShowProcessFinder()
    {
        if (_closing || _closed || _workspaceSwitchPending || !OperatingSystem.IsWindows()) return;
        if (!_restoreFinished)
        {
            SetStatus(Ui.Text("Дождитесь открытия рабочего пространства."));
            return;
        }

        var tab = _tabs.Values.FirstOrDefault(tab => tab.ProcessFinder is not null);
        if (tab is null)
        {
            tab = AddTab(select: false);
            tab.IsTransient = true;
            tab.CustomTitle = Ui.Text("Поиск процессов");
            tab.Item.Content = new ProcessFinderView();
            SetTabContextMenu(tab, CreateTabCloseMenu(tab));
            UpdateTab(tab);
        }

        Select(tab);
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ActiveTab, tab)) tab.ProcessFinder?.FocusInput();
        });
    }
}

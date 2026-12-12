namespace RustText.Demo;

public partial class MainWindow
{
    private void ShowProxyChecker()
    {
        if (_closing || _closed || _workspaceSwitchPending) return;
        if (!_restoreFinished)
        {
            SetStatus(Ui.Text("Дождитесь открытия рабочего пространства."));
            return;
        }

        if (_tabs.Values.FirstOrDefault(tab => tab.ProxyChecker is not null) is { } existing)
        {
            Select(existing);
            return;
        }

        var view = new ProxyCheckerView();
        var tab = AddTab(select: false);
        tab.IsTransient = true;
        tab.CustomTitle = Ui.Text("Прокси-чекер");
        tab.Item.Content = view;
        SetTabContextMenu(tab, CreateTabCloseMenu(tab));
        UpdateTab(tab);
        Select(tab);
    }
}

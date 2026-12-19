using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private static string UpdateResultLabel(UpdateCheckResult result) => result switch
    {
        { AvailableUpdate: not null } => Ui.Text("Доступна новая версия"),
        { LatestVersion: null } => Ui.Text("Обновление Avalonia-сборки не найдено."),
        _ when result.LatestVersion == CurrentUpdateVersion => Ui.Text("Установлена последняя версия"),
        _ => Ui.Text("Установлена более новая версия")
    };

    private Control BuildUpdateSettings(CheckBox autoUpdate, CheckBox useMirror)
    {
        var status = SettingsControl(new TextBlock
        {
            FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
        }, "SettingsUpdateStatus");
        var timestamp = SettingsControl(new TextBlock
        {
            FontSize = 12, Foreground = FocusTheme.Muted, TextWrapping = TextWrapping.Wrap
        }, "SettingsUpdateTime");
        var summary = new StackPanel { Spacing = 3, Children = { status, timestamp } };
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = 24, Height = 24, StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        header.Children.Add(new Border
        {
            Background = FocusTheme.Field, CornerRadius = new CornerRadius(20),
            Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Center, Child = icon
        });
        Grid.SetColumn(summary, 1);
        header.Children.Add(summary);

        var installed = SettingsControl(VersionNumber(CurrentUpdateVersion), "SettingsInstalledVersion");
        var latest = SettingsControl(VersionNumber("—"), "SettingsLatestVersion");
        var versions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        versions.Children.Add(VersionCell(Ui.Text("Установлена"), installed));
        var published = VersionCell(Ui.Text("Последний выпуск"), latest);
        Grid.SetColumn(published, 1);
        versions.Children.Add(published);

        var check = SettingsControl(FocusButton(Button(Ui.Text("Проверить обновления"),
            () => Run(() => CheckUpdatesAsync(manual: true))), primary: true), "SettingsCheckUpdates");
        check.Padding = new Thickness(12, 6);
        var history = SettingsControl(FocusButton(Button(Ui.Text("История выпусков…"), () =>
        {
            if (_workspace.SettingsDialog is { } settings) Run(() => ShowUpdateDialogAsync(settings.Dialog, null));
        })), "SettingsUpdateHistory");
        var manual = SettingsControl(ReleasePageButton(UpdateService.LatestReleasePage), "SettingsManualDownload");
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { check, history, manual } };
        var hint = SettingsControl(new TextBlock
        {
            Text = Ui.Text("Закройте настройки и нажмите на номер обновления в главном окне."),
            TextWrapping = TextWrapping.Wrap, Foreground = FocusTheme.Muted
        }, "SettingsUpdateHint");
        var card = new Border
        {
            Background = FocusTheme.Chrome, BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14),
            Child = new StackPanel { Spacing = 12, Children = { header, versions, actions, hint } }
        };
        var page = SettingsPage(Ui.Text("Обновления"), card, autoUpdate, useMirror);
        page.AttachedToVisualTree += (_, _) =>
        {
            _workspace.RefreshUpdateSettings += Refresh;
            Refresh();
        };
        page.DetachedFromVisualTree += (_, _) => _workspace.RefreshUpdateSettings -= Refresh;
        return page;

        void Refresh()
        {
            var last = _workspace.LastUpdateCheck;
            var result = last?.Result;
            var checking = _workspace.UpdateCheckInProgress;
            var failed = last is not null && result is null;
            var available = result?.AvailableUpdate is not null;
            status.Text = last switch
            {
                _ when checking => Ui.Text("Проверка обновлений…"),
                null => Ui.Text("Проверка ещё не выполнялась"),
                { SecureConnectionError: true } => SecureConnectionMessage,
                { Result: null } => Ui.Text("Не удалось проверить обновления"),
                { } completed => UpdateResultLabel(completed.Result)
            };
            timestamp.Text = last is { } attempt
                ? Ui.Combine(Ui.Text("Последняя проверка"), "  ·  ", attempt.Time.ToString("g"))
                : "RustText  ·  Windows x64";
            latest.Text = result?.LatestVersion ?? "—";
            latest.Foreground = available ? FocusTheme.Warning : result?.LatestVersion is null ? FocusTheme.Muted : FocusTheme.Text;
            check.IsEnabled = !checking && !_workspace.UpdateHandling;
            check.Content = failed && !checking ? Ui.Text("Повторить") : Ui.Text("Проверить обновления");
            hint.IsVisible = !checking && available && _availableUpdate is not null;

            var (color, path) = result switch
            {
                _ when failed && !checking => (FocusTheme.Danger, "M 12,3 L 22,20 H 2 Z M 12,9 V 13 M 12,16 V 16.3"),
                _ when checking || result?.LatestVersion is null => (FocusTheme.Link,
                    "M 3,10 A 9,9 0 0 1 19,6 L 21,9 M 21,4 V 9 H 16 M 21,14 A 9,9 0 0 1 5,18 L 3,15 M 3,20 V 15 H 8"),
                { AvailableUpdate: not null } => (FocusTheme.Warning, "M 12,3 V 15 M 6,9 L 12,15 L 18,9 M 4,16 V 20 H 20 V 16"),
                _ => (FocusTheme.Success, "M 4,12 L 10,18 L 20,6")
            };
            icon.Stroke = color;
            icon.Data = Geometry.Parse(path);
        }
    }
}

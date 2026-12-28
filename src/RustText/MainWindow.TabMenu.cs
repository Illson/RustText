using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private static readonly string EmptyDraftSha256 = Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>.Empty));
    private bool _closingTabBatch;

    private enum TabCloseTarget { Other, Unpinned, Left, Right, Unchanged }

    private static readonly (string Label, TabCloseTarget Target)[] TabCloseCommands =
    [
        (Ui.Text("Закрыть все, кроме текущей"), TabCloseTarget.Other),
        (Ui.Text("Закрыть все, кроме закреплённых"), TabCloseTarget.Unpinned),
        (Ui.Text("Закрыть все вкладки слева"), TabCloseTarget.Left),
        (Ui.Text("Закрыть все вкладки справа"), TabCloseTarget.Right),
        (Ui.Text("Закрыть все без изменений"), TabCloseTarget.Unchanged)
    ];

    private MenuItem CreateTabActionStrip(WorkTab tab, ContextMenu context)
    {
        var close = TabMenuButton("TabMenuClose", Ui.Text("Закрыть вкладку"), "M 4,4 L 12,12 M 12,4 L 4,12",
            () => Run(() => CloseTabAsync(tab)), context);
        var pin = new ToggleButton
        {
            Content = TabMenuIcon("M 5,3.5 L 11,3.5 M 6,3.5 L 6,7.5 L 4,9.5 L 12,9.5 L 10,7.5 L 10,3.5 M 8,9.5 L 8,12.5"),
            IsChecked = tab.IsPinned
        };
        PrepareTabMenuAction(pin, "TabMenuPin", Ui.Text("Закрепить вкладку"));
        pin.Click += (_, _) =>
        {
            context.Close();
            Run(() => ToggleTabPinAsync(tab));
        };
        var reveal = TabMenuButton("TabMenuReveal", Ui.Text("Показать в Проводнике"),
            "M 2.5,4.5 H 6 L 7.5,6 H 13.5 V 12.5 H 2.5 Z", () => RevealTab(tab), context);
        var rename = TabMenuButton("TabMenuRename", Ui.Text("Переименовать вкладку…"),
            "M 4,12 L 4,9.5 L 10,3.5 L 12.5,6 L 6.5,12 Z M 8.5,5 L 11,7.5",
            () => Run(() => RenameTabAsync(tab)), context);
        var color = CreateTabColorButton(tab, context);
        var autoRefresh = new ToggleButton
        {
            Content = TabMenuIcon("M 3,8 A 5,5 0 0 1 12,5 M 12,2.5 V 5 H 9.5 M 13,8 A 5,5 0 0 1 4,11 M 4,13.5 V 11 H 6.5"),
            IsChecked = TabAutoRefresh(tab)
        };
        PrepareTabMenuAction(autoRefresh, "TabMenuAutoRefresh", Ui.Text("Автообновление с диска"));
        autoRefresh.Click += (_, _) =>
        {
            context.Close();
            var enabled = !TabAutoRefresh(tab);
            SetTabAutoRefresh(tab, enabled);
            autoRefresh.IsChecked = enabled;
        };

        var strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { close, pin, reveal, rename, color, autoRefresh }
        };
        var item = new MenuItem
        {
            Header = strip,
            StaysOpenOnClick = true,
            Padding = new Thickness(4, 3)
        };
        item.Classes.Add("tab-menu-strip");
        void Refresh()
        {
            close.IsEnabled = TabCloseEnabled(tab);
            pin.IsVisible = !tab.IsTransient;
            pin.IsEnabled = TabCloseEnabled(tab);
            pin.IsChecked = tab.IsPinned;
            var pinLabel = tab.IsPinned ? Ui.Text("Открепить вкладку") : Ui.Text("Закрепить вкладку");
            AutomationProperties.SetName(pin, pinLabel);
            ToolTip.SetTip(pin, pinLabel);
            reveal.IsVisible = !tab.IsTransient && tab.Path is not null;
            rename.IsVisible = !tab.IsTransient;
            rename.IsEnabled = !tab.Closing && !tab.CheckingSession;
            autoRefresh.IsVisible = tab.Path is not null && tab.Recovery is null;
            autoRefresh.IsEnabled = !tab.Loading;
            autoRefresh.IsChecked = TabAutoRefresh(tab);
        }
        context.Opening += (_, _) => Refresh();
        context.Opened += (_, _) => Refresh();
        Refresh();
        return item;
    }

    private bool TabCloseEnabled(WorkTab tab) =>
        CanStartTabBatch() && IsOpenTab(tab) && !tab.Closing && !tab.CheckingSession;

    private static Avalonia.Controls.Shapes.Path TabMenuIcon(string data) => new()
    {
        Width = 16, Height = 16, Data = Geometry.Parse(data),
        StrokeThickness = 1.35,
        StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
    };

    private static void PrepareTabMenuAction(Control button, string id, string label)
    {
        button.Classes.Add("tab-menu-action");
        button.Width = 28;
        button.Height = 28;
        button.MinWidth = 28;
        button.MinHeight = 28;
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        ToolTip.SetShowOnDisabled(button, true);
    }

    private static Button TabMenuButton(string id, string label, string iconData, Action action, ContextMenu context)
    {
        var button = new Button { Content = TabMenuIcon(iconData) };
        PrepareTabMenuAction(button, id, label);
        button.Click += (_, _) =>
        {
            context.Close();
            action();
        };
        return button;
    }

    private void AttachTabMenu(WorkTab tab)
    {
        // ContextRequested preserves pointer/keyboard placement; Opened covers UI Automation.
        tab.Item.ContextRequested += Populate;
        tab.Item.ContextMenu = new ContextMenu();
        tab.Item.ContextMenu.Opened += (_, _) => Populate();

        void Populate(object? sender = null, ContextRequestedEventArgs? e = null)
        {
            tab.Item.ContextRequested -= Populate;
            var context = tab.Item.ContextMenu!;
            if (context.Items.Count != 0) return;
            context.Items.Add(CreateTabActionStrip(tab, context));
            context.Items.Add(new Separator());
            AddTabCloseCommands(tab, context);
            if (!tab.IsTool) AddDocumentCommands(tab, context);
        }
    }

    private void AddDocumentCommands(WorkTab tab, ContextMenu context)
    {
        var filter = Command(Ui.Text("Фильтр по уровню…"), () => Run(() => OpenTabLevelFilterAsync(tab)));
        var saveCopy = Command(Ui.Text("Сохранить копию…"), () => Run(() => SaveCurrentDraftCopyAsync(tab)));
        var logMode = Command(Ui.Text("Режим лога"), () => Run(() => ToggleLogModeAsync(tab)));
        logMode.ToggleType = MenuItemToggleType.CheckBox;
        var preview = Command(Ui.Text("Просмотр Markdown"), () => Run(() => ToggleMarkdownAsync(tab)));
        preview.ToggleType = MenuItemToggleType.CheckBox;
        var saveVersions = new MenuItem { Header = Ui.Text("Сохранять версии этого файла"), ToggleType = MenuItemToggleType.CheckBox };
        saveVersions.Click += (_, _) => Run(async () =>
        {
            if (!_workspace.SettingsReady || !IsOpenTab(tab) || tab.IsTransient || tab.Path is not { } path) return;
            var enabled = saveVersions.IsChecked;
            try
            {
                await SaveWorkspaceSettingsAsync(current =>
                {
                    if (!current.FileVersionsEnabled) return current;
                    var exclusions = new HashSet<string>(current.VersionExcludedPaths ?? [], FilePathIdentity.Comparer);
                    if (!(enabled ? exclusions.Remove(path) : exclusions.Add(path))) return current;
                    return current with { VersionExcludedPaths = exclusions.Count == 0 ? null : [.. exclusions] };
                });
            }
            finally { RefreshVersionPolicy(); }
        });
        var versions = Command(Ui.Text("Версии файла…"), () => Run(() => ShowTabVersionsAsync(tab)));
        var copyPath = Command(Ui.Text("Скопировать путь"), () => Run(() => CopyTextAsync(tab.Path)));
        var moveWorkspace = MenuGroup(Ui.Text("Рабочие пространства"));
        var moveWindow = Command(Ui.Text("Переместить в новое окно"), () => Run(() => OpenTabWindow(tab)));
        context.Items.Add(new Separator());
        foreach (var command in new[] { copyPath, versions, saveVersions, filter, saveCopy, preview, logMode, moveWorkspace, moveWindow })
            context.Items.Add(command);
        void Refresh()
        {
            copyPath.IsVisible = moveWorkspace.IsVisible = moveWindow.IsVisible = !tab.IsTransient;
            if (moveWorkspace.IsVisible) PopulateTabWorkspaceMenu(moveWorkspace, tab);
            versions.IsVisible = tab.Path is not null && !tab.IsTransient;
            versions.IsEnabled = CanShowVersions(tab);
            saveVersions.IsVisible = versions.IsVisible;
            RefreshVersionPolicy();
            logMode.IsVisible = !tab.IsTransient || tab.Console is not null;
            logMode.IsChecked = tab.OpensAsLog || tab.Deferred?.DraftLogMode == true
                || tab.Recovery is not null && tab.Log?.FileLength <= DocumentFiles.MaximumDocumentBytes;
            filter.IsEnabled = logMode.IsEnabled = !tab.Loading && !tab.Closing && !tab.Saving && !tab.CheckingSession;
            preview.IsVisible = tab.MarkdownButton is not null;
            preview.IsChecked = tab.IsMarkdownPreview;
            preview.IsEnabled = logMode.IsEnabled;
            filter.IsVisible = tab.Editor is not null || tab.Log is { CanFilterLevels: true }
                || tab.Deferred is { DraftLogMode: not true, DraftOffset: null } saved
                    && (saved.Log?.EditPages != true || LogLevels.IsLogPath(saved.Path));
            saveCopy.IsVisible = tab.Recovery is not null;
            saveCopy.IsEnabled = tab.Log?.HasPendingEdit != true;
        }
        void RefreshVersionPolicy()
        {
            saveVersions.IsEnabled = _workspace.SettingsReady && Settings.FileVersionsEnabled && !tab.Saving && !tab.Closing;
            saveVersions.IsChecked = _workspace.SettingsReady && tab.Path is { } path && Settings.SavesVersionsFor(path);
        }
        context.Opening += (_, _) =>
        {
            Refresh();
            if (!_workspace.SettingsReady && saveVersions.IsVisible)
                Run(async () =>
                {
                    await ReadCommittedSettingsAsync(_lifetime.Token);
                    if (IsOpenTab(tab)) RefreshVersionPolicy();
                });
        };
        context.Opened += (_, _) => Refresh();
        Refresh();
    }

    private void AddTabCloseCommands(WorkTab tab, ContextMenu context)
    {
        var actions = TabCloseCommands.Select(command =>
            Command(Ui.TranslateLabel(command.Label), () => Run(() => CloseTabBatchAsync(tab, command.Target)))).ToArray();
        var closeGroup = MenuGroup(Ui.Text("Закрытие вкладок"), actions);
        context.Items.Add(closeGroup);

        void Refresh()
        {
            var available = CanStartTabBatch() && IsOpenTab(tab);
            var canCloseBatch = available && !_tabs.Values.Any(candidate => candidate.Closing);
            if (canCloseBatch)
            {
                var tabs = TabsInVisualOrder().Where(candidate => ReferenceEquals(candidate.Group, tab.Group)).ToArray();
                for (var i = 0; i < actions.Length; i++)
                    actions[i].IsEnabled = TabCloseTargets(tabs, tab, TabCloseCommands[i].Target).Any();
            }
            closeGroup.IsEnabled = canCloseBatch && actions.Any(action => action.IsEnabled);
        }
        context.Opening += (_, _) => Refresh();
        context.Opened += (_, _) => Refresh();
        Refresh();
    }

    private bool IsOpenTab(WorkTab tab) =>
        _tabs.TryGetValue(tab.Id, out var current) && ReferenceEquals(tab, current);

    private bool CanStartTabBatch() =>
        !_closingTabBatch && !_confirmingTabClose && !_closing && !_closed && !_workspaceSwitchPending;

    private async Task ToggleTabPinAsync(WorkTab tab)
    {
        if (!CanStartTabBatch() || !IsOpenTab(tab) || tab.IsTransient || tab.Closing || tab.CheckingSession) return;
        tab.IsPinned = !tab.IsPinned;
        UpdateTab(tab);
        await SaveSessionAsync();
    }

    private async Task CloseTabBatchAsync(WorkTab anchor, TabCloseTarget target)
    {
        if (!CanStartTabBatch() || !IsOpenTab(anchor) || _tabs.Values.Any(tab => tab.Closing)) return;

        var group = anchor.Group;
        var tabs = TabsInVisualOrder().Where(tab => ReferenceEquals(tab.Group, group));
        if (target == TabCloseTarget.Unchanged)
        {
            // Closing the selected tab can start loading its deferred neighbor.
            var selected = group.Tabs.SelectedItem;
            tabs = tabs.OrderBy(tab => ReferenceEquals(tab.Item, selected));
        }
        _closingTabBatch = true;
        try
        {
            foreach (var tab in TabCloseTargets(tabs.ToArray(), anchor, target))
            {
                if (!IsOpenTab(tab) || !ReferenceEquals(tab.Group, group)) continue;
                if (!await TryCloseTabAsync(tab)) break;
            }
        }
        finally
        {
            _closingTabBatch = false;
        }
    }

    private IEnumerable<WorkTab> TabCloseTargets(WorkTab[] tabs, WorkTab anchor, TabCloseTarget target) =>
        target switch
        {
            TabCloseTarget.Other => tabs.Where(tab => !ReferenceEquals(tab, anchor)),
            TabCloseTarget.Unpinned => tabs.Where(tab => !tab.IsPinned),
            TabCloseTarget.Left => tabs.Take(Array.IndexOf(tabs, anchor)),
            TabCloseTarget.Right => tabs.Skip(Array.IndexOf(tabs, anchor) + 1),
            TabCloseTarget.Unchanged => tabs.Where(IsUnchangedTab),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

    private bool IsUnchangedTab(WorkTab tab) =>
        !tab.IsTransient && !tab.Dirty && !tab.Loading && !tab.Saving && !tab.CheckingSession
        && tab.Log?.HasPendingEdit != true && tab.Recovery is null
        && (tab.Deferred is not { DraftRef: not null } saved
            || string.Equals(saved.DraftSha256, EmptyDraftSha256, StringComparison.OrdinalIgnoreCase)
                && IsKnownEmptyUntitledDraft(saved, SessionStorage));
}

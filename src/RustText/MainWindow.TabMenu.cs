using System.Security.Cryptography;
using Avalonia.Controls;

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

    private ContextMenu CreateTabCloseMenu(WorkTab tab, params MenuItem[] documentCommands)
    {
        var close = Command(Ui.Text("Закрыть"), () => Run(() => CloseTabAsync(tab)));
        var pin = Command(Ui.Text("Закрепить вкладку"), () => Run(() => ToggleTabPinAsync(tab)));
        var actions = TabCloseCommands.Select(command =>
            Command(Ui.TranslateLabel(command.Label), () => Run(() => CloseTabBatchAsync(tab, command.Target)))).ToArray();
        var closeGroup = MenuGroup(Ui.Text("Закрытие вкладок"), actions);
        var context = new ContextMenu { Items = { close, closeGroup, pin } };
        if (documentCommands.Length > 0)
        {
            context.Items.Add(new Separator());
            foreach (var command in documentCommands) context.Items.Add(command);
        }

        context.Opening += (_, _) =>
        {
            var available = CanStartTabBatch() && IsOpenTab(tab);
            close.IsEnabled = available && !tab.Closing && !tab.CheckingSession;
            pin.IsVisible = !tab.IsTransient;
            pin.IsEnabled = close.IsEnabled;
            pin.Header = tab.IsPinned ? Ui.Text("Открепить вкладку") : Ui.Text("Закрепить вкладку");

            var canCloseBatch = available && !_tabs.Values.Any(candidate => candidate.Closing);
            if (canCloseBatch)
            {
                var tabs = TabsInVisualOrder().Where(candidate => ReferenceEquals(candidate.Group, tab.Group)).ToArray();
                for (var i = 0; i < actions.Length; i++)
                    actions[i].IsEnabled = TabCloseTargets(tabs, tab, TabCloseCommands[i].Target).Any();
            }
            closeGroup.IsEnabled = canCloseBatch && actions.Any(action => action.IsEnabled);
        };
        return context;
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

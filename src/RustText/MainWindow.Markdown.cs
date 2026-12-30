using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using RustText.Demo.Editor;

namespace RustText.Demo;

public partial class MainWindow
{
    private void SetMarkdownAvailable(WorkTab tab, bool available)
    {
        if (available == (tab.MarkdownButton is not null)) return;
        var header = (DockPanel)tab.Item.Header!;
        if (!available)
        {
            var restoreFocus = ReferenceEquals(tab, ActiveTab) && tab.MarkdownPreview?.IsKeyboardFocusWithin == true;
            ShowMarkdownSource(tab);
            header.Children.Remove(tab.MarkdownButton!);
            tab.MarkdownButton = null;
            if (restoreFocus) QueueEditorFocus(tab, null);
            return;
        }

        var button = Button("", () => Run(() => ToggleMarkdownAsync(tab)));
        button.Classes.Add("focus-icon");
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(button, "MarkdownMode");
        DockPanel.SetDock(button, Dock.Right);
        header.Children.Insert(1, button);
        tab.MarkdownButton = button;
        UpdateMarkdownIcon(tab);
    }

    private static void UpdateMarkdownIcon(WorkTab tab)
    {
        var button = tab.MarkdownButton!;
        var preview = tab.IsMarkdownPreview;
        var label = preview ? Ui.Text("Показать исходный текст Markdown") : Ui.Text("Просмотр Markdown");
        var icon = TabMenuIcon(preview
            ? "M 1,8 Q 8,-2 15,8 Q 8,18 1,8 Z M 10.3,8 A 2.3,2.3 0 1 1 5.7,8 A 2.3,2.3 0 1 1 10.3,8"
            : "M 4.5,4.5 L 1,8 4.5,11.5 M 9.5,2.5 L 6.5,13.5 M 11.5,4.5 L 15,8 11.5,11.5");
        icon.Stroke = preview ? FocusTheme.Accent : FocusTheme.Toolbar;
        icon.IsHitTestVisible = false;
        button.Content = icon;
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
    }

    private async Task ToggleMarkdownAsync(WorkTab tab)
    {
        if (!CanSwitch() || (tab.Loading && tab.Deferred is null)) return;
        // Reserve the navigation when clicked, not when the file finishes loading.
        var navigation = ++_navigationVersion;
        if (tab.Deferred is not null)
        {
            // Repeated clicks share the read, but only the latest request may switch modes.
            if (tab.Loading) await tab.WaitForLoadAsync();
            else await ActivateDeferredAsync(tab);
            if (navigation != _navigationVersion || _home || tab.Deferred is not null) return;
        }
        if (!CanSwitch() || tab.Loading || tab.Editor is null) return;
        if (!ReferenceEquals(tab, ActiveTab)) Select(tab);
        if (tab.MarkdownPreview is null)
        {
            if (PanelHost.IsVisible) CloseSearchPanel();
            CloseEditorLevelFilter(tab);
            ShowMarkdownPreview(tab);
        }
        else ShowMarkdownSource(tab);
        QueueEditorFocus(tab, FocusManager?.GetFocusedElement());

        bool CanSwitch() => IsOpenTab(tab) && !_closing && !_closed && !_workspaceSwitchPending
            && !tab.Closing && !tab.Saving && !tab.CheckingSession && tab.MarkdownButton is not null;
    }

    private void ShowMarkdownPreview(WorkTab tab, MarkdownPreview? preview = null, double? offset = null)
    {
        var editor = tab.Editor!;
        var revision = tab.Revision;
        // The text view is no longer laid out while the preview owns this tab.
        var restoreSource = CaptureEditorZoomAnchor(editor);
        if (restoreSource is not null)
        {
            tab.RestoreMarkdownSourceScroll = () =>
            {
                if (!editor.IsEffectivelyVisible || tab.Revision != revision) return;
                UpdateLayout();
                restoreSource();
            };
        }
        preview ??= new MarkdownPreview(_fontSize, offset);
        Grid.SetRow(preview, Grid.GetRow(editor));
        Grid.SetColumnSpan(preview, 2);
        ((Grid)editor.Parent!).Children.Add(preview);
        editor.IsReadOnly = true;
        editor.IsVisible = tab.MinimapDock!.IsVisible = false;
        tab.MarkdownPreview = preview;
        UpdateMarkdownIcon(tab);
        Run(() => preview.ShowAsync(editor.Document, tab.Format));
    }

    private void ShowMarkdownSource(WorkTab tab)
    {
        // A search can request the source before the idle-unloaded editor is reattached.
        if (tab.DeferredMarkdownOffset.HasValue)
        {
            tab.DeferredMarkdownOffset = null;
            if (tab.MarkdownButton is not null) UpdateMarkdownIcon(tab);
        }
        if (tab.MarkdownPreview is not { } preview) return;
        preview.Cancel();
        ((Grid)preview.Parent!).Children.Remove(preview);
        tab.MarkdownPreview = null;
        tab.Editor!.IsVisible = true;
        tab.MinimapDock!.IsVisible = ((Grid)tab.Editor.Parent!).Bounds.Width >= DocumentEditor.MinimumWidthWithMinimap;
        tab.Editor.IsReadOnly = false;
        var restoreSource = tab.RestoreMarkdownSourceScroll;
        tab.RestoreMarkdownSourceScroll = null;
        restoreSource?.Invoke();
        if (ReferenceEquals(tab, ActiveTab) && PanelHost.IsVisible) _findAll.IsEnabled = true;
        UpdateMarkdownIcon(tab);
    }
}

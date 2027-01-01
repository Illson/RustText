using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow
{
    private readonly FocusCoordinator _focus;

    internal static bool IsModifierKey(Key key) => key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
        or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    private sealed class FocusCoordinator(MainWindow window)
    {
        private long _intent;
        private (long Id, long Intent)? _restoreRequest;
        private bool _keyboardNavigationPending;

        public WorkTab? Selected => window._home ? null : window.SelectedIn(window._active);
        public WorkTab? SaveTarget => Selected is { } tab && CanReceive(tab) ? tab : null;

        private bool CanReceive(WorkTab tab) => !window._closing && !window._closed && !window._home
            && !tab.Closing && window.IsOpenTab(tab);

        // Deactivation cancels delivery, not the ownership of a still-focused local field.
        public void Deactivate() => _intent++;

        public void Invalidate()
        {
            _keyboardNavigationPending = false;
            _intent++;
        }

        // Scrolling and zoom invalidate a pending viewport restore, not a keyboard handoff.
        public void Navigate() => window._navigationVersion++;

        public void Input()
        {
            Navigate();
            _intent++;
        }

        public void GotFocus(NavigationMethod method, object? source)
        {
            _keyboardNavigationPending = method is NavigationMethod.Tab or NavigationMethod.Directional;
            if (_keyboardNavigationPending) Input();
            else if (source is not (Window or TabItem)) _intent++;
        }

        public void RecordKeyboardInput(KeyEventArgs? key = null)
        {
            // Save, workspace zoom and a rejected repeat do not choose a new input owner.
            // Never renew an intent invalidated by intervening input, even for the same tab.
            var repeat = key is { Key: Key.T, KeyModifiers: KeyModifiers.Control | KeyModifiers.Shift, Handled: false }
                && _restoreRequest is { } request && request.Intent == _intent
                && window._closedTabs.FirstOrDefault()?.Id == request.Id
                && window._workspace.ClosedTabOperations.Contains(request.Id);
            var zoom = key is { Key: Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract or Key.D0, Handled: false }
                && (key.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == KeyModifiers.Control;
            if (repeat || zoom || key is { Key: Key.S, KeyModifiers: KeyModifiers.Control, Handled: false })
                Navigate();
            else Input();
            if (_keyboardNavigationPending && key?.Key != Key.Tab && FocusedPeer() is { } tab
                && tab.Log?.HasLocalNavigationFocus == true) window.ActivateTab(tab);
            if (key is null) ResolveDocumentInput();
        }

        // A key passed on to the editor can move the caret or edit without TextInput.
        // Resolve its owner before the control checks whether it may execute the command.
        public void ResolveDocumentInput()
        {
            if (FocusedPeer() is { } tab && HasDocumentFocus(tab)) window.ActivateTab(tab);
        }

        private WorkTab? FocusedPeer()
        {
            if (window._home || window._root.Axis is null || window._active.View.IsKeyboardFocusWithin) return null;
            foreach (var group in window.Groups())
                if (group.View.IsKeyboardFocusWithin) return window.SelectedIn(group);
            return null;
        }

        public void DocumentFocused(Group group)
        {
            if (!ReferenceEquals(group, window._active) && window.SelectedIn(group) is { } tab && HasDocumentFocus(tab))
                window.ActivateTab(tab);
        }

        public void Activate(WorkTab tab)
        {
            Invalidate();
            Navigate();
            if (window._home) window.ShowGroups();
            window._active = tab.Group;
        }

        // Selection can supersede an opening handoff before the first Loaded callback.
        public void FocusSelection(WorkTab tab, TextEditor editor)
        {
            var request = Capture(tab, window.FocusManager?.GetFocusedElement());
            if (!Current(request)) return;
            if (tab.Shell is not null || request.Previous is null)
            {
                if (Available(request, editor.TextArea)) editor.TextArea.Focus();
            }
            else editor.Focus();
        }

        public void SelectEditor(WorkTab tab) => QueueEditor(tab, Select(tab, opening: true));

        public Action<WorkTab> SelectForOpen(WorkTab tab) => CaptureEditor(tab, Select(tab, opening: true));

        public Action<WorkTab> SelectForRestore(WorkTab tab, long id)
        {
            var focus = SelectForOpen(tab);
            _restoreRequest = (id, _intent);
            return focus;
        }

        public IInputElement? Select(WorkTab tab, bool opening = false)
        {
            var focused = window.FocusManager?.GetFocusedElement();
            var moveFocus = !tab.Group.View.IsKeyboardFocusWithin &&
                ((Selected is { } previous && HasDocumentFocus(previous))
                 || (focused as Visual)?.FindAncestorOfType<LogView>()?.HasLocalNavigationFocus == true);
            if (window._home) window.ShowGroups();
            window._active = tab.Group;
            // SelectionChanged activates a changed item and can start its deferred read synchronously.
            if (ReferenceEquals(tab.Group.Tabs.SelectedItem, tab.Item)) window.ActivateTab(tab);
            else tab.Group.Tabs.SelectedItem = tab.Item;
            if (moveFocus && focused is not null && (!opening || tab.Log is { EditsPagesByDefault: false }))
                Queue(tab, focused, () => tab.MarkdownPreview ?? (Control?)ToolbarEditor(tab)?.TextArea ?? tab.Log?.VisibleLogText);
            return focused;
        }

        private readonly record struct Request(long Intent, WorkTab Tab, Group Group, IInputElement? Previous);

        private Request Capture(WorkTab tab, IInputElement? previous) => new(_intent, tab, tab.Group, previous);

        private bool Current(Request request, bool allowPeer = false) =>
            request.Intent == _intent && window.IsActive && CanReceive(request.Tab)
            && ReferenceEquals(request.Group, request.Tab.Group)
            && ReferenceEquals(request.Tab, allowPeer ? window.SelectedIn(request.Group) : Selected);

        private bool Available(Request request, Control target) =>
            target.IsEffectivelyVisible && target.IsEffectivelyEnabled && ReferenceEquals(TopLevel.GetTopLevel(target), window)
            && (ReferenceEquals(target, request.Tab.Item) || request.Tab.Item.Content is Visual content && IsWithin(target, content));

        // Input within the old view may have cancelled the opening request. Carry only the
        // current focus across its replacement; the new TextArea may not be attached yet.
        public Action<WorkTab>? CaptureReplacement(WorkTab tab) =>
            (tab.Editor?.IsKeyboardFocusWithin == true || tab.MarkdownPreview?.IsKeyboardFocusWithin == true)
            && window.IsActive && ReferenceEquals(tab, Selected)
                ? CaptureEditor(tab, window.FocusManager?.GetFocusedElement()) : null;

        public Action<WorkTab> CaptureEditor(WorkTab tab, IInputElement? previous)
        {
            var request = Capture(tab, previous);
            return ready =>
            {
                if (request.Intent != _intent || !ReferenceEquals(ready, tab)) return;
                // A repeated open owns a new request, not the read started by the first command.
                if (tab.Loading && tab.Editor is null && tab.Log is null)
                    window.Run(async () =>
                    {
                        await tab.WaitForLoadAsync();
                        if (Current(request) && !tab.Loading) QueueEditor(request);
                    });
                else QueueEditor(request);
            };
        }

        public void QueueEditor(WorkTab tab, IInputElement? previous) => QueueEditor(Capture(tab, previous));

        private void QueueEditor(Request request)
        {
            var tab = request.Tab;
            if (tab.Editor is { } editor)
            {
                // A focused header hands off to its tab, even if a read replaces the editor before Loaded.
                var fromHeader = ReferenceEquals(request.Previous, tab.Item);
                Queue(request, () => tab.Editor is { } current && (fromHeader || ReferenceEquals(current, editor))
                    ? (Control?)tab.MarkdownPreview ?? current.TextArea : null, followEditor: fromHeader);
            }
            else if (tab.Log is { EditsPagesByDefault: true } log)
                Queue(request, () => ReferenceEquals(tab.Log, log) ? log.VisiblePageEditor?.TextArea : null, log.InitialPageLoad);
        }

        public void Queue(WorkTab tab, IInputElement? previous, Func<Control?> target) =>
            Queue(Capture(tab, previous), target);

        private void Queue(Request request, Func<Control?> target, Task? ready = null, bool followEditor = false)
        {
            var tab = request.Tab;
            var content = tab.Item.Content;
            if (ready is null) Dispatcher.UIThread.Post(Deliver, DispatcherPriority.Loaded);
            else window.Run(async () =>
            {
                await ready;
                Dispatcher.UIThread.Post(Deliver, DispatcherPriority.Loaded);
            });

            void Deliver()
            {
                if (!Current(request) || !followEditor && !ReferenceEquals(content, tab.Item.Content)) return;
                var focused = window.FocusManager?.GetFocusedElement();
                if ((focused is null || ReferenceEquals(focused, window) || ReferenceEquals(focused, request.Previous)
                    || ReferenceEquals(focused, tab.Item)) && target() is { } control && Available(request, control))
                    control.Focus();
            }
        }

        public Func<bool> CapturePage(WorkTab tab, LogView log, LogView.FocusReason reason)
        {
            var request = Capture(tab, window.FocusManager?.GetFocusedElement());
            if (reason == LogView.FocusReason.Replacement && !Current(request)) return static () => false;
            return () =>
            {
                // Only an explicit Edit command may activate the other visible group.
                if (!Current(request, allowPeer: reason == LogView.FocusReason.Edit) || !ReferenceEquals(tab.Log, log)
                    || !Available(request, log)) return false;
                var focused = window.FocusManager?.GetFocusedElement();
                return reason switch
                {
                    LogView.FocusReason.Query => ReferenceEquals(request.Previous, focused),
                    LogView.FocusReason.Draft => log.IsKeyboardFocusWithin,
                    _ => focused is null
                };
            };
        }
    }
}

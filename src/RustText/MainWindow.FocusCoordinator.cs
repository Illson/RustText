using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo.Logs;

namespace RustText.Demo;

// Only a key passed to and consumed by the control is input. A window shortcut
// can already be handled in the tunnel; a key without a binding can bubble unused.
internal sealed class ControlKeyRoute
{
    private KeyEventArgs? _pending;

    public void Begin(KeyEventArgs e) => _pending = e;
    public void Cancel() => _pending = null;
    public bool IsFrom(InputElement control) => ReferenceEquals(_pending?.Source, control);

    public bool WasConsumed(KeyEventArgs e)
    {
        if (!ReferenceEquals(e, _pending)) return false;
        Cancel();
        return e.Handled && e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin);
    }
}

public partial class MainWindow
{
    private readonly FocusCoordinator _focus;

    private sealed class FocusCoordinator(MainWindow window)
    {
        private long _intent;
        private long _navigationVersion;
        private Request? _pendingDocument;
        private (OpenBatch Batch, IInputElement? Returning)? _preparing;
        private readonly ControlKeyRoute _controlKeys = new();
        private bool _keyboardNavigationPending;

        // Applying an earlier command can raise SelectionChanged and GotFocus synchronously.
        // Invalidate stale handoffs, but don't treat these callbacks as a new user choice.
        private enum Effect { None, TabChange, Delivery }
        private Effect _effect;

        private readonly ref struct Applying
        {
            private readonly FocusCoordinator _owner;
            private readonly Effect _previous;

            public Applying(FocusCoordinator owner, Effect effect)
            {
                _owner = owner;
                _previous = owner._effect;
                owner._effect = effect;
            }

            public void Dispose() => _owner._effect = _previous;
        }

        public WorkTab? Selected => window._home ? null : window.SelectedIn(window._active);
        public WorkTab? SaveTarget => Selected is { } tab && CanReceive(tab) ? tab : null;

        private bool CanReceive(WorkTab tab) => !window._closing && !window._closed && !window._home
            && !tab.Closing && window.IsOpenTab(tab);

        private Navigation Input()
        {
            _preparing = null;
            _controlKeys.Cancel();
            CancelHandoff();
            return Navigate();
        }

        private void CancelHandoff()
        {
            _pendingDocument = null;
            _intent++;
        }

        // Deactivation cancels delivery, not the ownership of a still-focused local field.
        public void Deactivate() => Input();

        public void Invalidate()
        {
            _keyboardNavigationPending = false;
            Input();
        }

        // An older command can finish loading a file or editing text, but cannot select
        // its tab again. Unlike input, navigation (including zoom) need not move focus.
        public readonly struct Navigation(FocusCoordinator owner, long version)
        {
            public bool Current => owner._navigationVersion == version;
        }

        public Navigation Navigate() => new(this, ++_navigationVersion);

        public async Task<bool> PrepareViewAsync(WorkTab tab)
        {
            // A header command chooses its target before loading, even from a context menu.
            var navigation = Input();
            if (tab.Deferred is null) return true;
            var group = tab.Group;
            if (tab.Loading) await tab.WaitForLoadAsync();
            else await window.ActivateDeferredAsync(tab);
            return navigation.Current && tab.Deferred is null && CanReceive(tab)
                && ReferenceEquals(tab.Group, group);
        }

        // A search can move a selection without changing the keyboard owner.
        // A repeated request in the focused field need not raise GotFocus again.
        public void SearchNavigation(TextBox? input)
        {
            if (input?.IsKeyboardFocusWithin == true) Input();
            else Navigate();
        }

        // A command in a tab header acts on that tab, not on the group's selected document.
        public bool SelectsGroup(Group group, object? source, PointerUpdateKind kind)
        {
            if (ReferenceEquals(window._active, group)) return false;
            if (source is Visual visual && visual.FindAncestorOfType<TabItem>(includeSelf: true) is { } header
                && group.Tabs.Items.Contains(header))
                return kind is not (PointerUpdateKind.RightButtonPressed or PointerUpdateKind.MiddleButtonPressed)
                    && !IsTabButton(source);
            return true;
        }

        // The button may disappear with its tab. Preserve the actual input owner, including
        // when a transfer to a different group has not been delivered yet. Tab still works.
        public static void PreserveTabInput(object? sender, FocusChangingEventArgs e)
        {
            if (e.NavigationMethod == NavigationMethod.Pointer) e.TryCancel();
        }

        // Selection and GotFocus cover a new target. Clicking in the current field
        // can supersede a handoff without raising either event.
        public void RecordPointerInput(object? source)
        {
            if (window.FocusManager?.GetFocusedElement() is Visual focused and not Window
                && IsWithin(source as Visual, focused)) Input();
            else Navigate();
        }

        public void GotFocus(NavigationMethod method, object? source)
        {
            _keyboardNavigationPending = method is NavigationMethod.Tab or NavigationMethod.Directional;
            if (_keyboardNavigationPending) Input();
            // A control can move focus inside its own KeyDown (a button opening a field).
            // Cancel older deliveries, not the command still on its way back to the window.
            else if (source is not (Window or TabItem))
            {
                // On reactivation Avalonia may restore the control that owned input before
                // a modal prompt, before our own Loaded callback. This is not a new choice.
                if (_effect == Effect.None && _preparing is { } open
                    && (method != NavigationMethod.Unspecified || !ReferenceEquals(open.Returning, source)))
                    _preparing = null;
                CancelHandoff();
            }
        }

        // Traversal through the toolbar does not select a group. Resolve an intentional
        // stop in a local field before an actual window command looks up its target.
        public void BeforeWindowCommand()
        {
            Navigate();
            if (_keyboardNavigationPending && FocusedPeer(window._active) is { } tab
                && tab.Log?.HasLocalNavigationFocus == true) window.ActivateTab(tab);
        }

        public void BeginControlKey(KeyEventArgs key)
        {
            // Enter and ClickMode.Press can run Click inside KeyDown. Count the button's
            // input before Click, not on the way back after it reserved focus or navigation.
            if (key.Key is Key.Enter or Key.Space
                && key.Source is Button { IsFocused: true, IsEffectivelyEnabled: true })
                ResolveDocumentInput(key.Key);
            else _controlKeys.Begin(key);
        }

        public void EndControlKey(object? sender, KeyEventArgs key)
        {
            if (_controlKeys.WasConsumed(key)) ResolveDocumentInput(key.Key);
        }

        // Cut and paste check access inside the control, before the event bubbles back.
        // After dispatch a delayed clipboard read must check the actual selection again.
        public bool OwnsEditorCommand(WorkTab tab) => ReferenceEquals(tab, Selected)
            || tab.Editor?.TextArea is { IsFocused: true } area && _controlKeys.IsFrom(area)
                && ReferenceEquals(tab, InputPeer(window._active));

        public void ResolveDocumentInput(Key? key = null)
        {
            Input();
            if (InputPeer(window._active, key) is { } tab) window.ActivateTab(tab);
        }

        // The sender of a handoff and a control that actually receives input have the same owner.
        // Passing through a local field with Tab does not choose it; Tab in an editor can edit text.
        private WorkTab? InputPeer(Group relativeTo, Key? key = null)
        {
            if (FocusedPeer(relativeTo) is not { } tab) return null;
            if (HasDocumentFocus(tab)) return tab;
            return key != Key.Tab && tab.Log?.HasLocalNavigationFocus == true ? tab : null;
        }

        private WorkTab? FocusedPeer(Group relativeTo)
        {
            if (window._home || window._root.Axis is null || relativeTo.View.IsKeyboardFocusWithin) return null;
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
            if (_effect == Effect.None) Invalidate();
            else CancelHandoff();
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

        // A mode probe can suspend an open command before it has a tab. Later input or
        // another probe can take selection away; all requested files still load.
        public sealed class OpenBatch(FocusCoordinator owner)
        {
            private bool _canSelect = true;

            public ModeWait WaitForMode(IInputElement? returning = null)
            {
                if (_canSelect)
                {
                    owner.Navigate();
                    owner._preparing = (this, returning);
                }
                return new(owner, this);
            }

            public readonly struct ModeWait(FocusCoordinator coordinator, OpenBatch batch) : IDisposable
            {
                public void Dispose()
                {
                    batch._canSelect = ReferenceEquals(coordinator._preparing?.Batch, batch);
                    if (batch._canSelect) coordinator._preparing = null;
                }
            }

            public Action<WorkTab>? Select(WorkTab tab) => _canSelect ? owner.SelectForOpen(tab) : null;
        }

        // TabControl selects an item on insertion into an empty group and on removal.
        // Apply the resulting selection once, without revoking a newer open still in progress.
        public WorkTab AddPlaceholder()
        {
            using var change = new Applying(this, Effect.TabChange);
            return window.AddTab(select: false);
        }

        public void RemoveItem(WorkTab tab, bool active, Action<WorkTab>? focusNeighbor)
        {
            using var change = new Applying(this, Effect.TabChange);
            var tabs = tab.Group.Tabs;
            if (tab.Closing && ReferenceEquals(tabs.SelectedItem, tab.Item) && tabs.Items.Count > 1)
            {
                var index = tabs.SelectedIndex;
                tabs.SelectedIndex = index > 0 ? index - 1 : 1;
            }
            tabs.Items.Remove(tab.Item);
            if (!active || !ReferenceEquals(tab.Group, window._active)) return;
            if (window.SelectedIn(tab.Group) is { } next)
            {
                window.ActivateTab(next);
                focusNeighbor?.Invoke(next);
            }
            else window.RefreshToolbar(null);
        }

        public void ChooseHeader(WorkTab tab)
        {
            // Reselecting the same item need not raise SelectionChanged.
            Input();
            QueueEditor(tab, window.FocusManager?.GetFocusedElement());
        }

        public void SelectionChanged(Group group)
        {
            if (_effect == Effect.TabChange || !ReferenceEquals(group, window._active)) return;
            if (window.SelectedIn(group) is { } tab) window.ActivateTab(tab);
            else window.RefreshToolbar(null);
        }

        // An explicit open has one recipient, whether its view exists yet or not.
        public void SelectDocument(WorkTab tab) => QueueEditor(tab, SelectCore(tab));

        public Action<WorkTab> SelectForOpen(WorkTab tab) => CaptureEditor(tab, SelectCore(tab));

        // A rejected close reveals a busy tab, but is not a new choice of the current tab.
        // Leave both a pending handoff and a newer choice of input field alone.
        public void RevealBusy(WorkTab tab)
        {
            if (!ReferenceEquals(tab, Selected)) Select(tab);
        }

        public void Select(WorkTab tab)
        {
            // A previous selection may already name this tab while its handoff is pending.
            // Resolve the sender from the actual focus, just as for editor input.
            var moveFocus = InputPeer(tab.Group) is not null;
            var focused = SelectCore(tab);
            if (moveFocus) QueueEditor(tab, focused);
        }

        private IInputElement? SelectCore(WorkTab tab)
        {
            var focused = window.FocusManager?.GetFocusedElement();
            if (window._home) window.ShowGroups();
            window._active = tab.Group;
            // SelectionChanged activates a changed item and can start its deferred read synchronously.
            if (ReferenceEquals(tab.Group.Tabs.SelectedItem, tab.Item)) window.ActivateTab(tab);
            else tab.Group.Tabs.SelectedItem = tab.Item;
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

        private Request RequestDocument(WorkTab tab, IInputElement? previous)
        {
            var request = Capture(tab, previous);
            if (Current(request)) _pendingDocument = request;
            return request;
        }

        public Action<WorkTab> CaptureEditor(WorkTab tab, IInputElement? previous)
        {
            var request = RequestDocument(tab, previous);
            return ready =>
            {
                if (request.Intent == _intent && ReferenceEquals(ready, tab)) QueueDocument(request);
            };
        }

        // A failed open or a close may remove the selected tab before it receives focus.
        // Only its still-pending handoff or its own focused view can pass input to the neighbor.
        public Action<WorkTab>? CaptureNeighbor(WorkTab tab, IInputElement? beforeDisable = null)
        {
            if (!window.IsActive || !ReferenceEquals(tab, Selected)) return null;
            if (_pendingDocument is { } pending && ReferenceEquals(pending.Tab, tab)
                && ReferenceEquals(pending.Group, tab.Group))
            {
                _pendingDocument = null;
                // A field outside the disappearing tab keeps its input on failure. Only an
                // unfinished transfer from another document, or missing focus, needs a successor.
                if (window.FocusManager?.GetFocusedElement() is null or Window
                    || FocusedPeer(tab.Group) is { } peer && HasDocumentFocus(peer))
                    return next => QueueEditor(next, pending.Previous);
            }
            if (tab.Item.IsFocused || tab.Item.Content is Control { IsKeyboardFocusWithin: true }
                || beforeDisable is Visual previous && tab.Item.Content is Visual content && IsWithin(previous, content))
                return next => QueueEditor(next, beforeDisable);
            return null;
        }

        public void QueueEditor(WorkTab tab, IInputElement? previous) => QueueDocument(RequestDocument(tab, previous));

        // A tab handoff follows the selected document through loading and view replacement.
        // Waiting for its control never renews the user's request.
        private void QueueDocument(Request request)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!Current(request)) return;
                var tab = request.Tab;
                var ready = tab is { Loading: true, Editor: null, Log: null } ? tab.WaitForLoadAsync()
                    : tab.Log is { EditsPagesByDefault: true } log ? log.InitialPageLoad : null;
                if (ready is { IsCompleted: false })
                {
                    window.Run(async () =>
                    {
                        await ready;
                        if (Current(request)) QueueDocument(request);
                    });
                    return;
                }
                // During subsequent page reads the viewer owns input until the editor replaces it.
                var target = tab.MarkdownPreview ?? (Control?)ToolbarEditor(tab)?.TextArea ?? tab.Log?.VisibleLogText;
                if (_pendingDocument == request) _pendingDocument = null;
                Deliver(request, target);
            }, DispatcherPriority.Loaded);
        }

        // A specific field (e.g. the shell search) cannot follow a replacement view.
        public void Queue(WorkTab tab, IInputElement? previous, Func<Control?> target)
        {
            var request = Capture(tab, previous);
            var content = tab.Item.Content;
            Dispatcher.UIThread.Post(() =>
            {
                if (Current(request) && ReferenceEquals(content, tab.Item.Content)) Deliver(request, target());
            }, DispatcherPriority.Loaded);
        }

        private void Deliver(Request request, Control? control)
        {
            var focused = window.FocusManager?.GetFocusedElement();
            if ((focused is null || ReferenceEquals(focused, window) || ReferenceEquals(focused, request.Previous)
                || ReferenceEquals(focused, request.Tab.Item)) && control is not null && Available(request, control))
                ApplyFocus(control);
        }

        public void ApplyFocus(Control target)
        {
            using var delivery = new Applying(this, Effect.Delivery);
            target.Focus();
        }

        public Func<bool> CapturePage(WorkTab tab, LogView log, LogView.FocusReason reason)
        {
            // Explicit Edit also chooses a future target outside a keyboard route.
            if (reason == LogView.FocusReason.Edit) Input();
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
                    LogView.FocusReason.Field => ReferenceEquals(request.Previous, focused),
                    LogView.FocusReason.Draft => log.IsKeyboardFocusWithin,
                    _ => focused is null
                };
            };
        }
    }
}

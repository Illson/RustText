using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo.Logs;

namespace RustText.Demo;

public partial class MainWindow : Window
{
    private static string SplitAcrossLabel => Ui.Text("Разделить слева и справа");
    private static string SplitBelowLabel => Ui.Text("Разделить сверху и снизу");

    private readonly string[] _startupPaths;
    private readonly List<Grid> _splitGrids = [];
    private Dictionary<long, WorkTab> _tabs = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _checkpoint;
    private Group _root;
    private Group _active;
    private long _navigationVersion;
    private bool _home;
    private bool _closing;
    private Task _closeAttempt = Task.CompletedTask;
    private bool _closed;
    private bool _restartingForUpdate;
    private bool _restoreFinished;
    private bool _startEmpty;
    private bool _closeAfterStartupValidation;
    private bool _wordWrap = true;
    private double _fontSize = FocusTheme.EditorFontSize;
    private string _workspaceId = WorkspaceCatalogStore.DefaultWorkspaceId;
    private string _windowId = WorkspaceCatalogStore.PrimaryWindowId;
    private bool _shareDefaultSession;
    private string? _workspaceLoadWarning;
    private readonly Dictionary<string, WorkspaceViewState> _workspaceViews = new(StringComparer.Ordinal);
    private UserSettings Settings => _workspace.Settings;

    static MainWindow()
    {
        // Run before Avalonia's access-key handler can arm menu activation on Alt release.
        KeyDownEvent.AddClassHandler<MainWindow>(static (window, e) =>
        {
            if (e.Key is Key.LeftAlt or Key.RightAlt && !window.TopMenu.IsOpen)
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    public MainWindow() : this([])
    {
    }

    internal MainWindow(string[] startupPaths, UserSettings? settings = null)
        : this(startupPaths, new WorkspaceSession { StartupSettings = settings })
    {
    }

    private MainWindow(string[] startupPaths, WorkspaceSession workspace, string? workspaceId = null, string? windowId = null,
        bool shareDefaultSession = false, bool restoreWorkspace = true)
    {
        _workspace = workspace;
        _storage = _workspace.Storage;
        _workspaceId = workspaceId ?? WorkspaceCatalogStore.DefaultWorkspaceId;
        _windowId = windowId ?? WorkspaceCatalogStore.PrimaryWindowId;
        _shareDefaultSession = shareDefaultSession;
        _closedTabs = _workspace.GetClosedTabs(SessionStorage);
        _restoreWorkspace = restoreWorkspace;
        _workspace.Windows.Add(this);
        Closed += async (_, _) =>
        {
            _workspace.Windows.Remove(this);
            if (_workspace.Windows.All(window => window._closed))
            {
                _workspace.AutomaticUpdateTimer?.Stop();
                _workspace.AutomaticUpdateTimer = null;
            }
            if (_windowId == WorkspaceCatalogStore.PrimaryWindowId || _restartingForUpdate && HasRestorableWindowAssignment()) return;
            try
            {
                await ReleaseWindowAssignmentsAsync();
            }
            catch (Exception error) when (IsUserError(error))
            {
                SetStatus(Ui.Format($"Не удалось обновить список окон. {error.Message}"));
            }
        };
        _startupPaths = startupPaths;
        InitializeComponent();
        InitializeWindowSizeTracking();
        PropertyChanged += CaptionStateChanged;
        PropertyChanged += GlassTransparencyChanged;
        Activated += (_, _) =>
        {
            if (!_restoreFinished) return;
            FocusTheme.Apply(SelectedTheme);
            // A refresh in the background can remove the control Avalonia would refocus.
            if (!IsKeyboardFocusWithin && ActiveTab is { } tab) QueueEditorFocus(tab, FocusManager?.GetFocusedElement());
        };
        ToolTip.SetTip(CaptionMinimize, Ui.Text("Свернуть"));
        ToolTip.SetTip(CaptionMaximize, Ui.Text("Развернуть"));
        ToolTip.SetTip(CaptionClose, Ui.Text("Закрыть окно"));
        _root = _active = MakeGroup();
        BuildMenus();
        ApplyGlassToWindow(EffectiveGlassIntensity);
        BuildSearchPanel();
        _checkpoint = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _checkpoint.Tick += (_, _) =>
        {
            if (_home && DateTimeOffset.Now - _lastHomeRefresh > TimeSpan.FromSeconds(10))
            {
                _lastHomeRefresh = DateTimeOffset.Now;
                _refreshHomeTimes?.Invoke();
            }

            if (_workspace.SaveGate.CurrentCount > 0)
            {
                Run(SaveSessionAsync);
            }
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
        // Record input before controls handle it: the preview command itself then reserves
        // a newer version. Automatic search selections and queued focus are not input.
        AddHandler(PointerPressedEvent, (_, _) => _navigationVersion++, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, _) => RecordKeyboardInput(), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
                or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
            if (e.Key == Key.Tab) _navigationVersion++;
            else RecordKeyboardInput();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional) _navigationVersion++;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, TabDragMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, TabDragReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Track scroll input, not offset changes caused by search or layout.
        AddHandler(PointerWheelChangedEvent, OnWorkspacePointerWheel, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(ScrollGestureEvent, (_, e) =>
        {
            if (e.Delta != default) _navigationVersion++;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        PointerCaptureLost += TabDragCaptureLost;
        AddHandler(KeyDownEvent, OnWorkspaceKey, RoutingStrategies.Tunnel);
        Closing += WindowClosing;
        ShowGroups();
    }

    private void RecordKeyboardInput()
    {
        _navigationVersion++;
        // Tab can cross several controls. Only actual input in a peer log's local controls
        // selects its owner, before either the control or a window shortcut handles the key.
        if (_home || _root.Axis is null || _active.View.IsKeyboardFocusWithin) return;
        foreach (var group in Groups())
        {
            if (!group.View.IsKeyboardFocusWithin || SelectedIn(group) is not { } tab) continue;
            if (tab.Log?.HasLocalNavigationFocus == true) ActivateTab(tab);
            break;
        }
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        EnsureIdleUnloadTimer();
        if (!_restoreWorkspace)
        {
            ApplyTextAppearance();
            ApplyToolbarVisibility();
            RefreshHistoryMenusLocal();
            _restoreFinished = true;
            RefreshWorkspaceButton();
            _checkpoint.Start();
            ShowKnownUpdate();
            SynchronizeAutomaticUpdateTimer(runImmediately: true);
            return;
        }

        using var startup = Startup;
        await GuardAsync(async () =>
        {
            await RestoreSessionAsync();
            if (_closed) return;
            var restored = SelectedIn(_active);
            if (restored is not null && !WillCoverRestoredTab(restored))
            {
                await GuardAsync(() => OpenDeferredTabAsync(restored));
                restored = null;
            }
            if (_closed) return;
            await RestoreAssignedWorkspaceWindowsAsync();
            if (_closeAfterStartupValidation)
            {
                Close();
                return;
            }
            await OpenPathsAsync(_startupPaths);
            if (!_closed && restored is not null && ReferenceEquals(restored, SelectedIn(restored.Group)))
                await GuardAsync(() => OpenDeferredTabAsync(restored));
            if (!_closed && _tabs.Count == 0)
            {
                await ShowHomeAsync();
            }
            if (!_closed && _workspaceLoadWarning is not null)
                SetStatus(_workspaceLoadWarning);
        });
        if (_closed || _closing) return;
        _restoreFinished = true;
        RefreshWorkspaceButton();
        _checkpoint.Start();
        ShowKnownUpdate();
        SynchronizeAutomaticUpdateTimer(runImmediately: true);
    }

    private Group MakeGroup(long? id = null)
    {
        var group = new Group(id ?? NextId());
        var add = Button("+", () => { _active = group; NewTab(); });
        ToolTip.SetTip(add, Ui.Text("Новая вкладка"));
        var restore = Button("↶", () => Run(RestoreLastClosedAsync));
        ToolTip.SetTip(restore, Ui.Text("Восстановить закрытую вкладку"));
        var across = group.SplitAcrossButton = Button("│", () => SplitGroup(group, Orientation.Horizontal));
        ToolTip.SetTip(across, SplitAcrossLabel);
        AutomationProperties.SetName(across, SplitAcrossLabel);
        var below = group.SplitBelowButton = Button("─", () => SplitGroup(group, Orientation.Vertical));
        ToolTip.SetTip(below, SplitBelowLabel);
        AutomationProperties.SetName(below, SplitBelowLabel);
        group.CloseButton = Button("×", () => CloseGroup(group));
        ToolTip.SetTip(group.CloseButton, Ui.Text("Закрыть группу"));
        AutomationProperties.SetName(group.CloseButton, Ui.Text("Закрыть группу"));
        var tools = new WrapPanel { ItemSpacing = 2, Classes = { "tab-actions" } };
        foreach (var button in new[] { add, restore, across, below, group.CloseButton })
        {
            button.Classes.Add("focus-icon");
            tools.Children.Add(button);
        }

        ApplyTabHeaderSettings(group);
        group.Tabs.HeaderHeightChanged += () =>
        {
            if (!PanelHost.IsVisible) return;
            _searchPanel.UpdateHeight();
            // A wrapped tab strip can compact during arrange without changing
            // the search panel's height. Refresh row limits before the next drag.
            if (_searchPanel.AtMinimumHeight)
                foreach (var split in group.Tabs.GetVisualAncestors().OfType<VerticalSearchSplit>())
                    split.InvalidateMeasure();
        };
        group.Tabs.HeaderActions = tools;
        group.View.Children.Add(group.Tabs);
        group.Tabs.SelectionChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, group.Tabs))
            {
                var selected = SelectedIn(group);
                if (ReferenceEquals(group, _active))
                {
                    if (selected is not null) ActivateTab(selected);
                    else RefreshToolbar(null);
                }
            }
        };
        group.View.AddHandler(GotFocusEvent, (_, _) =>
        {
            if (ReferenceEquals(group, _active) || SelectedIn(group) is not { } tab) return;
            // Commands can return focus to the document via Focus(). Passing over buttons is not activation.
            if (HasDocumentFocus(tab)) ActivateTab(tab);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        group.View.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (ReferenceEquals(_active, group)) return;
            var kind = e.GetCurrentPoint(null).Properties.PointerUpdateKind;
            if (kind is PointerUpdateKind.RightButtonPressed or PointerUpdateKind.MiddleButtonPressed
                && e.Source is Visual source
                && source.FindAncestorOfType<TabItem>(includeSelf: true) is { } header
                && group.Tabs.Items.Contains(header))
            {
                return;
            }

            if (kind == PointerUpdateKind.LeftButtonPressed && PanelHost.IsVisible
                && e.Source is Visual target && target.FindAncestorOfType<Button>(includeSelf: true) is { } command)
                HoldSearchHeight(command, e.Pointer);
            _active = group;
            if (SelectedIn(group) is { } tab) ActivateTab(tab);
            else RefreshToolbar(null);
        }, RoutingStrategies.Tunnel);
        group.Tabs.DoubleTapped += (_, e) =>
        {
            var inTabBar = false;
            for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent())
            {
                if (visual is TabItem || visual is Avalonia.Controls.Button || visual is Avalonia.Controls.Primitives.ScrollBar)
                {
                    break;
                }

                if (visual is Border { Name: "TabBar" })
                {
                    inTabBar = true;
                    break;
                }
            }

            if (inTabBar && !new Rect(tools.Bounds.Size).Contains(e.GetPosition(tools)))
            {
                _active = group;
                NewTab();
            }
        };
        return group;
    }

    private WorkTab AddTab(long? id = null, Group? group = null, bool select = true) =>
        AddTabTo(_tabs, group ?? _active, id, select);

    private WorkTab AddTabTo(Dictionary<long, WorkTab> tabs, Group group, long? id, bool select, int? insertIndex = null)
    {
        var tab = new WorkTab(id ?? NextId(), group);
        _workspace.NextId = Math.Max(_workspace.NextId, tab.Id);
        var label = new TextBlock
        {
            Text = Ui.Text("Без имени"), TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 200, VerticalAlignment = VerticalAlignment.Center
        };
        var dirtyMark = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 5, Height = 5, Fill = FocusTheme.Success, Opacity = 0,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        var close = Button("", () => Run(() => CloseTabAsync(tab)));
        close.VerticalContentAlignment = VerticalAlignment.Center;
        close.Content = new Avalonia.Controls.Shapes.Path
        {
            Width = 12, Height = 12, Data = Geometry.Parse("M 2,2 L 10,10 M 10,2 L 2,10"),
            Stroke = FocusTheme.Muted, StrokeThickness = 1.65, StrokeLineCap = PenLineCap.Round
        };
        close.Classes.Add("focus-icon");
        AutomationProperties.SetName(close, Ui.Text("Закрыть вкладку"));
        ToolTip.SetTip(close, Ui.Text("Закрыть вкладку"));
        var header = new DockPanel { HorizontalSpacing = 5 };
        var title = new DockPanel();
        var pinMark = new Avalonia.Controls.Shapes.Path
        {
            Width = 12, Height = 12, Data = Geometry.Parse("M 3,2 L 9,2 M 4,2 L 4,6 L 2,8 L 10,8 L 8,6 L 8,2 M 6,8 L 6,11"),
            Stroke = FocusTheme.Accent, StrokeThickness = 1.25, StrokeLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0), IsVisible = false, IsHitTestVisible = false
        };
        var draftMark = new Avalonia.Controls.Shapes.Path
        {
            Width = 12, Height = 12,
            Data = Geometry.Parse("M 4.8,7.2 L 7.2,4.8 M 6.3,4.1 L 8.1,2.3 A 2.1,2.1 0 0 1 11.1,5.3 L 9.3,7.1 M 5.7,7.9 L 3.9,9.7 A 2.1,2.1 0 0 1 .9,6.7 L 2.7,4.9"),
            Stroke = FocusTheme.Warning, StrokeThickness = 1.25, StrokeLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false, IsHitTestVisible = false
        };
        var draftLabel = Ui.Text("Черновик");
        AutomationProperties.SetName(draftMark, draftLabel);
        title.Children.Add(pinMark);
        title.Children.Add(label);
        var loadMark = new TextBlock
        {
            IsVisible = false, FontSize = 12, Foreground = FocusTheme.Accent,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        var marks = new Grid { Width = 13, Background = Brushes.Transparent };
        marks.Children.Add(dirtyMark);
        marks.Children.Add(draftMark);
        marks.Children.Add(loadMark);
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(marks, Dock.Right);
        DockPanel.SetDock(tab.LineCountLabel, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(marks);
        header.Children.Add(tab.LineCountLabel);
        header.Children.Add(title);
        tab.Label = label;
        tab.PinMark = pinMark;
        tab.DraftMark = draftMark;
        tab.DirtyMark = dirtyMark;
        tab.LoadMark = loadMark;
        tab.HeaderMarks = marks;
        tab.Item.Classes.Add("focus-tab");
        tab.Item.Header = header;
        tab.Item.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(null).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed) return;
            e.Handled = true;
            Run(() => CloseTabAsync(tab));
        }, RoutingStrategies.Tunnel);
        AttachTabMenu(tab);
        RegisterTabDrag(tab);
        tab.Item.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (!e.Handled && e.InitialPressMouseButton == MouseButton.Left && _draggedTabId != tab.Id
                && ReferenceEquals(tab, ActiveTab) && !IsTabButton(e.Source))
            {
                QueueEditorFocus(tab, FocusManager?.GetFocusedElement());
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        tab.Item.DoubleTapped += (_, e) =>
        {
            if (IsTabButton(e.Source)) return;
            e.Handled = true;
            if (Settings.CloseTabOnDoubleClick && _draggedTabId != tab.Id) Run(() => CloseTabAsync(tab));
        };
        tabs.Add(tab.Id, tab);
        try
        {
            if (insertIndex is { } index) group.Tabs.Items.Insert(Math.Clamp(index, 0, group.Tabs.Items.Count), tab.Item);
            else group.Tabs.Items.Add(tab.Item);
        }
        catch
        {
            RemoveTab(tab, tabs);
            throw;
        }
        if (select)
        {
            _active = group;
            group.Tabs.SelectedItem = tab.Item;
            ActivateTab(tab);
        }

        return tab;
    }

    private async Task OpenTabLevelFilterAsync(WorkTab tab)
    {
        if (_closing || _closed || _workspaceSwitchPending || tab.Loading || tab.Closing || tab.Saving || tab.CheckingSession)
            return;
        if (tab.Deferred is not null) await ActivateDeferredAsync(tab);
        if (_closing || _closed || _workspaceSwitchPending || tab.Closing || tab.Deferred is not null
            || !_tabs.TryGetValue(tab.Id, out var current) || !ReferenceEquals(current, tab)) return;

        if (!ReferenceEquals(tab, ActiveTab)) Select(tab);
        if (tab.Log is { CanFilterLevels: true } log) log.OpenInlineLevelFilter();
        else if (tab.Editor is not null) ShowEditorLevelFilter(tab);
        else SetStatus(Ui.Text("Фильтр уровней недоступен для этой вкладки."));
    }

    private void MoveTab(WorkTab tab, Group target, WorkTab? before)
    {
        if (ReferenceEquals(tab, before))
        {
            return;
        }

        tab.Group.Tabs.Items.Remove(tab.Item);
        var insertion = before is null ? target.Tabs.Items.Count : target.Tabs.Items.IndexOf(before.Item);
        target.Tabs.Items.Insert(Math.Max(0, insertion), tab.Item);
        tab.Group = target;

        _active = target;
        target.Tabs.SelectedItem = tab.Item;
        ActivateTab(tab);
    }

    private void SplitGroup(Group group, Orientation orientation)
    {
        if (_home || _closing || _closed || _workspaceSwitchPending || group.Axis is not null)
        {
            return;
        }

        var movedTab = group.Tabs.Items.Count > 1 ? SelectedIn(group) : null;
        var focused = FocusManager?.GetFocusedElement() as Control;
        var restoreFocus = movedTab?.Item.Content is Visual content && IsWithin(focused, content);
        var second = MakeGroup();
        var split = new Group(NextId()) { Axis = orientation, First = group, Second = second };
        _root = ReplaceGroup(_root, group, split);
        _active = second;
        ShowGroups();
        if (movedTab is not null)
        {
            MoveTab(movedTab, second, null);
            if (restoreFocus) QueueTabFocus(movedTab, focused, () => focused);
        }
        else
        {
            NewTab();
        }
    }

    private static Group ReplaceGroup(Group node, Group source, Group target)
    {
        if (ReferenceEquals(node, source))
        {
            return target;
        }

        if (node.First is { } first && node.Second is { } second)
        {
            node.First = ReplaceGroup(first, source, target);
            node.Second = ReplaceGroup(second, source, target);
        }

        return node;
    }

    private void CloseGroup(Group group)
    {
        var parent = FindParentGroup(_root, group);
        if (group.Axis is not null || parent is not { First: { } first, Second: { } second })
        {
            return;
        }

        var closingFirst = ReferenceEquals(group, first);
        var sibling = closingFirst ? second : first;
        var neighbor = closingFirst ? Groups(sibling).First() : Groups(sibling).Last();
        var keepActive = ReferenceEquals(_active, group);
        var selected = keepActive ? SelectedIn(group) ?? SelectedIn(neighbor) : SelectedIn(neighbor);
        if (keepActive)
        {
            _active = neighbor;
        }

        var tabsByItem = _tabs.Values.Where(tab => ReferenceEquals(tab.Group, group)).ToDictionary(tab => tab.Item);
        var insertion = closingFirst ? 0 : neighbor.Tabs.Items.Count;
        foreach (var item in group.Tabs.Items.OfType<TabItem>().ToArray())
        {
            var tab = tabsByItem[item];
            group.Tabs.Items.Remove(item);
            tab.Group = neighbor;
            neighbor.Tabs.Items.Insert(insertion++, item);
        }

        _root = ReplaceGroup(_root, parent, sibling);
        ShowGroups();
        if (selected is not null)
        {
            neighbor.Tabs.SelectedItem = selected.Item;
        }
        if (SelectedIn(_active) is { } active)
        {
            ActivateTab(active);
        }
    }

    private static Group? FindParentGroup(Group node, Group child)
    {
        if (node is not { First: { } first, Second: { } second })
        {
            return null;
        }

        return ReferenceEquals(first, child) || ReferenceEquals(second, child) ? node
            : FindParentGroup(first, child) ?? FindParentGroup(second, child);
    }

    private void ShowGroups()
    {
        _refreshHome = null;
        _refreshHomeTimes = null;
        _home = false;
        WorkspaceHost.Background = null;
        WorkspaceHost.Content = null;
        foreach (var grid in _splitGrids)
        {
            grid.Children.Clear();
        }

        _splitGrids.Clear();
        foreach (var group in Groups())
        {
            ApplyTabHeaderSettings(group);
            group.CloseButton.IsEnabled = !ReferenceEquals(group, _root);
            group.CloseButton.IsVisible = group.CloseButton.IsEnabled;
        }
        WorkspaceHost.Content = BuildGroupView(_root);
        var selected = SelectedIn(_active);
        SetCaption(selected?.Label.Text);
        RefreshToolbar(selected);
    }

    private Control BuildGroupView(Group group)
    {
        if (group.Axis is null || group.First is null || group.Second is null)
        {
            return group.View;
        }

        var first = BuildGroupView(group.First);
        var second = BuildGroupView(group.Second);
        var horizontal = group.Axis == Orientation.Horizontal;
        var split = horizontal ? new Grid() : new VerticalSearchSplit(this, group);
        _splitGrids.Add(split);
        var splitter = new GridSplitter
        {
            Background = FocusTheme.Border,
            ResizeDirection = horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows
        };
        if (horizontal)
        {
            split.ColumnDefinitions = new ColumnDefinitions
            {
                new(new GridLength(group.Ratio, GridUnitType.Star)),
                new(new GridLength(5)),
                new(new GridLength(1 - group.Ratio, GridUnitType.Star))
            };
            Grid.SetColumn(splitter, 1);
        }
        else
        {
            split.RowDefinitions = new RowDefinitions
            {
                new(new GridLength(group.Ratio, GridUnitType.Star)),
                new(new GridLength(5)),
                new(new GridLength(1 - group.Ratio, GridUnitType.Star))
            };
            Grid.SetRow(splitter, 1);
        }

        // Reused group views retain the attached coordinates from their previous split.
        Grid.SetColumn(first, 0);
        Grid.SetRow(first, 0);
        Grid.SetColumn(second, horizontal ? 2 : 0);
        Grid.SetRow(second, horizontal ? 0 : 2);

        splitter.DragCompleted += (_, _) =>
        {
            var left = horizontal ? first.Bounds.Width : first.Bounds.Height;
            var right = horizontal ? second.Bounds.Width : second.Bounds.Height;
            if (left + right > 0)
            {
                group.Ratio = Math.Clamp(left / (left + right), .1, .9);
                if (!horizontal && PanelHost.IsVisible) _searchPanel.UpdateHeight();
            }
        };
        split.Children.Add(first);
        split.Children.Add(splitter);
        split.Children.Add(second);
        return split;
    }

    private void ApplyTabHeaderSettings()
    {
        foreach (var group in Groups()) ApplyTabHeaderSettings(group);
    }

    private void ApplyTabHeaderSettings(Group group)
    {
        group.Tabs.MaxTabRows = Settings.MaxTabRows;
        group.SplitAcrossButton.IsVisible = group.SplitBelowButton.IsVisible = Settings.ShowTabSplitButtons;
    }

    private IEnumerable<Group> Groups(Group? node = null)
    {
        node ??= _root;
        if (node.Axis is null)
        {
            yield return node;
            yield break;
        }

        foreach (var group in Groups(node.First!))
        {
            yield return group;
        }

        foreach (var group in Groups(node.Second!))
        {
            yield return group;
        }
    }

    private WorkTab? SelectedIn(Group group) =>
        group.Tabs.SelectedItem is TabItem item ? _tabs.Values.FirstOrDefault(tab => ReferenceEquals(tab.Item, item)) : null;

    private WorkTab? ActiveTab => _home ? null : SelectedIn(_active);
    private long NextId() => ++_workspace.NextId;

    private void ActivateTab(WorkTab tab)
    {
        _navigationVersion++;
        if (_home)
        {
            ShowGroups();
        }

        _active = tab.Group;
        tab.LastWorked = DateTimeOffset.Now;
        if (tab.Shell?.HistorySearch is { } search)
            QueueTabFocus(tab, null, () => tab.Shell?.HistorySearch == search ? search : null);
        if (tab.Deferred is not null && !tab.Loading && !tab.CheckingSession && !_mountingSessionTabs)
        {
            Run(() => OpenDeferredTabAsync(tab));
        }

        UpdateStatus(tab);
        if (tab.IsTool && PanelHost.IsVisible) CloseSearchPanel();
        else RefreshSearchForActiveTab();
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is { Length: > 0 })
        {
            e.DragEffects = DragDropEffects.Copy;
        }
    }

    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is { Length: > 0 } files)
        {
            var paths = new List<string>(files.Length);
            foreach (var file in files)
            {
                using (file)
                {
                    if (file.TryGetLocalPath() is { } path)
                    {
                        paths.Add(path);
                    }
                }
            }

            e.Handled = true;
            Run(() => OpenPathsAsync(paths));
        }
    }

    private void SetClosing(bool closing)
    {
        _closing = closing;
        // A clipboard read may finish on a detached page, even when the window is disabled.
        foreach (var tab in LoadedWorkspaceTabs())
            tab.Log?.SetWindowCloseInputBlocked(closing);
        if (closing)
        {
            CancelTabDrag();
            _checkpoint.Stop();
        }
        else _checkpoint.Start();
    }

    private async Task SelectPendingPageAsync(WorkTab tab)
    {
        if (!IsOpenTab(tab))
        {
            // Use the owning view (including the empty startup workspace), not a window-local tab number.
            var workspace = _workspaceViews.FirstOrDefault(pair =>
                ReferenceEquals(pair.Value.Tabs.GetValueOrDefault(tab.Id), tab)).Key;
            if (workspace is null) return;
            await SwitchWorkspaceWithGateAsync(workspace);
            if (!IsOpenTab(tab)) return;
        }
        Select(tab);
        QueueTabFocus(tab, FocusManager?.GetFocusedElement(), () => tab.Log?.VisiblePageEditor?.TextArea);
    }

    private async void WindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closed)
        {
            return;
        }

        if (_validatingStartupSession)
        {
            if (_windowId != WorkspaceCatalogStore.PrimaryWindowId && HasRestorableWindowAssignment()
                || LoadedWorkspaceTabs().Any(tab => !tab.CheckingSession && (tab.Dirty || tab.Saving || tab.Log?.HasPendingEdit == true)))
            {
                _closeAfterStartupValidation = true;
                e.Cancel = true;
            }
            else
            {
                CloseWorkspaceContents();
            }
            return;
        }

        e.Cancel = true;
        if (_closing)
        {
            return;
        }

        if (LoadedWorkspaceTabs().Any(tab => tab.Closing))
        {
            SetStatus(Ui.Text("Дождитесь сохранения закрываемой вкладки."));
            return;
        }
        if (LoadedWorkspaceTabs().FirstOrDefault(tab => tab.Saving || tab.Log?.IsWritingPage == true) is { } pending)
        {
            if (IsOpenTab(pending)) Select(pending);
            SetStatus(Ui.Text("Завершите сохранение или отмените правки страницы перед закрытием окна."));
            return;
        }
        if (_workspaceSwitchPending)
        {
            SetStatus(Ui.Text("Дождитесь завершения переключения пространства перед закрытием окна."));
            return;
        }

        // A page prompt or a failed session save can still leave this window open.
        var closeAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closeAttempt = closeAttempt.Task;
        SetClosing(true);
        var closeGateHeld = false;
        var switchGateHeld = false;
        var sessionSaved = false;
        (TextEditor Editor, bool WasEnabled)[] closingEditors = [];
        var priorHistory = new List<ClosingSessionHistory>();
        try
        {
            _themeMenu.IsSubMenuOpen = false;
            await _glassMenuSave;
            foreach (var tab in LoadedWorkspaceTabs().Where(tab => tab.Log?.HasPendingEdit == true).ToArray())
            {
                if (!IsOpenTab(tab))
                {
                    // A change of workspace needs a fresh close decision in the owning context.
                    await SelectPendingPageAsync(tab);
                    if (IsOpenTab(tab)) SetStatus(Ui.Text("Завершите сохранение или отмените правки страницы перед закрытием окна."));
                    return;
                }
                if (!await ResolvePendingPageAsync(tab)) return;
            }
            await _workspace.CloseGate.WaitAsync();
            closeGateHeld = true;
            await _workspace.WorkspaceSwitchGate.WaitAsync();
            switchGateHeld = true;
            if (_closed) return;

            var closingViews = _workspaceViews.Values.Prepend(CaptureWorkspaceView()).ToArray();
            closingEditors = closingViews.Select(view => view.Storage).Distinct()
                .SelectMany(storage => SessionViews(storage, null))
                .SelectMany(pair => pair.View.Tabs.Values)
                .Select(tab => tab.Editor)
                .OfType<TextEditor>()
                .Distinct()
                .Select(editor => (editor, editor.IsEnabled))
                .ToArray();
            foreach (var (editor, _) in closingEditors) editor.IsEnabled = false;

            await ArchiveClosingSharedViewsAsync(closingViews, priorHistory);
            await SaveSessionAsync();
            await PreserveDetachedDraftsOnCloseAsync();
            await _storage.DrainSearchHistoryAsync(CancellationToken.None);
            await PreserveBorrowedWindowAssignmentAsync();
            foreach (var store in _archivedClosingStores)
                if (!PreserveEmptyHistory(store)) StorageService.TrimClosedBookmarks(_workspace.GetClosedTabs(store));
            sessionSaved = true;

            CloseWorkspaceContents();
            Close();
            if (priorHistory.Count > 0) RefreshHistoryMenus();
        }
        catch (Exception error) when (IsUserError(error) && !sessionSaved)
        {
            RestoreClosingSessionHistory(priorHistory);

            SetStatus(Ui.Format($"Не удалось записать сессию. {error.Message}"));
        }
        finally
        {
            foreach (var (editor, wasEnabled) in closingEditors) editor.IsEnabled = wasEnabled;
            if (switchGateHeld) _workspace.WorkspaceSwitchGate.Release();
            if (closeGateHeld) _workspace.CloseGate.Release();
            if (!_closed) SetClosing(false);
            closeAttempt.SetResult();
        }
    }

    private void CloseWorkspaceContents()
    {
        _closing = _closed = true;
        CancelTabDrag();
        _idleUnloadTimer?.Stop();
        _lifetime.Cancel();
        _searchCancellation?.Cancel();
        foreach (var tab in LoadedWorkspaceTabs().ToArray()) ReleaseTabContents(tab);
        _workspaceViews.Clear();
    }

    private void ReleaseTabContents(WorkTab tab)
    {
        tab.LoadCancellation?.Cancel();
        tab.ProxyChecker?.Dispose();
        tab.ProcessFinder?.Dispose();
        tab.Log?.Close();
        tab.Log = null;
        tab.ConsoleText?.Dispose();
        tab.Console?.Dispose();
        tab.Console = null;
        tab.Shell?.Dispose();
        tab.Shell = null;
        DetachEditor(tab);
        tab.Item.Content = null;
    }

    private void HomeClicked(object? sender, RoutedEventArgs e) => Run(ShowHomeAsync);

    private void Run(Func<Task> action) => _ = GuardAsync(action);

    private async Task GuardAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                SetStatus(Ui.Text("Операция отменена."));
            }
        }
        catch (Exception error) when (IsUserError(error))
        {
            if (!_closed)
            {
                SetStatus(WorkspaceCatalogStore.ErrorMessage(error));
            }
        }
    }

    private static bool IsUserError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException or TimeoutException
        or System.Text.Json.JsonException or System.Text.RegularExpressions.RegexMatchTimeoutException
        or System.ComponentModel.Win32Exception or HttpRequestException;

    private void SetStatus(string? message) => StatusText.Text = message;

    private void SetCaption(string? document)
    {
        Title = document is null ? "RustText" : $"{document} — RustText";
    }

    private static Button Button(string label, Action action)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => action();
        return button;
    }

    private static MenuItem Command(string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuItem MenuGroup(string label, params object[] items)
    {
        var group = new MenuItem { Header = label };
        foreach (var item in items)
        {
            group.Items.Add(item);
        }

        return group;
    }

    private async Task CopyTextAsync(string? text)
    {
        if (text is not null && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    internal async Task ReceivePathsAsync(IReadOnlyList<string> paths, bool activate)
    {
        if (activate && !_closed && !_closing)
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();
        }
        await GuardAsync(() => OpenPathsAsync(paths));
    }

    private sealed class Group(long id)
    {
        public long Id { get; } = id;
        public Grid View { get; } = new();
        public WorkspaceTabs Tabs { get; } = new();
        public Button SplitAcrossButton { get; set; } = null!;
        public Button SplitBelowButton { get; set; } = null!;
        public Button CloseButton { get; set; } = null!;
        public Orientation? Axis { get; init; }
        public Group? First { get; set; }
        public Group? Second { get; set; }
        public double Ratio { get; set; } = .5;
        public DraftTransferNotice? TransferNotice { get; set; }
    }
}

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal sealed class ProxyCheckerView : UserControl, IDisposable
{
    private const double ResultRowMinHeight = 27;
    private static readonly FontFamily AddressFont = new("Cascadia Mono, Consolas, monospace");
    private static readonly ProxyProtocol[] Protocols = [ProxyProtocol.Http, ProxyProtocol.Https, ProxyProtocol.Socks5];
    private static readonly TimeSpan ResultBatchBudget = TimeSpan.FromMilliseconds(6);

    private readonly TextEditor _input = new()
    {
        Name = "ProxyCheckerInput",
        Background = FocusTheme.Editor,
        Foreground = FocusTheme.Text,
        Document = new TextDocument(),
        FontFamily = AddressFont,
        FontSize = FocusTheme.EditorFontSize,
        ShowLineNumbers = true,
        LineNumbersForeground = FocusTheme.Gutter,
        LineNumbersMargin = new Thickness(6, 0, 8, 0),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private readonly ComboBox _protocol = new()
    {
        Name = "ProxyCheckerDefaultProtocol",
        ItemsSource = Protocols.Select(ProtocolName).ToArray(),
        SelectedIndex = 0,
        MinWidth = 88
    };

    private readonly NumericUpDown _timeout = Number(5, 1, 120);
    private readonly NumericUpDown _parallelism = Number(8, 1, int.MaxValue);
    private readonly CheckBox _lookupRegion = new() { Name = "ProxyCheckerLookupRegion", Content = Ui.Text("Проверять регион") };
    private readonly Button _start = new() { Content = Ui.Text("Проверить"), Classes = { "focus-primary" } };
    private readonly Button _stop = new() { Content = Ui.Text("Остановить") };
    private readonly ComboBox _copyFilter = new RegionFilter { Name = "ProxyCheckerCopyFilter" };
    private readonly CheckBox _includeRegion = new() { Name = "ProxyCheckerIncludeRegion", Content = Ui.Text("С регионом") };
    private readonly List<string> _regions = [];
    private readonly Button _copy = new() { Content = Ui.Text("Копировать рабочие") };
    private readonly Button _delay = new() { Content = Ui.Text("Задержка ↕"), Classes = { "focus-quiet" } };
    private readonly Button[] _filters = [new(), new(), new()];
    private readonly TextBlock _progress = Label("");
    private readonly TextBlock _empty = Label("");
    private readonly ScrollViewer _footerScroll;
    private readonly List<ProxyCheckResult> _results = [];
    private readonly ObservableCollection<ProxyCheckResult> _visibleResults = [];
    private readonly ConcurrentQueue<ProxyCheckResult> _pending = new();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private CancellationTokenSource? _run;
    private int _filter;
    private bool? _ascending;
    private int _working;
    private int _total;
    private bool _disposed;

    public ProxyCheckerView()
    {
        Name = nameof(ProxyCheckerView);
        _input.Options.EnableHyperlinks = false;
        _input.Options.EnableEmailHyperlinks = false;
        AutomationProperties.SetName(_input, Ui.Text("Список прокси"));
        ToolTip.SetTip(_protocol, Ui.Text("Протокол для строк без http://, https:// или socks5://"));
        AutomationProperties.SetName(_copyFilter, Ui.Text("Регион для копирования"));
        ToolTip.SetTip(_copyFilter, Ui.Text("Регион для копирования"));
        ToolTip.SetTip(_includeRegion, Ui.Text("Добавляет регион после адреса через табуляцию. Сначала включите проверку региона."));
        ResetCopyFilter();
        ToolTip.SetTip(_copy, Ui.Text("Копирует адреса со схемой и введёнными данными авторизации"));
        _parallelism.Name = "ProxyCheckerParallelism";
        ToolTip.SetTip(_parallelism, Ui.Text("Не больше числа адресов. Высокая параллельность увеличивает нагрузку на сеть."));
        ToolTip.SetTip(_lookupRegion, Ui.Text("После проверки определяет регион выходного IP через ipwho.is. Запрос идёт через проверяемый прокси."));

        var commands = new WrapPanel
        {
            Margin = new Thickness(10, 8),
            ItemSpacing = 8,
            LineSpacing = 6,
            Children =
            {
                _start, _stop, LabeledField(Ui.Text("Без схемы"), _protocol),
                LabeledField(Ui.Text("Тайм-аут, с"), _timeout, wrap: true), LabeledField(Ui.Text("Параллельно"), _parallelism), _lookupRegion
            }
        };
        var toolbar = new Border
        {
            Child = ScrollPanel(commands),
            Background = FocusTheme.Panel,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1)
        };

        var inputHint = Label(Ui.Text("По одному адресу на строку"));
        inputHint.TextTrimming = TextTrimming.CharacterEllipsis;
        var inputHeader = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(10, 7),
            Children = { new TextBlock { Text = Ui.Text("Список прокси"), FontWeight = FontWeight.SemiBold }, inputHint }
        };
        // The editor's horizontal scrollbar overlays the last line on long addresses.
        double InputLineHeight() => _input.TextArea.TextView.DefaultLineHeight
            + (this.FindResource("ScrollBarSize") is double size ? size : 0);
        var left = Pane(inputHeader, _input, InputLineHeight);

        var filters = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, Margin = new Thickness(8, 7) };
        for (var i = 0; i < _filters.Length; i++)
        {
            var filter = i;
            _filters[i].Click += (_, _) =>
            {
                _filter = filter;
                UpdateFilter();
            };
            filters.Children.Add(_filters[i]);
        }

        var tableHeader = new Border
        {
            Background = FocusTheme.Panel,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 1),
            Child = Columns(Cell(Ui.Text("Прокси"), FocusTheme.Text), Cell(Ui.Text("Статус"), FocusTheme.Text),
                _delay, Cell(Ui.Text("Регион / детали"), FocusTheme.Text))
        };
        var list = new ListBox
        {
            Background = FocusTheme.Editor,
            ItemsSource = _visibleResults,
            ItemTemplate = new FuncDataTemplate<ProxyCheckResult>((result, _) => result is null ? null : CreateRow(result), supportsRecycling: false)
        };
        list.Styles.Add(new Style(s => s.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(PaddingProperty, new Thickness(0)),
                new Setter(MinHeightProperty, ResultRowMinHeight)
            }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center;
        _empty.IsHitTestVisible = false;
        var results = new Panel { Children = { list, _empty } };
        var right = Pane(new StackPanel { Children = { filters, tableHeader } }, results, () => ResultRowMinHeight);

        var splitter = new GridSplitter
        {
            Background = FocusTheme.Border,
            ResizeDirection = GridResizeDirection.Columns
        };
        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,2*"),
            Children = { left, splitter, right }
        };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(right, 2);

        var copyOptions = new WrapPanel
        {
            ItemSpacing = 8, LineSpacing = 4,
            Children = { _copyFilter, _includeRegion, _copy }
        };
        var footer = new WrapPanel
        {
            Margin = new Thickness(10, 6),
            ItemSpacing = 8, LineSpacing = 4,
            Children = { _progress, copyOptions }
        };
        _progress.TextWrapping = TextWrapping.Wrap;
        ToolTip.SetTip(_progress, Ui.Format($"Адрес проверки: {ProxyChecker.ProbeUrl}"));
        _footerScroll = ScrollPanel(footer);
        var status = new Border
        {
            Child = _footerScroll,
            Background = FocusTheme.Panel,
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0)
        };

        Content = new CheckerLayout(toolbar, status, body, () =>
        {
            var inputHeight = inputHeader.DesiredSize.Height + InputLineHeight();
            var resultsHeight = filters.DesiredSize.Height + tableHeader.DesiredSize.Height + ResultRowMinHeight;
            return Math.Ceiling(Math.Max(inputHeight, resultsHeight));
        })
        {
            Background = FocusTheme.Editor,
            Children = { toolbar, status, body }
        };
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);

        Loaded += (_, _) => _input.TextArea.Focus();
        _start.Click += async (_, _) => await CheckAsync();
        _stop.Click += (_, _) =>
        {
            _stop.IsEnabled = false;
            _run?.Cancel();
        };
        _copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await CopyWorkingAsync(clipboard.SetTextAsync);
        };
        _delay.Click += (_, _) =>
        {
            _ascending = _ascending is null ? true : !_ascending.Value;
            _delay.Content = _ascending == true ? Ui.Text("Задержка ↑") : Ui.Text("Задержка ↓");
            UpdateFilter();
        };
        _input.TextChanged += (_, _) => _start.IsEnabled = _run is null && _input.Document.TextLength > 0;
        _refresh.Tick += (_, _) => ReceiveResults();
        UpdateControls();
        UpdateResults();
        _progress.Text = Ui.Text("Проверка через connectivitycheck.gstatic.com");
    }

    private sealed class RegionFilter : ComboBox
    {
        protected override Type StyleKeyOverride => typeof(ComboBox);

        // Keep a stable width when the selection changes, but never push the arrow out of the column.
        protected override Size MeasureOverride(Size availableSize) =>
            base.MeasureOverride(availableSize).WithWidth(Math.Min(180, availableSize.Width));
    }

    private static DockPanel Pane(Control header, Control content, Func<double> lineHeight)
    {
        var scroll = ScrollPanel(header, lineHeight);
        DockPanel.SetDock(scroll, Dock.Top);
        return new DockPanel { Children = { scroll, content } };
    }

    private sealed class HeaderScroll(Func<double> lineHeight) : ScrollViewer
    {
        protected override Type StyleKeyOverride => typeof(ScrollViewer);

        protected override Size MeasureOverride(Size availableSize) =>
            base.MeasureOverride(availableSize.WithHeight(Math.Max(0, availableSize.Height - Math.Ceiling(lineHeight()))));
    }

    private sealed class CheckerLayout(Control toolbar, Control status, Control body, Func<double> minimumBodyHeight) : DockPanel
    {
        // Two status lines with the top margin and separator, or a full row of buttons.
        private const double CommandRowHeight = 43;
        private const double CompactFooterHeight = 56;
        private bool _compact;
        private bool _sideCommands;

        protected override Size MeasureOverride(Size availableSize)
        {
            // At minimum window height even the smallest global search leaves too little
            // room for a command row above the filter and a result. Use the sides instead.
            _sideCommands = availableSize.Height < CommandRowHeight + 2 * ResultRowMinHeight;
            if (_sideCommands)
            {
                var side = availableSize.WithWidth(availableSize.Width / 4);
                toolbar.Measure(side);
                status.Measure(side);
                body.Measure(availableSize.WithWidth(availableSize.Width / 2));
                return new Size(toolbar.DesiredSize.Width + body.DesiredSize.Width + status.DesiredSize.Width,
                    Math.Max(body.DesiredSize.Height, Math.Max(toolbar.DesiredSize.Height, status.DesiredSize.Height)));
            }

            // Reserve a full line below the wrapping headers before measuring both command areas.
            body.Measure(availableSize);
            var chromeHeight = Math.Max(0, availableSize.Height - minimumBodyHeight());
            // In a short split, share one row between both independently scrollable command areas.
            _compact = chromeHeight < CommandRowHeight + CompactFooterHeight;
            if (_compact)
            {
                var commands = new Size(availableSize.Width / 2, CommandRowHeight);
                toolbar.Measure(commands);
                status.Measure(commands);
                body.Measure(availableSize.WithHeight(Math.Max(0, availableSize.Height - CommandRowHeight)));
                return new Size(Math.Max(body.DesiredSize.Width, toolbar.DesiredSize.Width + status.DesiredSize.Width),
                    CommandRowHeight + body.DesiredSize.Height);
            }

            status.Measure(availableSize.WithHeight(chromeHeight));
            // Leave room for a two-line status or a full control when both bars need to scroll.
            var reservedFooter = Math.Min(status.DesiredSize.Height, CompactFooterHeight);
            toolbar.Measure(availableSize.WithHeight(chromeHeight - reservedFooter));
            status.Measure(availableSize.WithHeight(chromeHeight - toolbar.DesiredSize.Height));
            var dockedHeight = toolbar.DesiredSize.Height + status.DesiredSize.Height;
            body.Measure(availableSize.WithHeight(availableSize.Height - dockedHeight));
            return new Size(Math.Max(body.DesiredSize.Width, Math.Max(toolbar.DesiredSize.Width, status.DesiredSize.Width)),
                dockedHeight + body.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (_sideCommands)
            {
                var side = finalSize.Width / 4;
                toolbar.Arrange(new Rect(0, 0, side, finalSize.Height));
                body.Arrange(new Rect(side, 0, finalSize.Width / 2, finalSize.Height));
                status.Arrange(new Rect(finalSize.Width - side, 0, side, finalSize.Height));
                return finalSize;
            }
            if (!_compact) return base.ArrangeOverride(finalSize);
            var half = finalSize.Width / 2;
            toolbar.Arrange(new Rect(0, 0, half, CommandRowHeight));
            status.Arrange(new Rect(half, 0, half, CommandRowHeight));
            body.Arrange(new Rect(0, CommandRowHeight, finalSize.Width, Math.Max(0, finalSize.Height - CommandRowHeight)));
            return finalSize;
        }
    }

    private static ScrollViewer ScrollPanel(Control content, Func<double>? reserveLine = null)
    {
        var scroll = reserveLine is null ? new ScrollViewer() : new HeaderScroll(reserveLine);
        scroll.Content = content;
        scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        scroll.AllowAutoHide = false;
        return scroll;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refresh.Stop();
        _run?.Cancel();
    }

    private async Task CheckAsync()
    {
        if (_disposed || _run is not null) return;
        _footerScroll.ScrollToHome();
        var input = _input.Text;
        using var reader = new StringReader(input);
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line)) count++;
        }
        if (count == 0)
        {
            _progress.Text = Ui.Text("Добавьте хотя бы один адрес");
            return;
        }

        var protocol = Protocols[Math.Max(0, _protocol.SelectedIndex)];
        var timeout = TimeSpan.FromSeconds((double)(_timeout.Value ?? 5));
        var parallelism = Math.Min(count, (int)(_parallelism.Value ?? 8));
        var lookupRegion = _lookupRegion.IsChecked == true;
        using var cancellation = new CancellationTokenSource();
        _run = cancellation;
        _total = count;
        _working = 0;
        _results.Clear();
        _visibleResults.Clear();
        ResetCopyFilter();
        if (!lookupRegion) _includeRegion.IsChecked = false;
        UpdateControls();
        UpdateResults();
        _refresh.Start();

        var interrupted = false;
        try
        {
            await Task.Run(() => ProxyChecker.CheckAsync(
                input, protocol, timeout, parallelism, _pending.Enqueue, cancellation.Token, lookupRegion));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            interrupted = true;
        }
        finally
        {
            _refresh.Stop();
            while (!_disposed && !_pending.IsEmpty)
            {
                ReceiveResults();
                if (!_pending.IsEmpty) await Dispatcher.Yield(DispatcherPriority.Background);
            }
            _run = null;
            if (!_disposed)
            {
                if (cancellation.IsCancellationRequested)
                    _progress.Text = Ui.Format($"Остановлено · {_results.Count} из {_total}");
                else if (interrupted)
                    _progress.Text = Ui.Format($"Проверка прервана · {_results.Count} из {_total}");
                UpdateControls();
                // Leave the scroll position alone while batches arrive; reveal the final status once.
                _footerScroll.ScrollToHome();
            }
        }
    }

    private void ResetCopyFilter()
    {
        _regions.Clear();
        _copyFilter.Items.Clear();
        _copyFilter.Items.Add(new ComboBoxItem { Content = Ui.Text("Все регионы") });
        _copyFilter.SelectedIndex = 0;
    }

    // Keep the unknown region in one group even if the UI language changes mid-check.
    private static string RegionKey(string region) => Ui.IsLabel(region) ? "" : region;

    private void AddCopyRegion(string region)
    {
        var key = RegionKey(region);
        var index = _regions.BinarySearch(key, StringComparer.Ordinal);
        if (index >= 0) return;
        var insertion = ~index;
        _regions.Insert(insertion, key);
        _copyFilter.Items.Insert(insertion + 1, new ComboBoxItem { Content = Ui.TranslateLabel(region) });
    }

    private async Task CopyWorkingAsync(Func<string, Task> setClipboardText)
    {
        try
        {
            var working = _results.Where(result => result.CopyValue is not null);
            if (_copyFilter.SelectedIndex > 0)
            {
                var filter = _regions[_copyFilter.SelectedIndex - 1];
                working = working.Where(result => result.Region is { } region && RegionKey(region) == filter);
            }
            var includeRegion = _includeRegion.IsChecked == true;
            var lines = working.OrderBy(result => result.LineNumber).Select(result => includeRegion && result.Region is { } region
                ? $"{result.CopyValue}\t{Ui.TranslateLabel(region)}"
                : result.CopyValue);
            await setClipboardText(string.Join(Environment.NewLine, lines));
        }
        catch (Exception)
        {
            if (_disposed) return;
            _progress.Text = Ui.Text("Не удалось записать в буфер обмена");
            _footerScroll.ScrollToHome();
        }
    }

    private void ReceiveResults()
    {
        var started = Stopwatch.GetTimestamp();
        var received = 0;
        while (received < 512 && _pending.TryDequeue(out var result))
        {
            received++;
            _results.Add(result);
            if (result.Status == ProxyCheckStatus.Working)
            {
                _working++;
                if (result.Region is { } region) AddCopyRegion(region);
            }
            if (MatchesFilter(result)) AddVisible(result);
            if (Stopwatch.GetElapsedTime(started) >= ResultBatchBudget) break;
        }
        if (received != 0) UpdateResults();
    }

    private void AddVisible(ProxyCheckResult result)
    {
        if (_ascending is null)
        {
            _visibleResults.Add(result);
            return;
        }

        var first = 0;
        var last = _visibleResults.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (CompareDelay(_visibleResults[middle], result) <= 0) first = middle + 1;
            else last = middle;
        }
        _visibleResults.Insert(first, result);
    }

    private int CompareDelay(ProxyCheckResult left, ProxyCheckResult right)
    {
        if (left.ElapsedMilliseconds is not { } first) return right.ElapsedMilliseconds is null ? 0 : 1;
        if (right.ElapsedMilliseconds is not { } second) return -1;
        return _ascending == true ? first.CompareTo(second) : second.CompareTo(first);
    }

    private bool MatchesFilter(ProxyCheckResult result) => _filter switch
    {
        1 => result.Status == ProxyCheckStatus.Working,
        2 => result.Status != ProxyCheckStatus.Working,
        _ => true
    };

    private void UpdateFilter()
    {
        var visible = _results.Where(MatchesFilter).ToList();
        if (_ascending is not null) visible.Sort(CompareDelay);
        _visibleResults.Clear();
        foreach (var result in visible) _visibleResults.Add(result);
        UpdateFiltersAndEmptyState();
    }

    private void UpdateResults()
    {
        UpdateFiltersAndEmptyState();
        _copy.IsEnabled = _working > 0;
        _copyFilter.IsEnabled = _includeRegion.IsEnabled = _regions.Count > 0;
        _progress.Text = Ui.Format($"Проверено {_results.Count} из {_total}");
    }

    private void UpdateFiltersAndEmptyState()
    {
        _filters[0].Content = Ui.Format($"Все {_results.Count}");
        _filters[1].Content = Ui.Format($"Работают {_working}");
        _filters[2].Content = Ui.Format($"Ошибки {_results.Count - _working}");
        for (var i = 0; i < _filters.Length; i++)
        {
            _filters[i].BorderBrush = i == _filter ? FocusTheme.Accent : FocusTheme.Border;
        }

        _empty.IsVisible = _visibleResults.Count == 0;
        _empty.Text = _total == 0 ? Ui.Text("Здесь появятся результаты") : Ui.Text("Нет результатов");
    }

    private void UpdateControls()
    {
        var running = _run is not null;
        _start.IsEnabled = !running && _input.Document.TextLength > 0;
        _stop.IsEnabled = running;
        _input.IsReadOnly = running;
        _protocol.IsEnabled = _timeout.IsEnabled = _parallelism.IsEnabled = !running;
        _lookupRegion.IsEnabled = !running;
    }

    private static Control CreateRow(ProxyCheckResult result)
    {
        var (status, brush) = result.Status switch
        {
            ProxyCheckStatus.Working => (Ui.Text("Работает"), FocusTheme.Success),
            ProxyCheckStatus.Timeout => (Ui.Text("Тайм-аут"), FocusTheme.Warning),
            ProxyCheckStatus.Invalid => (Ui.Text("Ошибка ввода"), FocusTheme.Danger),
            _ => (Ui.Text("Ошибка"), FocusTheme.Danger)
        };

        // A filtered or virtualized row may have been produced before the language changed.
        var address = Cell(Ui.TranslateLabel(result.Address), FocusTheme.Text);
        address.FontFamily = AddressFont;
        var detail = result.Protocol is { } protocol ? ProtocolName(protocol) : "";
        if (result.Detail.Length != 0) detail = AppendDetail(detail, Ui.TranslateLabel(result.Detail));
        if (result.Region is { } region) detail = AppendDetail(detail, Ui.TranslateLabel(region));
        var elapsed = result.ElapsedMilliseconds is { } delay ? Ui.Format($"{delay} мс") : "—";
        var details = Cell(detail, FocusTheme.Muted);
        if (detail.Length != 0) ToolTip.SetTip(details, detail);
        return new Border
        {
            BorderBrush = FocusTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = Columns(address, Cell(status, brush), Cell(elapsed, FocusTheme.Text), details)
        };

        static string AppendDetail(string current, string value) =>
            current.Length == 0 ? value : Ui.Format($"{current} · {value}");
    }

    private static Grid Columns(params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2.55*,1.35*,1.2*,2*") };
        for (var col = 0; col < cells.Length; col++)
        {
            Grid.SetColumn(cells[col], col);
            grid.Children.Add(cells[col]);
        }
        return grid;
    }

    private static TextBlock Cell(string text, IBrush brush)
    {
        var cell = Label(text);
        cell.Margin = new Thickness(8, 2);
        cell.Foreground = brush;
        cell.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(cell, text);
        return cell;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text, Foreground = FocusTheme.Muted, VerticalAlignment = VerticalAlignment.Center
    };

    private static Panel LabeledField(string text, Control field, bool wrap = false)
    {
        AutomationProperties.SetName(field, text);
        var label = Label(text);
        if (!wrap)
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { label, field } };
        label.TextWrapping = TextWrapping.Wrap;
        return new WrapPanel { ItemSpacing = 6, LineSpacing = 3, Children = { label, field } };
    }

    private static NumericUpDown Number(int value, int minimum, int maximum) => new()
    {
        Minimum = minimum, Maximum = maximum, Value = value, Increment = 1, FormatString = "0", ShowButtonSpinner = false, Width = 48
    };

    private static string ProtocolName(ProxyProtocol protocol) => protocol switch
    {
        ProxyProtocol.Https => "HTTPS",
        ProxyProtocol.Socks5 => "SOCKS5",
        _ => "HTTP"
    };
}

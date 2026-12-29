using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;

namespace RustText.Demo.Logs;

internal sealed class EditorLogFilter : IDisposable
{
    private readonly TextEditor _source;
    private readonly Control? _minimapDock;
    private readonly bool _sourceWasReadOnly;
    private readonly Action _closeRequested;
    private readonly Action _searchContentChanged;
    private readonly LogLevelFilterPanel _panel;
    private TextEditor? _projection;
    private TextBlock? _status;
    private readonly Grid _host;
    private readonly ScrollViewer _controls = new();
    private readonly StackPanel _commands = new();
    private readonly EventHandler<DocumentChangeEventArgs> _sourceChanged;
    private GroupedLineNumberMargin? _lineNumberMargin;
    private CancellationTokenSource? _scanCancellation;
    private long _generation;
    private bool _closing;
    private bool _disposed;

    internal EditorLogFilter(Grid host, TextEditor source, Control? minimapDock, Action closeRequested, Action searchContentChanged)
    {
        _source = source;
        _minimapDock = minimapDock;
        _sourceWasReadOnly = source.IsReadOnly;
        _closeRequested = closeRequested;
        _searchContentChanged = searchContentChanged;
        _panel = new LogLevelFilterPanel();
        _panel.LevelsChanged += OnLevelsChanged;
        _panel.CloseRequested += OnCloseRequested;
        _panel.SizeChanged += (_, _) => SearchChromeSizeChanged?.Invoke();
        _sourceChanged = (_, _) =>
        {
            if (_panel.SelectedLevels != LogLevel.All) _ = RefreshProjectionAsync(_panel.SelectedLevels);
        };
        source.Document.Changed += _sourceChanged;
        _commands.Children.Add(_panel);
        _controls.Content = _commands;
        _host = host;
        _host.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        _host.Children.Add(_controls);
        _host.SizeChanged += OnHostSizeChanged;
        UpdateLayout();
    }

    private void OnHostSizeChanged(object? sender, SizeChangedEventArgs args) => UpdateLayout();

    private void UpdateLayout()
    {
        // A short split needs the same space for text with or without a projection.
        var compact = _host.Bounds.Height < 110;
        Grid.SetRow(_controls, compact ? 2 : 1);
        Grid.SetColumn(_controls, compact ? 2 : 0);
        Grid.SetColumnSpan(_controls, compact ? 1 : 2);
        _controls.Width = compact ? Math.Min(250, _host.Bounds.Width * 0.45) : double.NaN;
        UpdateGutters();
    }

    internal void UpdateGutters()
    {
        // Zoom can change the line height without resizing the host. Reserve the
        // same scrollbar allowance as the outer search panel for both editors.
        var compact = Grid.GetColumn(_controls) == 2;
        var textHeight = Math.Max(48, Math.Ceiling(VisibleEditor.TextArea.TextView.DefaultLineHeight) + 16);
        _controls.MaxHeight = compact ? double.PositiveInfinity : Math.Max(0, _host.Bounds.Height - textHeight);
        var available = _host.Bounds.Width - (compact ? _controls.Width : 0);
        if (_minimapDock is not null) _minimapDock.IsVisible = !IsFiltering && available >= 160;
        var visible = available >= _source.FontSize * 4 + 32;
        foreach (var margin in _source.TextArea.LeftMargins.OfType<GroupedLineNumberMargin>()) margin.IsVisible = visible;
        if (_lineNumberMargin is not null) _lineNumberMargin.IsVisible = visible;
    }

    internal LogLevelFilterPanel PanelControl => _panel;
    internal bool IsFiltering => _panel.SelectedLevels != LogLevel.All;
    internal TextEditor VisibleEditor => IsFiltering && _projection is { } projection ? projection : _source;
    // Wrapped controls in the side column must not grow the vertical reservation and move themselves back on top.
    internal double SearchChromeHeight => Grid.GetColumn(_controls) == 2 ? 32 : _controls.DesiredSize.Height;
    internal TextEditor? SearchEditor => IsFiltering && SourceLines is not { Count: > 0 } ? null : VisibleEditor;
    internal IReadOnlyList<int>? SourceLines { get; private set; }
    internal event Action? TextPositionChanged;
    internal event Action? SearchChromeSizeChanged;
    internal SearchHighlights? Highlights { get; private set; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closing = true;
        _panel.LevelsChanged -= OnLevelsChanged;
        _panel.CloseRequested -= OnCloseRequested;
        _source.Document.Changed -= _sourceChanged;
        _host.SizeChanged -= OnHostSizeChanged;
        _host.Children.Remove(_controls);
        _host.ColumnDefinitions.RemoveAt(2);
        CancelScan();
        _source.IsReadOnly = _sourceWasReadOnly;
        _source.IsVisible = true;
        if (_minimapDock is not null) _minimapDock.IsVisible = true;
        foreach (var margin in _source.TextArea.LeftMargins.OfType<GroupedLineNumberMargin>()) margin.IsVisible = true;
        ReleaseProjection();
    }

    private void OnLevelsChanged()
    {
        if (_panel.SelectedLevels == LogLevel.All)
        {
            CancelScan();
            _source.IsVisible = true;
            _source.IsReadOnly = _sourceWasReadOnly;
            UpdateLayout();
            ReleaseProjection();
            SearchChromeSizeChanged?.Invoke();
            _searchContentChanged();
            return;
        }
        EnsureProjection();
        _source.IsReadOnly = true;
        _source.IsVisible = false;
        if (_minimapDock is not null) _minimapDock.IsVisible = false;
        _ = RefreshProjectionAsync(_panel.SelectedLevels);
    }

    private void OnCloseRequested() => RequestClose();

    private void RequestClose()
    {
        if (_closing || _disposed) return;
        _closing = true;
        _closeRequested();
    }

    private void CancelScan()
    {
        _generation++;
        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        _scanCancellation = null;
    }

    private async Task RefreshProjectionAsync(LogLevel levels)
    {
        var generation = ++_generation;
        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _scanCancellation = cancellation;
        var token = cancellation.Token;
        SourceLines = null;
        _searchContentChanged();
        var snapshot = _source.Document.CreateSnapshot();
        try
        {
            var filtered = await Task.Run(() =>
            {
                using var reader = snapshot.CreateReader();
                return FilterText(reader, levels, token);
            }, token);
            if (_disposed || token.IsCancellationRequested || generation != _generation) return;
            var document = new TextDocument(filtered.Text);
            document.UndoStack.MarkAsOriginalFile();
            if (_projection is not { } projection || _status is not { } status) return;
            projection.Document = document;
            projection.CaretOffset = 0;
            _lineNumberMargin ??= GroupedLineNumberMargin.ReplaceExisting(projection);
            _lineNumberMargin?.SetSourceLineNumbers(filtered.SourceLines);
            UpdateGutters();
            SourceLines = filtered.SourceLines;
            status.Text = Ui.Format($"Просмотр фильтра · только чтение · {filtered.SourceLines.Count} строк");
            _searchContentChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && !token.IsCancellationRequested && generation == _generation && _status is { } status)
                status.Text = Ui.Format($"Не удалось обновить фильтр: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_scanCancellation, cancellation))
            {
                _scanCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private void EnsureProjection()
    {
        if (_projection is not null) return;
        var status = new TextBlock
        {
            Text = Ui.Text("Подготовка фильтрованного просмотра · только чтение"),
            Foreground = FocusTheme.Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 2)
        };
        var projection = new TextEditor
        {
            FontFamily = _source.FontFamily, FontSize = _source.FontSize,
            Background = FocusTheme.Editor, Foreground = FocusTheme.Text, LineNumbersForeground = FocusTheme.Gutter,
            LineNumbersMargin = new Thickness(8, 0, 12, 0), WordWrap = _source.WordWrap, ShowLineNumbers = true,
            IsReadOnly = true, HorizontalScrollBarVisibility = _source.HorizontalScrollBarVisibility,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(projection, Ui.Text("Строки лога с выбранными уровнями"));
        AutomationProperties.SetAutomationId(projection, "LogLevelFilterResults");
        AutomationProperties.SetAutomationId(status, "LogLevelFilterStatus");
        status.SizeChanged += (_, _) => SearchChromeSizeChanged?.Invoke();
        SelectionAutoScroll.Attach(projection.TextArea);
        EditorCaret.Attach(projection.TextArea);
        MainWindow.TrackEditorStatistics(projection.TextArea);
        projection.TextArea.Caret.PositionChanged += (_, _) => TextPositionChanged?.Invoke();
        projection.TextArea.SelectionChanged += (_, _) => TextPositionChanged?.Invoke();
        var logLevels = new LogLevelColorizer { Enabled = true };
        projection.TextArea.TextView.LineTransformers.Add(logLevels);
        projection.TextArea.TextView.BackgroundRenderers.Add(logLevels);
        Highlights = new SearchHighlights(projection);
        projection.TextArea.TextView.BackgroundRenderers.Add(Highlights);
        FocusTheme.ThemeChanged += projection.TextArea.TextView.Redraw;
        _commands.Children.Add(status);
        Grid.SetRow(projection, 2);
        Grid.SetColumnSpan(projection, 2);
        _host.Children.Add(projection);
        _status = status;
        _projection = projection;
    }

    private void ReleaseProjection()
    {
        if (_projection is { } projection)
        {
            FocusTheme.ThemeChanged -= projection.TextArea.TextView.Redraw;
            projection.Document = new TextDocument();
        }
        if (_status is not null) _commands.Children.Remove(_status);
        if (_projection is not null) _host.Children.Remove(_projection);
        _projection = null;
        _status = null;
        _lineNumberMargin = null;
        SourceLines = null;
        Highlights = null;
    }

    private static (string Text, IReadOnlyList<int> SourceLines) FilterText(TextReader reader, LogLevel levels, CancellationToken token)
    {
        if (levels == 0) return (string.Empty, Array.Empty<int>());
        var result = new StringBuilder();
        var sourceLines = new List<int>();
        string? line;
        var lineNumber = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            token.ThrowIfCancellationRequested();
            lineNumber++;
            if ((levels & LogLevels.Classify(line)) == 0) continue;
            if (sourceLines.Count > 0) result.Append('\n');
            result.Append(line);
            sourceLines.Add(lineNumber);
        }
        return (result.ToString(), sourceLines);
    }
}

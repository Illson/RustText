using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit.Document;
using System.Text;
using Markdig;
using Markdig.Helpers;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace RustText.Demo.Editor;

internal sealed class MarkdownPreview : ScrollViewer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { MaximumNestingDepth = 32 }
        .DisableHtml().UsePipeTables(new PipeTableOptions { UseGfmRules = true })
        .UseTaskLists().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).Build();
    private static readonly SemaphoreSlim ParseGate = new(1, 1);

    private readonly LayoutTransformControl _page = new();
    private CancellationTokenSource? _pending;
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    internal MarkdownPreview(double fontSize)
    {
        Background = FocusTheme.Editor;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Focusable = true;
        Content = _page;
        DetachedFromVisualTree += (_, _) => _pending?.Cancel();
        SetZoom(fontSize);
    }

    internal void SetZoom(double fontSize)
    {
        var zoom = fontSize / FocusTheme.EditorFontSize;
        _page.LayoutTransform = new ScaleTransform(zoom, zoom);
    }

    internal async Task ShowAsync(TextDocument source)
    {
        _pending?.Cancel();
        var pending = new CancellationTokenSource();
        _pending = pending;
        var version = source.Version;
        try
        {
            if (_page.Child is not null)
            {
                // A second view can edit the shared document while this tab is reading it.
                await Task.Delay(200, pending.Token);
                if (!Current()) return;
            }
            else _page.Child = Message(Ui.Text("Загрузка…"));

            // Bound both parsing and the number of Avalonia elements laid out at once.
            if (source.TextLength <= 1024 * 1024)
            {
                await ParseGate.WaitAsync(pending.Token);
                MarkdownDocument? document;
                try
                {
                    var snapshot = source.CreateSnapshot();
                    document = await Task.Run(() =>
                    {
                        pending.Token.ThrowIfCancellationRequested();
                        var text = snapshot.Text;
                        if (!SafeToParse(text)) return null;
                        var parsed = Markdown.Parse(text, Pipeline);
                        return parsed.Descendants().Skip(10_000).Any()
                            || parsed.Descendants().OfType<LeafBlock>().Any(block =>
                                block.Lines.Count > 2048 || block.Lines.ToString().Length > 64 * 1024)
                            ? null : parsed;
                    }, pending.Token);
                }
                finally { ParseGate.Release(); }
                if (!Current()) return;
                if (document is not null)
                {
                    var page = Blocks(document, 14);
                    page.MaxWidth = 800;
                    page.Margin = new Thickness(24, 20, 24, 48);
                    _page.Child = page;
                    return;
                }
            }
            _page.Child = Message(Ui.Text("Слишком большой документ для просмотра Markdown. Откройте исходный текст."));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Current()) _page.Child = Message(Ui.Text("Не удалось показать Markdown. Откройте исходный текст."));
        }
        finally
        {
            if (ReferenceEquals(_pending, pending)) _pending = null;
            pending.Dispose();
        }

        bool Current() => !pending.IsCancellationRequested && Parent is not null && ReferenceEquals(version, source.Version);
    }

    internal void Cancel() => _pending?.Cancel();

    // shortcut: large blocks and potentially expanded tables use the source view; virtualize preview to lift these limits.
    private static bool SafeToParse(string text)
    {
        var lines = 0;
        var consecutive = 0;
        var columns = 0;
        var rows = 0;
        char fence = '\0';
        var fenceLength = 0;
        ReadOnlySpan<char> previous = default;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (++lines > 4096 || line.Length > 16 * 1024) return false;
            var trimmed = line.Trim();
            var content = trimmed.TrimStart("> \t".AsSpan());
            if (trimmed.IsEmpty) consecutive = 0;
            else if (++consecutive > 2048) return false;
            if (fence != '\0')
            {
                if (MarkdownFences.IsClosing(content, fence, fenceLength)) fence = '\0';
                previous = default;
                columns = rows = 0;
                continue;
            }
            if (MarkdownFences.TryOpen(content, out fence, out fenceLength))
            {
                previous = default;
                columns = rows = 0;
                continue;
            }
            fence = '\0';
            if (columns > 0)
            {
                if (trimmed.IsEmpty) { columns = rows = 0; }
                else if (++rows * columns > 8000) return false;
            }
            else if (content.Contains('-') && content.IndexOfAnyExcept("|:- \t".AsSpan()) < 0
                && previous.Contains('|') && CountColumns(previous) == CountColumns(content))
            {
                columns = CountColumns(previous);
                rows = 1;
                if (columns > 8000) return false;
            }
            previous = line;
        }
        return true;

        static int CountColumns(ReadOnlySpan<char> line)
        {
            var content = line.Trim().TrimStart("> \t".AsSpan()).Trim();
            var count = 1;
            for (var i = 0; i < content.Length; i++)
                if (content[i] == '|' && (i == 0 || content[i - 1] != '\\')) count++;
            if (content.StartsWith('|')) count--;
            if (content.EndsWith('|') && (content.Length == 1 || content[^2] != '\\')) count--;
            return count;
        }
    }

    private static TextBlock Message(string text) => new()
    {
        Text = text, Foreground = FocusTheme.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24)
    };

    private static StackPanel Blocks(ContainerBlock blocks, double spacing = 5)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var block in blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var title = Paragraph(heading, heading.Level switch { 1 => 28, 2 => 22, 3 => 19, _ => 16 });
                    title.FontWeight = FontWeight.Bold;
                    panel.Children.Add(new Border
                    {
                        BorderBrush = FocusTheme.Border, BorderThickness = new Thickness(0, 0, 0, heading.Level <= 2 ? 1 : 0),
                        Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 8, 0, 0),
                        Padding = new Thickness(0, 0, 0, 5), Child = title
                    });
                    break;
                case ThematicBreakBlock:
                    panel.Children.Add(new Border { Background = FocusTheme.Border, Height = 1 });
                    break;
                case QuoteBlock quote:
                    panel.Children.Add(new Border
                    {
                        BorderBrush = FocusTheme.Border, BorderThickness = new Thickness(4, 0, 0, 0),
                        Padding = new Thickness(14, 2, 0, 2), Child = Blocks(quote)
                    });
                    break;
                case ListBlock list:
                    var items = new StackPanel { Spacing = list.IsLoose ? 10 : 4 };
                    int.TryParse(list.OrderedStart, out var number);
                    foreach (ListItemBlock item in list)
                    {
                        var marker = new TextBlock
                        {
                            Text = list.IsOrdered ? $"{number++}." : "•", Foreground = FocusTheme.Text,
                            FontSize = 15, LineHeight = 23, MinWidth = 16, TextAlignment = TextAlignment.Right
                        };
                        items.Children.Add(new DockPanel { HorizontalSpacing = 7, Children = { marker, Blocks(item) } });
                    }
                    panel.Children.Add(items);
                    break;
                case Table table:
                    panel.Children.Add(RenderTable(table));
                    break;
                case CodeBlock code:
                    panel.Children.Add(RenderCode(code));
                    break;
                case ParagraphBlock paragraph:
                    panel.Children.Add(Paragraph(paragraph));
                    break;
            }
        }
        return panel;
    }

    private static Control RenderCode(CodeBlock code)
    {
        var text = new SelectableTextBlock
        {
            Text = code.Lines.ToString(), FontFamily = FocusTheme.DefaultEditorFont,
            FontSize = 14, Foreground = FocusTheme.Text, TextWrapping = TextWrapping.Wrap
        };
        var copy = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right, Classes = { "focus-icon" }
        };
        var label = Ui.Text("Копировать код");
        AutomationProperties.SetName(copy, label);
        AutomationProperties.SetAutomationId(copy, "MarkdownCopyCode");
        ToolTip.SetTip(copy, label);
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = 16, Height = 16, Data = Geometry.Parse("M 5.5,1.5 H 14 V 11 H 5.5 Z M 3,5 H 2 V 14.5 H 11 V 13"),
            Stroke = FocusTheme.Toolbar, StrokeThickness = 1.35,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
        };
        copy.Content = icon;
        var request = 0;
        copy.Click += async (_, _) =>
        {
            var current = ++request;
            try
            {
                if (TopLevel.GetTopLevel(copy)?.Clipboard is not { } clipboard) return;
                var content = new StringBuilder();
                foreach (var line in code.Lines.Lines)
                    content.Append(line.Slice.ToString()).Append(line.NewLine.AsString());
                await clipboard.SetTextAsync(content.ToString());
                if (current != request || TopLevel.GetTopLevel(copy) is null) return;
                ToolTip.SetTip(copy, label);
                AutomationProperties.SetName(copy, label);
                icon.Data = Geometry.Parse("M 2,8 L 6,12 L 14,3");
                icon.Stroke = FocusTheme.Success;
                await Task.Delay(1800);
                if (current == request && TopLevel.GetTopLevel(copy) is not null)
                {
                    icon.Data = Geometry.Parse("M 5.5,1.5 H 14 V 11 H 5.5 Z M 3,5 H 2 V 14.5 H 11 V 13");
                    icon.Stroke = FocusTheme.Toolbar;
                }
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
                if (current == request && TopLevel.GetTopLevel(copy) is not null)
                {
                    var failure = Ui.Text("Не удалось записать в буфер обмена");
                    ToolTip.SetTip(copy, failure);
                    AutomationProperties.SetName(copy, failure);
                    icon.Stroke = FocusTheme.Warning;
                }
            }
        };
        var content = new StackPanel { Children = { copy, text } };
        return new Border
        {
            Background = FocusTheme.Panel, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(14, 10), Child = content
        };
    }

    private static Control RenderTable(Table table)
    {
        var grid = new Grid { Background = FocusTheme.Border, ColumnSpacing = 1, RowSpacing = 1 };
        var widths = new int[table.ColumnDefinitions.Count];
        foreach (TableRow row in table)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var i = 0; i < row.Count; i++)
            {
                var cell = (TableCell)row[i];
                var content = Blocks(cell);
                content.VerticalAlignment = VerticalAlignment.Center;
                foreach (var text in content.Children.OfType<TextBlock>())
                {
                    widths[i] = Math.Max(widths[i], text.Inlines?.Text?.Length ?? 0);
                    if (row.IsHeader) text.FontWeight = FontWeight.Bold;
                    text.TextAlignment = table.ColumnDefinitions[i].Alignment switch
                    {
                        TableColumnAlign.Center => TextAlignment.Center,
                        TableColumnAlign.Right => TextAlignment.Right,
                        _ => row.IsHeader ? TextAlignment.Center : TextAlignment.Left
                    };
                }
                var frame = new Border
                {
                    Background = row.IsHeader ? FocusTheme.Panel : FocusTheme.Editor,
                    Padding = new Thickness(10, 6), Child = content
                };
                Grid.SetColumn(frame, i);
                Grid.SetRow(frame, grid.RowDefinitions.Count - 1);
                grid.Children.Add(frame);
            }
        }
        foreach (var width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition(Math.Clamp(width, 12, 38), GridUnitType.Star)
            {
                MinWidth = 60
            });
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Child = grid, BorderBrush = FocusTheme.Border, BorderThickness = new Thickness(1) }
        };
    }

    private static SelectableTextBlock Paragraph(LeafBlock block, double size = 15)
    {
        var text = new SelectableTextBlock
        {
            FontSize = size, LineHeight = Math.Ceiling(size * 1.5),
            Foreground = FocusTheme.Text, TextWrapping = TextWrapping.Wrap
        };
        if (block.Inline is { } inline) Append(text.Inlines!, inline);
        return text;
    }

    private static void Append(InlineCollection target, ContainerInline container, int depth = 0)
    {
        if (depth > Pipeline.MaximumNestingDepth) throw new InvalidDataException();
        foreach (var inline in container)
        {
            if (inline is ContainerInline nested)
            {
                var span = new Span();
                switch (nested)
                {
                    case EmphasisInline { DelimiterChar: '~' }: span.TextDecorations = TextDecorations.Strikethrough; break;
                    case EmphasisInline { DelimiterCount: 2 }: span.FontWeight = FontWeight.Bold; break;
                    case EmphasisInline: span.FontStyle = FontStyle.Italic; break;
                    case LinkInline: span.Foreground = FocusTheme.Link; break;
                }
                Append(span.Inlines, nested, depth + 1);
                target.Add(span);
                continue;
            }
            target.Add(inline switch
            {
                CodeInline code => new Run(code.Content)
                {
                    FontFamily = FocusTheme.DefaultEditorFont, FontWeight = FontWeight.Normal,
                    Background = FocusTheme.Panel, Foreground = FocusTheme.Text
                },
                LineBreakInline br => new Run(br.IsHard ? "\n" : " "),
                TaskList task => new Run(task.Checked ? "☑" : "☐"),
                HtmlEntityInline entity => new Run(entity.Transcoded.ToString()),
                AutolinkInline link => new Run(link.Url) { Foreground = FocusTheme.Link },
                _ => new Run(inline.ToString())
            });
        }
    }
}

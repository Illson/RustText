using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit.Document;
using Markdig;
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

    private readonly LayoutTransformControl _page = new();
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    internal MarkdownPreview(double fontSize)
    {
        Background = FocusTheme.Editor;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Focusable = true;
        Content = _page;
        SetZoom(fontSize);
    }

    internal void SetZoom(double fontSize)
    {
        var zoom = fontSize / FocusTheme.EditorFontSize;
        _page.LayoutTransform = new ScaleTransform(zoom, zoom);
    }

    internal async Task ShowAsync(TextDocument source)
    {
        var version = source.Version;
        if (_page.Child is not null)
        {
            // A second view can edit the shared document while this tab is reading it.
            await Task.Delay(200);
            if (!Current()) return;
        }
        else _page.Child = Message(Ui.Text("Загрузка…"));

        try
        {
            // Bound both parsing and the number of Avalonia elements laid out at once.
            if (source.TextLength <= 1024 * 1024)
            {
                var snapshot = source.CreateSnapshot();
                var document = await Task.Run(() =>
                {
                    var parsed = Markdown.Parse(snapshot.Text, Pipeline);
                    return parsed.Descendants().Skip(10_000).Any() ? null : parsed;
                });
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
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Current()) _page.Child = Message(Ui.Text("Не удалось показать Markdown. Откройте исходный текст."));
        }

        bool Current() => Parent is not null && ReferenceEquals(version, source.Version);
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
                    panel.Children.Add(new Border
                    {
                        Background = FocusTheme.Panel, CornerRadius = new CornerRadius(5), Padding = new Thickness(14, 10),
                        Child = new SelectableTextBlock
                        {
                            Text = code.Lines.ToString(), FontFamily = FocusTheme.DefaultEditorFont,
                            FontSize = 14, Foreground = FocusTheme.Text, TextWrapping = TextWrapping.Wrap
                        }
                    });
                    break;
                case ParagraphBlock paragraph:
                    panel.Children.Add(Paragraph(paragraph));
                    break;
            }
        }
        return panel;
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
            grid.ColumnDefinitions.Add(new ColumnDefinition(Math.Clamp(width, 12, 38), GridUnitType.Star));
        return new Border { Child = grid, BorderBrush = FocusTheme.Border, BorderThickness = new Thickness(1) };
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

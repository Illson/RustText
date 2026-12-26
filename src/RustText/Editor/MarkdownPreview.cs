using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit.Document;
using System.Collections.Immutable;
using System.Text;
using Markdig;
using Markdig.Helpers;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdownInline = Markdig.Syntax.Inlines.Inline;

namespace RustText.Demo.Editor;

internal sealed class MarkdownPreview : ScrollViewer
{
    private static readonly MarkdownPipeline Pipeline = CreatePipeline();
    private static readonly SemaphoreSlim ParseGate = new(1, 1);

    private readonly LayoutTransformControl _page = new();
    private CancellationTokenSource? _pending;
    private ITextSourceVersion? _pageVersion;
    private double? _initialOffset;
    internal double ReadingOffset => _initialOffset ?? Offset.Y;
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    internal MarkdownPreview(double fontSize, double? initialOffset = null)
    {
        Background = FocusTheme.Editor;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Focusable = true;
        Content = _page;
        SetZoom(fontSize);
        if (initialOffset is > 0)
        {
            _initialOffset = initialOffset;
            LayoutUpdated += RestoreReadingOffset;
        }
    }

    private void RestoreReadingOffset(object? sender, EventArgs e)
    {
        // A background tab may finish parsing before its first visible layout.
        if (_pending is not null || _page.Child is not { IsArrangeValid: true } || Viewport.Height <= 0) return;
        LayoutUpdated -= RestoreReadingOffset;
        var y = Math.Clamp(ReadingOffset, 0, ScrollBarMaximum.Y);
        _initialOffset = null;
        SetCurrentValue(OffsetProperty, new Vector(0, y));
    }

    internal void SetZoom(double fontSize)
    {
        var zoom = fontSize / FocusTheme.EditorFontSize;
        if (zoom != PageZoom) _page.LayoutTransform = new ScaleTransform(zoom, zoom);
    }

    private double PageZoom => _page.LayoutTransform?.Value.M22 ?? 1;

    internal Action? CaptureZoomAnchor(double fontSize)
    {
        var zoom = PageZoom;
        var y = Offset.Y;
        if (y <= 0 || fontSize / FocusTheme.EditorFontSize == zoom) return null;

        if (_page.Child is not StackPanel page || FindAnchor(page) is not { } anchor)
            return () => SetCurrentValue(OffsetProperty, new Vector(Offset.X, y / zoom * PageZoom));

        var (block, clipped) = anchor;
        return () =>
        {
            if (block.TranslatePoint(default, _page) is not { } newTop) return;
            var withinBlock = Math.Min(clipped, Math.Max(0, block.Bounds.Height - 1));
            SetCurrentValue(OffsetProperty, new Vector(Offset.X, newTop.Y + withinBlock * PageZoom));
        };

        (Control Block, double Clipped)? FindAnchor(Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child.TranslatePoint(default, _page) is not { } top || top.Y + child.Bounds.Height * zoom <= y)
                    continue;
                var nested = child switch
                {
                    Border { Child: StackPanel content } => content,
                    StackPanel list => list,
                    DockPanel item => item.Children.OfType<StackPanel>().FirstOrDefault(),
                    _ => null
                };
                return (nested is null ? null : FindAnchor(nested)) ?? (child, (y - top.Y) / zoom);
            }
            return null;
        }
    }

    internal async Task ShowAsync(TextDocument source, EditorFileFormat? format = null)
    {
        _pending?.Cancel();
        var pending = new CancellationTokenSource();
        _pending = pending;
        _pageVersion = null;
        var version = source.Version;
        try
        {
            var refreshing = _page.Child is not null;
            if (_page.Child is StackPanel)
            {
                // Move focus before detaching its subtree, only while this window owns it.
                if (_page.IsKeyboardFocusWithin && TopLevel.GetTopLevel(this) is Window { IsActive: true })
                    Focus();
                // Keep the scroll range until the new page is laid out, including across rapid edits.
                var zoom = PageZoom;
                _page.Child = new Border
                {
                    MinHeight = Extent.Height / zoom,
                    Padding = new Thickness(0, Offset.Y / zoom, 0, 0),
                    Child = Message(Ui.Text("Загрузка…"))
                };
            }
            else if (!refreshing) _page.Child = Message(Ui.Text("Загрузка…"));
            if (refreshing)
            {
                // A second view can edit the shared document while this tab is reading it.
                await Task.Delay(200, pending.Token);
                if (!Current()) return;
            }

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
                        // Enter can insert CRLF in an empty document; files are loaded with LF.
                        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                        if (!SafeToParse(normalized, pending.Token)) return null;
                        if (format is { Ending: not LineEndingKind.Lf } && normalized.Contains('\n'))
                            text = DocumentFiles.RestoreLineEndingMap(normalized, format.Ending, format.MixedEndings?.ToImmutableArray() ?? []);
                        var parsed = Markdown.Parse(text, Pipeline, new TableBudget(pending.Token));
                        pending.Token.ThrowIfCancellationRequested();
                        return FitsPreview(parsed, pending.Token) ? parsed : null;
                    }, pending.Token);
                }
                catch (ParseLimitException) { document = null; }
                finally { ParseGate.Release(); }
                if (!Current()) return;
                if (document is not null)
                {
                    var page = Blocks(document, 14);
                    page.MaxWidth = 800;
                    page.Margin = new Thickness(24, 20, 24, 48);
                    _pageVersion = version;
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

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder { MaximumNestingDepth = 32 }.DisableHtml()
            .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough);
        builder.InlineParsers.InsertBefore<LinkInlineParser>(new MarkdownTaskListParser());
        builder.InlineParsers.InsertBefore<LinkInlineParser>(new ParseGuardParser());
        // GFM expands short rows during block parsing. Charge only rows accepted by Markdig.
        var parsers = builder.BlockParsers;
        parsers.Replace<QuoteBlockParser>(new LimitedQuoteParser());
        var original = parsers.ToArray();
        new PipeTableExtension(new PipeTableOptions { UseGfmRules = true }).Setup(builder);
        foreach (var parser in parsers.Except(original).ToArray())
            parsers[parsers.IndexOf(parser)] = new LimitedTableParser(parser);
        return builder.Build();
    }

    private const int MaxInlineBracketNesting = 64;

    private sealed class TableBudget(CancellationToken token) : MarkdownParserContext
    {
        public int Remaining = 8000;
        public int Columns;
        public CancellationToken Token { get; } = token;
    }

    private class ParseLimitException : Exception;
    private sealed class TableLimitException : ParseLimitException;
    private sealed class InlineLimitException : ParseLimitException;

    private sealed class LimitedQuoteParser : QuoteBlockParser
    {
        public override BlockState TryOpen(BlockProcessor processor)
        {
            ((TableBudget)processor.Context!).Token.ThrowIfCancellationRequested();
            // Markdig checks nesting after block parsing, when walking ancestors is already expensive.
            var depth = 0;
            for (var block = processor.CurrentContainer; block?.Parent is not null; block = block.Parent)
                if (++depth >= Pipeline.MaximumNestingDepth) throw new ParseLimitException();
            return base.TryOpen(processor);
        }
    }

    private sealed class LimitedTableParser(BlockParser parser) : BlockParser
    {
        public override BlockState TryOpen(BlockProcessor processor)
        {
            if (processor.Context is TableBudget { Token: var token }) token.ThrowIfCancellationRequested();
            var header = processor.CurrentBlock is ParagraphBlock;
            var line = processor.Line;
            var state = parser.TryOpen(processor);
            if (state == BlockState.None) return state;

            var budget = (TableBudget)processor.Context!;
            if (header) budget.Columns = line.AsSpan().Trim().Trim('|').Count('|') + 1;
            budget.Remaining -= budget.Columns;
            if (budget.Remaining < 0) throw new TableLimitException();
            return state;
        }
    }

    private sealed class GuardState
    {
        public int Depth;
    }

    // Checks cancellation during inline parsing and bounds the lookahead of unclosed link labels.
    private sealed class ParseGuardParser : InlineParser
    {
        private static readonly char[] Opening =
            ['[', ']', '!', '*', '_', '~', '`', '<', '&', '\\', '\r', '\n'];

        public ParseGuardParser() => OpeningCharacters = Opening;

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            if (processor.Context is TableBudget { Token: var token }) token.ThrowIfCancellationRequested();
            var state = processor.GetParserState<GuardState>(this);
            switch (slice.CurrentChar)
            {
                case '[':
                    if (++state.Depth > MaxInlineBracketNesting) throw new InlineLimitException();
                    break;
                case '!':
                    if (slice.PeekChar() == '[' && ++state.Depth > MaxInlineBracketNesting)
                        throw new InlineLimitException();
                    break;
                case ']':
                    if (state.Depth > 0) state.Depth--;
                    break;
            }
            return false;
        }
    }

    // GFM task markers only appear at the start of the first paragraph of a list item.
    private sealed class MarkdownTaskListParser : InlineParser
    {
        public MarkdownTaskListParser() => OpeningCharacters = ['['];

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            if (processor.Block is not ParagraphBlock paragraph
                || paragraph.Parent is not ListItemBlock item || item.Count == 0 || item[0] != paragraph
                || slice.CurrentChar != '[' || slice.Start + 2 > slice.End) return false;
            var text = slice.Text;
            var mark = text[slice.Start + 1];
            if (mark is not (' ' or 'x' or 'X') || text[slice.Start + 2] != ']') return false;
            var after = slice.Start + 3;
            if (after <= slice.End && text[after] is not (' ' or '\t' or '\r' or '\n')) return false;

            var position = processor.GetSourcePosition(slice.Start, out var line, out var column);
            if (position != paragraph.Span.Start) return false;

            var task = new TaskList { Checked = mark is 'x' or 'X' };
            task.Span = new SourceSpan(position, position + 2);
            task.Line = line;
            task.Column = column;
            slice.SkipChar();
            slice.SkipChar();
            slice.SkipChar();
            processor.Inline = task;
            return true;
        }
    }

    // shortcut: large blocks use the source view; virtualize preview to lift these limits.
    private static bool SafeToParse(ReadOnlySpan<char> source, CancellationToken token)
    {
        var lines = 0;
        var consecutive = 0;
        // Markdig treats form feeds and Unicode line separators as part of the row.
        foreach (var range in source.Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            var line = source[range];
            if (++lines > 4096 || line.Length > 16 * 1024) return false;
            if (line.Trim().IsEmpty) consecutive = 0;
            else if (++consecutive > 2048) return false;
        }
        return true;
    }

    private static bool FitsPreview(MarkdownDocument document, CancellationToken token)
    {
        var nodes = 0;
        var remainingText = 64 * 1024;
        foreach (var node in document.Descendants())
        {
            token.ThrowIfCancellationRequested();
            if (++nodes > 10_000 || node is LeafBlock { Lines.Count: > 2048 } or LeafBlock { Span.Length: > 64 * 1024 })
                return false;
            switch (node)
            {
                case CodeBlock code:
                    for (var i = 0; i < code.Lines.Count; i++)
                    {
                        ref var line = ref code.Lines.Lines[i];
                        remainingText -= line.Slice.Length;
                        if (i < code.Lines.Count - 1) remainingText -= line.NewLine.Length();
                    }
                    break;
                case LiteralInline literal: remainingText -= literal.Content.Length; break;
                case HtmlEntityInline entity: remainingText -= entity.Transcoded.Length; break;
                case MarkdownInline inline: remainingText -= InlineText(inline)?.Length ?? 0; break;
            }
            if (remainingText < 0) return false;
        }
        return true;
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

    internal (string Text, int? SourceOffset, int LeadingSpaces, int TrailingSpaces)? SearchSelection(
        SelectableTextBlock block, TextDocument source)
    {
        if (block.SelectedText is not { Length: > 0 } selected) return null;
        if (block.Tag is not StringLineGroup lines) return (TextUtilities.NormalizeNewLines(selected, "\n"), null, 0, 0);
        if (!ReferenceEquals(_pageVersion, source.Version)) return null;

        var start = SourceOffset(Math.Min(block.SelectionStart, block.SelectionEnd), end: false, out var leadingSpaces);
        var end = SourceOffset(Math.Max(block.SelectionStart, block.SelectionEnd), end: true, out var trailingSpaces);
        return start >= 0 && end > start ? (source.GetText(start, end - start), start, leadingSpaces, trailingSpaces) : null;

        int SourceOffset(int offset, bool end, out int padding)
        {
            padding = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                ref var line = ref lines.Lines[i];
                var length = line.Slice.Length;
                var displayDelimiter = line.NewLine.Length();
                if (offset >= length + displayDelimiter && i < lines.Count - 1)
                {
                    offset -= length + displayDelimiter;
                    continue;
                }

                var original = source.GetLineByNumber(line.Line + 1);
                // A selection ending at the next line's start has not selected its container prefix.
                if (end && offset == 0 && i > 0) return original.Offset;
                if (offset > length) return original.EndOffset + Math.Min(offset - length, original.DelimiterLength);

                // Markdig's code slices run to the end of each line, after the container prefix.
                var column = original.Length - length;
                if (column >= 0 && source.GetText(original.Offset + column, length).AsSpan().SequenceEqual(line.Slice.AsSpan()))
                    return original.Offset + column + offset;

                // A partially consumed indentation tab is rendered as spaces by Markdig.
                var spaces = CharHelper.AddTab(line.Column) - line.Column;
                column += spaces - 1;
                if (column < 0 || column >= original.Length || spaces > length
                    || source.GetCharAt(original.Offset + column) != '\t'
                    || !source.GetText(original.Offset + column + 1, length - spaces).AsSpan().SequenceEqual(line.Slice.AsSpan()[spaces..]))
                    return -1;
                var tabOffset = original.Offset + column;
                if (offset >= spaces) return tabOffset + 1 + offset - spaces;
                if (end)
                {
                    if (offset == 0) return tabOffset;
                    padding = spaces - offset;
                    return tabOffset + 1;
                }

                // Preserve both the container columns and the visible spaces before the selection.
                var tabColumn = 0;
                foreach (var character in source.GetText(original.Offset, column))
                    tabColumn = character == '\t' ? CharHelper.AddTab(tabColumn) : tabColumn + 1;
                padding = line.Column - tabColumn + offset;
                return padding >= 0 ? tabOffset : -1;
            }
            return -1;
        }
    }

    private static Control RenderCode(CodeBlock code)
    {
        var text = new SelectableTextBlock
        {
            Text = code.Lines.ToString(), FontFamily = FocusTheme.DefaultEditorFont,
            Tag = code.Lines,
            FontSize = 14, Foreground = FocusTheme.Text, TextWrapping = TextWrapping.Wrap
        };
        var copy = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right, Classes = { "focus-icon" }
        };
        AutomationProperties.SetAutomationId(copy, "MarkdownCopyCode");
        SetCopyLabel();
        void SetCopyLabel()
        {
            var label = Ui.Text("Копировать код");
            AutomationProperties.SetName(copy, label);
            ToolTip.SetTip(copy, label);
        }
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
                for (var i = 0; i < code.Lines.Count; i++)
                {
                    var line = code.Lines.Lines[i];
                    content.Append(line.Slice.ToString()).Append(line.NewLine.AsString());
                }
                await clipboard.SetTextAsync(content.ToString());
                if (current != request || TopLevel.GetTopLevel(copy) is null) return;
                SetCopyLabel();
                icon.Data = Geometry.Parse("M 2,8 L 6,12 L 14,3");
                icon.Stroke = FocusTheme.Success;
                await Task.Delay(1800);
                if (current == request)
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
                if (nested is DelimiterInline delimiter) span.Inlines.Add(new Run(delimiter.ToLiteral()));
                Append(span.Inlines, nested, depth + 1);
                target.Add(span);
                continue;
            }
            var run = new Run(InlineText(inline));
            switch (inline)
            {
                case CodeInline:
                    run.FontFamily = FocusTheme.DefaultEditorFont;
                    run.FontWeight = FontWeight.Normal;
                    run.Background = FocusTheme.Panel;
                    run.Foreground = FocusTheme.Text;
                    break;
                case AutolinkInline: run.Foreground = FocusTheme.Link; break;
            }
            target.Add(run);
        }
    }

    private static string? InlineText(MarkdownInline inline) => inline switch
    {
        DelimiterInline delimiter => delimiter.ToLiteral(),
        ContainerInline => null,
        CodeInline code => code.Content,
        LineBreakInline br => br.IsHard ? "\n" : " ",
        TaskList task => task.Checked ? "☑" : "☐",
        HtmlEntityInline entity => entity.Transcoded.ToString(),
        AutolinkInline link => link.Url,
        _ => inline.ToString()
    };
}

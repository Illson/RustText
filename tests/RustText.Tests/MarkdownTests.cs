using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class MarkdownTests
{
    [Theory]
    [InlineData("# Заголовок", true)]
    [InlineData("Текст с **выделением** и `кодом`", true)]
    [InlineData("Это *важно*.", true)]
    [InlineData("План:\r\n- раз\r\n- два", true)]
    [InlineData("- [x] Готово", true)]
    [InlineData("1. Анализ\n2. Проверка", true)]
    [InlineData("```json\n{}\n```", true)]
    [InlineData("A | B\n--- | ---", true)]
    [InlineData("[Документация](https://example.org)", true)]
    [InlineData("[\"**json**\"]", false)]
    [InlineData("[/* ](url) */ 1]", false)]
    [InlineData("[ \t/* ](url) */ 1]", false)]
    [InlineData("[ // ](url)\n1]", false)]
    [InlineData("[1, /* ](url) */ 2 3]", false)]
    [InlineData("[1, // ](url)\n2 3]", false)]
    [InlineData("[1, /* ](url) */ 2]", false)]
    [InlineData("""[1, /* ](url) */ {"a" /* note */: 2}]""", false)]
    [InlineData("[01 2, /* ](url) */ 3.e+]", false)]
    [InlineData("[false, -1.5e+2,\t/* ](url) */ null]", false)]
    [InlineData("[1 /* ](url) */, 2]", false)]
    [InlineData("[1, /* before */ 2, /* ](url) */ 3]", false)]
    [InlineData("[{}, /* ](url) */ 2]", false)]
    [InlineData("[1, /* ](url) */ /* ](url) */ 2]", false)]
    [InlineData("[1, /* пример ](url) */ [2], 3]", false)]
    [InlineData("[1, /* ](url) */]", false)]
    [InlineData("[new // docs](https://example.org)\nSee [note]", true)]
    [InlineData("[new // docs](https://example.org)\n2]", true)]
    [InlineData("[1, // Docs](https://example.org)", true)]
    [InlineData("[1, // Docs](https://example.org)\n[More](https://example.org)", true)]
    [InlineData("[1, // Docs](https://example.org)\nSee [note]", true)]
    [InlineData("[1, // Docs](https://example.org)\n[2]", true)]
    [InlineData("""[1, /* Docs](url) */ "not the outer ]" /* ] */""", true)]
    [InlineData("[1, /* Docs */](https://example.org)", true)]
    [InlineData("[1, /* literal](https://example.org) */ See [note]", true)]
    [InlineData("[https://example.org](https://example.org)\nSee [note]", true)]
    [InlineData("[Docs /* tip](https://example.org)\nNote */ [note]", true)]
    [InlineData("[Docs, /examples](https://example.org)", true)]
    [InlineData("\uFEFF{\"k\":\"**x**\"}", false)]
    [InlineData(" \uFEFF [\"**x**\"]", false)]
    [InlineData("\uFEFF/* comment */\n{\"k\":\"**x**\"}", false)]
    [InlineData("// test\n{\"text\":\"`json`\"}", false)]
    [InlineData("var snake_case_name = 10 * 20;", false)]
    [InlineData("[INFO] #42: `log`", false)]
    [InlineData("обычный текст", false)]
    public void RecognizesMessageStructure(string text, bool expected) =>
        Assert.Equal(expected, MarkdownFormat.LooksLikeMarkdown(new TextDocument(text)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProbingAfterTypingDoesNotAllocateAPrefixPerKey(bool atEnd)
    {
        var document = new TextDocument(string.Concat(Enumerable.Repeat(
            "Text for editing, scrolling, search and replacement.\n", 200)));
        Assert.False(MarkdownFormat.LooksLikeMarkdown(document));
        long allocated = 0;
        for (var i = 0; i < 64; i++)
        {
            document.Insert(atEnd ? document.TextLength : i, "ж");
            var before = GC.GetAllocatedBytesForCurrentThread();
            var markdown = MarkdownFormat.LooksLikeMarkdown(document);
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.False(markdown);
        }
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Fact]
    public void ProbeReadsAgainOnlyWhenAnEditTouchesThePrefix()
    {
        var document = new TextDocument(new string(' ', 4093) + "#  " + new string('x', 64));
        var reads = 0;
        Action onRead = () => reads++;

        Assert.False(MarkdownFormat.LooksLikeMarkdown(document, onRead));
        Assert.Equal(1, reads);
        InsertOutsidePrefix(4096);
        InsertOutsidePrefix(4097);
        InsertOutsidePrefix(document.TextLength);

        document.Replace(4095, 1, "A");
        Assert.True(MarkdownFormat.LooksLikeMarkdown(document, onRead));
        Assert.Equal(2, reads);
        Assert.True(MarkdownFormat.LooksLikeMarkdown(document, onRead));
        Assert.Equal(2, reads);

        void InsertOutsidePrefix(int offset)
        {
            document.Insert(offset, "y");
            Assert.False(MarkdownFormat.LooksLikeMarkdown(document, onRead));
            Assert.Equal(1, reads);
        }
    }

    [Fact]
    public void RecognizesJsonArrayNestedBeyondDefaultReaderDepth()
    {
        var text = "[1, /* ](url) */ " + new string('[', 64) + "0" + new string(']', 65);
        Assert.False(MarkdownFormat.LooksLikeMarkdown(new TextDocument(text)));
    }

    [Theory]
    [InlineData("Текст [пример", "Текст [пример")]
    [InlineData("Текст ![пример", "Текст ![пример")]
    [InlineData("Текст [пример](https://example.org)", "Текст пример")]
    public Task UnclosedLabelKeepsLiteralMarker(string markdown, string expected) => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument(markdown));
            window.UpdateLayout();
            var paragraph = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Equal(expected, paragraph.Inlines?.Text);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("- [x] Готово", "☑ Готово")]
    [InlineData("- [ ] Готово", "☐ Готово")]
    [InlineData("- [x](https://example.org)", "x")]
    [InlineData("- список [x] текст", "список [x] текст")]
    [InlineData("- [X]test", "[X]test")]
    [InlineData("- [x] first\n  continuation", "☑ first continuation")]
    [InlineData("- [ ] first\n  continuation", "☐ first continuation")]
    [InlineData("# Title\n\n- [x] first\n  continuation", "☑ first continuation")]
    [InlineData("> - [x] first\n>   continuation", "☑ first continuation")]
    [InlineData("- - [X] first\n    continuation", "☑ first continuation")]
    [InlineData("- [x](https://example.org)\n  continuation", "x continuation")]
    [InlineData("- first\n  [x] continuation", "first [x] continuation")]
    public Task TaskListOnlyRecognizesItemPrefix(string markdown, string expected) => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument(markdown));
            window.UpdateLayout();
            var paragraph = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>(),
                text => text.FontSize == 15);
            Assert.Equal(expected, paragraph.Inlines?.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TaskListRequiresFirstParagraph() => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument("- item\n\n  [x] text\n  continuation"));
            window.UpdateLayout();
            var paragraphs = preview.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Select(paragraph => paragraph.Inlines?.Text ?? "").ToArray();
            Assert.Equal(["item", "[x] text continuation"], paragraphs);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("    # literal", false)]
    [InlineData("=\u00A0", false)]
    [InlineData("=\f", false)]
    [InlineData("= ", true)]
    [InlineData("=\t", true)]
    public Task HeadingKeepsParagraphAndFenceInSync(string secondLine, bool fenced) => HeadlessTests.RunAsync(async _ =>
    {
        var document = new TextDocument($"intro\n{secondLine}\n2. ~~~\n   # Title");
        var engine = new HighlightingEngine(ScriptHighlighting.ForExtension(".md")!.MainRuleSet);
        var code = document.Lines.Select(line => MarkdownFences.Process(engine, document, line, true, default)!
            .Sections.Any(section => section.Color.Name == "Code")).ToArray();

        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(document);
            window.UpdateLayout();
            var texts = preview.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
            Assert.Equal(fenced ? "intro" : "Title", Assert.Single(texts, text => text.FontSize == 28).Inlines?.Text);
            Assert.Equal(fenced, CopyButton(window) is not null);
            Assert.Equal([false, false, fenced, fenced], code);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("> text\n  ===\n> 2. ~~~\n>    # Title", "Title", false)]
    [InlineData("- text\n===\n    ~~~\n    code\n    ~~~\n\n# Title", "Title", true)]
    [InlineData("intro\n1.  \u00A0\n    ~~~\n    code\n    ~~~\n\n# Title", "Title", true)]
    [InlineData("intro\n1.\n    ~~~\n    code\n    ~~~\n\n# Title", "Title", false)]
    [InlineData("intro\n1.  \n    ~~~\n    code\n    ~~~\n\n# Title", "Title", false)]
    [InlineData("intro\n1.\t\n    ~~~\n    code\n    ~~~\n\n# Title", "Title", false)]
    [InlineData("[a]: example\n-\n2. ~~~\n   # inside", "inside", false)]
    [InlineData("[a]: example\n=\n2. ~~~\n   # inside", "inside", false)]
    [InlineData("[a]: example\n2. ~~~\n   # inside", "inside", false)]
    public Task ContainerFenceMatchesPreview(string markdown, string heading, bool fenced) => HeadlessTests.RunAsync(async _ =>
    {
        var document = new TextDocument(markdown);
        var engine = new HighlightingEngine(ScriptHighlighting.ForExtension(".md")!.MainRuleSet);
        var codeLines = document.Lines.Where(line => MarkdownFences.Process(engine, document, line, true, default)!
            .Sections.Any(section => section.Color.Name == "Code")).Select(line => line.LineNumber).ToArray();

        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(document);
            window.UpdateLayout();
            var texts = preview.GetVisualDescendants().OfType<SelectableTextBlock>();
            Assert.Equal(heading, Assert.Single(texts, text => text.FontSize == 28).Inlines?.Text);
            Assert.Equal(fenced, CopyButton(window) is not null);
            Assert.Equal(fenced ? [3, 4, 5] : [], codeLines);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData('\u00A0', true)]
    [InlineData('\f', true)]
    [InlineData('\u2028', false)]
    [InlineData('\v', false)]
    [InlineData('\t', true)]
    [InlineData(' ', true)]
    public Task ClosingFenceWhitespaceMatchesPreview(char suffix, bool closes) => HeadlessTests.RunAsync(async _ =>
    {
        var markdown = $"~~~\n~~~{suffix}\n# inside\n~~~\n# outside";
        var document = new TextDocument(markdown);
        var engine = new HighlightingEngine(ScriptHighlighting.ForExtension(".md")!.MainRuleSet);
        var code = document.Lines.Select(line => MarkdownFences.Process(engine, document, line, true, default)!
            .Sections.Any(section => section.Color.Name == "Code")).ToArray();

        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(document);
            window.UpdateLayout();
            var texts = preview.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
            var heading = closes ? "inside" : "outside";
            var content = closes ? "# outside" : "# inside";
            Assert.Equal(heading, Assert.Single(texts, text => text.FontSize == 28).Inlines?.Text);
            Assert.Contains(texts, text => text.FontSize == 14 && text.Text?.Contains(content) == true);
            Assert.Equal([true, true, !closes, true, closes], code);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task DeepUnclosedInlineDelimitersAreRejectedPromptly() => HeadlessTests.RunAsync(async _ =>
    {
        var text = string.Join("\n\n", Enumerable.Repeat(new string('[', 10000), 20));
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            var timer = Stopwatch.StartNew();
            await preview.ShowAsync(new TextDocument(text));
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), timer.Elapsed.ToString());
            Assert.Contains(preview.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Text?.Contains("Слишком большой документ") == true);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancelingLargePreviewReleasesQueueAndKeepsSource(bool quotes) => HeadlessTests.RunAsync(async _ =>
    {
        var text = quotes ? string.Join("\n", Enumerable.Repeat(new string('>', 10000), 100))
            : string.Join("\n\n", Enumerable.Repeat(new string('[', 64) + new string('a', 16_000), 60));
        var source = new TextDocument(text);
        var first = new MarkdownPreview(14);
        var second = new MarkdownPreview(14);
        var window = new Window { Content = new StackPanel { Children = { first, second } } };
        window.Show();
        try
        {
            var firstTask = first.ShowAsync(source);
            await Task.Delay(20);
            first.Cancel();
            var timer = Stopwatch.StartNew();
            await second.ShowAsync(new TextDocument("# Short"));
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), timer.Elapsed.ToString());
            var shortText = Assert.Single(second.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Equal("Short", shortText.Inlines?.Text);
            await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(text, source.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task QuoteLimitAppliesToBlocksOnly() => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            var code = new string('>', 10000);
            await preview.ShowAsync(new TextDocument($"> quote\n\n~~~\n{code}\n~~~"));
            Assert.True(Shows(preview, "quote"));
            Assert.Contains(preview.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == code);
            window.UpdateLayout();
            await preview.ShowAsync(new TextDocument(new string('>', 33) + " deep"));
            Assert.Contains("Слишком большой документ", Assert.Single(preview.GetVisualDescendants().OfType<TextBlock>()).Text);
        }
        finally { window.Close(); }
    });

    private static string Table(int columns, int rows, string dash = "---", int groups = 1)
    {
        string Row(string value) => string.Join("|\f", Enumerable.Repeat(string.Join('|', Enumerable.Repeat(value, columns)), groups));
        return Row("x") + "\n" + Row(dash) + "\n" + string.Concat(Enumerable.Repeat("x\n", rows));
    }

    [Theory]
    [InlineData(128, 100)]
    [InlineData(256, 512)]
    [InlineData(256, 512, "> ")]
    [InlineData(256, 512, "", "-")]
    [InlineData(256, 512, "> ", "-")]
    [InlineData(256, 512, "    ~~~\n\n")]
    [InlineData(256, 512, "> ```\n\n")]
    [InlineData(256, 512, "- |")]
    [InlineData(255, 512, "a\\\\|b|", "-")]
    [InlineData(128, 60, "", "---", 5)]
    [InlineData(4000, 2, "", "-", 1, 8)]
    public Task ExpandedTableIsRejectedBeforeRendering(int columns, int rows, string prefix = "",
        string dash = "---", int copies = 1, int groups = 1) => HeadlessTests.RunAsync(async _ =>
    {
        var table = Table(columns, rows, dash, groups);
        table = prefix switch
        {
            "> " => prefix + table.Replace("\n", "\n> "),
            "- |" => prefix + table.Replace("\n", "\n  |"),
            "a\\\\|b|" => prefix + table[2..],
            _ => prefix + table
        };
        var source = new TextDocument(string.Concat(Enumerable.Repeat(table + "\n", copies)));
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            var before = GC.GetTotalAllocatedBytes(true);
            await preview.ShowAsync(source);
            Assert.InRange(GC.GetTotalAllocatedBytes(true) - before, 0, 16 * 1024 * 1024);
            Assert.Contains(preview.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("Слишком большой документ") == true);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("", 65536)]
    [InlineData("", 65537)]
    [InlineData("", 262175)]
    [InlineData("> ", 262175)]
    public Task MultilineParagraphRespectsBlockLimit(string prefix, int length) => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview, Width = 700, Height = 500 };
        window.Show();
        try
        {
            var line = prefix + new string('x', 8192) + "\n";
            var text = string.Concat(Enumerable.Repeat(line, 32))[..length];
            await preview.ShowAsync(new TextDocument(text));
            if (length <= 65536)
            {
                Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
                return;
            }
            Assert.Empty(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Contains(preview.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("Слишком большой документ") == true);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TableBudgetStopsAtTheNextBlock() => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument(Table(100, 2)
                + string.Concat(Enumerable.Repeat("# Title\n", 80)) + "\n" + Table(2, 1)));
            window.UpdateLayout();
            var children = preview.GetVisualDescendants().ToArray();
            Assert.Equal(80, children.OfType<SelectableTextBlock>().Count(text => text.Inlines?.Text == "Title"));
            Assert.Contains(children.OfType<Grid>(), grid => grid.Children.Count == 300);
            Assert.Contains(children.OfType<Grid>(), grid => grid.Children.Count == 4);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task VeryLongTextBlockKeepsSourceAvailable(bool fenced) => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            var content = string.Concat(Enumerable.Repeat("x\n", fenced ? 5000 : 3000));
            await preview.ShowAsync(new TextDocument(fenced ? "```\n" + content + "```" : content));
            Assert.Contains(preview.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("Слишком большой документ") == true);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TableLikeTextInsideCodeDoesNotExhaustTableBudget() => HeadlessTests.RunAsync(async _ =>
    {
        var source = new TextDocument("```\n" + new string('|', 100) + "\n---\n"
            + string.Concat(Enumerable.Repeat("x\n", 80)) + "```");
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(source);
            Assert.Contains(preview.GetVisualDescendants().OfType<SelectableTextBlock>(),
                text => text.Text?.Contains(new string('|', 100)) == true);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NonTableOrQuotedCodeDoesNotTriggerTableBudget(bool quotedCode) => HeadlessTests.RunAsync(async _ =>
    {
        var source = quotedCode
            ? "> ```\n> " + new string('|', 100) + "\n> ---\n"
                + string.Concat(Enumerable.Repeat("> x\n", 80)) + "> ```"
            : string.Join('|', Enumerable.Repeat("a", 129)) + "\n-\n"
                + string.Concat(Enumerable.Repeat("x\n", 63));
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument(source));
            Assert.DoesNotContain(preview.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("Слишком большой документ") == true);
            Assert.NotEmpty(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(40, 12)]
    [InlineData(10, 36)]
    [InlineData(8, 48)]
    public Task WideTableKeepsReadableColumnsAndScrolls(int columns, double fontSize) => HeadlessTests.RunAsync(async _ =>
    {
        var content = string.Join('|', Enumerable.Range(0, columns).Select(i => $"Column{i}"));
        var preview = new MarkdownPreview(fontSize);
        var window = new Window { Content = preview, Width = 700, Height = 500 };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument(content + "\n" + string.Join('|', Enumerable.Repeat("---", columns))
                + "\n" + string.Join('|', Enumerable.Range(0, columns).Select(i => $"Value{i}"))));
            window.UpdateLayout();
            var grid = Assert.Single(preview.GetVisualDescendants().OfType<Grid>(),
                item => item.ColumnDefinitions.Count == columns);
            Assert.True(grid.ColumnDefinitions.All(column => column.ActualWidth >= 40));
            var scroll = Assert.Single(preview.GetVisualDescendants().OfType<ScrollViewer>(),
                item => item != preview && item.HorizontalScrollBarVisibility == Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
            Assert.True(scroll.Extent.Width > scroll.Viewport.Width);
            scroll.Offset = new Vector(scroll.ScrollBarMaximum.X, 0);
            window.UpdateLayout();
            Assert.True(scroll.Offset.X > 0);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData('`', 3)]
    [InlineData('`', 4)]
    [InlineData('~', 5)]
    [InlineData('`', 9)]
    public Task FencesRequireMatchingCharacterAndLengthAcrossPages(char marker, int length) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var fence = new string(marker, length);
            var shorter = new string(marker, length - 1);
            var other = new string(marker == '`' ? '~' : '`', length + 1);
            var path = Path.Combine(profile, "fences.md");
            await File.WriteAllTextAsync(path, fence + "\n# code\n" + shorter + "\n" + other + "\n"
                + string.Concat(Enumerable.Repeat("plain\n", 65)) + "# still code\n" + fence
                + "\n# heading\n" + fence + "\n# unclosed code");
            var window = new MainWindow([path]);
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any());
                var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
                var view = editor.TextArea.TextView;
                await HeadlessTests.WaitForAsync(() => Color(2) == FocusTheme.Link.Color
                    && Color(72) != FocusTheme.Text.Color);
                Assert.Equal(FocusTheme.Link.Color, Color(70));
                Assert.Equal(FocusTheme.JsonKey.Color, Color(72));
                Assert.Equal(FocusTheme.Link.Color, Color(74));

                Avalonia.Media.Color Color(int number) =>
                    ((ISolidColorBrush)view.GetOrConstructVisualLine(editor.Document.GetLineByNumber(number))
                        .Elements.First().TextRunProperties.ForegroundBrush!).Color;
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("- ", "  ```")]
    [InlineData("1. ", "   ```")]
    [InlineData("* ", "")]
    [InlineData("- ", "  ```", "\t")]
    [InlineData("1. ", "\t```", "\t")]
    [InlineData("-\t", "    ```", "    ")]
    [InlineData("- - ", "    ```")]
    [InlineData("- item\n\n  ", "    ```", "  ")]
    [InlineData("- item\n\n  ", "", "  ")]
    [InlineData("10. item\n\n    ", "    ```", "    ")]
    [InlineData("- - item\n\n    ", "    ```", "    ")]
    [InlineData("> ", "> ```", "> ")]
    [InlineData("> - item\n>\n>   ", ">   ```", ">   ")]
    [InlineData("- item\n\n  > ", "", "  > ")]
    [InlineData("10. item\n\n\t", "\t```", "\t")]
    [InlineData("- item\ncontinued\n\n  ", "    ```", "  ")]
    [InlineData("10. item\ncontinued\n\n    ", "    ```", "    ")]
    [InlineData("- - -\n\n  ", "  ```", "")]
    [InlineData("* * *\n\n  ", "  ```", "")]
    [InlineData("abc\n2. item\n\n   ", "   ```", "")]
    [InlineData("1. item\n2. item\n\n   ", "     ```", "   ")]
    [InlineData("a | b\n---|---\n2. item\n\n   ", "     ```", "   ")]
    [InlineData("\n| a\\|b | c |\n| :- | -: |\nrow | two\n10. item\n\n    ", "    ```", "    ")]
    [InlineData("a | b\n---|---|---\n2. item\n\n   ", "   ```", "")]
    [InlineData("a | b\n---|---\n|\n2. item\n\n   ", "   ```", "")]
    [InlineData("- a | b\ncontinued\n  ---|---\n  2. item\n\n     ", "     ```", "  ", "  # Title")]
    [InlineData("- first\na | b\n  ---|---\n  2. item\n\n      ", "       ```", "     ")]
    [InlineData("- a | b\n---|---\n  2. item\n\n     ", "     ```", "  ")]
    [InlineData("> a | b\ncontinued\n> ---|---\n> 2. item\n>\n>    ", ">    ```", "> ")]
    [InlineData("\n-\n\n  ", "  ```", "")]
    [InlineData("*\n\n  ", "  ```", "")]
    [InlineData("1.\n\n   ", "   ```", "")]
    [InlineData("1.\n   ", "     ```", "   ")]
    [InlineData("-  \n  ", "    ```", "  ")]
    [InlineData("- item\n\n  -\n\n  ", "    ```", "  ")]
    public Task ListFenceEndsBeforeTheNextHeading(string marker, string close, string? indent = null,
        string heading = "# Title") => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "list.md");
        indent ??= new string(' ', marker.Length);
        // Put the continuation on the next page, beyond the list marker.
        if (marker.Contains('\n')) marker = new string('\n', 62) + marker;
        var first = marker.Count(c => c == '\n') + 2;
        await File.WriteAllTextAsync(path, marker + "```cs\n" + indent + "var x = 1;\n"
            + string.Concat(Enumerable.Repeat(indent + "code\n", 65)) + close + "\n\n" + heading);
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Color ColorAt(int number) => ((ISolidColorBrush)editor.TextArea.TextView
                .GetOrConstructVisualLine(editor.Document.GetLineByNumber(number))
                .Elements.First().TextRunProperties.ForegroundBrush!).Color;
            await HeadlessTests.WaitForAsync(() => ColorAt(first) == FocusTheme.Link.Color
                && ColorAt(first + 68) == FocusTheme.JsonKey.Color);
            Assert.Equal(FocusTheme.Link.Color, ColorAt(first + 65));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("    ```cs")]
    [InlineData("-```cs")]
    [InlineData("10.```cs")]
    [InlineData("- item\n\n      ```cs")]
    [InlineData("10. item\n\n# Outside\n\n    ```cs")]
    public void IndentedCodeAndInvalidListMarkersDoNotOpenFences(string prefix)
    {
        var document = new TextDocument(prefix + "\n    plain");
        var engine = new HighlightingEngine(ScriptHighlighting.ForExtension(".md")!.MainRuleSet);
        for (var i = 1; i <= document.LineCount; i++)
        {
            var result = MarkdownFences.Process(engine, document, document.GetLineByNumber(i), true, default);
            Assert.DoesNotContain(result!.Sections, section => section.Color.Name == "Code");
        }
    }

    [Theory]
    [InlineData("```json\n{\"k\": 1}\n```", "{\"k\": 1}\n")]
    [InlineData("```csharp\n\tЖ 😀\n\n  nested\n```", "\tЖ 😀\n\n  nested\n")]
    [InlineData("```\nfirst\n```\n\n```python\nsecond\n```", "first\n")]
    [InlineData("```\n```", "")]
    [InlineData("````\n```\n````", "```\n")]
    [InlineData("```javascript\nconsole.log('ok');\n```", "console.log('ok');\n")]
    [InlineData("```bash\nprintf 'hi'", "printf 'hi'")]
    [InlineData("    indented\n    code", "indented\ncode")]
    [InlineData("```sql\r\nSELECT 1;\r\n\r\n```", "SELECT 1;\r\n\r\n")]
    public Task CodeCopyUsesEachBlocksSource(string markdown, string expected) => HeadlessTests.RunAsync(async _ =>
    {
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview, Width = 400, Height = 400 };
        window.Show();
        try
        {
            await preview.ShowAsync(new TextDocument(markdown));
            window.UpdateLayout();
            var buttons = preview.GetVisualDescendants().OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) == "MarkdownCopyCode").ToArray();
            Assert.NotEmpty(buttons);
            Assert.Equal("Копировать код", ToolTip.GetTip(buttons[0]));
            if (markdown.StartsWith("```json") && Environment.GetEnvironmentVariable("RUSTTEXT_MARKDOWN_SCREENSHOT") is { } screenshot)
            {
                using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
                bitmap.Render(window);
                using var output = File.Create(screenshot);
                bitmap.Save(output, PngBitmapEncoderOptions.Default);
            }
            await window.Clipboard!.SetTextAsync("previous");
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync() ?? "");
            Assert.Equal("Копировать код", ToolTip.GetTip(buttons[0]));
            if (buttons.Length > 1)
            {
                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == "second\n");
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NewPreviewSkipsStaleParseAndRapidCopyKeepsLatestFeedback() => HeadlessTests.RunAsync(async _ =>
    {
        var source = new TextDocument("```json\n{\"first\":1}\n```");
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            var old = preview.ShowAsync(source);
            source.Text = "```sql\nSELECT 2;\n```";
            var current = preview.ShowAsync(source);
            await Task.WhenAll(old, current);
            var code = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Equal("SELECT 2;", code.Text);
            var copy = Assert.Single(preview.GetVisualDescendants().OfType<Button>());
            var icon = Assert.IsType<Avalonia.Controls.Shapes.Path>(copy.Content);
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("SELECT 2;\n", await window.Clipboard!.TryGetTextAsync());
            Assert.Equal("Копировать код", AutomationProperties.GetName(copy));
            await HeadlessTests.WaitForAsync(() => ReferenceEquals(icon.Stroke, FocusTheme.Success));
            window.Content = null;
            await HeadlessTests.WaitForAsync(() => ReferenceEquals(icon.Stroke, FocusTheme.Toolbar));
            preview.Cancel();
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("api.MD")]
    [InlineData("api.mdx")]
    public Task HeaderAndMenuSwitchTheSameUnsavedDocument(string name) => HeadlessTests.RunAsync(async profile =>
    {
        var markdown = """
            # Документация HTTP API — `status`

            Сервис **проверки** статуса. [Справка](https://example.org) ~~Архив~~

            ---

            ## Подключение

            - **Базовый URL:** `localhost`
            - Авторизация
              - `X-API-Key`

            > Храните ключ в `config.json`.

            ## Эндпоинты

            | Метод и путь | Назначение | Доступ |
            |---|---|---|
            | `GET /health` | Проверка состояния сервиса | Нет |
            | `POST /api/v1/check` | Проверка одного канала | Да |

            ```text
            # не заголовок
            ```
            """.ReplaceLineEndings("\n");
        var path = Path.Combine(profile, name);
        await File.WriteAllTextAsync(path, markdown);
        var window = new MainWindow([path]) { Width = 1080, Height = 820 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is { Bounds.Width: > 0 });
            var tab = Assert.Single(window.GetVisualDescendants().OfType<TabItem>());
            var button = Mode(window)!;
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            var document = editor.Document;
            var original = editor.Text;
            var view = editor.TextArea.TextView;
            var first = document.GetLineByNumber(1);
            await HeadlessTests.WaitForAsync(() => view.GetOrConstructVisualLine(first).Elements.First()
                .TextRunProperties.Typeface.Weight == FontWeight.Bold);
            var heading = view.GetOrConstructVisualLine(first).Elements;
            Assert.Equal(FocusTheme.JsonKey.Color, ((ISolidColorBrush)heading.First().TextRunProperties.ForegroundBrush!).Color);
            Assert.Equal(FocusTheme.Link.Color, ((ISolidColorBrush)heading.Last().TextRunProperties.ForegroundBrush!).Color);
            var decorations = view.GetOrConstructVisualLine(document.GetLineByNumber(3)).Elements
                .SelectMany(element => element.TextRunProperties.TextDecorations ?? [])
                .Select(decoration => decoration.Location).ToArray();
            Assert.Contains(TextDecorationLocation.Underline, decorations);
            Assert.Contains(TextDecorationLocation.Strikethrough, decorations);
            Assert.Equal("Просмотр Markdown", ToolTip.GetTip(button));

            document.Insert(document.TextLength, "\n\nНовая строка");
            editor.Select(2, 5);
            window.UpdateLayout();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(editor.IsReadOnly);
            Assert.False(editor.IsVisible);
            Assert.Equal("Показать исходный текст Markdown", ToolTip.GetTip(button));
            var preview = Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>());
            await HeadlessTests.WaitForAsync(() => preview.GetVisualDescendants().OfType<SelectableTextBlock>().Any());
            window.UpdateLayout();
            var texts = preview.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
            Assert.Contains(texts, text => text.FontSize == 28 && text.Inlines!.Text!.Contains("Документация"));
            Assert.Contains(texts, text => text.Inlines!.Text == "Новая строка");
            Assert.Contains(texts, text => text.Text == "# не заголовок" && text.FontSize == 14);
            var copy = Assert.Single(preview.GetVisualDescendants().OfType<Button>(),
                control => AutomationProperties.GetAutomationId(control) == "MarkdownCopyCode");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == "# не заголовок\n");
            preview.SetZoom(36);
            Assert.Equal("# не заголовок\n", await window.Clipboard!.TryGetTextAsync());
            var table = Assert.Single(preview.GetVisualDescendants().OfType<Grid>(), grid => grid.ColumnDefinitions.Count == 3);
            Assert.Equal(9, table.Children.Count);
            Assert.Equal(markdown, await File.ReadAllTextAsync(path));

            var header = await HeadlessTests.VisibleTabHeaderPointAsync(window, tab);
            window.MouseDown(header, MouseButton.Right);
            window.MouseUp(header, MouseButton.Right);
            var menu = tab.ContextMenu!;
            Assert.True(menu.IsOpen);
            var toggle = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Просмотр Markdown"));
            Assert.True(toggle.IsChecked);
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.True(editor.IsVisible);
            Assert.False(editor.IsReadOnly);
            Assert.Same(document, editor.Document);
            Assert.Equal((2, 5), (editor.SelectionStart, editor.SelectionLength));
            Assert.True(editor.Undo());
            Assert.Equal(original, editor.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("A\r\n\r\nB\r\n")]
    [InlineData("A\n\r\nB\r")]
    public Task CopyUsesFileEndingsAndCurrentLanguage(string content) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "copy.md");
        var original = "```sql\r\n" + content + "```";
        await File.WriteAllTextAsync(path, original);
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
            var copy = CopyButton(window)!;
            typeof(MainWindow).GetMethod("ApplyLanguage", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(window, ["en"]);
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(content, await window.Clipboard!.TryGetTextAsync());
            Assert.Equal("Copy code", ToolTip.GetTip(copy));
            Assert.Equal("Copy code", AutomationProperties.GetName(copy));
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally
        {
            Ui.Initialize("ru");
            window.Close();
        }
    });

    [Fact]
    public Task SharedPreviewKeepsReadingPositionThroughRapidEdits() => WithSharedPreviewAsync(
        async (window, other, preview, document) =>
        {
            const double readingOffset = 2000;
            preview.Offset = new Vector(0, readingOffset);
            Assert.Equal(readingOffset, preview.Offset.Y);
            other.Activate();
            var editor = Assert.Single(other.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.True(editor.TextArea.Focus());
            var oldCopy = CopyButton(window)!;
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("previous");

            document.Insert(document.TextLength, "X");
            Assert.Null(CopyButton(window));
            oldCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("previous", await clipboard.TryGetTextAsync());
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            document.Insert(document.TextLength, "Y");
            await HeadlessTests.WaitForAsync(() => Shows(preview, "Paragraph 100XY"));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(readingOffset, preview.Offset.Y);
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);

            var start = document.Text.IndexOf("Paragraph 051", StringComparison.Ordinal);
            document.Replace(start, document.TextLength - start, "Shorter");
            await HeadlessTests.WaitForAsync(() => Shows(preview, "Shorter"));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.InRange(preview.ScrollBarMaximum.Y, 1, readingOffset - 1);
            Assert.Equal(preview.ScrollBarMaximum.Y, preview.Offset.Y);
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);
        });

    [Fact]
    public Task SharedPreviewKeepsKeyboardScrollingWhenReplacingFocusedText() => WithSharedPreviewAsync(
        async (window, _, preview, document) =>
        {
            window.Activate();
            var paragraph = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>(),
                text => text.Inlines?.Text == "Paragraph 001");
            Assert.True(paragraph.Focus(NavigationMethod.Pointer));
            paragraph.SelectAll();
            Assert.Same(paragraph, window.FocusManager!.GetFocusedElement());

            document.Insert(document.TextLength, "X");
            Assert.Same(preview, window.FocusManager.GetFocusedElement());
            await HeadlessTests.WaitForAsync(() => Shows(preview, "Paragraph 100X"));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(preview.IsKeyboardFocusWithin);
            var before = preview.Offset.Y;
            window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
            Assert.True(preview.Offset.Y > before);

            document.Insert(document.TextLength, "Y");
            Assert.True(Mode(window)!.Focus());
            await HeadlessTests.WaitForAsync(() => Shows(preview, "Paragraph 100XY"));
            Assert.True(Mode(window)!.IsFocused);
        });

    [Theory]
    [InlineData("shared.txt", true)]
    [InlineData("shared.txt", false)]
    [InlineData("shared", true)]
    [InlineData("shared.md", true)]
    public Task SharedEditHandsOffFocusOnlyWhenTheFocusedPreviewDisappears(string name, bool focusPreview) =>
        WithSharedPreviewAsync(async (window, other, preview, document) =>
        {
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            var peer = Assert.Single(other.GetVisualDescendants().OfType<DocumentEditor>());
            var heading = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.Inlines?.Text == "Title");
            var neighbor = window.GetVisualDescendants().OfType<TabItem>().Single();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True((focusPreview ? (Control)heading : neighbor).Focus());
            Assert.Equal(focusPreview, preview.IsKeyboardFocusWithin);
            Assert.True(window.IsActive);

            peer.Document.Replace(0, 2, "");
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal("Title\n\nOther", document.Text);

            if (name.EndsWith(".md", StringComparison.Ordinal))
            {
                await HeadlessTests.WaitForAsync(() => preview.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(block => block.Inlines?.Text == "Title" && block.FontSize == 15));
                Assert.Same(preview, Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>()));
                Assert.True(preview.IsKeyboardFocusWithin);
                Assert.False(editor.IsVisible);
                window.KeyTextInput("X");
                Assert.Equal("Title\n\nOther", document.Text);
                return;
            }

            Assert.Empty(window.GetVisualDescendants().OfType<MarkdownPreview>());
            Assert.Null(Mode(window));
            Assert.True(editor.IsVisible && !editor.IsReadOnly);
            Assert.Same(focusPreview ? (Control)editor.TextArea : neighbor, window.FocusManager!.GetFocusedElement());
            var caret = editor.CaretOffset;
            window.KeyTextInput("X");
            Assert.Equal(focusPreview ? "Title\n\nOther".Insert(caret, "X") : "Title\n\nOther", peer.Text);
        }, name, "# Title\n\nOther");

    [Fact]
    public Task RemovingMarkdownInTheOtherWindowKeepsInputThereThroughUndo() =>
        WithSharedPreviewAsync(async (window, other, preview, document) =>
        {
            var peer = Assert.Single(other.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.True(preview.Focus());
            other.Activate();
            Assert.True(peer.TextArea.Focus());
            peer.Document.Remove(0, 2);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Null(Mode(window));
            Assert.True(peer.TextArea.IsKeyboardFocusWithin);

            peer.Undo();
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            Assert.Empty(window.GetVisualDescendants().OfType<MarkdownPreview>());
            Assert.Equal("# Title", document.Text);
            Assert.True(peer.TextArea.IsKeyboardFocusWithin);
            var caret = peer.CaretOffset;
            other.KeyTextInput("X");
            Assert.Equal("# Title".Insert(caret, "X"), document.Text);
        }, "shared.txt", "# Title");

    private static Task WithSharedPreviewAsync(Func<MainWindow, MainWindow, MarkdownPreview, TextDocument, Task> test,
        string name = "shared.md", string? markdown = null) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Second");
            var path = Path.Combine(profile, name);
            await File.WriteAllTextAsync(path, markdown ?? "```\nORIGINAL\n```\n\n" + string.Join("\n\n",
                Enumerable.Range(1, 100).Select(number => $"Paragraph {number:000}")));
            var window = new MainWindow([path]) { Width = 800, Height = 500 };
            MainWindow? other = null;
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
                var open = typeof(MainWindow).GetMethod("OpenWorkspaceWindowAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)open.Invoke(window, [workspace.Id])!;
                other = Assert.IsType<MainWindow>(window.FindOtherWindow());
                await other.ReceivePathsAsync([path], activate: false);
                var document = Assert.Single(other.GetVisualDescendants().OfType<DocumentEditor>()).Document;
                Assert.Same(document, Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>()).Document);

                window.Activate();
                Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<SelectableTextBlock>().Any());
                window.UpdateLayout();
                var preview = Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>());
                await test(window, other, preview, document);
            }
            finally
            {
                other?.Close();
                window.Close();
                await HeadlessTests.WaitForAsync(() => other?.IsVisible != true && !window.IsVisible);
            }
        });

    private static bool Shows(MarkdownPreview preview, string text) =>
        preview.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Inlines?.Text == text);

    [Fact]
    public Task LatestPreviewSurvivesTabSwitchAndMoveToWindow() => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "plain.txt");
        var path = Path.Combine(profile, "transfer.md");
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, "```\nORIGINAL\n```");
        var window = new MainWindow([plain, path]);
        MainWindow? other = null;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window)?.FindAncestorOfType<TabItem>()?.IsSelected == true);
            var tab = Mode(window)!.FindAncestorOfType<TabItem>()!;
            var neighbor = window.GetVisualDescendants().OfType<TabItem>().Single(t => t != tab);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
            editor.Document.Replace(4, 8, "UPDATED");
            Assert.Null(CopyButton(window));
            neighbor.IsSelected = true;
            window.UpdateLayout();
            Assert.Null(CopyButton(window));
            tab.IsSelected = true;
            await CheckCopy(window);
            other = MoveToWindow(window);
            await CheckCopy(other);

            static async Task CheckCopy(MainWindow owner)
            {
                await HeadlessTests.WaitForAsync(() => owner.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(text => text.Text == "UPDATED"));
                await owner.Clipboard!.SetTextAsync("previous");
                CopyButton(owner)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("UPDATED\n", await owner.Clipboard!.TryGetTextAsync());
            }
        }
        finally
        {
            other?.Close();
            window.Close();
            await HeadlessTests.WaitForAsync(() => other?.IsVisible != true && !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReplaceButtonsOpenSourceWhenReturningToMarkdownPreview(bool all) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "plain.txt");
        var path = Path.Combine(profile, "other.md");
        const string neighbor = "abc and abc";
        await File.WriteAllTextAsync(plain, neighbor);
        await File.WriteAllTextAsync(path, "# abc");
        var window = new MainWindow([plain, path]) { Width = 1000, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window)?.FindAncestorOfType<TabItem>()?.IsSelected == true);
            window.Activate();
            var mode = Mode(window)!;
            var markdownTab = mode.FindAncestorOfType<TabItem>()!;
            var plainTab = window.GetVisualDescendants().OfType<TabItem>().Single(tab => tab != markdownTab);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<MarkdownPreview>()
                .Any(preview => Shows(preview, "abc")));

            Click(await HeadlessTests.VisibleTabHeaderPointAsync(window, plainTab));
            Assert.True(plainTab.IsSelected);
            window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            search.Text = "abc";
            var replacement = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                input => input.PlaceholderText == "Заменить на" && input.IsEffectivelyVisible);
            replacement.Text = "XYZ";
            Click(await HeadlessTests.VisibleTabHeaderPointAsync(window, markdownTab));
            Assert.True(markdownTab.IsSelected);
            Assert.True(editor.IsReadOnly && !editor.IsVisible);
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(status => status.Text == "Найдено 1"));
            var replace = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, all ? "Заменить все" : "Заменить"));
            var findAll = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Найти все"));
            Assert.False(findAll.IsEffectivelyEnabled);
            var sourceVisibleDuringEdit = false;
            editor.Document.Changing += (_, _) => sourceVisibleDuringEdit = editor.IsEffectivelyVisible && !editor.IsReadOnly;
            var clicks = 0;
            replace.Click += (_, _) => clicks++;
            ClickReplace();
            Assert.Equal(1, clicks);
            Assert.True(editor.IsVisible && !editor.IsReadOnly);
            Assert.Empty(window.GetVisualDescendants().OfType<MarkdownPreview>());
            Assert.True(findAll.IsEffectivelyEnabled);
            if (!all)
            {
                await HeadlessTests.WaitForAsync(() => editor.SelectedText == "abc");
                Assert.Equal("# abc", editor.Text);
                ClickReplace();
                Assert.Equal(2, clicks);
            }
            await HeadlessTests.WaitForAsync(() => editor.Text == "# XYZ");
            Assert.True(sourceVisibleDuringEdit);
            Assert.Equal("# abc", await File.ReadAllTextAsync(path));

            Click(await HeadlessTests.VisibleTabHeaderPointAsync(window, plainTab));
            Assert.Equal(neighbor, Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>()).Text);
            Click(await HeadlessTests.VisibleTabHeaderPointAsync(window, markdownTab));
            Assert.Same(editor, Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>()));
            Assert.True(editor.IsVisible && !editor.IsReadOnly);
            Assert.Equal("# XYZ", editor.Text);
            Assert.Equal("abc", search.Text);
            Assert.Equal("XYZ", replacement.Text);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            search.Text = "XYZ";
            window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, "");
            await HeadlessTests.WaitForAsync(() => editor.SelectedText == "XYZ");
            editor.Undo();
            Assert.Equal("# abc", editor.Text);

            void ClickReplace()
            {
                window.UpdateLayout();
                Assert.True(replace.IsEffectivelyEnabled && replace.IsEffectivelyVisible);
                var point = replace.TranslatePoint(new Point(replace.Bounds.Width / 2, replace.Bounds.Height / 2), window)!.Value;
                Click(point);
            }

            void Click(Point point)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("eye")]
    [InlineData("search")]
    [InlineData("escape")]
    public Task SearchPanelFollowsVisibleMarkdownMode(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "plain.txt");
        var path = Path.Combine(profile, "other.md");
        await File.WriteAllTextAsync(plain, "abc");
        await File.WriteAllTextAsync(path, "# Title\n\nabc and abc\n\n" + string.Concat(Enumerable.Repeat("paragraph\n\n", 80)));
        var window = new MainWindow([plain, path]) { Width = 1000, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window)?.FindAncestorOfType<TabItem>()?.IsSelected == true);
            window.Activate();
            var mode = Mode(window)!;
            var tab = mode.FindAncestorOfType<TabItem>()!;
            var other = window.GetVisualDescendants().OfType<TabItem>().Single(t => t != tab);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<MarkdownPreview>()
                .Any(p => Shows(p, "Title")));
            Click(await HeadlessTests.VisibleTabHeaderPointAsync(window, other));
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            search.Text = "abc";
            Click(await HeadlessTests.VisibleTabHeaderPointAsync(window, tab));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == "Найдено 2"));
            var findAll = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Найти все"));
            Assert.False(findAll.IsEffectivelyEnabled);
            Assert.True(search.Focus());
            if (action == "escape")
            {
                var preview = Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>());
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                Assert.False(search.IsEffectivelyVisible);
                Assert.True(preview.IsKeyboardFocusWithin);
                window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
                await HeadlessTests.WaitForAsync(() => preview.Offset.Y > 0);
                return;
            }
            if (action == "eye") mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else
            {
                search.SelectAll();
                window.KeyTextInput("Title");
                await HeadlessTests.WaitForAsync(() => editor.SelectedText == "Title");
            }
            Assert.True(editor.IsEffectivelyVisible && !editor.IsReadOnly);
            Assert.True(findAll.IsEffectivelyEnabled);
            Assert.Equal(action == "eye" ? "abc" : "Title", search.Text);

            void Click(Point point)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task TypedCodeKeepsLineEndingsForCopyAndSearch(bool draft, bool paste) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, draft ? "empty.txt" : "empty.md");
        await File.WriteAllTextAsync(path, "");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => e.TextArea.IsLoaded));
            window.Activate();
            if (draft)
            {
                window.KeyPress(Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
                window.UpdateLayout();
            }
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.TextArea.Focus();
            if (paste)
            {
                window.KeyTextInput("# Title");
                editor.TextArea.PerformTextInput("\n");
                await window.Clipboard!.SetTextAsync("~~~\r\nA\r\nB\r\n~~~");
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                await HeadlessTests.WaitForAsync(() => editor.Text.EndsWith("~~~", StringComparison.Ordinal));
            }
            else
            {
                foreach (var line in new[] { "~~~", "A", "B" })
                {
                    window.KeyTextInput(line);
                    editor.TextArea.PerformTextInput("\n");
                }
                window.KeyTextInput("~~~");
            }
            var source = editor.Text;
            Assert.Equal(paste ? "# Title\r\n~~~\nA\nB\n~~~" : "~~~\r\nA\r\nB\r\n~~~", source);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
            var block = Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "A\r\nB");
            CopyButton(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("A\r\nB\r\n", await window.Clipboard!.TryGetTextAsync());
            block.Focus();
            block.SelectAll();
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var expected = paste ? "A\nB" : "A\r\nB";
            Assert.Equal(expected, Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement()).Text);
            await HeadlessTests.WaitForAsync(() => editor.SelectedText == expected);
            Assert.Equal(source, editor.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("> ~~~\r\n> A\n> B\r\n> ~~~", "A\n> B", "A\nB\r\n", true)]
    [InlineData("- ~~~\n  A\n  B\n  ~~~", "A\n  B", "A\nB\n", true)]
    [InlineData("    A\n    B\n", "A\n    B", "A\nB\n", true)]
    [InlineData("~~~\nA\nB\n~~~", "A\nB", "A\nB\n", true)]
    [InlineData("~~~\nA\nB\n~~~", "A\nB", "A\nB\n", true, true)]
    [InlineData("> ~~~\n> A\n> B\n> ~~~", "A\n> B", "A\nB\n", false)]
    public Task CodeSelectionOpensTheSameSourceRange(string code, string query, string clipboard, bool replace, bool openFindFirst = false)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "range.md");
        const string duplicate = "A\nB\n\n";
        var source = duplicate + code;
        var normalized = source.ReplaceLineEndings("\n");
        await File.WriteAllTextAsync(path, source);
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            window.Activate();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
            CopyButton(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(clipboard, await window.Clipboard!.TryGetTextAsync());
            var block = Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                t => t.Text?.ReplaceLineEndings("\n") == "A\nB");
            Assert.True(block.Focus());
            block.SelectionStart = block.Text!.Length;
            block.SelectionEnd = 0;
            if (replace && !openFindFirst) window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            else window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            Assert.Equal(query, Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement()).Text);
            bool Found() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(status => status.Text == (query == "A\nB" ? "Найдено 2" : "Найдено 1"));
            await HeadlessTests.WaitForAsync(Found);
            var offset = normalized.IndexOf(query, duplicate.Length, StringComparison.Ordinal);
            Assert.Equal((offset, query), (editor.SelectionStart, editor.SelectedText));
            if (replace)
            {
                if (openFindFirst)
                {
                    window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
                    Assert.False(Found());
                    await HeadlessTests.WaitForAsync(Found);
                }
                var replacement = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                    input => input.PlaceholderText == "Заменить на" && input.IsEffectivelyVisible);
                replacement.Text = "X";
                Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Заменить"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => editor.Text != normalized);
                Assert.Equal(normalized.Remove(offset, query.Length).Insert(offset, "X"), editor.Text);
                if (openFindFirst)
                    await HeadlessTests.WaitForAsync(() => editor.SelectionStart == 0 && editor.SelectedText == query);
                editor.Undo();
                Assert.Equal(normalized, editor.Text);
                if (code.Contains('\r'))
                {
                    Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
                    await window.Clipboard!.SetTextAsync("");
                    CopyButton(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(clipboard, await window.Clipboard!.TryGetTextAsync());
                }
            }
            Assert.Equal(source, await File.ReadAllTextAsync(path));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public Task PreviewBoundsCombinedParagraphsBeforeLayout(int count) => HeadlessTests.RunAsync(async profile =>
    {
        var paragraph = string.Join('\n', Enumerable.Repeat(new string('x', 8000), 8));
        var source = string.Join("\n\n", Enumerable.Repeat(paragraph, count));
        var path = Path.Combine(profile, "budget.md");
        await File.WriteAllTextAsync(path, source);
        var window = new MainWindow([path]) { Width = 800, Height = 600 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            var mode = Mode(window)!;
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var preview = Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>());
            bool Rejected() => preview.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text?.StartsWith("Слишком большой документ", StringComparison.Ordinal) == true);
            await HeadlessTests.WaitForAsync(() => Rejected() || preview.GetVisualDescendants().OfType<SelectableTextBlock>().Any());
            Assert.Equal(count > 1, Rejected());
            Assert.Equal(count == 1, preview.GetVisualDescendants().OfType<SelectableTextBlock>().Any());
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(editor.IsEffectivelyVisible && !editor.IsReadOnly);
            Assert.Equal(source, editor.Text);
            Assert.Equal(source, await File.ReadAllTextAsync(path));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MarkdownZoomKeepsTheVisibleBlockAndSourcePosition(bool quote) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "zoom.md");
        var prefix = quote ? "> " : "";
        var paragraphs = Enumerable.Range(1, 200).Select(i =>
            prefix + $"Paragraph {i:000}" + (i % 10 == 0 ? " " + new string('x', 160 + i) : ""));
        await File.WriteAllTextAsync(path, string.Join(quote ? "\n>\n" : "\n\n", paragraphs));
        var window = new MainWindow([path]) { Width = 800, Height = 600 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            window.Activate();
            var mode = Mode(window)!;
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            window.UpdateLayout();
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            var view = editor.TextArea.TextView;
            var sourceSelection = editor.Document.GetLineByNumber(199).Offset + prefix.Length;
            editor.Select(sourceSelection, 9);
            scroll.Offset = new Vector(0, view.GetVisualTopByDocumentLine(179) + 2);
            window.UpdateLayout();
            Assert.Equal(179, view.VisualLines[0].FirstDocumentLine.LineNumber);
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var preview = Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>());
            await HeadlessTests.WaitForAsync(() => preview.Extent.Height > 4000);
            preview.Offset = new Vector(0, 3200);
            window.UpdateLayout();
            var original = Visible();
            var size = editor.FontSize;
            Zoom(1);
            Assert.Equal(size + 1, editor.FontSize);
            var enlarged = Visible();
            Zoom(-1);
            Assert.Equal(size, editor.FontSize);
            var reduced = Visible();
            Zoom(1);
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => editor.TextArea.IsKeyboardFocusWithin);
            window.UpdateLayout();
            Assert.Equal(original.Text, enlarged.Text);
            Assert.Equal(original.Text, reduced.Text);
            Assert.InRange(Math.Abs(original.Clipped - enlarged.Clipped), 0, 1);
            Assert.InRange(Math.Abs(original.Clipped - reduced.Clipped), 0, 1);
            Assert.Equal(179, view.VisualLines[0].FirstDocumentLine.LineNumber);
            Assert.InRange(scroll.Offset.Y - view.GetVisualTopByDocumentLine(179), 1, 3);
            Assert.Equal((sourceSelection, "Paragraph"), (editor.SelectionStart, editor.SelectedText));

            void Zoom(int delta)
            {
                var point = preview.TranslatePoint(new Point(120, 90), window)!.Value;
                window.MouseWheel(point, new Vector(0, delta), RawInputModifiers.Control);
                window.UpdateLayout();
            }

            (string? Text, double Clipped) Visible()
            {
                var presenter = Assert.Single(preview.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>());
                var block = preview.GetVisualDescendants().OfType<SelectableTextBlock>().First(t =>
                    t.TranslatePoint(new Point(0, t.Bounds.Height), presenter)?.Y > 0);
                return (block.Inlines?.Text, -block.TranslatePoint(default, presenter)!.Value.Y
                    * FocusTheme.EditorFontSize / editor.FontSize);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(0, 5, "  X", "Заменить")]
    [InlineData(1, 0, "  X ABC", "Заменить")]
    [InlineData(0, 5, "  X", "Заменить", 1)]
    [InlineData(1, 0, "  X ABC", "Заменить", 2)]
    [InlineData(1, 2, "$&ABC", "Заменить все")]
    [InlineData(5, 0, "\tABC", "изменить запрос")]
    [InlineData(0, 5, "  X", "перейти из поиска")]
    [InlineData(0, 5, "X", "сменить вкладку")]
    public Task ReplacingFromAPreviewSelectionWithAPartialTab(int start, int end, string expected, string action, int caseToggles = 0)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "tab-indent.md");
        const string source = "ABC\r\n\n- ~~~\r\n\tABC\r\n  ~~~\n\n\tABC\r\n";
        const string normalized = "ABC\n\n- ~~~\n\tABC\n  ~~~\n\n\tABC\n";
        await File.WriteAllTextAsync(path, source);
        var switchTab = action == "сменить вкладку";
        var neighbor = Path.Combine(profile, "plain.txt");
        if (switchTab) await File.WriteAllTextAsync(neighbor, "Plain");
        var window = new MainWindow(switchTab ? [neighbor, path] : [path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window)?.FindAncestorOfType<TabItem>()?.IsSelected == true);
            window.Activate();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SelectableTextBlock? Code() => window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .SingleOrDefault(t => t.Text == "  ABC");
            await HeadlessTests.WaitForAsync(() => Code() is not null);
            var block = Code()!;
            Assert.True(block.Focus());
            block.SelectionStart = start;
            block.SelectionEnd = end;
            if (action == "перейти из поиска")
                window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            var query = Math.Max(start, end) > 2 ? "\tABC" : "\t";
            Assert.Equal(query, search.Text);
            Assert.Equal((normalized.IndexOf(query, StringComparison.Ordinal), query), (editor.SelectionStart, editor.SelectedText));
            if (caseToggles > 0)
            {
                var matchCase = Assert.Single(window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
                    button => Equals(button.Content, "Aa"));
                Task WaitForMatchesAsync() => HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                    .Any(status => status.Text == "Найдено 2"));
                await WaitForMatchesAsync();
                for (var toggle = 0; toggle < caseToggles; toggle++)
                {
                    matchCase.IsChecked = matchCase.IsChecked != true;
                    await WaitForMatchesAsync();
                    Assert.Equal(query, search.Text);
                    Assert.Equal((normalized.IndexOf(query, StringComparison.Ordinal), query), (editor.SelectionStart, editor.SelectedText));
                }
            }
            var changedQuery = action == "изменить запрос";
            if (changedQuery)
            {
                window.KeyTextInput("ABC");
                Assert.Equal("ABC", search.Text);
                await HeadlessTests.WaitForAsync(() => editor.SelectionStart == 0 && editor.SelectedText == "ABC");
            }
            if (switchTab)
            {
                var markdownTab = Mode(window)!.FindAncestorOfType<TabItem>()!;
                Assert.Single(window.GetVisualDescendants().OfType<TabItem>(), tab => tab != markdownTab).IsSelected = true;
                window.UpdateLayout();
                markdownTab.IsSelected = true;
                window.UpdateLayout();
                Assert.Equal((normalized.IndexOf(query, StringComparison.Ordinal), query), (editor.SelectionStart, editor.SelectedText));
            }
            var replaceAll = action == "Заменить все";
            Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                t => t.PlaceholderText == "Заменить на" && t.IsEffectivelyVisible).Text = replaceAll ? "$&" : "X";
            Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => Equals(b.Content, replaceAll ? "Заменить все" : "Заменить"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => editor.Text != normalized);
            Assert.Equal($"{(changedQuery ? "X" : "ABC")}\n\n- ~~~\n{expected}\n  ~~~\n\n{(replaceAll ? "$&" : "\t")}ABC\n", editor.Text);

            editor.Undo();
            Assert.Equal(normalized, editor.Text);
            Assert.Equal(source, await File.ReadAllTextAsync(path));
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => Code() is not null);
            var frame = Code()!.FindAncestorOfType<Border>()!;
            Assert.Single(frame.GetVisualDescendants().OfType<Button>()).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("  ABC\r\n", await window.Clipboard!.TryGetTextAsync());
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(0, 3, "AB\n")]
    [InlineData(2, 4, "\n>\t")]
    [InlineData(6, 1, "B\n>\tC")]
    public Task CodeSelectionMapsAClippedTabAndLineBoundary(int start, int end, string expected)
        => HeadlessTests.RunAsync(async _ =>
    {
        var source = new TextDocument("> ~~~\n> AB\n>\tCD\n> ~~~");
        var preview = new MarkdownPreview(15);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(source);
            var block = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Equal("AB\n  CD", block.Text);
            block.SelectionStart = start;
            block.SelectionEnd = end;
            Assert.Equal((expected, source.Text.IndexOf(expected, StringComparison.Ordinal)),
                preview.SearchSelection(block, source) is { SourceOffset: int offset } selected
                    ? (selected.Text, offset) : default);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(0, 10, "A\r\nB\nC\r\nD")]
    [InlineData(10, 3, "B\nC\r\nD")]
    public Task CodeSearchUsesEachSelectedSourceDelimiter(int start, int end, string expected) => HeadlessTests.RunAsync(async _ =>
    {
        var source = new TextDocument("~~~\nA\r\nB\nC\r\nD\n~~~");
        var preview = new MarkdownPreview(14);
        var window = new Window { Content = preview };
        window.Show();
        try
        {
            await preview.ShowAsync(source, new EditorFileFormat(TextEncodingKind.Utf8, LineEndingKind.CrLf));
            var block = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Equal("A\r\nB\r\nC\r\nD", block.Text);
            block.SelectionStart = start;
            block.SelectionEnd = end;
            Assert.Equal(expected, preview.SearchSelection(block, source)?.Text);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("VISIBLE")]
    [InlineData("ABC\r\nDEF")]
    [InlineData("ABC\rDEF")]
    public Task SearchUsesVisibleSelectionAndCloseFocusesNeighbor(string visible) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "plain.txt");
        var path = Path.Combine(profile, "search.md");
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, $"HIDDEN\n\n```\n{visible}\n```");
        var window = new MainWindow([plain, path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window)?.FindAncestorOfType<TabItem>()?.IsSelected == true);
            window.Activate();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.Select(0, 6);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
            var code = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == visible);
            code.Focus();
            code.SelectAll();
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var expected = visible.ReplaceLineEndings("\n");
            Assert.Equal(expected, Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement()).Text);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var status = (TextBlock)typeof(MainWindow).GetField("_searchStatus", flags)!.GetValue(window)!;
            await HeadlessTests.WaitForAsync(() => status.Text?.Contains('1') == true);
            var storage = (StorageService)typeof(MainWindow).GetField("_storage", flags)!.GetValue(window)!;
            Assert.Equal(expected, Assert.Single(await storage.LoadSearchHistoryAsync(CancellationToken.None)).Pattern);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<MarkdownPreview>()
                .Any(p => p.IsKeyboardFocusWithin));
            window.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, "w");
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => e.TextArea.IsKeyboardFocusWithin && e.Text == "Plain"));
            window.KeyTextInput("X");
            Assert.Equal("XPlain", Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>()).Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UndoableRefreshInPreviewRestoresLocalEditsWithKeyboard(bool move) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { CreateDraftOnExternalRefresh = false });
        var path = Path.Combine(profile, "undo.md");
        const string source = "# Note\n\n```\ncode\n```";
        await File.WriteAllTextAsync(path, source);
        var original = new MainWindow([path]);
        var window = original;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            window.Activate();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.Document.Insert(6, " LOCAL");
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            if (move)
            {
                // Closing the last tab's old window temporarily disables the new editor.
                var workspace = typeof(MainWindow).GetField("_workspace", flags)!.GetValue(original)!;
                var gate = (SemaphoreSlim)workspace.GetType().GetProperty("SaveGate")!.GetValue(workspace)!;
                await gate.WaitAsync();
                try
                {
                    window = MoveToWindow(original);
                    window.Activate();
                    await HeadlessTests.WaitForAsync(() => CopyButton(window) is not null);
                    editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
                    Assert.False(editor.IsEnabled);
                    var code = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == "code");
                    Assert.True(code.Focus());
                    code.SelectAll();
                    await File.WriteAllTextAsync(path, "# EXTERNAL");
                    var tab = typeof(MainWindow).GetProperty("ActiveTab", flags)!.GetValue(window)!;
                    var watch = tab.GetType().GetProperty("FileWatch")!.GetValue(tab);
                    var refresh = typeof(MainWindow).GetMethod("RefreshEditorFileAsync", flags)!;
                    Assert.True(await (Task<bool>)refresh.Invoke(window, [tab, watch, 0])!);
                    Assert.True(code.IsFocused);
                }
                finally { gate.Release(); }
            }
            else
            {
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<MarkdownPreview>()
                    .Any(p => p.IsKeyboardFocusWithin));
                await File.WriteAllTextAsync(path, "# EXTERNAL");
            }
            await HeadlessTests.WaitForAsync(() => editor.Text == "# EXTERNAL" && editor.TextArea.IsKeyboardFocusWithin);
            Assert.True(editor.IsVisible && !editor.IsReadOnly);
            Assert.Same(editor.TextArea, window.FocusManager!.GetFocusedElement());
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.Equal(source.Insert(6, " LOCAL"), editor.Text);
            window.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            Assert.Equal("# EXTERNAL", editor.Text);
            Assert.Equal("# EXTERNAL", await File.ReadAllTextAsync(path));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible && !original.IsVisible);
        }
    });

    [Theory]
    [InlineData("note.md", "# Updated", false)]
    [InlineData("note.txt", "Updated", false)]
    [InlineData("note.md", "# Updated", true)]
    [InlineData("note.txt", "Updated", true)]
    [InlineData("note.md", null, false)]
    [InlineData("note.md", null, true)]
    public Task CleanRefreshRestoresFocusToTheVisibleDocument(string name, string? updated, bool inactive) => HeadlessTests.RunAsync(async profile =>
    {
        var paged = updated is null;
        updated ??= new string('x', OpenedFileText.MaxEditorLineLength + 1);
        var plain = Path.Combine(profile, "plain.txt");
        var path = Path.Combine(profile, name);
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, "# Note");
        var window = new MainWindow([plain, path]);
        MainWindow? other = null;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window)?.FindAncestorOfType<TabItem>()?.IsSelected == true);
            window.Activate();
            if (inactive)
            {
                var note = Mode(window)!.FindAncestorOfType<TabItem>()!;
                window.KeyPress(Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
                window.UpdateLayout();
                var extra = window.GetVisualDescendants().OfType<TabItem>().Single(t => t.IsSelected);
                other = MoveToWindow(window, extra);
                note.IsSelected = true;
                window.Activate();
            }
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bool PreviewFocused() => window.GetVisualDescendants().OfType<MarkdownPreview>().Any(p => p.IsKeyboardFocusWithin);
            await HeadlessTests.WaitForAsync(PreviewFocused);
            if (other is not null)
            {
                other.Activate();
                await HeadlessTests.WaitForAsync(() => other.GetVisualDescendants().OfType<DocumentEditor>()
                    .Any(e => e.TextArea.Focus()));
                Assert.False(PreviewFocused());
            }
            await File.WriteAllTextAsync(path + ".tmp", updated);
            File.Move(path + ".tmp", path, overwrite: true);
            LogView? Page() => window.GetVisualDescendants().OfType<LogView>().SingleOrDefault();
            if (paged)
                await HeadlessTests.WaitForAsync(() => Page()?.InitialPageLoad.IsCompletedSuccessfully == true);
            else await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == updated));
            if (other is not null)
            {
                Assert.True(other.GetVisualDescendants().OfType<DocumentEditor>().Single().IsKeyboardFocusWithin);
                if (name == "note.md")
                {
                    other.Close();
                    await HeadlessTests.WaitForAsync(() => !other.IsVisible);
                }
                window.Activate();
            }
            if (name == "note.md")
            {
                await HeadlessTests.WaitForAsync(() => paged
                    ? Page()?.VisiblePageEditor?.TextArea.IsKeyboardFocusWithin == true : PreviewFocused());
                window.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, "w");
            }
            var expected = name == "note.md" ? "Plain" : updated;
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => e.Text == expected && e.TextArea.IsKeyboardFocusWithin));
            window.KeyTextInput("X");
            Assert.Equal("X" + expected, Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>()).Text);
            Assert.Equal(updated, await File.ReadAllTextAsync(path));
        }
        finally
        {
            if (other?.IsVisible == true) other.Close();
            window.Close();
            await HeadlessTests.WaitForAsync(() => other?.IsVisible != true && !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(200)]
    [InlineData(20)]
    public Task DiskRefreshPreservesPreviewOffset(int blocks) => HeadlessTests.RunAsync(async profile =>
    {
        static string Headings(int count) => string.Join("\n\n", Enumerable.Range(1, count).Select(i => $"## Block {i}"));
        var path = Path.Combine(profile, "note.md");
        await File.WriteAllTextAsync(path, Headings(200));
        var window = new MainWindow([path]) { Width = 820, Height = 590 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MarkdownPreview? Preview() => window.GetVisualDescendants().OfType<MarkdownPreview>().SingleOrDefault();
            await HeadlessTests.WaitForAsync(() => Preview() is { } preview && Shows(preview, "Block 200"));
            window.UpdateLayout();
            const double offset = 2000;
            Preview()!.Offset = new Vector(0, offset);
            Assert.Equal(offset, Preview()!.Offset.Y);

            await File.WriteAllTextAsync(path, Headings(blocks) + "\n\n# Last");
            await HeadlessTests.WaitForAsync(() => Preview() is { } preview && Shows(preview, "Last"));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var updated = Preview()!;
            Assert.True(updated.ScrollBarMaximum.Y > 0);
            Assert.Equal(blocks == 200, updated.ScrollBarMaximum.Y > offset);
            Assert.Equal(Math.Min(offset, updated.ScrollBarMaximum.Y), updated.Offset.Y);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task SaveAndReloadInPreviewKeepMarkdownOnDisk() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "note.markdown");
        await File.WriteAllTextAsync(path, "# Note\r\n");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.Document.Insert(editor.Document.TextLength, "**Draft**");
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => Shows("Draft"));
            window.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            var tab = typeof(MainWindow).GetProperty("ActiveTab", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var saving = tab.GetType().GetProperty("Saving")!;
            await HeadlessTests.WaitForAsync(() => saving.GetValue(tab) is false);
            Assert.Equal("# Note\r\n**Draft**", await File.ReadAllTextAsync(path));
            await File.WriteAllTextAsync(path, "# On disk");
            await HeadlessTests.WaitForAsync(() => Shows("On disk"));
            Assert.False(Shows("Draft"));

            bool Shows(string value) => window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(text => text.Inlines?.Text == value);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("[/* ](url) */ 1 2]")]
    [InlineData("[1, /* ](url) */ 2 3]")]
    [InlineData("[1, // ](url)\n2 3]")]
    [InlineData("[1, /* before */ 2, /* ](url) */ 3 4]")]
    [InlineData("[1, /* ](url) */ tru]")]
    public Task DraftLinkTakesPrecedenceOverJsonUntilReplaced(string invalidJson) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "empty.txt");
        await File.WriteAllTextAsync(path, "");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any());
            window.KeyPress(Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
            window.UpdateLayout();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            var json = Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<JsonColorizer>());
            editor.Text = "[Docs](https://example.org)";
            Assert.False(json.Enabled);
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            editor.Text = "[\"**value**\"]";
            Assert.True(json.Enabled);
            Assert.Null(editor.SyntaxHighlighting);
            Assert.Null(Mode(window));
            editor.Text = "\uFEFF{\"k\":\"**x**\"}";
            Assert.True(json.Enabled);
            Assert.Null(editor.SyntaxHighlighting);
            Assert.Null(Mode(window));
            editor.Text = " \uFEFF[\"**x**\"]";
            Assert.True(json.Enabled);
            editor.Text = invalidJson;
            Assert.True(json.Enabled);
            Assert.Null(Mode(window));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text?.Contains("Ошибка JSON") == true && text.IsVisible));
            editor.Text = "\uFEFF{\"k\":}";
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text?.Contains("Ошибка JSON") == true && text.IsVisible));
            editor.Text = "\uFEFF# Markdown";
            Assert.False(json.Enabled);
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task DeferredPreviewRespectsLaterTabAndSearch(bool viaMenu, bool returnToFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var first = Path.Combine(profile, "first.txt");
        var path = Path.Combine(profile, "help.md");
        var last = Path.Combine(profile, "last.txt");
        await File.WriteAllTextAsync(first, "First");
        await File.WriteAllTextAsync(path, "# Help\n\n" + string.Concat(Enumerable.Repeat(new string('x', 950) + "\n\n", 40)));
        await File.WriteAllTextAsync(last, "ccc");
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, first, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8), new(3, last, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "First"));
            window.Activate();
            var button = Mode(window)!;
            var markdown = button.FindAncestorOfType<TabItem>()!;
            var tabs = window.GetVisualDescendants().OfType<TabItem>().ToArray();
            var initial = tabs.Single(t => t.IsSelected);
            var neighbor = tabs.Single(t => t != markdown && t != initial);
            neighbor.IsSelected = true;
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "ccc"));
            initial.IsSelected = true;
            window.UpdateLayout();

            if (viaMenu)
                HeadlessTests.TabCommands(markdown).Items.OfType<MenuItem>()
                    .Single(item => Equals(item.Header, "Просмотр Markdown")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            // Make the later choice before yielding to the file read continuation.
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            Assert.False(Loaded());
            neighbor.IsSelected = true;
            if (returnToFirst) initial.IsSelected = true;
            typeof(MainWindow).GetMethod("OpenSearchPanel", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            search.Text = "ccc";
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True((returnToFirst ? initial : neighbor).IsSelected);
            Assert.True(search.IsEffectivelyVisible);
            Assert.Equal("ccc", search.Text);
            Assert.Same(search, window.FocusManager.GetFocusedElement());
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("open")]
    [InlineData("type")]
    [InlineData("replace")]
    [InlineData("replaceAll")]
    [InlineData("case")]
    [InlineData("Enter")]
    public Task DeferredPreviewRespectsLaterSearchWithoutChangingTabs(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var path = Path.Combine(profile, "help.md");
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, "# Help\n\n" + new string('x', 40000));
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "Plain"));
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.TextArea.Focus();
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);
            var button = Mode(window)!;
            var markdown = button.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            void OpenSearch() => editor.TextArea.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = action is "replace" or "replaceAll" ? Key.H : Key.F, KeyModifiers = KeyModifiers.Control
            });
            if (action != "open") OpenSearch();
            if (action == "replace")
            {
                var replacement = (TextBox)typeof(MainWindow).GetField("_replacement", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                Assert.True(replacement.Focus());
            }
            if (action is "Enter" or "case" or "replaceAll") Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement()).Text = "Plain";
            if (action == "replaceAll")
                window.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Заменить на").Text = "Changed";
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(Loaded());

            // Dispatch the later command before the queued file read can complete.
            if (action == "open") OpenSearch();
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            if (action == "replaceAll")
                window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Заменить все"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else if (action == "case") ToggleCase(window);
            else if (action == "Enter") search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            else search.Text = "Plain";
            Assert.False(markdown.IsSelected);
            Assert.True(search.IsEffectivelyVisible);
            await HeadlessTests.WaitForAsync(() => Loaded() && (action != "replaceAll" || editor.Text == "Changed"));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.False(markdown.IsSelected);
            Assert.True(search.IsEffectivelyVisible);
            Assert.Equal("Plain", search.Text);
            Assert.Same(search, window.FocusManager.GetFocusedElement());

            // A fresh preview request after loading should still win over the older search.
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(markdown.IsSelected);
            Assert.False(search.IsEffectivelyVisible);
            Assert.True(Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>()).IsKeyboardFocusWithin);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("query")]
    [InlineData("replacement")]
    [InlineData("collapse")]
    [InlineData("untouched")]
    public Task DeferredPreviewRespectsSearchClicksWithoutTyping(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var path = Path.Combine(profile, "help.md");
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, "# Help" + LargeCodeBlock());
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "Plain"));
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.TextArea.Focus();
            editor.TextArea.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.H, KeyModifiers = KeyModifiers.Control });
            window.UpdateLayout();
            var button = Mode(window)!;
            var markdown = button.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            var replacement = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Заменить на");
            Control target = action switch
            {
                "collapse" => window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Список ▾")),
                "query" => Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement()),
                _ => replacement
            };
            Assert.True(replacement.IsEffectivelyVisible);
            var gate = LargeDocumentGate();
            await gate.WaitAsync();
            try
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (action != "untouched")
                {
                    await ClickControlAsync(window, target);
                    Assert.True(target.IsFocused);
                    if (target is Button toggle) Assert.Equal("Список ▸", toggle.Content);
                }
                Assert.False(Loaded());
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(action == "untouched", markdown.IsSelected);
            if (action == "untouched")
                Assert.True(Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>()).IsKeyboardFocusWithin);
            else
            {
                Assert.True(replacement.IsEffectivelyVisible);
                Assert.Same(target, window.FocusManager!.GetFocusedElement());
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("click")]
    [InlineData("focusedEditorClick")]
    [InlineData("editorFocus")]
    [InlineData("escape")]
    [InlineData("escapeThenEdit")]
    [InlineData("tab")]
    [InlineData("focus")]
    [InlineData("type")]
    [InlineData("caret")]
    [InlineData("automatic")]
    [InlineData("keyboardPreview")]
    [InlineData("enterPreview")]
    [InlineData("enterThenFocus")]
    [InlineData("untouched")]
    public Task DeferredPreviewRespectsLaterWindowInput(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var path = Path.Combine(profile, "help.md");
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, "# Help" + LargeCodeBlock());
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "Plain"));
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.True(editor.TextArea.Focus());
            window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            window.KeyRelease(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            if (action is "type" or "focusedEditorClick") Assert.True(editor.TextArea.Focus());
            var button = Mode(window)!;
            var markdown = button.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            void Press(Key key, PhysicalKey physical)
            {
                window.KeyPress(key, RawInputModifiers.None, physical, "");
                window.KeyRelease(key, RawInputModifiers.None, physical, "");
            }

            var replacement = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Заменить на");
            Control? target = action switch
            {
                "automatic" or "keyboardPreview" or "enterPreview" or "untouched" => null,
                "tab" or "focus" or "enterThenFocus" => replacement,
                "caret" => query,
                _ => editor.TextArea
            };
            var expectedText = editor.Text;
            var gate = LargeDocumentGate();
            await gate.WaitAsync();
            try
            {
                // Invoke without moving focus when the next input needs the current keyboard target.
                if (action is "automatic" or "caret") window.KeyTextInput("Plain");
                if (action is "type" or "caret" or "focusedEditorClick" or "tab" or "automatic")
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if (action is "keyboardPreview" or "enterPreview" or "enterThenFocus")
                {
                    Assert.True(button.Focus(NavigationMethod.Tab));
                    if (action == "keyboardPreview") Press(Key.Space, PhysicalKey.Space);
                    else Press(Key.Enter, PhysicalKey.Enter);
                }
                else await ClickControlAsync(window, button);
                Assert.False(Loaded());

                if (action is "escape" or "escapeThenEdit")
                {
                    Press(Key.Escape, PhysicalKey.Escape);
                    Assert.False(replacement.IsEffectivelyVisible);
                }
                if (action is "click" or "focusedEditorClick" or "escapeThenEdit") await ClickControlAsync(window, editor.TextArea);
                if (action == "editorFocus") Assert.True(editor.TextArea.Focus(NavigationMethod.Tab));
                if (action is "type" or "escapeThenEdit")
                {
                    expectedText = expectedText.Insert(editor.CaretOffset, "Ж");
                    window.KeyTextInput("Ж");
                    Assert.Equal(expectedText, editor.Text);
                }
                if (action == "caret")
                {
                    Assert.Equal(5, query.CaretIndex);
                    Press(Key.Home, PhysicalKey.Home);
                    Assert.Equal(0, query.CaretIndex);
                }
                if (action == "tab")
                {
                    for (var i = 0; i < 10 && !replacement.IsFocused; i++) Press(Key.Tab, PhysicalKey.Tab);
                    Assert.True(replacement.IsFocused);
                }
                if (action is "focus" or "enterThenFocus") Assert.True(replacement.Focus());
                if (action == "automatic") await HeadlessTests.WaitForAsync(() => editor.SelectedText == "Plain");
                if (target is not null) Assert.Same(target, window.FocusManager.GetFocusedElement());
                Assert.False(markdown.IsSelected);
                Assert.False(Loaded());
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(target is null, markdown.IsSelected);
            Assert.Equal(expectedText, editor.Text);
            if (target is null) Assert.True(Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>()).IsKeyboardFocusWithin);
            else
            {
                Assert.Equal(action is not ("escape" or "escapeThenEdit"), replacement.IsEffectivelyVisible);
                Assert.Same(target, window.FocusManager.GetFocusedElement());
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("editor")]
    [InlineData("horizontal")]
    [InlineData("minimap")]
    [InlineData("results")]
    [InlineData("gesture")]
    [InlineData("automatic")]
    public Task DeferredPreviewRespectsUserScrolling(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var path = Path.Combine(profile, "help.md");
        await File.WriteAllLinesAsync(plain, Enumerable.Repeat("needle " + new string('x', 300), 200));
        await File.WriteAllTextAsync(path, "# Help" + LargeCodeBlock());
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(e => TopLevel.GetTopLevel(e.TextArea) == window));
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            editor.WordWrap = false;
            Assert.True(editor.TextArea.Focus());
            window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            window.KeyRelease(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("needle");
            var results = Assert.Single(window.GetVisualDescendants().OfType<ListBox>(), list => list.IsEffectivelyVisible);
            await HeadlessTests.WaitForAsync(() => results.ItemCount > 5 && editor.SelectedText == "needle");
            window.UpdateLayout();
            var button = Mode(window)!;
            var markdown = button.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            Control pane = action is "results" or "gesture" ? results : editor;
            var scroll = Assert.Single(pane.GetVisualDescendants().OfType<ScrollViewer>());
            var gate = LargeDocumentGate();
            await gate.WaitAsync();
            Vector moved;
            try
            {
                await ClickControlAsync(window, button);
                Assert.False(Loaded());
                var before = scroll.Offset;
                if (action == "automatic") scroll.Offset = before + new Vector(0, 100);
                else if (action == "gesture") scroll.Presenter!.RaiseEvent(new ScrollGestureEventArgs(1, new Vector(0, 100)));
                else
                {
                    Control target = action == "minimap" ? Assert.Single(window.GetVisualDescendants().OfType<DocumentMinimap>()) : pane;
                    var point = await HitPointAsync(window, target);
                    window.MouseMove(point);
                    window.MouseWheel(point, action == "horizontal" ? new Vector(-0.5, 0) : new Vector(0, -3));
                }
                await HeadlessTests.WaitForAsync(() => action == "horizontal" ? scroll.Offset.X > before.X : scroll.Offset.Y > before.Y);
                moved = scroll.Offset;
                Assert.False(markdown.IsSelected);
                Assert.False(Loaded());
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(action == "automatic", markdown.IsSelected);
            if (action != "automatic")
            {
                Assert.True(editor.IsEffectivelyVisible && results.IsEffectivelyVisible && query.IsEffectivelyVisible);
                Assert.Equal("needle", query.Text);
                Assert.Equal("needle", editor.SelectedText);
                Assert.Equal(moved, scroll.Offset);
                await ClickControlAsync(window, Mode(window)!);
            }
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<MarkdownPreview>().Any(p => p.IsKeyboardFocusWithin));
            Assert.True(markdown.IsSelected);
            Assert.False(results.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    private static string LargeCodeBlock() => "\n```\n" + string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", 1024)) + "```\n";

    private static SemaphoreSlim LargeDocumentGate() => (SemaphoreSlim)typeof(OpenedFileText).GetField("LargeDocumentGate",
        BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private static async Task<Point> HitPointAsync(Window window, Control target)
    {
        window.UpdateLayout();
        Point Center() => target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center()) is Visual hit && (hit == target || target.IsVisualAncestorOf(hit)));
        return Center();
    }

    private static async Task ClickControlAsync(Window window, Control target)
    {
        var point = await HitPointAsync(window, target);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void ToggleCase(Control panel)
    {
        var option = Assert.Single(panel.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
            button => button.IsEffectivelyVisible && Equals(button.Content, "Aa"));
        option.IsChecked = !option.IsChecked;
    }

    [Theory]
    [InlineData("query")]
    [InlineData("focusedQuery")]
    [InlineData("collapse")]
    [InlineData("keyboard")]
    [InlineData("focus")]
    [InlineData("escape")]
    [InlineData("untouched")]
    public Task DeferredPreviewRespectsLogSearchWithoutTyping(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "help.md");
        var logPath = Path.Combine(profile, "active.log");
        await File.WriteAllTextAsync(path, "# Help" + LargeCodeBlock());
        await File.WriteAllTextAsync(logPath, "needle in the log");
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, logPath, TextEncodingKind.Utf8, Log: new LogTabState(AutoRefresh: false)),
            new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<LogView>().Any());
            var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            window.Activate();
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("needle");
            await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "needle");
            var toggle = Assert.Single(log.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Список ▾"));
            var preview = Mode(window)!;
            var markdown = preview.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            if (action is "keyboard" or "focus") Assert.True(toggle.Focus());
            var gate = LargeDocumentGate();
            await gate.WaitAsync();
            try
            {
                // Invoke without moving focus for the already-focused field and keyboard cases.
                if (action is "query" or "collapse" or "untouched") await ClickControlAsync(window, preview);
                else preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (action is "query" or "focusedQuery" or "collapse")
                {
                    Control target = action == "collapse" ? toggle : query;
                    if (action == "focusedQuery") Assert.True(query.IsFocused);
                    await ClickControlAsync(window, target);
                    Assert.True(target.IsFocused);
                }
                else if (action == "focus") Assert.True(query.Focus());
                else if (action is "keyboard" or "escape")
                {
                    var key = action == "keyboard" ? Key.Space : Key.Escape;
                    var physical = action == "keyboard" ? PhysicalKey.Space : PhysicalKey.Escape;
                    window.KeyPress(key, RawInputModifiers.None, physical, "");
                    window.KeyRelease(key, RawInputModifiers.None, physical, "");
                }
                if (action is "collapse" or "keyboard") Assert.Equal("Список ▸", toggle.Content);
                if (action == "escape") Assert.False(query.IsEffectivelyVisible);
                Assert.False(Loaded());
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Equal(action == "untouched", markdown.IsSelected);
            if (action is "query" or "focusedQuery" or "focus") Assert.True(query.IsFocused);
            if (action is "collapse" or "keyboard") Assert.True(toggle.IsFocused);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("open")]
    [InlineData("hit")]
    [InlineData("more")]
    [InlineData("case")]
    [InlineData("F3")]
    [InlineData("submit")]
    [InlineData("type")]
    [InlineData("Enter")]
    public Task DeferredPreviewRespectsLogSearchNavigation(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "help.md");
        var logPath = Path.Combine(profile, "active.log");
        await File.WriteAllTextAsync(path, "# Help");
        await File.WriteAllLinesAsync(logPath, Enumerable.Repeat("needle in the log", action == "more" ? 80 : 1));
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, logPath, TextEncodingKind.Utf8, Log: new LogTabState(AutoRefresh: false)),
            new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<LogView>().Any());
            var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            window.Activate();
            window.UpdateLayout();
            var find = Assert.Single(log.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Поиск в логе"));
            find.BringIntoView();
            Point Center() => find.TranslatePoint(new Point(find.Bounds.Width / 2, find.Bounds.Height / 2), window)!.Value;
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center()) is Visual hit
                && (hit == find || find.IsVisualAncestorOf(hit)));
            var preview = Mode(window)!;
            var markdown = preview.FindAncestorOfType<TabItem>()!;
            bool Loaded() => markdown.Content is Grid grid && grid.Children.OfType<DocumentEditor>().Any();
            Button? result = null;
            StackPanel? matches = null;
            TextBox? query = null;
            if (action != "open")
            {
                find.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                query = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
                query.Text = action == "type" ? "need" : "needle";
                var hits = (StackPanel)typeof(LogView).GetField("_searchResultButtons", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(log)!;
                await HeadlessTests.WaitForAsync(() => hits.Children.Count > 0 && log.VisibleLogText.SelectedText == query.Text);
                matches = hits;
                result = Assert.IsType<Button>(hits.Children[0]);
                log.VisibleLogText.ClearSelection();
            }
            preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(Loaded());

            if (result is not null)
            {
                if (action == "case") ToggleCase(log);
                else if (action == "more")
                    Assert.Single(log.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Ещё"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if (action == "hit") result.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if (action == "type") query!.Text = "needle";
                else if (action == "submit")
                    Assert.Single(log.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Найти"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if (action == "Enter") query!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                else window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F3 });
                await HeadlessTests.WaitForAsync(Loaded);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.False(markdown.IsSelected);
                if (action == "more") await HeadlessTests.WaitForAsync(() => matches!.Children.Count == 64);
                else await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "needle");
                return;
            }
            // Headless pointer input pumps the dispatcher; dispatch the hit-tested button's click
            // without yielding so the deferred file read cannot win the race first.
            find.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            search.Text = "needle";
            await HeadlessTests.WaitForAsync(Loaded);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.False(markdown.IsSelected);
            Assert.True(search.IsEffectivelyVisible);
            Assert.Same(search, window.FocusManager.GetFocusedElement());
            Assert.Equal("needle", search.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("repeat")]
    [InlineData("searchThenRepeat")]
    [InlineData("searchThenRepeatAfterLoad")]
    [InlineData("repeatThenSearch")]
    [InlineData("repeatThenSelectSource")]
    [InlineData("selectThenRepeat")]
    public Task RepeatedDeferredPreviewHonorsLastAction(string action) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var path = Path.Combine(profile, "help.md");
        var text = "# Help" + LargeCodeBlock();
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, text);
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "Plain"));
            window.Activate();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.H, KeyModifiers = KeyModifiers.Control });
            var search = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
            var button = Mode(window)!;
            var tab = button.FindAncestorOfType<TabItem>()!;
            DocumentEditor? Editor() => (tab.Content as Grid)?.Children.OfType<DocumentEditor>().SingleOrDefault();
            var clicks = 0;
            button.Click += (_, _) => clicks++;
            var gate = LargeDocumentGate();
            await gate.WaitAsync();
            try
            {
                if (action == "selectThenRepeat") tab.IsSelected = true;
                await ClickControlAsync(window, button);
                Assert.Equal(1, clicks);
                var loading = Assert.IsType<StackPanel>(tab.Content);
                if (action is "searchThenRepeat" or "searchThenRepeatAfterLoad")
                {
                    await ClickControlAsync(window, search);
                    Assert.True(search.IsFocused);
                }
                if (action != "searchThenRepeatAfterLoad")
                {
                    Assert.True(button.IsEffectivelyEnabled);
                    await ClickControlAsync(window, button);
                    Assert.Equal(2, clicks);
                }
                if (action == "repeatThenSearch") await ClickControlAsync(window, search);
                if (action == "repeatThenSelectSource") tab.IsSelected = true;
                Assert.Same(loading, tab.Content);
            }
            finally { gate.Release(); }

            await HeadlessTests.WaitForAsync(() => Editor() is not null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            var editor = Editor()!;
            Assert.Equal(text, editor.Text);
            if (action is "repeatThenSearch" or "searchThenRepeatAfterLoad")
            {
                Assert.False(tab.IsSelected);
                Assert.True(editor.IsVisible);
                Assert.True(search.IsFocused);
                if (action == "repeatThenSearch") return;
                await ClickControlAsync(window, Mode(window)!);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            }
            Assert.True(tab.IsSelected);
            if (action == "repeatThenSelectSource")
            {
                Assert.True(editor.IsEffectivelyVisible);
                Assert.Empty(window.GetVisualDescendants().OfType<MarkdownPreview>());
                return;
            }
            Assert.False(editor.IsVisible);
            Assert.False(search.IsEffectivelyVisible);
            Assert.True(Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>()).IsKeyboardFocusWithin);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LatestDeferredPreviewRequestWinsInEitherLoadOrder(bool olderLoadsFirst) => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var a = Path.Combine(profile, "A.md");
        var b = Path.Combine(profile, "B.md");
        var large = LargeCodeBlock();
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(a, "# First" + (olderLoadsFirst ? "" : large));
        await File.WriteAllTextAsync(b, "# Second" + (olderLoadsFirst ? large : ""));
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, a, TextEncodingKind.Utf8), new(3, b, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any(e => e.Text == "Plain"));
            window.Activate();
            window.UpdateLayout();
            var buttons = window.GetVisualDescendants().OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) == "MarkdownMode").ToArray();
            Assert.Equal(2, buttons.Length);
            var older = buttons[0].FindAncestorOfType<TabItem>()!;
            var latest = buttons[1].FindAncestorOfType<TabItem>()!;
            var early = olderLoadsFirst ? older : latest;
            var late = olderLoadsFirst ? latest : older;
            var gate = LargeDocumentGate();
            await gate.WaitAsync();
            try
            {
                buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(Editor(older));
                Assert.Null(Editor(latest));
                await HeadlessTests.WaitForAsync(() => Editor(early) is not null);
                Assert.Equal(olderLoadsFirst ? "# First" : "# Second", Editor(early)!.Text);
                Assert.Null(Editor(late));
                Assert.False(older.IsSelected);
                Assert.Equal(!olderLoadsFirst, latest.IsSelected);
            }
            finally { gate.Release(); }

            await HeadlessTests.WaitForAsync(() => Editor(late) is not null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.False(older.IsSelected);
            Assert.True(latest.IsSelected);
            Assert.True(Editor(older)!.IsVisible);
            Assert.False(Editor(latest)!.IsVisible);
            Assert.True(Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>()).IsKeyboardFocusWithin);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }

        static DocumentEditor? Editor(TabItem item) => (item.Content as Grid)?.Children.OfType<DocumentEditor>().SingleOrDefault();
    });

    [Fact]
    public Task CanPreviewAnInactiveRestoredMarkdownTab() => HeadlessTests.RunAsync(async profile =>
    {
        var plain = Path.Combine(profile, "notes.txt");
        var path = Path.Combine(profile, "help.md");
        await File.WriteAllTextAsync(plain, "Plain");
        await File.WriteAllTextAsync(path, "# Help");
        await StorageService.OpenDefault().SaveSessionAsync(new([
            new(1, plain, TextEncodingKind.Utf8), new(2, path, TextEncodingKind.Utf8)]));
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>()
                .Any(editor => editor.Text == "Plain"));
            var tab = Mode(window)!.FindAncestorOfType<TabItem>()!;
            Assert.False(tab.IsSelected);
            var menu = HeadlessTests.TabCommands(tab);
            var toggle = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Просмотр Markdown"));
            Assert.True(toggle.IsVisible && toggle.IsEnabled);
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(text => text.Inlines?.Text == "Help"));
            Assert.True(tab.IsSelected);
            Assert.Equal(2, window.GetVisualDescendants().OfType<TabItem>().Count());
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task LargeMarkdownKeepsEditableSourceAvailable() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "large.md");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("# Title\n", 131_073)));
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Mode(window) is not null);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            var preview = Assert.Single(window.GetVisualDescendants().OfType<MarkdownPreview>());
            Assert.Contains(preview.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("Слишком большой документ") == true);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.True(editor.IsVisible && !editor.IsReadOnly);
            Assert.Equal(131_074, editor.Document.LineCount);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("notes")]
    [InlineData(null)]
    public Task MarkdownFollowsEditsWithinTheProbe(string? fileName) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, fileName ?? "empty.txt");
        await File.WriteAllTextAsync(path, "Title");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any());
            if (fileName is null)
            {
                window.KeyPress(Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
                window.UpdateLayout();
            }
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            if (fileName is null) editor.Text = "Title";
            var document = editor.Document;
            editor.CaretOffset = 0;
            editor.TextArea.PerformTextInput("#");
            Assert.Null(editor.SyntaxHighlighting);
            editor.TextArea.PerformTextInput(" ");
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            document.Remove(0, 2);
            Assert.Null(editor.SyntaxHighlighting);
            editor.Select(0, 0);
            EditorClipboard.PasteText(editor, "# ");
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            document.UndoStack.Undo();
            Assert.Equal("Title", editor.Text);
            Assert.Null(editor.SyntaxHighlighting);

            // The first non-space of the heading must be inside [0, 4096).
            editor.Text = new string(' ', 4093) + "# ";
            document.Insert(4095, "x");
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            document.Insert(4096, "y");
            document.Insert(4097, "z");
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            using (document.RunUpdate())
            {
                document.Replace(4095, 1, " ");
                document.Insert(document.TextLength, "!");
            }
            Assert.Null(editor.SyntaxHighlighting);
            document.UndoStack.Undo();
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            document.UndoStack.Redo();
            Assert.Null(editor.SyntaxHighlighting);
            if (fileName is null)
            {
                // JSON detection can depend on text beyond the Markdown probe.
                editor.Text = new string(' ', 4096);
                var json = Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<JsonColorizer>());
                document.Insert(4096, "{}");
                Assert.True(json.Enabled);
                document.UndoStack.Undo();
                Assert.False(json.Enabled);
            }
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task PastedMessageUpdatesSyntaxAndSearchRevealsSource() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "message.txt");
        await File.WriteAllTextAsync(path, "Текст");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any());
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.Null(Mode(window));
            editor.Text = "Пример **сообщения**";
            window.UpdateLayout();
            Assert.Equal("Markdown", editor.SyntaxHighlighting?.Name);
            Mode(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(editor.IsVisible);
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            Assert.True(editor.IsVisible);
            editor.Text = "Текст";
            Assert.Null(editor.SyntaxHighlighting);
            Assert.Null(Mode(window));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    private static MainWindow MoveToWindow(MainWindow window, TabItem? tab = null)
    {
        tab ??= Mode(window)!.FindAncestorOfType<TabItem>()!;
        HeadlessTests.TabCommands(tab).Items.OfType<MenuItem>()
            .Single(menu => Equals(menu.Header, "Переместить в новое окно"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return Assert.IsType<MainWindow>(window.FindOtherWindow());
    }

    private static Button? Mode(Window window) => window.GetVisualDescendants().OfType<Button>()
        .SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == "MarkdownMode");

    private static Button? CopyButton(Window window) => window.GetVisualDescendants().OfType<Button>()
        .SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == "MarkdownCopyCode");
}

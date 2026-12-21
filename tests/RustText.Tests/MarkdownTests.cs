using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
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
    [InlineData("// test\n{\"text\":\"`json`\"}", false)]
    [InlineData("var snake_case_name = 10 * 20;", false)]
    [InlineData("[INFO] #42: `log`", false)]
    [InlineData("обычный текст", false)]
    public void RecognizesMessageStructure(string text, bool expected) =>
        Assert.Equal(expected, MarkdownFormat.LooksLikeMarkdown(new TextDocument(text)));

    [Theory]
    [InlineData("api.MD")]
    [InlineData("api.mdx")]
    public Task HeaderAndMenuSwitchTheSameUnsavedDocument(string name) => HeadlessTests.RunAsync(async profile =>
    {
        const string markdown = """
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
            """;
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

    [Fact]
    public Task DraftLinkTakesPrecedenceOverJsonUntilReplaced() => HeadlessTests.RunAsync(async profile =>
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
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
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

    private static Button? Mode(Window window) => window.GetVisualDescendants().OfType<Button>()
        .SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == "MarkdownMode");
}

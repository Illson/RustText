using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class HtmlHighlightingTests
{
    [Theory]
    [InlineData(".html")]
    [InlineData(".htm")]
    public Task HtmlUsesTheCurrentTheme(string extension) => HeadlessTests.RunAsync(async profile =>
    {
        const string html = "<!-- note -->\n<div class=\"card\" custom='x'>&amp; text</div>\n" +
            "<span title='x'>X</span> <SPAN>Y</SPAN> <title>T</title>\n<script>if (ready) run();</script>";
        var path = Path.Combine(profile, "sample" + extension);
        await File.WriteAllTextAsync(path, html);
        var window = new MainWindow([path]) { Width = 900, Height = 600 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>().Any());
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal("HTML", editor.SyntaxHighlighting?.Name);
            var view = editor.TextArea.TextView;
            Color ColorAt(string fragment, int index = 0)
            {
                var offset = html.IndexOf(fragment, StringComparison.Ordinal) + index;
                var line = editor.Document.GetLineByOffset(offset);
                var column = offset - line.Offset;
                var element = Assert.Single(view.GetOrConstructVisualLine(line).Elements,
                    element => column >= element.RelativeTextOffset
                        && column < element.RelativeTextOffset + element.DocumentLength);
                return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
            }

            await HeadlessTests.WaitForAsync(() => ColorAt("<div") == FocusTheme.JsonKey.Color);
            foreach (var theme in Enum.GetValues<AppTheme>())
            {
                FocusTheme.Apply(theme);
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("<div"));
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("</div"));
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("<span", 1));
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("</span", 2));
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("<SPAN", 1));
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("<title", 1));
                Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("title="));
                Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("class"));
                Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("custom"));
                Assert.Equal(FocusTheme.JsonString.Color, ColorAt("card"));
                Assert.Equal(FocusTheme.JsonNumber.Color, ColorAt("&amp;"));
                Assert.Equal(FocusTheme.Muted.Color, ColorAt("<!--"));
                Assert.Equal(FocusTheme.Text.Color, ColorAt("text"));
                Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("if"));
            }
            Assert.Equal(html, editor.Text);
        }
        finally
        {
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(".css")]
    [InlineData(".md")]
    public Task BuiltInWithoutThemeOpensAsPlainText(string extension) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "sample" + extension);
        await File.WriteAllTextAsync(path, "/* comment */\nbody { color: red; }");
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentEditor>().Any());
            var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
            Assert.Null(editor.SyntaxHighlighting);
            Color FirstColor()
            {
                editor.TextArea.TextView.EnsureVisualLines();
                return Assert.IsAssignableFrom<ISolidColorBrush>(
                    editor.TextArea.TextView.GetOrConstructVisualLine(editor.Document.Lines[0])
                        .Elements.First().TextRunProperties.ForegroundBrush).Color;
            }
            await HeadlessTests.WaitForAsync(() => FirstColor() == FocusTheme.Text.Color);
            Assert.All(editor.TextArea.TextView.GetOrConstructVisualLine(editor.Document.Lines[0]).Elements,
                element => Assert.Equal(FocusTheme.Text.Color,
                    Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });
}

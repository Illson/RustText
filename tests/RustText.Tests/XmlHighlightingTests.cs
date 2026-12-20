using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class XmlHighlightingTests
{
    [Theory]
    [InlineData(".XML")]
    [InlineData(".csproj")]
    public Task OpenXmlUsesTheCurrentThemeForItsSyntaxColors(string extension) => HeadlessTests.RunAsync(async profile =>
    {
        var xml = """
            <?xml version="1.0"?>
            <!DOCTYPE item>
            <!-- comment
              <ignored/>
            -->
            <item kind="first &amp; second"
                  other='single'>plain<![CDATA[<raw>]]></item>
            """.ReplaceLineEndings("\n");
        var path = Path.Combine(profile, "sample" + extension);
        await File.WriteAllTextAsync(path, xml.ReplaceLineEndings("\r\n"));
        var window = new MainWindow([path]) { Width = 900, Height = 600 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>().Any());
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal(xml, editor.Text);
            var view = editor.TextArea.TextView;

            Color ColorAt(string fragment)
            {
                var offset = xml.IndexOf(fragment, StringComparison.Ordinal);
                var line = editor.Document.GetLineByOffset(offset);
                var column = offset - line.Offset;
                var element = Assert.Single(view.GetOrConstructVisualLine(line).Elements,
                    element => column >= element.RelativeTextOffset
                        && column < element.RelativeTextOffset + element.DocumentLength);
                return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
            }

            await HeadlessTests.WaitForAsync(() => ColorAt("<item") == FocusTheme.JsonKey.Color);
            foreach (var theme in new[] { AppTheme.Focus, AppTheme.Neon, AppTheme.ViceCity, AppTheme.Focus })
            {
                FocusTheme.Apply(theme);
                window.UpdateLayout();
                view.EnsureVisualLines();

                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("<item"));
                Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("</item"));
                Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("kind"));
                Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("other"));
                Assert.Equal(FocusTheme.JsonString.Color, ColorAt("first"));
                Assert.Equal(FocusTheme.JsonString.Color, ColorAt("single"));
                Assert.Equal(FocusTheme.JsonString.Color, ColorAt("<raw>"));
                Assert.Equal(FocusTheme.JsonNumber.Color, ColorAt("&amp;"));
                Assert.Equal(FocusTheme.Muted.Color, ColorAt("<?xml"));
                Assert.Equal(FocusTheme.Muted.Color, ColorAt("<!DOCTYPE"));
                Assert.Equal(FocusTheme.Muted.Color, ColorAt("<ignored/>"));
                Assert.Equal(FocusTheme.Text.Color, ColorAt("plain"));
            }

            Assert.Equal(xml, editor.Text);
        }
        finally
        {
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });
}

using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class BuiltInHighlightingTests
{
    [Theory]
    [InlineData(".cs", "class Sample { int Count { get; set; } void Update(ref int count) {} }", "get", "set", "ref")]
    [InlineData(".java", "class Sample { public void run() {} }", "public")]
    [InlineData(".cpp", "class Sample { friend class Peer; };", "friend")]
    public Task BuiltInKeywordsKeepTheirColorsWhenTheThemeChanges(string extension, string code, params string[] keywords) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "Sample" + extension);
            await File.WriteAllTextAsync(path, code);
            var window = new MainWindow([path]);
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>().Any());
                var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
                var view = editor.TextArea.TextView;
                Color ColorAt(string word)
                {
                    var offset = code.IndexOf(word, StringComparison.Ordinal);
                    var line = view.GetOrConstructVisualLine(editor.Document.Lines[0]);
                    var element = Assert.Single(line.Elements, run => run.RelativeTextOffset <= offset
                        && offset + word.Length <= run.RelativeTextOffset + run.DocumentLength);
                    return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
                }

                await HeadlessTests.WaitForAsync(() => ColorAt(keywords[0]) == FocusTheme.JsonLiteral.Color);
                foreach (var theme in Enum.GetValues<AppTheme>())
                {
                    FocusTheme.Apply(theme);
                    window.UpdateLayout();
                    view.EnsureVisualLines();
                    foreach (var keyword in keywords)
                        Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt(keyword));
                    if (extension == ".java") Assert.Equal(FocusTheme.JsonNumber.Color, ColorAt("void"));
                    Assert.Equal(FocusTheme.Text.Color, ColorAt("Sample"));
                }
                Assert.Equal(code, editor.Text);
            }
            finally
            {
                FocusTheme.Apply(AppTheme.Focus);
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        });
}

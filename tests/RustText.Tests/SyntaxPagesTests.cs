using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SyntaxPagesTests
{
    [Theory]
    [InlineData(".ps1", "<#", "#>", "Get-Item $path")]
    [InlineData(".js", "/*", "*/", "if (ready) run();")]
    public Task JumpAcrossPagesKeepsMultilineStateAndEditsInvalidateFollowingLines(
        string extension, string start, string end, string command) => HeadlessTests.RunAsync(async _ =>
    {
        const int lines = 4800;
        var text = start + "\n" + string.Concat(Enumerable.Repeat("plain\n", lines)) + command + "\n" + end + "\n" + command;
        var document = new TextDocument(text);
        var editor = new DocumentEditor
        {
            Document = document,
            Foreground = FocusTheme.Text,
            SyntaxHighlighting = ScriptHighlighting.ForExtension(extension)
        };
        var window = new Window { Width = 900, Height = 600, Content = editor };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            Color FirstColor(int number)
            {
                view.EnsureVisualLines();
                var element = view.GetOrConstructVisualLine(document.GetLineByNumber(number)).Elements.First();
                return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
            }

            var codeColor = extension == ".ps1" ? FocusTheme.Link.Color : FocusTheme.JsonLiteral.Color;
            editor.ScrollToEnd();
            await HeadlessTests.WaitForAsync(() => FirstColor(lines + 4) == codeColor);
            Assert.Equal(FocusTheme.Muted.Color, FirstColor(lines + 2));
            document.Replace(0, start.Length, "  ");
            await HeadlessTests.WaitForAsync(() => FirstColor(lines + 2) == codeColor);
            editor.Undo();
            await HeadlessTests.WaitForAsync(() => FirstColor(lines + 2) == FocusTheme.Muted.Color);
            Assert.Equal(text, editor.Text);
        }
        finally
        {
            editor.SyntaxHighlighting = null;
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });
}

using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ShellHighlightingTests
{
    [Theory]
    [InlineData(".ps1", "PowerShell")]
    [InlineData(".PSM1", "PowerShell")]
    [InlineData(".psd1", "PowerShell")]
    [InlineData(".ps1xml", "XML")]
    [InlineData(".sh", "Bash")]
    [InlineData(".BASH", "Bash")]
    [InlineData(".zsh", "Bash")]
    [InlineData(".cmd", "Batch")]
    [InlineData(".BAT", "Batch")]
    [InlineData(".mjs", "JavaScript")]
    [InlineData(".cjs", "JavaScript")]
    [InlineData(".unknown", null)]
    [InlineData("", null)]
    public void SyntaxFollowsTheFileExtension(string extension, string? name) =>
        Assert.Equal(name, ScriptHighlighting.ForExtension(extension)?.Name);

    [Fact]
    public void PowerShellDistinguishesArrayIndicesFromTypes()
    {
        Assert.Equal(
            [("Type", "[string[]]"), ("Variable", "$items"), ("NumberLiteral", "0")],
            Highlight(ScriptHighlighting.ForExtension(".ps1")!, "[string[]]$items[0]"));
    }

    [Fact]
    public void PowerShellRecognizesScientificNotation()
    {
        Assert.Equal(
            [("NumberLiteral", "1e6"), ("NumberLiteral", "1.2e-5"), ("NumberLiteral", "3E+7")],
            Highlight(ScriptHighlighting.ForExtension(".ps1")!, "1e6 + 1.2e-5 + 3E+7"));
    }

    [Theory]
    [InlineData("Write-Host \"Name: $($name.Replace('\"', ''))\"")]
    [InlineData("Write-Host \"$(($name).Replace(')', '\"'))\"")]
    [InlineData("Write-Host \"$(\n  $name.Replace('\"', '')\n)\"")]
    public void PowerShellNestedQuotesDoNotConsumeLaterCommands(string first)
    {
        var text = first + "\nGet-Item -Path $path";
        Assert.Equal(
            [("Command", "Get-Item"), ("Parameter", "-Path"), ("Variable", "$path")],
            Highlight(ScriptHighlighting.ForExtension(".ps1")!, text, first.Count(c => c == '\n') + 2));
    }

    [Fact]
    public void PowerShellKeepsUrlFragmentsInsideSubexpressions()
    {
        const string text = "Write-Output \"URL: $(Write-Output https://example.org/#intro)\"\nWrite-Output OK # done";
        var syntax = ScriptHighlighting.ForExtension(".ps1")!;
        Assert.DoesNotContain(Highlight(syntax, text), token => token.Name == "Comment");
        Assert.Equal([("Command", "Write-Output"), ("Comment", "# done")], Highlight(syntax, text, 2));
    }

    [Fact]
    public void PowerShellHonorsBackticksAndExpandsOnlyDoubleQuotedStrings()
    {
        const string line = """Write-Host '$name' "x `" `$cash $env:PATH" # $other""";
        Assert.Equal(
            [
                ("Command", "Write-Host"), ("String", "'$name'"), ("String", "\"x `\" `$cash $env:PATH\""),
                ("Variable", "$env:PATH"), ("Comment", "# $other")
            ],
            Highlight(ScriptHighlighting.ForExtension(".psm1")!, line));
    }

    [Theory]
    [InlineData(".PS1", "[CmdletBinding()]\nparam([string]$Path)\n<# note\n#>\nif ($LASTEXITCODE -eq 0) {\nGet-Item -Path $Path\nthrow 'stop'\n}", "param", "stop", "note")]
    [InlineData(".cmd", "REM start\nif exist \"file\" echo ok", "if", "file", "start")]
    [InlineData(".sh", "# start\nif test -f 'file'; then echo ok; fi", "then", "file", "start")]
    [InlineData(".py", "# start\nif value: print(\"file\")", "if", "file", "start")]
    [InlineData(".js", "// start\nif (value) alert(\"file\");", "if", "file", "start")]
    public Task ScriptColorsFollowTheThemeInTheOpenEditor(string extension, string script, string keyword, string literal, string comment) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "sample" + extension);
            await File.WriteAllTextAsync(path, script.ReplaceLineEndings("\r\n"));
            var window = new MainWindow([path]) { Width = 900, Height = 600 };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>().Any());
                var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
                var view = editor.TextArea.TextView;
                Color ColorAt(string fragment)
                {
                    var offset = script.IndexOf(fragment, StringComparison.Ordinal);
                    var line = editor.Document.GetLineByOffset(offset);
                    var column = offset - line.Offset;
                    var element = Assert.Single(view.GetOrConstructVisualLine(line).Elements,
                        run => column >= run.RelativeTextOffset && column < run.RelativeTextOffset + run.DocumentLength);
                    return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
                }

                foreach (var theme in Enum.GetValues<AppTheme>())
                {
                    FocusTheme.Apply(theme);
                    window.UpdateLayout();
                    view.EnsureVisualLines();
                    Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt(keyword));
                    Assert.Equal(FocusTheme.JsonString.Color, ColorAt(literal));
                    Assert.Equal(FocusTheme.Muted.Color, ColorAt(comment));
                    if (extension != ".PS1") continue;
                    Assert.Equal(FocusTheme.JsonNumber.Color, ColorAt("CmdletBinding"));
                    Assert.Equal(FocusTheme.JsonNumber.Color, ColorAt("string"));
                    Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("$Path"));
                    Assert.Equal(FocusTheme.JsonKey.Color, ColorAt("LASTEXITCODE"));
                    Assert.Equal(FocusTheme.JsonLiteral.Color, ColorAt("-eq"));
                    Assert.Equal(FocusTheme.Link.Color, ColorAt("Get-Item"));
                    Assert.Equal(FocusTheme.Success.Color, ColorAt("-Path"));
                }
                Assert.Equal(script, editor.Text);
            }
            finally
            {
                FocusTheme.Apply(AppTheme.Focus);
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        });

    [Fact]
    public void BashAnsiQuotesAllowEscapedApostrophesWithoutExpandingVariables()
    {
        const string text = "echo $'don\\'t $HOME'\necho \"$USER\"";
        var syntax = ScriptHighlighting.ForExtension(".sh")!;
        Assert.Equal([("Command", "echo"), ("String", "$'don\\'t $HOME'")], Highlight(syntax, text));
        Assert.Equal([("Command", "echo"), ("String", "\"$USER\""), ("Variable", "$USER")], Highlight(syntax, text, 2));
    }

    [Theory]
    [InlineData(".mjs", true)]
    [InlineData(".cjs", false)]
    public Task MinifiedJavaScriptSkipsLongLinesAndKeepsFollowingSyntax(string extension, bool wrap) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "bundle" + extension);
            var line = string.Concat(Enumerable.Repeat("a(1,\"b\");", 640));
            await File.WriteAllTextAsync(path, line + "/*\ninside */\nif (ready) run();");
            var window = new MainWindow([path]) { Width = 900, Height = 600 };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<TextEditor>().Any());
                var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
                editor.WordWrap = wrap;
                var view = editor.TextArea.TextView;
                window.UpdateLayout();
                view.EnsureVisualLines();
                var lines = editor.Document.Lines;
                Assert.Single(view.GetOrConstructVisualLine(lines[0]).Elements);
                Color FirstColor(int index) => Assert.IsAssignableFrom<ISolidColorBrush>(
                    view.GetOrConstructVisualLine(lines[index]).Elements.First().TextRunProperties.ForegroundBrush).Color;
                Assert.Equal(FocusTheme.Muted.Color, FirstColor(1));
                Assert.Equal(FocusTheme.JsonLiteral.Color, FirstColor(2));
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        });

    [Fact]
    public void BashExpandsVariablesOnlyOutsideSingleQuotesAndComments()
    {
        const string line = """echo '$USER' "$USER ${#name} #1" # $USER""";
        Assert.Equal(
            [
                ("Command", "echo"), ("String", "'$USER'"), ("String", "\"$USER ${#name} #1\""),
                ("Variable", "$USER"), ("Variable", "${#name}"), ("Comment", "# $USER")
            ],
            Highlight(ScriptHighlighting.ForExtension(".sh")!, line));
    }

    [Fact]
    public void BatchRecognizesCommandsAndExpansionsRegardlessOfCase()
    {
        const string line = """IF exist "%~dp0file" Echo %PATH% !name!""";
        Assert.Equal(
            [
                ("Keywords", "IF"), ("Keywords", "exist"), ("String", "\"%~dp0file\""),
                ("Variable", "%~dp0"), ("Command", "Echo"), ("Variable", "%PATH%"), ("Variable", "!name!")
            ],
            Highlight(ScriptHighlighting.ForExtension(".bat")!, line));
        Assert.Equal([("Comment", "REM echo %PATH%")], Highlight(ScriptHighlighting.ForExtension(".cmd")!, "REM echo %PATH%"));
    }

    private static (string Name, string Value)[] Highlight(IHighlightingDefinition definition, string text, int line = 1)
    {
        var document = new TextDocument(text);
        using var highlighter = new DocumentHighlighter(document, definition);
        return highlighter.HighlightLine(line).Sections
            .Select(section => (section.Color.Name, document.GetText(section.Offset, section.Length)))
            .ToArray();
    }
}

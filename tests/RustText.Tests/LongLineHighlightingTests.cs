using System.Text.RegularExpressions;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LongLineHighlightingTests
{
    [Theory]
    [InlineData(".ps1", "$s = \"", "$($x)", "$(Get-Item \n'path')\" <#\ncomment #>\nGet-Item $path")]
    [InlineData(".ps1", "@\"\n", "text `\" ", "$name\n\"@\nWrite-Output ok")]
    [InlineData(".mjs", "", "a(1,\"b\");", "/*\ninside */\nif (ready) run();")]
    [InlineData(".js", "/* open\n", "still a comment ", "*/ const s = \"open\nclosed\";")]
    [InlineData(".sh", "echo \"", "$(printf '%s' \"don't\")", "$(\necho ok)\"\necho $USER")]
    [InlineData(".bash", "echo $'", "don\\'t ", "\nclose'\necho ok")]
    [InlineData(".cmd", "echo ", "^\" ", "REM text\necho ok")]
    [InlineData(".cs", "var name = @\"", "a\"\"b", "\nend\";\nreturn;")]
    public void ScanKeepsTheSameMultilineStateAsAvaloniaEdit(string extension, string prefix, string fragment, string suffix)
    {
        var text = prefix + string.Concat(Enumerable.Repeat(fragment, 4096 / fragment.Length + 1)) + suffix;
        var document = new TextDocument(text);
        var rules = ScriptHighlighting.ForExtension(extension)!.MainRuleSet;
        var expected = new HighlightingEngine(rules);
        var actual = new HighlightingEngine(rules);
        foreach (var line in document.Lines)
        {
            expected.ScanLine(document, line);
            LongLineHighlighting.Scan(actual, rules, document, line, CancellationToken.None);
            Assert.Equal(expected.CurrentSpanStack.ToArray(), actual.CurrentSpanStack.ToArray());
        }
    }

    [Fact]
    public void CancelledScanDoesNotChangeTheExistingStack()
    {
        var document = new TextDocument("/*\n*/" + new string('x', 5000));
        var rules = ScriptHighlighting.ForExtension(".js")!.MainRuleSet;
        var engine = new HighlightingEngine(rules);
        engine.ScanLine(document, document.Lines[0]);
        var initial = engine.CurrentSpanStack;
        Assert.False(initial.IsEmpty);
        var token = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            LongLineHighlighting.Scan(engine, rules, document, document.Lines[1], token));
        Assert.Equal(token, error.CancellationToken);
        Assert.Same(initial, engine.CurrentSpanStack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsEmptySpansThatReopenAtTheSamePosition(bool recursive)
    {
        var rules = new HighlightingRuleSet();
        var empty = new Regex("(?=x)");
        rules.Spans.Add(new HighlightingSpan
        {
            StartExpression = empty,
            EndExpression = empty,
            RuleSet = recursive ? rules : null
        });
        var document = new TextDocument("abcx");
        var engine = new HighlightingEngine(rules);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.Throws<InvalidOperationException>(() =>
            LongLineHighlighting.Scan(engine, rules, document, document.Lines[0], timeout.Token));
        Assert.True(engine.CurrentSpanStack.IsEmpty);
    }
}

using System.Xml;
using Avalonia.Media;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;

namespace RustText.Demo.Editor;

internal static class ScriptHighlighting
{
    internal static IHighlightingDefinition? ForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".ps1" or ".psm1" or ".psd1" => PowerShell.Value,
        ".sh" or ".bash" or ".zsh" => Bash.Value,
        ".bat" or ".cmd" => Batch.Value,
        var ext when MarkdownFormat.IsExtension(ext) => Markdown.Value,
        ".mjs" or ".cjs" => HighlightingManager.Instance.GetDefinitionByExtension(".js"),
        _ => HighlightingManager.Instance.GetDefinitionByExtension(extension) is { } definition && HasTheme(definition.Name)
            ? definition : null
    };

    internal static bool HasTheme(string name) => name is "HTML" or "XML" or "Python" or "JavaScript" or "TSQL"
        or "C#" or "C++" or "Java" or "PHP" or "VB" or "Markdown";

    private static IHighlightingDefinition Load(string name, string rules)
    {
        using var reader = XmlReader.Create(new StringReader($$"""
            <SyntaxDefinition name="{{name}}" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
                <Color name="Comment" />
                <Color name="String" />
                <Color name="Variable" />
                <Color name="Keywords" />
                <Color name="Type" />
                <Color name="Command" />
                <Color name="Parameter" />
                <Color name="Operator" />
                <Color name="NumberLiteral" />
                {{rules}}
            </SyntaxDefinition>
            """));
        var definition = HighlightingLoader.Load(reader, null);
        // AvaloniaEdit skips empty styles before ThemedColorizer can assign the current foreground.
        foreach (var color in definition.NamedHighlightingColors) color.FontWeight ??= FontWeight.Normal;
        return definition;
    }

    private static readonly Lazy<IHighlightingDefinition> Markdown = new(() => Load("Markdown", """
        <Color name="Heading" fontWeight="bold" />
        <Color name="Strong" fontWeight="bold" />
        <Color name="Emphasis" fontStyle="italic" />
        <Color name="Strike" strikethrough="true" />
        <Color name="Code" />
        <Color name="Link" underline="true" />
        <RuleSet name="Inline">
            <Rule>\\.</Rule>
            <Rule color="Code">(?&lt;ticks>`+)[^`]+\k&lt;ticks></Rule>
            <Rule color="Link">!?\[[^\]]*\]\([^)]+\)</Rule>
            <Rule color="Strong">\*\*(?!\s).+?(?&lt;!\s)\*\*|(?&lt;!\w)__(?!\s).+?(?&lt;!\s)__(?!\w)</Rule>
            <Rule color="Emphasis">\*(?![\s*])[^*]+?(?&lt;!\s)\*|(?&lt;!\w)_(?![\s_])[^_]+?(?&lt;!\s)_(?!\w)</Rule>
            <Rule color="Strike">~~[^~]+~~</Rule>
            <Rule color="Operator">\|</Rule>
        </RuleSet>
        <RuleSet>
            <Span color="Code" begin="^[ ]{0,3}`{3,}" end="^[ ]{0,3}`{3,}\s*$" multiline="true" />
            <Span color="Code" begin="^[ ]{0,3}~{3,}" end="^[ ]{0,3}~{3,}\s*$" multiline="true" />
            <Span color="Heading" begin="^[ ]{0,3}\#{1,6}(?=\s|$)" end="$" ruleSet="Inline" />
            <Rule color="Heading">^[ ]{0,3}(?:-{3,}|_{3,}|\*{3,}|={3,})\s*$</Rule>
            <Rule color="Operator">^\s*(?:&gt;+|[-+*]|\d+[.)])(?=\s)</Rule>
            <Import ruleSet="Inline" />
        </RuleSet>
        """));

    private static readonly Lazy<IHighlightingDefinition> PowerShell = new(() => Load("PowerShell", """
        <RuleSet name="Expansions" ignoreCase="true">
            <Span begin="`." end="(?=)" />
            <Span begin="\$\(" end="\)" multiline="true" ruleSet="Subexpression" />
            <Rule color="Keywords">\$(?:true|false|null)\b</Rule>
            <Rule color="Variable">\$(?:\{[^}]+\}|(?:\w+:)?\w+|[?^$])</Rule>
        </RuleSet>
        <RuleSet name="Subexpression" ignoreCase="true">
            <Span begin="\(" end="\)" multiline="true" ruleSet="Subexpression" />
            <Import ruleSet="Code" />
        </RuleSet>
        <RuleSet name="Code" ignoreCase="true">
            <Span color="Comment" begin="&lt;\#" end="\#&gt;" multiline="true" />
            <Span color="Comment" begin="(?&lt;![^\s;|&amp;(){},'&quot;\]])\#" end="$" />
            <!-- In expression mode a number or variable can touch the comment.
                 In argument mode the same hash can be part of the argument. -->
            <Span color="Comment" end="$">
                <Begin>(?&lt;= (?: ^ | [;({,] | (?: \$(?:\w+:)?[\w.]+ | \] ) \s* [-+*/%]?= ) \s*
                    (?: \$(?:\w+:)?[\w.]+ | 0x[0-9a-f]+ | \d+(?:\.\d+)?(?:e[+-]?\d+)?(?:[kmgtp]b)? )
                )\#</Begin>
            </Span>
            <Span color="String" begin="@'\s*$" end="^'@" multiline="true" />
            <Span color="String" begin="@&quot;\s*$" end="^&quot;@" multiline="true" ruleSet="Expansions" />
            <Span color="String" begin="'" end="'" multiline="true" />
            <Span color="String" begin="&quot;" end="&quot;" multiline="true" ruleSet="Expansions" />
            <Import ruleSet="Expansions" />
            <Rule color="Type">\[[\p{L}_][\w.]*(?:(?:\[\]|\(\))?\]|(?=\())</Rule>
            <Rule color="Command">\b[a-z]\w*-[a-z][\w-]*\b</Rule>
            <Rule color="Keywords">\b(?:begin|break|catch|class|continue|data|default|do|dynamicparam|else|elseif|end|enum|exit|filter|finally|for|foreach|from|function|if|in|param|process|return|switch|throw|trap|try|until|using|while)\b</Rule>
            <Rule color="Operator">-(?:[ci]?(?:eq|ne|gt|ge|lt|le|(?:not)?(?:like|match|contains|in)|replace|split)|and|or|not|xor|is|isnot|as|join|f|band|bor|bxor|bnot|shl|shr)\b</Rule>
            <Rule color="Parameter">-[a-z]\w*\b</Rule>
            <Rule color="NumberLiteral">\b(?:0x[0-9a-f]+|\d+(?:\.\d+)?(?:e[+-]?\d+)?(?:[kmgtp]b)?)\b</Rule>
        </RuleSet>
        <RuleSet>
            <Import ruleSet="Code" />
        </RuleSet>
        """));

    private static readonly Lazy<IHighlightingDefinition> Bash = new(() => Load("Bash", """
        <RuleSet name="Expansions">
            <Span begin="\\." end="(?=)" />
            <Span begin="\$\(\(" end="\)\)" multiline="true" ruleSet="Arithmetic" />
            <Span begin="\$\[" end="\]" multiline="true" ruleSet="Arithmetic" />
            <Span begin="\$\(" end="\)" multiline="true" ruleSet="Substitution" />
            <Rule color="Variable">\$(?:\{[^}]*\}|[a-zA-Z_]\w*|[\d#?!$*@-])</Rule>
        </RuleSet>
        <RuleSet name="Arithmetic">
            <Span begin="\(" end="\)" multiline="true" ruleSet="Arithmetic" />
            <Import ruleSet="Expansions" />
        </RuleSet>
        <RuleSet name="Substitution">
            <Import ruleSet="Code" />
            <Span begin="\(" end="\)" multiline="true" ruleSet="Substitution" />
        </RuleSet>
        <RuleSet name="Code">
            <Span color="Comment" begin="(?&lt;![^\s;|&amp;(])\#" end="$" />
            <Span begin="\(\(" end="\)\)" multiline="true" ruleSet="Arithmetic" />
            <Span color="String" begin="\$'" end="'" multiline="true">
                <RuleSet>
                    <Span begin="\\." end="(?=)" />
                </RuleSet>
            </Span>
            <Span color="String" begin="'" end="'" multiline="true" />
            <Span color="String" begin="&quot;" end="&quot;" multiline="true" ruleSet="Expansions" />
            <Import ruleSet="Expansions" />
            <Span color="Operator" begin="(?&lt;!&lt;)&lt;&lt;(?!&lt;)-?" end="(?=)" />
            <Rule color="Variable">\b[a-zA-Z_]\w*(?==)</Rule>
            <Rule color="Keywords">\b(?:if|then|elif|else|fi|for|while|until|in|do|done|case|esac|function|return|break|continue|exit)\b</Rule>
            <Rule color="Command">\b(?:cd|echo|printf|read|local|export|set|unset|source|test|exec|eval|pwd|ls|cat|grep|sed|awk|find|cp|mv|mkdir|rm|curl)\b</Rule>
        </RuleSet>
        <RuleSet>
            <Import ruleSet="Code" />
        </RuleSet>
        """));

    private static readonly Lazy<IHighlightingDefinition> Batch = new(() => Load("Batch", """
        <RuleSet name="Expansions" ignoreCase="true">
            <!-- A loop letter can itself be a modifier. Prefer the declared letter when visible on this line. -->
            <Rule color="Variable">%%~(?&lt;=\bfor\s+%%(?&lt;loop>[a-z])\s+in\b.*)[fdpnxsatz]*(?-i:\k&lt;loop>)</Rule>
            <Rule color="Variable">%(?:%[a-z]|%~[fdpnxsatz]*(?:\$[\w]+:)?[a-z]|~[fdpnxsatz]*(?:\$[\w]+:)?\d|[\d*]|[^%\s]+%)|![^!\s]+!</Rule>
        </RuleSet>
        <RuleSet ignoreCase="true">
            <Span color="Comment" begin="^\s*@?(?:rem\b|::)" end="$" />
            <Span color="String" begin="&quot;" end="&quot;" ruleSet="Expansions" />
            <Span begin="\^." end="(?=)" />
            <Import ruleSet="Expansions" />
            <Rule color="Keywords">\b(?:if|else|for|in|do|not|exist|defined|errorlevel|goto|call|exit)\b</Rule>
            <Rule color="Command">\b(?:echo|set|setlocal|endlocal|cd|pushd|popd|dir|type|copy|move|del|mkdir|rmdir|start|pause|cls|findstr)\b</Rule>
        </RuleSet>
        """));
}

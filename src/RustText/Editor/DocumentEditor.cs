using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;

namespace RustText.Demo.Editor;

internal sealed class DocumentEditor : TextEditor
{
    protected override Type StyleKeyOverride => typeof(TextEditor);

    protected override IVisualLineTransformer CreateColorizer(IHighlightingDefinition definition) => definition.Name switch
    {
        "PowerShell" or "Bash" or "Batch" => new ThemedColorizer(definition, customScript: true),
        "XML" or "Python" or "JavaScript" or "TSQL"
            or "C#" or "C++" or "Java" or "PHP" or "VB" => new ThemedColorizer(definition),
        _ => base.CreateColorizer(definition)
    };

    private sealed class ThemedColorizer(IHighlightingDefinition definition, bool customScript = false)
        : HighlightingColorizer(definition)
    {
        private readonly bool _limitLongLines = customScript || definition.Name == "JavaScript";

        protected override void ColorizeLine(DocumentLine line)
        {
            // Avoid splitting very long lines into thousands of visual runs.
            if (!_limitLongLines || line.Length <= 4096) base.ColorizeLine(line);
        }

        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            if (!customScript) base.ApplyColorToElement(element, color);
            var brush = color.Name switch
            {
                "XmlTag" or "Variable" or "This" or "ThisOrBaseReference" => FocusTheme.JsonKey,
                "AttributeValue" or "CData" or "String" or "Character" or "Char" or "Regex" or "XmlString"
                    or "DateLiteral" => FocusTheme.JsonString,
                "Entity" or "Digits" or "NumberLiteral" or "Type" or "DataTypes" or "ValueTypes" or "ReferenceTypes"
                    or "ValueTypeKeywords" or "ReferenceTypeKeywords" or "JavaScriptIntrinsics" => FocusTheme.JsonNumber,
                "Command" or "MethodCall" or "FunctionCall" or "MethodName" or "JavaScriptGlobalFunctions" => FocusTheme.Link,
                "AttributeName" or "Keywords" or "Operator" or "Operators" or "Modifiers" or "Visibility" or "ControlFlow"
                    or "JavaScriptKeyWords" or "JavaScriptLiterals" or "TrueFalse" or "BooleanConstants" or "Constants"
                    or "Literals" or "Preprocessor" => FocusTheme.JsonLiteral,
                "Parameter" => FocusTheme.Success,
                "BrokenEntity" => FocusTheme.Danger,
                "Comment" or "DocComment" or "DocType" or "XmlDeclaration" => FocusTheme.Muted,
                { } name when name.EndsWith("Keywords", StringComparison.Ordinal)
                    || name.EndsWith("Statements", StringComparison.Ordinal) => FocusTheme.JsonLiteral,
                _ => FocusTheme.Text
            };
            element.TextRunProperties.SetForegroundBrush(brush);
        }
    }
}

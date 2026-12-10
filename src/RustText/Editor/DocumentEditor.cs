using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;

namespace RustText.Demo.Editor;

internal sealed class DocumentEditor : TextEditor
{
    protected override Type StyleKeyOverride => typeof(TextEditor);

    protected override IVisualLineTransformer CreateColorizer(IHighlightingDefinition definition) =>
        definition.Name == "XML" ? new XmlColorizer(definition) : base.CreateColorizer(definition);

    private sealed class XmlColorizer(IHighlightingDefinition definition) : HighlightingColorizer(definition)
    {
        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            var brush = color.Name switch
            {
                "XmlTag" => FocusTheme.JsonKey,
                "AttributeName" => FocusTheme.JsonLiteral,
                "AttributeValue" or "CData" => FocusTheme.JsonString,
                "Entity" => FocusTheme.JsonNumber,
                "BrokenEntity" => FocusTheme.Danger,
                "Comment" or "DocType" or "XmlDeclaration" => FocusTheme.Muted,
                _ => FocusTheme.Text
            };
            element.TextRunProperties.SetForegroundBrush(brush);
        }
    }
}

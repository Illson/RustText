using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;

namespace RustText.Demo.Editor;

internal sealed class DocumentEditor : TextEditor
{
    protected override Type StyleKeyOverride => typeof(TextEditor);
    private double? _normalLineSpacing;

    // After a font change TextView.DefaultLineHeight can still describe the previous
    // size, especially for a hidden source editor. Reserve the new line before layout.
    internal static double RequiredLineHeight(TextEditor editor, bool minimumSpacing = false)
    {
        var metrics = new Typeface(editor.FontFamily).GlyphTypeface.Metrics;
        var spacing = minimumSpacing ? 1 : (editor as DocumentEditor)?._normalLineSpacing ?? editor.Options.LineHeightFactor;
        return Math.Ceiling(metrics.LineSpacing * editor.FontSize / metrics.DesignEmHeight * spacing);
    }

    internal const double MinimumWidthWithMinimap = 160;
    internal GroupedLineNumberMargin? NumberMargin { private get; set; }
    internal static bool RoomForNumbers(double width, double fontSize) => width >= fontSize * 4 + 32;

    internal Action<bool>? SlowHighlighting { get; set; }

    internal ViewportScrollBar? InitialScrollBar { private get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Match the width Grid will give us when Auto shows the bar, without forcing a wrap that creates overflow.
        if (InitialScrollBar is { IsVisible: false, Width: > 0 } bar && WordWrap && FirstLineOverflows(availableSize))
        {
            var width = bar.UseLayoutRounding
                ? LayoutHelper.RoundLayoutValueUp(bar.Width, LayoutHelper.GetLayoutScale(bar)) : bar.Width;
            availableSize = availableSize.WithWidth(Math.Max(0, availableSize.Width - width));
        }
        InitialScrollBar = null;
        // The grid has already deducted the actual minimap, scrollbar and any side filter.
        if (NumberMargin is { } margin) margin.IsVisible = RoomForNumbers(availableSize.Width, FontSize);
        // A caret occupies the entire line including leading. As on an editable
        // log page, give up the leading only while the normal line cannot fit.
        if (availableSize.Height > 0 && availableSize.Height < RequiredLineHeight(this))
        {
            _normalLineSpacing ??= Options.LineHeightFactor;
            Options.LineHeightFactor = 1;
        }
        else if (_normalLineSpacing is { } spacing)
        {
            Options.LineHeightFactor = spacing;
            _normalLineSpacing = null;
        }
        return base.MeasureOverride(availableSize);
    }

    private bool FirstLineOverflows(Size availableSize)
    {
        var length = Document.GetLineByNumber(1).Length;
        if (length < 64 * 1024) return false;

        var view = TextArea.TextView;
        var cells = Math.Ceiling(availableSize.Width / view.WideSpaceWidth)
            * Math.Ceiling(availableSize.Height / view.DefaultLineHeight);
        if (!(cells > 0 && cells < length) || !new Typeface(FontFamily).GlyphTypeface.Metrics.IsFixedPitch) return false;

        // Count only non-space ASCII in up to two screens. A run of spaces can fit at the end of one row.
        var prefix = Document.GetTextAsMemory(0, (int)Math.Min(length, 2 * cells)).Span;
        return prefix.IndexOfAnyExceptInRange(' ', '~') < 0 && prefix.Length - prefix.Count(' ') > cells;
    }

    protected override IVisualLineTransformer CreateColorizer(IHighlightingDefinition definition) =>
        new ThemedColorizer(definition, visible => SlowHighlighting?.Invoke(visible));

    private sealed class ThemedColorizer(IHighlightingDefinition definition, Action<bool> showChoice)
        : HighlightingColorizer
    {
        private readonly bool _customScript = definition.Name is "PowerShell" or "Bash" or "Batch";
        private readonly bool _themed = ScriptHighlighting.HasTheme(definition.Name);
        private SyntaxPages? _pages;

        protected override IHighlighter CreateHighlighter(TextView view, TextDocument document)
        {
            // A DocumentHighlighter would synchronously scan every preceding line during layout.
            _pages = new SyntaxPages(definition, view, document, showChoice);
            return null!;
        }

        protected override void DeregisterServices(TextView view)
        {
            _pages?.Dispose();
            _pages = null;
            base.DeregisterServices(view);
        }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (_pages?.GetSections(line) is not { } sections) return;
            foreach (var section in sections)
            {
                var start = line.Offset + section.Offset;
                // The built-in HTML grammar also lists lowercase tag names like "span" as attributes.
                if (section.Color.Name == "Attributes" && definition.Name == "HTML" && section.Offset > 0)
                {
                    var document = CurrentContext.Document;
                    var previous = document.GetCharAt(start - 1);
                    if (previous == '<' || previous == '/' && section.Offset > 1 && document.GetCharAt(start - 2) == '<')
                        continue;
                }
                ChangeLinePart(start, start + section.Length, element => ApplyColorToElement(element, section.Color));
            }
        }

        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            if (!_customScript) base.ApplyColorToElement(element, color);
            if (!_customScript && !_themed) return;
            var brush = color.Name switch
            {
                "XmlTag" or "HtmlTag" or "Tags" or "ScriptTag" or "JavaScriptTag" or "JScriptTag"
                    or "VBScriptTag" or "UnknownScriptTag" or "Variable" or "This" or "ThisOrBaseReference"
                    or "Heading" => FocusTheme.JsonKey,
                "AttributeValue" or "CData" or "String" or "Character" or "Char" or "Regex" or "XmlString"
                    or "DateLiteral" => FocusTheme.JsonString,
                "Entity" or "EntityReference" or "Entities" or "Digits" or "NumberLiteral" or "Type" or "DataTypes" or "ValueTypes" or "ReferenceTypes"
                    or "ValueTypeKeywords" or "ReferenceTypeKeywords" or "JavaScriptIntrinsics" or "Void" => FocusTheme.JsonNumber,
                "Command" or "MethodCall" or "FunctionCall" or "MethodName" or "JavaScriptGlobalFunctions"
                    or "Code" or "Link" => FocusTheme.Link,
                "AttributeName" or "Attributes" or "UnknownAttribute" or "Keywords" or "Operator" or "Operators"
                    or "Modifiers" or "Visibility" or "ControlFlow"
                    or "JavaScriptKeyWords" or "JavaScriptLiterals" or "TrueFalse" or "BooleanConstants" or "Constants"
                    or "Literals" or "Preprocessor" or "GetSetAddRemove" or "ParameterModifiers" or "AccessModifiers"
                    or "Friend" => FocusTheme.JsonLiteral,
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

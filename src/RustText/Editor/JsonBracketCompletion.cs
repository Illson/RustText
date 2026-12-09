using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;

namespace RustText.Demo.Editor;

internal static class JsonBracketCompletion
{
    internal static Action Bind(TextArea area, JsonColorizer syntax, Func<bool> isDraft)
    {
        var document = area.Document;
        TextSegmentCollection<TextSegment>? closers = null;
        area.TextEntering += OnTextEntering;
        area.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        return () =>
        {
            area.TextEntering -= OnTextEntering;
            area.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            document.Changing -= ForgetReplacedClosers;
            closers?.Disconnect(document);
        };

        bool CanComplete() => !area.IsReadOnly && !area.OverstrikeMode && MultiCaretEditing.Count(area) == 1 && area.Selection.IsEmpty
            && area.Selection is not RectangleSelection && !area.Caret.IsInVirtualSpace;

        TextSegment? CloserAt(int offset) =>
            closers?.FindSegmentsContaining(offset).FirstOrDefault(segment => segment.StartOffset == offset);

        void OnTextEntering(object? sender, TextInputEventArgs e)
        {
            // Pasting calls PerformTextInput without a routed source.
            if (e.Source is null || e.Text is not ("{" or "[" or "}" or "]") || !CanComplete()) return;

            var offset = area.Caret.Offset;
            var next = offset < document.TextLength ? document.GetCharAt(offset) : '\0';
            var typed = e.Text[0];
            if (typed is '}' or ']')
            {
                if (!syntax.Enabled || typed != next || CloserAt(offset) is not { } closer || !syntax.IsCodeAt(document, offset))
                    return;
                closers!.Remove(closer);
                area.Caret.Offset = offset + 1;
            }
            else
            {
                if (next is not ('\0' or ',' or '}' or ']') && !char.IsWhiteSpace(next)) return;
                var inJsonCode = syntax.Enabled ? syntax.IsCodeAt(document, offset) : CanStartDraft(offset);
                if (!inJsonCode || !area.ReadOnlySectionProvider.CanInsert(offset)) return;

                if (closers is null)
                {
                    document.Changing += ForgetReplacedClosers;
                    closers = new TextSegmentCollection<TextSegment>(document);
                }
                using (document.RunUpdate())
                {
                    document.Insert(offset, typed == '{' ? "{}" : "[]");
                    closers.Add(new TextSegment { StartOffset = offset + 1, Length = 1 });
                    area.Caret.Offset = offset + 1;
                }
            }

            area.Caret.BringCaretToView();
            e.Handled = true;
        }

        bool CanStartDraft(int offset) => isDraft()
            && JsonColorizer.NextNonTrivia(document, offset, allowComments: true) is null
            && JsonColorizer.NextNonTrivia(document, 0, allowComments: true, endOffset: offset) is null;

        void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Back || e.KeyModifiers != KeyModifiers.None || !syntax.Enabled || !CanComplete()) return;
            var offset = area.Caret.Offset;
            if (offset == 0 || CloserAt(offset) is null) return;
            var pair = (document.GetCharAt(offset - 1), document.GetCharAt(offset));
            if (pair is not (('{', '}') or ('[', ']')) || !syntax.IsCodeAt(document, offset)) return;

            var range = new SimpleSegment(offset - 1, 2);
            if (!area.ReadOnlySectionProvider.GetDeletableSegments(range)
                    .Any(segment => segment.Offset == range.Offset && segment.Length == range.Length))
                return;
            document.Remove(range.Offset, range.Length);
            e.Handled = true;
        }

        void ForgetReplacedClosers(object? sender, DocumentChangeEventArgs e)
        {
            if (e.RemovalLength == 0) return;
            foreach (var closer in closers!.FindOverlappingSegments(e.Offset, e.RemovalLength))
                if (closer.StartOffset >= e.Offset && closer.StartOffset < e.Offset + e.RemovalLength)
                    closers.Remove(closer);
        }
    }
}

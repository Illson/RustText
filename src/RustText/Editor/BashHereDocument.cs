using System.Text;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace RustText.Demo.Editor;

internal static class BashHereDocument
{
    // XSHD has fixed end patterns. A here-document instead ends on the exact
    // delimiter from its command, including after a jump to a later line.
    private sealed class Body(string delimiter, bool stripTabs) : HighlightingSpan
    {
        internal bool EndsAt(TextDocument document, DocumentLine line)
        {
            if (!stripTabs && line.Length != delimiter.Length) return false;
            var text = document.GetTextAsMemory(line.Offset, line.Length).Span;
            return (stripTabs ? text.TrimStart('\t') : text).SequenceEqual(delimiter);
        }
    }

    internal static HighlightedLine? Process(HighlightingEngine engine, TextDocument document,
        DocumentLine line, bool highlight, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var stack = engine.CurrentSpanStack;
        if (!stack.IsEmpty && stack.Peek() is Body body)
        {
            if (body.EndsAt(document, line))
                engine.CurrentSpanStack = stack.Pop();
            if (!highlight) return null;
            var result = new HighlightedLine(document, line);
            if (line.Length > 0) result.Sections.Add(new HighlightedSection
            {
                Offset = line.Offset, Length = line.Length, Color = body.SpanColor
            });
            return result;
        }

        if (!highlight)
        {
            if (line.Length > 4096 || document.GetTextAsMemory(line.Offset, line.Length).Span.Contains("<<", StringComparison.Ordinal))
            {
                Stack<Body>? pending = null;
                var rules = ScriptHighlighting.ForExtension(".sh")!.MainRuleSet;
                LongLineHighlighting.Scan(engine, rules, document, line, token, (span, tail) =>
                {
                    if (span.SpanColor?.Name == "Operator" && ReadBody(tail) is { } next)
                        (pending ??= new()).Push(next);
                });
                if (pending is not null)
                    foreach (var next in pending) engine.CurrentSpanStack = engine.CurrentSpanStack.Push(next);
            }
            else engine.ScanLine(document, line);
            return null;
        }

        var code = engine.HighlightLine(document, line);
        // Only the code rules emit << or <<- operators, never quotes, comments or arithmetic.
        // Process multiple redirects left to right by pushing the last one first.
        for (var i = code.Sections.Count - 1; i >= 0; i--)
        {
            var section = code.Sections[i];
            if (section.Color.Name != "Operator") continue;
            var tail = document.GetTextAsMemory(section.Offset, line.EndOffset - section.Offset).Span;
            if (ReadBody(tail) is { } next) engine.CurrentSpanStack = engine.CurrentSpanStack.Push(next);
        }
        return code;
    }

    private static Body? ReadBody(ReadOnlySpan<char> redirect)
    {
        var stripTabs = redirect.StartsWith("<<-", StringComparison.Ordinal);
        var text = redirect[(stripTabs ? 3 : 2)..].TrimStart(" \t");
        if (text.IsEmpty || text[0] == '#') return null;
        var word = new StringBuilder();
        char quote = '\0';
        int i = 0;
        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (quote == '\0' && c is ' ' or '\t' or ';' or '|' or '&' or '(' or ')' or '<' or '>') break;
            // Bash's $'...' and $"..." quote prefixes aren't part of the closing word.
            if (quote == '\0' && c == '$' && i + 1 < text.Length && text[i + 1] is '\'' or '"') continue;
            if (quote == '\0' && c is '\'' or '"') quote = c;
            else if (c == quote) quote = '\0';
            else if (c == '\\' && quote != '\'' && i + 1 < text.Length
                && (quote == '\0' || text[i + 1] is '\\' or '"' or '$' or '\x60'))
                word.Append(text[++i]);
            else word.Append(c);
        }
        if (i == 0 || quote != '\0') return null;
        return new Body(word.ToString(), stripTabs)
        {
            SpanColor = ScriptHighlighting.ForExtension(".sh")!.GetNamedColor("String")
        };
    }
}

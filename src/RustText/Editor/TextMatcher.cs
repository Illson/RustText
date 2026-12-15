using System.Text;
using System.Text.RegularExpressions;

namespace RustText.Demo.Editor;

internal readonly record struct TextMatch(int Index, int Length);

internal readonly struct TextMatcher
{
    public TextMatcher(SearchOptions options, Regex? expression = null, bool multiline = true)
    {
        if (options.Pattern.Length == 0) throw new ArgumentException(Ui.Text("Введите текст для поиска."));
        Options = options;
        if (!options.IsRegex && options.MatchCase && !options.WholeWord)
            Literal = options.Pattern;
        else
        {
            Expression = expression ?? TextOperations.BuildRegex(options, multiline);
            if (!options.IsRegex && Ascii.IsValid(options.Pattern))
                _asciiOptions = options;
        }
    }

    public string? Literal { get; }
    // A unique first character rules out overlapping matches when scanning backwards.
    public bool CanReverseLiteral => Literal is { } literal && !literal.AsSpan(1).Contains(literal[0]);
    public SearchOptions Options { get; }
    public bool IsRegex => Options.IsRegex;
    public Regex? Expression { get; }
    private readonly SearchOptions? _asciiOptions;

    // Unicode folding and word categories stay with Regex. On a large contiguous document
    // avoid scanning for ASCII after an anchor jump or spending the timeout rejecting partial words.
    public Matches EnumerateDocument(ReadOnlySpan<char> text, int start = 0) =>
        _asciiOptions is { } options && (text.Length <= 64 * 1024 || start == 0 && !options.WholeWord)
            && Ascii.IsValid(text)
            ? new(text, start, options.Pattern, null, !options.MatchCase, options.WholeWord) : Enumerate(text, start);

    public Matches Enumerate(ReadOnlySpan<char> text, int start = 0) => new(text, start, Literal, Expression);

    internal ref struct Matches(ReadOnlySpan<char> text, int start, string? literal, Regex? expression,
        bool ignoreCase = false, bool wholeWord = false)
    {
        private readonly ReadOnlySpan<char> _text = text;
        private int _next = start;
        private Regex.ValueMatchEnumerator _regex = expression is null ? default : expression.EnumerateMatches(text, start);

        public TextMatch Current { get; private set; }
        public Matches GetEnumerator() => this;

        public bool MoveNext()
        {
            if (literal is null)
            {
                if (!_regex.MoveNext()) return false;
                Current = new(_regex.Current.Index, _regex.Current.Length);
                return true;
            }

            while (true)
            {
                var relative = ignoreCase
                    ? _text[_next..].IndexOf(literal.AsSpan(), StringComparison.OrdinalIgnoreCase)
                    : _text[_next..].IndexOf(literal.AsSpan(), StringComparison.Ordinal);
                if (relative < 0) return false;
                var index = _next + relative;
                var end = index + literal.Length;
                if (wholeWord && ((index > 0 && IsWord(_text[index - 1])) || (end < _text.Length && IsWord(_text[end]))))
                {
                    // A rejected candidate can overlap a valid one, e.g. "--" in "x---".
                    _next = index + 1;
                    while (_next < _text.Length && IsWord(_text[_next - 1])) _next++;
                    continue;
                }
                Current = new(index, literal.Length);
                _next = end;
                return true;
            }

            static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        }
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace RustText.Demo.Editor;

internal readonly record struct TextMatch(int Index, int Length);

internal readonly struct TextMatcher
{
    public TextMatcher(SearchOptions options, Regex? expression = null, bool multiline = true)
    {
        if (options.Pattern.Length == 0) throw new ArgumentException("Введите текст для поиска.");
        IsRegex = options.IsRegex;
        if (!options.IsRegex && options.MatchCase && !options.WholeWord)
            Literal = options.Pattern;
        else
        {
            Expression = expression ?? TextOperations.BuildRegex(options, multiline);
            if (!options.IsRegex && !options.MatchCase && !options.WholeWord)
                _ignoreCaseLiteral = options.Pattern;
        }
    }

    public string? Literal { get; }
    // A unique first character rules out overlapping matches when scanning backwards.
    public bool CanReverseLiteral => Literal is { } literal && !literal.AsSpan(1).Contains(literal[0]);
    public bool IsRegex { get; }
    public Regex? Expression { get; }
    private readonly string? _ignoreCaseLiteral;

    // Only a full scan can amortize checking the entire input. Unicode folding stays with Regex.
    public Matches EnumerateDocument(ReadOnlySpan<char> text, int start = 0) =>
        _ignoreCaseLiteral is { } literal && Ascii.IsValid(literal) && Ascii.IsValid(text)
            ? new(text, start, literal, null, ignoreCase: true) : Enumerate(text, start);

    public Matches Enumerate(ReadOnlySpan<char> text, int start = 0) => new(text, start, Literal, Expression);

    internal ref struct Matches(ReadOnlySpan<char> text, int start, string? literal, Regex? expression, bool ignoreCase = false)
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

            var relative = ignoreCase
                ? _text[_next..].IndexOf(literal.AsSpan(), StringComparison.OrdinalIgnoreCase)
                : _text[_next..].IndexOf(literal.AsSpan(), StringComparison.Ordinal);
            if (relative < 0) return false;
            Current = new(_next + relative, literal.Length);
            _next = Current.Index + Current.Length;
            return true;
        }
    }
}

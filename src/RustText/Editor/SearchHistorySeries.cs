using Avalonia.Controls;

namespace RustText.Demo.Editor;

// One series per search input. The persisted identifier allows replacing its row
// even when another window has written to the shared history in the meantime.
internal sealed class SearchHistorySeries
{
    private Guid? _id;
    private SearchOptions? _lastQuery;

    internal void Observe(TextBox input)
    {
        var previous = input.Text ?? "";
        var paste = false;
        var replaceAll = false;
        input.AddHandler(TextBox.PastingFromClipboardEvent, (_, _) =>
        {
            paste = true;
            replaceAll = Math.Abs(input.SelectionEnd - input.SelectionStart) == previous.Length;
        });
        input.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty) return;
            var next = input.Text ?? "";
            if (next.Length == 0 || paste && (replaceAll || !next.StartsWith(previous, StringComparison.Ordinal))) Reset();
            previous = next;
            paste = false;
        };
    }

    internal Guid? Record(SearchOptions options, bool submitted)
    {
        if (!submitted && _lastQuery == options) return null;
        _lastQuery = options;
        var id = _id ??= Guid.NewGuid();
        if (submitted) _id = null;
        return id;
    }

    internal void Reset()
    {
        _id = null;
        _lastQuery = null;
    }
}

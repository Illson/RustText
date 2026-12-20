namespace RustText.Demo.Platform;

// Per-session frames distinguish host signals from ordinary output that looks like a prompt.
internal sealed class ShellActivityReader
{
    internal string Prefix { get; } = "\u001b]" + Guid.NewGuid().ToString("N");
    private string _pending = "";

    internal string Read(string text, Action<bool> setRunning, Action? inputProcessed = null)
    {
        if (_pending.Length != 0)
        {
            text = _pending + text;
            _pending = "";
        }

        for (var index = text.IndexOf('\u001b'); index >= 0; index = text.IndexOf('\u001b', index))
        {
            var tail = text.AsSpan(index);
            if (Prefix.AsSpan().StartsWith(tail, StringComparison.Ordinal))
            {
                // Even the final state character may arrive in the next stdout read.
                _pending = text[index..];
                return text[..index];
            }

            if (tail.StartsWith(Prefix, StringComparison.Ordinal) && tail[Prefix.Length] is 'B' or 'E' or 'R')
            {
                if (tail[Prefix.Length] == 'R') inputProcessed?.Invoke();
                else setRunning(tail[Prefix.Length] == 'B');
                text = text.Remove(index, Prefix.Length + 1);
            }
            else index++;
        }
        return text;
    }

    internal string Finish() => _pending;
}

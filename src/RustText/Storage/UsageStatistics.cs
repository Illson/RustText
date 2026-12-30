using System.Text.Json;
using RustText.Demo.Editor;

namespace RustText.Demo;

internal record struct UsageTotals
{
    public long TypedCharacters { get; set; }
    public long CopiedCharacters { get; set; }
    public long PastedCharacters { get; set; }
    public long Copies { get; set; }
    public long TextFiles { get; set; }
    public long LogFiles { get; set; }
    public long JsonFiles { get; set; }
    public long MarkdownFiles { get; set; }
    public long XmlFiles { get; set; }
    public long OtherFiles { get; set; }
}

// One instance per profile, shared by all windows. Only the UI thread changes counters;
// the gate serializes file operations, never keyboard input.
internal sealed class UsageStatistics(string directory)
{
    private readonly string _path = Path.Combine(directory, "statistics.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UsageTotals _current;
    private UsageTotals? _saved;

    internal void Typed(int length) => _current.TypedCharacters = Add(_current.TypedCharacters, length);

    internal void Pasted(int length) => _current.PastedCharacters = Add(_current.PastedCharacters, length);

    internal void Copied(int length)
    {
        if (length <= 0) return;
        _current.CopiedCharacters = Add(_current.CopiedCharacters, length);
        _current.Copies = Add(_current.Copies, 1);
    }

    internal void Opened(string extension)
    {
        switch (extension.ToLowerInvariant())
        {
            case ".txt": _current.TextFiles = Add(_current.TextFiles, 1); break;
            case ".log": _current.LogFiles = Add(_current.LogFiles, 1); break;
            case ".json" or ".jsonc" or ".jsonl" or ".ndjson": _current.JsonFiles = Add(_current.JsonFiles, 1); break;
            case ".xml": _current.XmlFiles = Add(_current.XmlFiles, 1); break;
            case EncryptedTabFile.Extension: break;
            case var ext when MarkdownFormat.IsExtension(ext): _current.MarkdownFiles = Add(_current.MarkdownFiles, 1); break;
            default: _current.OtherFiles = Add(_current.OtherFiles, 1); break;
        }
    }

    private static long Add(long value, long delta) => value + Math.Clamp(delta, 0, long.MaxValue - value);

    internal UsageTotals Totals => _current;

    internal async Task ClearAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await Task.Run(() => File.Delete(_path));
            _saved = _current = default;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> FlushAsync(bool loadForDisplay = false)
    {
        if (!loadForDisplay && _current == _saved.GetValueOrDefault() && _gate.CurrentCount != 0) return true;
        await _gate.WaitAsync();
        try
        {
            await LoadAsync();
            var snapshot = _current;
            if (snapshot == _saved) return true;
            await StorageService.WriteJsonAsync(_path, snapshot, StorageJsonContext.Default.UsageTotals, CancellationToken.None);
            _saved = snapshot;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // An optional counter file must not prevent saving documents or closing a window.
            return false;
        }
        finally { _gate.Release(); }
    }

    private async Task LoadAsync()
    {
        if (_saved.HasValue) return;
        UsageTotals prior;
        try
        {
            await using var stream = File.OpenRead(_path);
            if (stream.Length > 16 * 1024) throw new JsonException();
            prior = await JsonSerializer.DeserializeAsync(stream, StorageJsonContext.Default.UsageTotals);
        }
        catch (FileNotFoundException) { prior = default; }
        _current.TypedCharacters = Add(_current.TypedCharacters, prior.TypedCharacters);
        _current.CopiedCharacters = Add(_current.CopiedCharacters, prior.CopiedCharacters);
        _current.PastedCharacters = Add(_current.PastedCharacters, prior.PastedCharacters);
        _current.Copies = Add(_current.Copies, prior.Copies);
        _current.TextFiles = Add(_current.TextFiles, prior.TextFiles);
        _current.LogFiles = Add(_current.LogFiles, prior.LogFiles);
        _current.JsonFiles = Add(_current.JsonFiles, prior.JsonFiles);
        _current.MarkdownFiles = Add(_current.MarkdownFiles, prior.MarkdownFiles);
        _current.XmlFiles = Add(_current.XmlFiles, prior.XmlFiles);
        _current.OtherFiles = Add(_current.OtherFiles, prior.OtherFiles);
        _saved = prior;
    }
}
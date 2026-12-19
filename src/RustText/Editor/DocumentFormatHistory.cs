using System.Runtime.CompilerServices;
using AvaloniaEdit.Document;

namespace RustText.Demo.Editor;

internal sealed record EditorFileFormat(TextEncodingKind Encoding, LineEndingKind Ending,
    MixedLineEndings? MixedEndings = null)
{
    public static EditorFileFormat From(TextEncodingKind encoding, LineEndingKind ending, IEnumerable<LineEndingKind>? endings) =>
        new(encoding, ending, ending == LineEndingKind.Mixed
            ? endings as MixedLineEndings ?? new MixedLineEndings(endings ?? [])
            : null);

    public byte[]? CaptureLineEndings() => MixedEndings?.Capture();

    // Restoring a checkpoint creates a new map even when every delimiter is unchanged.
    public bool Matches(EditorFileFormat other) => this == other
        || Encoding == other.Encoding && Ending == other.Ending
        && MixedEndings is { } current && other.MixedEndings is { } saved
        && current.Count == saved.Count && current.SequenceEqual(saved);
}

// The format and saved state belong to the document, including when several tabs share it.
internal sealed class DocumentFormatHistory
{
    private static readonly ConditionalWeakTable<TextDocument, DocumentFormatHistory> Histories = new();
    private readonly TextDocument _document;
    private DocumentSavePoint? _savePoint;
    private bool _restoringFormat;
    private (int First, int Removed, int OldLineCount)? _pending;
    public EditorFileFormat Current { get; private set; }
    public bool? IsSaved { get; private set; }
    public bool HasUndoableLocalEdit { get; set; }
    public event Action<EditorFileFormat>? Changed;
    public event Action? SavedStateChanged;

    public static DocumentFormatHistory For(TextDocument document, EditorFileFormat initial) =>
        Histories.GetValue(document, key => new(key, initial));

    private DocumentFormatHistory(TextDocument document, EditorFileFormat initial)
    {
        _document = document;
        // Older checkpoints may still contain the original file's pre-edit map.
        if (initial.MixedEndings is { } map && map.Count != document.LineCount - 1)
        {
            var count = document.LineCount - 1;
            initial = initial with { MixedEndings = map.AdjustLength(map.Count, count - map.Count) };
        }
        Current = initial;
        document.Changing += BeforeTextChange;
        document.Changed += AfterTextChange;
    }

    private void BeforeTextChange(object? sender, DocumentChangeEventArgs e)
    {
        _savePoint?.OnTextChanging(_document.TextLength, e);
        if (_restoringFormat || Current.MixedEndings is null || !_document.UndoStack.AcceptChanges) return;
        var offset = e.Offset;
        var oldEnd = offset + e.RemovalLength;
        // Some editing commands replace a whole selection even when its edges are unchanged.
        if (e.RemovalLength != 0 && e.InsertionLength != 0)
        {
            var oldText = e.RemovedText.Text.AsSpan();
            var newText = e.InsertedText.Text.AsSpan();
            var prefix = oldText.CommonPrefixLength(newText);
            offset += prefix;
            var suffixLimit = Math.Min(oldText.Length, newText.Length) - prefix;
            for (var i = 1; i <= suffixLimit && oldText[^i] == newText[^i]; i++) oldEnd--;
        }
        var first = _document.GetLineByOffset(offset).LineNumber - 1;
        var last = _document.GetLineByOffset(oldEnd).LineNumber - 1;
        _pending = (first, last - first, _document.LineCount);
    }

    private void AfterTextChange(object? sender, DocumentChangeEventArgs e)
    {
        if (_pending is not { } change) return;
        _pending = null;
        var delta = _document.LineCount - change.OldLineCount;
        if (delta == 0) return;
        var map = Current.MixedEndings!;
        // Retain existing delimiters in the replaced span and all delimiters outside the edit.
        var end = Math.Clamp(change.First + change.Removed, Math.Max(0, -delta), map.Count);
        SetUndoable(Current with { MixedEndings = map.AdjustLength(end, delta) });
    }

    public void Restore(string text, EditorFileFormat format) =>
        Replace(0, _document.TextLength, text, format);

    public void Restore(ITextSource text, EditorFileFormat format) =>
        Replace(0, _document.TextLength, text, format);

    public void Replace(int offset, int length, string text, EditorFileFormat format) =>
        Replace(offset, length, new StringTextSource(text), format);

    private void Replace(int offset, int length, ITextSource text, EditorFileFormat format)
    {
        using var update = _document.RunUpdate();
        _restoringFormat = true;
        try
        {
            _document.Replace(offset, length, text);
            SetUndoable(format);
        }
        finally { _restoringFormat = false; }
    }

    public void MarkSaved(EditorFileFormat format) =>
        MarkSaved(_document.CreateSnapshot(0, _document.TextLength), format, textIsCurrent: true);

    public void MarkSaved(ITextSource text, EditorFileFormat format, bool textIsCurrent)
    {
        if (_savePoint is null) _document.UpdateFinished += AfterDocumentUpdate;
        _savePoint = new DocumentSavePoint(text, format, textIsCurrent);
        UpdateSavedState();
    }

    private void AfterDocumentUpdate(object? sender, EventArgs e) => UpdateSavedState();

    private void UpdateSavedState()
    {
        if (_savePoint is not { } savePoint) return;
        var saved = savePoint.Matches(_document, Current);
        if (saved == IsSaved) return;
        IsSaved = saved;
        SavedStateChanged?.Invoke();
    }

    private void SetUndoable(EditorFileFormat format)
    {
        if (Current == format) return;
        _document.UndoStack.Push(new FormatChange(this, Current, format));
        Set(format);
    }

    private void Set(EditorFileFormat format)
    {
        Current = format;
        Changed?.Invoke(format);
        if (!_document.IsInUpdate) UpdateSavedState();
    }

    private sealed class FormatChange(DocumentFormatHistory owner, EditorFileFormat before, EditorFileFormat after) : IUndoableOperation
    {
        public void Undo() => owner.Set(before);
        public void Redo() => owner.Set(after);
    }
}

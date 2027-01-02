using System.Runtime.CompilerServices;
using AvaloniaEdit.Document;

namespace RustText.Demo.Editor;

// UI-thread state. Transfers can pass just the TextDocument; neither a path nor a tab ID
// identifies it. Do not retain windows or views here, even while the picker is pending.
internal sealed class DocumentSession
{
    private static readonly ConditionalWeakTable<TextDocument, DocumentSession> Sessions = new();
    public TextDocument Document { get; }
    public DocumentFormatHistory History { get; }
    public Write? CurrentWrite { get; private set; }

    private DocumentSession(TextDocument document, EditorFileFormat initial)
    {
        Document = document;
        History = new(document, initial);
    }

    public static DocumentSession For(TextDocument document, EditorFileFormat initial) =>
        Sessions.GetValue(document, key => new(key, initial));

    public bool IsOriginal(bool named) =>
        named && History.IsSaved is { } saved ? saved : Document.UndoStack.IsOriginalFile;

    public Write? TryBeginWrite() => CurrentWrite is null ? CurrentWrite = new Write(this) : null;

    public sealed record Snapshot(ITextSource Text, EditorFileFormat Format, ITextSourceVersion Version);

    public sealed class Write(DocumentSession source) : IDisposable
    {
        private DocumentSession _owner = source;
        public Snapshot? Captured { get; private set; }

        public Snapshot Capture()
        {
            var document = _owner.Document;
            return Captured ??= new(document.CreateSnapshot(0, document.TextLength),
                _owner.History.Current, document.Version);
        }

        // Only a published Save As may fork. The other views keep the full original undo
        // stack; the new file starts at the written snapshot, with any later edits undoable.
        public DocumentSession Confirm(bool fork)
        {
            if (!ReferenceEquals(_owner.CurrentWrite, this) || Captured is not { } saved)
                throw new InvalidOperationException();
            var document = _owner.Document;
            var current = ReferenceEquals(document.Version, saved.Version) && saved.Format == _owner.History.Current;
            if (fork)
            {
                // Undo can return to the captured state without restoring its version.
                if (!current && saved.Format.Matches(_owner.History.Current))
                    current = new DocumentSavePoint(saved.Text, saved.Format, textIsCurrent: false)
                        .Matches(document, _owner.History.Current);
                var copy = new TextDocument(saved.Text);
                var target = For(copy, saved.Format);
                copy.UndoStack.MarkAsOriginalFile();
                if (!current) target.History.Restore(document.CreateSnapshot(), _owner.History.Current);
                _owner.CurrentWrite = null;
                _owner = target;
                _owner.CurrentWrite = this;
            }
            _owner.History.MarkSaved(saved.Text, saved.Format, current);
            _owner.History.HasUndoableLocalEdit = false;
            if (!fork && current) document.UndoStack.MarkAsOriginalFile();
            return _owner;
        }

        public void Dispose()
        {
            if (ReferenceEquals(_owner.CurrentWrite, this)) _owner.CurrentWrite = null;
        }
    }
}

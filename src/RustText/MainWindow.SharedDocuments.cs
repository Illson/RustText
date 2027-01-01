using AvaloniaEdit.Document;

namespace RustText.Demo;

public partial class MainWindow
{
    private IEnumerable<(MainWindow Owner, WorkTab Tab)> FileViews(string path, bool includeClosing = false)
    {
        foreach (var window in _workspace.Windows)
        {
            if (window._closed) continue;
            foreach (var tab in window.LoadedWorkspaceTabs())
                // Closing disables input, but the view stays attached until the user confirms and it is removed.
                if ((includeClosing || !tab.Closing) && !tab.IsLog && SamePath(tab.Path, path))
                    yield return (window, tab);
        }
    }

    private (MainWindow Owner, WorkTab Tab)[] DocumentViews(WorkTab tab, bool includeClosing = false)
    {
        if (tab.Path is not { } path || tab.Session is not { } session)
            return [(this, tab)];
        return FileViews(path, includeClosing).Where(view => ReferenceEquals(view.Tab.Session, session)).ToArray();
    }

    private void EnsureSaveTargetAvailable(string path)
    {
        if (FileViews(path, includeClosing: true).Any())
            throw new IOException(Ui.Text("Этот файл уже открыт в другой вкладке."));
    }

    private WorkTab? FindSharedFileEditor(WorkTab tab, TextEncodingKind encoding, bool allowAutoDetected,
        FileStamp? stamp = null, TextDocument? replacing = null, bool restoringDraft = false)
    {
        if (tab.Path is not { } path) return null;
        WorkTab? compatible = null;
        (bool Current, bool Edited, bool ExactStamp, bool SameMode) best = default;
        foreach (var (_, candidate) in FileViews(path))
        {
            // Only a reload of the shared document must exclude its other views.
            if (ReferenceEquals(candidate, tab) || candidate.Encoding != encoding || candidate.Editor is not { } editor
                || ReferenceEquals(editor.Document, replacing) || !allowAutoDetected && candidate.ReadEncoding != encoding)
                continue;
            // A BOM change can split the views. When their decoders agree again, prefer
            // the document based on the bytes just read, including its edits and undo stack.
            var current = stamp is not null && candidate.Stamp is { } saved
                && saved.Length == stamp.Length && saved.Sha256 == stamp.Sha256;
            var sameMode = candidate.ReadEncoding == tab.ReadEncoding;
            // A draft has no fresh auto-detection result. Across decoder modes we can
            // only reuse an editor based on the same bytes as the saved draft.
            if (restoringDraft && !sameMode && !current) continue;

            // Prefer edits even if an external write made every candidate stale.
            // For identical bytes an exact timestamp can still identify the saving editor.
            var match = (current, candidate.Dirty, current && candidate.Stamp == stamp, sameMode);
            if (compatible is not null && match.CompareTo(best) <= 0) continue;
            compatible = candidate;
            best = match;
        }
        return compatible;
    }

    private bool TryShareFileEditor(WorkTab tab, TextEncodingKind encoding, string? recoveredText = null,
        bool allowAutoDetected = true, FileStamp? stamp = null)
    {
        if (FindSharedFileEditor(tab, encoding, allowAutoDetected, stamp,
            restoringDraft: recoveredText is not null) is not { } other) return false;
        ShareFileEditor(tab, other, recoveredText);
        return true;
    }

    private void ShareFileEditor(WorkTab tab, WorkTab other, string? recoveredText = null)
    {
        var editor = other.Editor!;
        var status = other.DiskStatus;
        if (recoveredText is not null && (!tab.Format.Matches(other.Format)
            || !string.Equals(editor.Text, recoveredText, StringComparison.Ordinal)))
        {
            // A checkpoint can predate the live file in another workspace. Retain both versions.
            AddExternalDraft(tab, new TextDocument(recoveredText));
            status = Ui.Text("Открыт общий документ. Отличающаяся сохранённая версия восстановлена в отдельном черновике.");
        }

        tab.Format = other.Format;
        tab.DiskEncoding = other.DiskEncoding;
        tab.Stamp = other.Stamp;
        tab.Dirty = other.Dirty;
        tab.RestoredDirty = other.RestoredDirty;
        tab.DiskStatus = status;
        AttachEditor(tab, editor.Document);
        tab.DecodedSnapshot = other.DecodedSnapshot;
    }
}

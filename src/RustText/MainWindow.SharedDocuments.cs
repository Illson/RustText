using AvaloniaEdit.Document;

namespace RustText.Demo;

public partial class MainWindow
{
    private IEnumerable<(MainWindow Owner, WorkTab Tab)> FileViews(string path)
    {
        foreach (var window in _workspace.Windows)
        {
            if (window._closed) continue;
            foreach (var tab in window.LoadedWorkspaceTabs())
                if (!tab.Closing && !tab.IsLog && SamePath(tab.Path, path))
                    yield return (window, tab);
        }
    }

    private (MainWindow Owner, WorkTab Tab)[] DocumentViews(WorkTab tab)
    {
        if (tab.Path is not { } path || tab.Editor?.Document is not { } document)
            return [(this, tab)];
        return FileViews(path).Where(view => ReferenceEquals(view.Tab.Editor?.Document, document)).ToArray();
    }

    private WorkTab? FindSharedFileEditor(WorkTab tab, TextEncodingKind encoding, bool allowAutoDetected = true,
        TextDocument? replacing = null)
    {
        if (tab.Path is not { } path) return null;
        WorkTab? compatible = null;
        foreach (var (_, candidate) in FileViews(path))
        {
            // Only a reload of the shared document must exclude its other views.
            if (ReferenceEquals(candidate, tab) || candidate.Encoding != encoding || candidate.Editor is not { } editor
                || ReferenceEquals(editor.Document, replacing) || !allowAutoDetected && candidate.ReadEncoding != encoding)
                continue;
            if (candidate.ReadEncoding == tab.ReadEncoding) return candidate;
            compatible ??= candidate;
        }
        return compatible;
    }

    private bool TryShareFileEditor(WorkTab tab, TextEncodingKind encoding, string? recoveredText = null,
        bool allowAutoDetected = true)
    {
        if (FindSharedFileEditor(tab, encoding, allowAutoDetected) is not { } other) return false;
        ShareFileEditor(tab, other, recoveredText);
        return true;
    }

    private void ShareFileEditor(WorkTab tab, WorkTab other, string? recoveredText = null)
    {
        var editor = other.Editor!;
        var status = other.DiskStatus;
        if (recoveredText is not null && !string.Equals(editor.Text, recoveredText, StringComparison.Ordinal))
        {
            // A checkpoint can predate the live file in another workspace. Retain both versions.
            AddExternalDraft(tab, new TextDocument(recoveredText));
            status = "Открыт общий документ. Отличающаяся сохранённая версия восстановлена в отдельном черновике.";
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

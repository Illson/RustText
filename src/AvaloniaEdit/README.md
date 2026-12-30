# AvaloniaEdit 12.0.0

`TextArea.Selection` directly calls the non-virtual `TextView.Redraw`. The local
project keeps the changes to these classes in [layout.patch](layout.patch).
The implementation lives in [LongLineLayout.cs](LongLineLayout.cs). Only RustText
enables the selection shortcut, when it installs its own selection layer.

[WrapEstimates.cs](WrapEstimates.cs) seeds the height tree for editors with a
minimap before the first viewport is measured. For a bounded number of lines it
uses line lengths and the current column width, without laying out hidden text.
Before estimating, it checks that the cached metrics were measured with the
current typeface and size, including after a change in the settings dialog.
The normal formatter replaces estimates as lines enter the viewport.

[AsciiLine.cs](AsciiLine.cs) stores row offsets for uniform printable ASCII
lines of at least 65,536 characters in Cascadia Mono, Consolas or Lucida Console.
It checks the font's glyphs and advances, then draws only the visible rows and
columns. Other fonts, mixed styles, tabs and Unicode use the normal formatter.
[TextDocument.Ascii.cs](TextDocument.Ascii.cs) checks the selected line's range
in the document's rope buffers without copying it or priming the formatter's text cache.

The [MIT-licensed](LICENSE) source archive contains the 240 `.cs`, `.xaml`,
`.resx` and `.xshd` files under
[`src/AvaloniaEdit` at 86fdebec](https://github.com/AvaloniaUI/AvaloniaEdit/tree/86fdebec4cff7affb0e14c7885df71d28edce777/src/AvaloniaEdit).
It includes original copyright notices. The build checks the archive, unpacks
it in `obj` and runs `git apply` there. No upstream checkout is needed to build.

To audit the archive, extract the upstream GitHub source ZIP with LF endings.
Run the following from the repository root, substituting the upstream directory:

```python
from pathlib import Path
from zipfile import ZipFile

src = Path("upstream/src/AvaloniaEdit")
files = {p.relative_to(src).as_posix(): p for p in src.rglob("*")
         if p.suffix in {".cs", ".xaml", ".resx", ".xshd"}}
with ZipFile("src/AvaloniaEdit/AvaloniaEdit-12.0.0.zip") as archive:
    assert len(files) == len(archive.namelist()) == 240
    assert all(archive.read(name) == path.read_bytes() for name, path in files.items())
```

When updating the dependency, check upstream resource names, review the patch
and recheck `TextRunCache` ownership (preview API in Avalonia 12.1.6).
Check the `TextBounds` and `TextRunBounds` constructor signatures used by
`UnsafeAccessor` and compare line breaks, hits and pixels with the formatter.
Run `AsciiLineTests`, `LongLineLayoutTests` and `WrappedSelectionTests` before the full suite.

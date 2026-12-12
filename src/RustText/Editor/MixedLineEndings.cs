using System.Collections;
using System.Runtime.InteropServices;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

// One byte per delimiter in shared rope leaves. Only clones are mutated, so undo, saves
// and the live document can safely share the unchanged parts of a large map.
internal sealed class MixedLineEndings : IReadOnlyList<LineEndingKind>
{
    private readonly Rope<LineEndingKind> _values;
    private WeakReference<byte[]>? _capture;

    public MixedLineEndings(IEnumerable<LineEndingKind> values) => _values = new(values);
    private MixedLineEndings(Rope<LineEndingKind> values) => _values = values;

    public int Count => _values.Length;
    public LineEndingKind this[int index] => _values[index];
    public IEnumerator<LineEndingKind> GetEnumerator() => _values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public MixedLineEndings AdjustLength(int end, int delta) => delta switch
    {
        < 0 => ReplaceRange(end + delta, -delta, []),
        > 0 => ReplaceRange(end, 0, Enumerable.Repeat(LineEndingKind.Lf, delta)),
        _ => this
    };

    public MixedLineEndings ReplaceRange(int offset, int count, IEnumerable<LineEndingKind> replacement)
    {
        var updated = _values.Clone();
        if (count != 0) updated.RemoveRange(offset, count);
        updated.InsertRange(offset, replacement);
        return new(updated);
    }

    internal sealed class Builder
    {
        private readonly Rope<LineEndingKind> _values = new();

        public int Count => _values.Length;
        public void Add(LineEndingKind ending) => _values.Add(ending);
        public void AddRange(MixedLineEndings source, int offset, int count) =>
            _values.AddRange(source._values.GetRange(offset, count));
        public MixedLineEndings Build() => new(_values.Clone());
    }

    // Session snapshots never edit the bytes. Do not retain a full byte array per undo step.
    public byte[] Capture()
    {
        if (_capture is { } cached && cached.TryGetTarget(out var existing)) return existing;
        var bytes = GC.AllocateUninitializedArray<byte>(Count);
        _values.CopyTo(MemoryMarshal.Cast<byte, LineEndingKind>(bytes), 0);
        _capture = new(bytes);
        return bytes;
    }
}

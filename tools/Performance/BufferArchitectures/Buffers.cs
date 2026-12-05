using System.Buffers;
using System.Text;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace RustText.Performance.Buffers;

internal readonly record struct Location(int Line, int Column);
internal readonly record struct Summary(int Length, long Utf8Bytes, int Lfs, int Prefix, int Suffix, int Maximum, char First, char Last)
{
    internal static Summary From(ReadOnlySpan<char> text)
    {
        var lfs = 0; var prefix = text.Length; var last = 0; var maximum = 0;
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n')
        {
            if (lfs++ == 0) prefix = i;
            maximum = Math.Max(maximum, i - last); last = i + 1;
        }
        var suffix = text.Length - last;
        return new(text.Length, Encoding.UTF8.GetByteCount(text), lfs, prefix, suffix,
            Math.Max(maximum, suffix), text.IsEmpty ? '\0' : text[0], text.IsEmpty ? '\0' : text[^1]);
    }
    internal static Summary Add(Summary left, Summary right)
    {
        if (left.Length == 0) return right;
        if (right.Length == 0) return left;
        // UTF-16 storage may split a surrogate pair between chunks. Its UTF-8 summary must not count two replacements.
        var pairCorrection = char.IsHighSurrogate(left.Last) && char.IsLowSurrogate(right.First) ? 2 : 0;
        return new(left.Length + right.Length, left.Utf8Bytes + right.Utf8Bytes - pairCorrection, left.Lfs + right.Lfs,
            left.Lfs == 0 ? left.Length + right.Prefix : left.Prefix,
            right.Lfs == 0 ? right.Length + left.Suffix : right.Suffix,
            Math.Max(Math.Max(left.Maximum, right.Maximum), left.Suffix + right.Prefix), left.First, right.Last);
    }
}

internal interface IBuffer
{
    string Name { get; }
    int Length { get; }
    void CopyTo(int offset, Span<char> destination);
    void Replace(int offset, int removed, string inserted);
    object Snapshot();
    string SnapshotText(object snapshot);
    bool Undo();
    bool Redo();
    void ClearHistory();
    Location Locate(int offset);
    int OffsetAt(int line, int column);
    Summary? Aggregates { get; }
    long OwnedPayloadBytes { get; }
    (int Nodes, int Height, int Pieces) Structure { get; }
}

internal static class BufferOperations
{
    internal static string Text(this IBuffer buffer) => string.Create(buffer.Length, buffer,
        static (span, value) => value.CopyTo(0, span));
    internal static string Range(this IBuffer buffer, int offset, int length) => string.Create(length, (buffer, offset),
        static (span, state) => state.buffer.CopyTo(state.offset, span));
    internal static TextDocument Adapt(this IBuffer buffer)
    {
        var rope = new Rope<char>();
        var chunk = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            for (var offset = 0; offset < buffer.Length; offset += 32768)
            {
                var count = Math.Min(32768, buffer.Length - offset);
                buffer.CopyTo(offset, chunk.AsSpan(0, count)); rope.AddRange(chunk, 0, count);
            }
            return new TextDocument(rope);
        }
        finally { ArrayPool<char>.Shared.Return(chunk, clearArray: true); }
    }
    internal static long WriteUtf8(this IBuffer buffer, Stream stream)
    {
        var encoder = new UTF8Encoding(false, true).GetEncoder();
        var chars = ArrayPool<char>.Shared.Rent(32768);
        var bytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(32768));
        long length = 0;
        try
        {
            for (var offset = 0; offset <= buffer.Length; offset += 32768)
            {
                var count = Math.Min(32768, buffer.Length - offset);
                buffer.CopyTo(offset, chars.AsSpan(0, count));
                var final = offset + count == buffer.Length;
                var written = encoder.GetBytes(chars.AsSpan(0, count), bytes, final);
                stream.Write(bytes.AsSpan(0, written)); length += written;
                if (final) break;
            }
            return length;
        }
        finally { ArrayPool<char>.Shared.Return(chars, true); ArrayPool<byte>.Shared.Return(bytes, true); }
    }
}

internal sealed class AvaloniaBuffer(string text) : IBuffer
{
    internal readonly TextDocument Document = new(text);
    public string Name => "avalonia-rope-document";
    public int Length => Document.TextLength;
    public void CopyTo(int offset, Span<char> destination)
    {
        using var reader = Document.CreateReader(offset, destination.Length);
        if (reader.ReadBlock(destination) != destination.Length) throw new EndOfStreamException();
    }
    public void Replace(int offset, int removed, string inserted) => Document.Replace(offset, removed, inserted);
    public object Snapshot() => Document.CreateSnapshot();
    public string SnapshotText(object snapshot) => ((ITextSource)snapshot).Text;
    public bool Undo() { if (!Document.UndoStack.CanUndo) return false; Document.UndoStack.Undo(); return true; }
    public bool Redo() { if (!Document.UndoStack.CanRedo) return false; Document.UndoStack.Redo(); return true; }
    public void ClearHistory() => Document.UndoStack.ClearAll();
    public Location Locate(int offset) { var p = Document.GetLocation(offset); return new(p.Line - 1, p.Column - 1); }
    public int OffsetAt(int line, int column) => Document.GetOffset(line + 1, column + 1);
    public Summary? Aggregates => null;
    public long OwnedPayloadBytes => Length * 2L;
    public (int Nodes, int Height, int Pieces) Structure => (Document.LineCount, -1, -1);
}

internal abstract class Chunk
{
    internal const int Limit = 1024;
    internal readonly Summary Sum;
    protected Chunk(Summary sum) => Sum = sum;
    internal abstract void CopyTo(int offset, Span<char> destination);
    internal abstract Chunk Slice(int offset, int length);
    internal abstract Chunk Concat(Chunk other);
    internal abstract long PayloadBytes { get; }
    internal Summary Prefix(int length)
    {
        Span<char> value = stackalloc char[Sum.Length]; CopyTo(0, value); return Summary.From(value[..length]);
    }
    internal int LfOffset(int ordinal)
    {
        Span<char> value = stackalloc char[Sum.Length]; CopyTo(0, value);
        for (var i = 0; i < value.Length; i++) if (value[i] == '\n' && ordinal-- == 0) return i;
        throw new ArgumentOutOfRangeException(nameof(ordinal));
    }
    internal static IEnumerable<Chunk> Split(string text, bool utf8)
    {
        if (utf8) _ = new UTF8Encoding(false, true).GetByteCount(text);
        for (var offset = 0; offset < text.Length;)
        {
            var count = Math.Min(Limit, text.Length - offset);
            if (utf8 && offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]) && char.IsLowSurrogate(text[offset + count])) count--;
            var value = text.Substring(offset, count);
            yield return utf8 ? new Utf8Chunk(value) : new Utf16Chunk(value);
            offset += count;
        }
    }
}
internal sealed class Utf16Chunk(string text) : Chunk(Summary.From(text))
{
    internal override void CopyTo(int offset, Span<char> destination) => text.AsSpan(offset, destination.Length).CopyTo(destination);
    internal override Chunk Slice(int offset, int length) => new Utf16Chunk(text.Substring(offset, length));
    internal override Chunk Concat(Chunk other)
    {
        Span<char> chars = stackalloc char[Sum.Length + other.Sum.Length]; CopyTo(0, chars[..Sum.Length]); other.CopyTo(0, chars[Sum.Length..]);
        return new Utf16Chunk(new string(chars));
    }
    internal override long PayloadBytes => text.Length * 2L;
}
internal sealed class Utf8Chunk : Chunk
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly byte[] _bytes;
    internal Utf8Chunk(string text) : base(Summary.From(text)) => _bytes = Utf8.GetBytes(text);
    private Utf8Chunk(byte[] bytes, Summary sum) : base(sum) => _bytes = bytes;
    internal override void CopyTo(int offset, Span<char> destination)
    {
        Span<char> chars = stackalloc char[Sum.Length]; Utf8.GetChars(_bytes, chars);
        chars.Slice(offset, destination.Length).CopyTo(destination);
    }
    internal override Chunk Slice(int offset, int length)
    {
        Span<char> chars = stackalloc char[Sum.Length]; Utf8.GetChars(_bytes, chars);
        return new Utf8Chunk(new string(chars.Slice(offset, length)));
    }
    internal override Chunk Concat(Chunk other)
    {
        var rhs = (Utf8Chunk)other; var bytes = new byte[_bytes.Length + rhs._bytes.Length];
        _bytes.CopyTo(bytes, 0); rhs._bytes.CopyTo(bytes, _bytes.Length);
        return new Utf8Chunk(bytes, Summary.Add(Sum, other.Sum));
    }
    internal override long PayloadBytes => _bytes.Length;
    internal void Write(Stream stream) => stream.Write(_bytes);
}

// Persistent, height-balanced 16-way B-tree. Split roots may have relaxed minimum occupancy.
// This independent prototype is not the implementation of Zed SumTree.
internal sealed class SumTreeBuffer : IBuffer
{
    private const int Fanout = 16;
    private sealed class Node
    {
        internal readonly Chunk? Leaf;
        internal readonly Node[]? Children;
        internal readonly int Height;
        internal readonly Summary Sum;
        internal Node(Chunk leaf) { Leaf = leaf; Sum = leaf.Sum; }
        internal Node(Node[] children)
        {
            if (children.Length is < 1 or > Fanout) throw new InvalidOperationException("B-tree arity");
            Children = children; Height = children[0].Height + 1;
            foreach (var child in children)
            {
                if (child.Height + 1 != Height) throw new InvalidOperationException("B-tree height balance");
                Sum = Summary.Add(Sum, child.Sum);
            }
        }
    }
    private Node? _root;
    private readonly bool _utf8;
    private readonly Stack<Node?> _undo = new(), _redo = new();
    internal SumTreeBuffer(string text, bool utf8 = false) { _utf8 = utf8; _root = Build(text); }
    public string Name => _utf8 ? "utf8-sum-btree" : "utf16-sum-btree";
    public int Length => _root?.Sum.Length ?? 0;
    public Summary? Aggregates => _root?.Sum ?? default(Summary);
    public long OwnedPayloadBytes => Leaves(_root).Sum(chunk => chunk.PayloadBytes);
    public (int Nodes, int Height, int Pieces) Structure => (Count(_root), _root?.Height ?? 0, Leaves(_root).Count());
    public object Snapshot() => new RootSnapshot(_root);
    private sealed record RootSnapshot(Node? Root);
    public string SnapshotText(object snapshot) => Text(((RootSnapshot)snapshot).Root);
    public void CopyTo(int offset, Span<char> destination) => Copy(_root, offset, destination);
    public void Replace(int offset, int removed, string inserted)
    {
        if (offset < 0 || removed < 0 || offset + removed > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (removed == 0 && inserted.Length == 0) return;
        if (_utf8)
        {
            CheckBoundary(offset); CheckBoundary(offset + removed);
            _ = new UTF8Encoding(false, true).GetByteCount(inserted);
        }
        var (left, tail) = Split(_root, offset); var (_, right) = Split(tail, removed);
        var next = DropUnary(Join(Join(DropUnary(left), Build(inserted)), DropUnary(right)));
        _undo.Push(_root); _redo.Clear(); _root = next;
    }
    private void CheckBoundary(int offset)
    {
        if (offset <= 0 || offset >= Length) return;
        Span<char> chars = stackalloc char[2]; CopyTo(offset - 1, chars);
        if (char.IsHighSurrogate(chars[0]) && char.IsLowSurrogate(chars[1])) throw new ArgumentException("UTF-8 edit splits a surrogate pair");
    }
    public bool Undo() { if (!_undo.TryPop(out var root)) return false; _redo.Push(_root); _root = root; return true; }
    public bool Redo() { if (!_redo.TryPop(out var root)) return false; _undo.Push(_root); _root = root; return true; }
    public void ClearHistory() { _undo.Clear(); _redo.Clear(); }
    public Location Locate(int offset) { var p = Prefix(_root, offset); return new(p.Lfs, p.Suffix); }
    public int OffsetAt(int line, int column)
    {
        var count = _root?.Sum.Lfs ?? 0;
        if (line < 0 || line > count) throw new ArgumentOutOfRangeException(nameof(line));
        var start = line == 0 ? 0 : Lf(_root!, line - 1) + 1;
        var end = line == count ? Length : Lf(_root!, line);
        return start + Math.Clamp(column, 0, end - start);
    }
    internal long WriteDirectUtf8(Stream stream)
    {
        if (!_utf8) return this.WriteUtf8(stream);
        foreach (var leaf in Leaves(_root)) ((Utf8Chunk)leaf).Write(stream);
        return _root?.Sum.Utf8Bytes ?? 0;
    }
    private Node? Build(string text)
    {
        var level = Chunk.Split(text, _utf8).Select(chunk => new Node(chunk)).ToArray();
        while (level.Length > 1)
        {
            var groups = (level.Length + Fanout - 1) / Fanout; var next = new Node[groups]; var offset = 0;
            for (var i = 0; i < groups; i++) { var count = (level.Length - offset + groups - i - 1) / (groups - i); next[i] = new(level[offset..(offset + count)]); offset += count; }
            level = next;
        }
        return level.Length == 0 ? null : level[0];
    }
    private static Node? DropUnary(Node? root) { while (root?.Children is { Length: 1 } children) root = children[0]; return root; }
    private static Node Pack(List<Node> children)
    {
        if (children.Count <= Fanout) return new(children.ToArray());
        var middle = children.Count / 2;
        return new([new(children.Take(middle).ToArray()), new(children.Skip(middle).ToArray())]);
    }
    private static Node? Join(Node? left, Node? right)
    {
        if (left is null) return right; if (right is null) return left;
        if (left.Height == right.Height)
        {
            if (left.Leaf is { } a && right.Leaf is { } b)
                return a.Sum.Length + b.Sum.Length <= Chunk.Limit ? new(a.Concat(b)) : new([left, right]);
            var lhs = left.Children!; var rhs = right.Children!; var touching = Join(lhs[^1], rhs[0])!;
            var children = lhs[..^1].ToList();
            if (touching.Height == lhs[0].Height) children.Add(touching); else children.AddRange(touching.Children!);
            children.AddRange(rhs[1..]); return Pack(children);
        }
        if (left.Height > right.Height)
        {
            var children = left.Children!.ToList(); var last = Join(children[^1], right)!; children.RemoveAt(children.Count - 1);
            if (last.Height == left.Height - 1) children.Add(last); else children.AddRange(last.Children!);
            return Pack(children);
        }
        else
        {
            var first = Join(left, right.Children![0])!; var children = new List<Node>();
            if (first.Height == right.Height - 1) children.Add(first); else children.AddRange(first.Children!);
            children.AddRange(right.Children[1..]); return Pack(children);
        }
    }
    private static (Node? Left, Node? Right) Split(Node? root, int offset)
    {
        if (root is null) return (null, null);
        if (offset == 0) return (null, root); if (offset == root.Sum.Length) return (root, null);
        if (root.Leaf is { } leaf) return (new(leaf.Slice(0, offset)), new(leaf.Slice(offset, leaf.Sum.Length - offset)));
        var children = root.Children!; var current = 0;
        for (var i = 0; i < children.Length; i++)
        {
            if (offset <= current + children[i].Sum.Length)
            {
                var (a, b) = Split(children[i], offset - current);
                var lhs = children[..i].ToList(); if (a is not null) lhs.Add(a);
                var rhs = new List<Node>(); if (b is not null) rhs.Add(b); rhs.AddRange(children[(i + 1)..]);
                return (lhs.Count == 0 ? null : new(lhs.ToArray()), rhs.Count == 0 ? null : new(rhs.ToArray()));
            }
            current += children[i].Sum.Length;
        }
        throw new ArgumentOutOfRangeException(nameof(offset));
    }
    private static void Copy(Node? root, int offset, Span<char> output)
    {
        if (output.IsEmpty) return;
        if (root is null) throw new ArgumentOutOfRangeException(nameof(offset));
        if (root.Leaf is { } leaf) { leaf.CopyTo(offset, output); return; }
        foreach (var child in root.Children!)
        {
            if (offset >= child.Sum.Length) { offset -= child.Sum.Length; continue; }
            var count = Math.Min(output.Length, child.Sum.Length - offset); Copy(child, offset, output[..count]);
            output = output[count..]; offset = 0; if (output.IsEmpty) return;
        }
        throw new ArgumentOutOfRangeException(nameof(output));
    }
    private static Summary Prefix(Node? node, int length)
    {
        if (length == 0 || node is null) return default;
        if (length == node.Sum.Length) return node.Sum;
        if (node.Leaf is { } leaf) return leaf.Prefix(length);
        var sum = default(Summary);
        foreach (var child in node.Children!)
        {
            var take = Math.Min(length, child.Sum.Length); sum = Summary.Add(sum, Prefix(child, take)); length -= take;
            if (length == 0) break;
        }
        return sum;
    }
    private static int Lf(Node node, int ordinal)
    {
        if (node.Leaf is { } leaf) return leaf.LfOffset(ordinal);
        var offset = 0;
        foreach (var child in node.Children!) { if (ordinal < child.Sum.Lfs) return offset + Lf(child, ordinal); ordinal -= child.Sum.Lfs; offset += child.Sum.Length; }
        throw new ArgumentOutOfRangeException(nameof(ordinal));
    }
    private static IEnumerable<Chunk> Leaves(Node? node)
    {
        if (node?.Leaf is { } leaf) yield return leaf;
        else if (node?.Children is { } children) foreach (var child in children) foreach (var item in Leaves(child)) yield return item;
    }
    private static int Count(Node? node) => node is null ? 0 : 1 + (node.Children?.Sum(Count) ?? 0);
    private static string Text(Node? root) => string.Create(root?.Sum.Length ?? 0, root, static (span, node) => Copy(node, 0, span));
}

// Persistent AVL sequence of immutable string pieces, with append-only ownership of inserted chunks.
internal sealed class PieceTreeBuffer : IBuffer
{
    private sealed record Piece(string Buffer, int Offset, int Length)
    {
        internal Summary Sum { get; } = Summary.From(Buffer.AsSpan(Offset, Length));
        internal Piece Slice(int offset, int length) => new(Buffer, Offset + offset, length);
    }
    private sealed class Node(Piece piece, Node? left = null, Node? right = null)
    {
        internal readonly Piece Piece = piece;
        internal readonly Node? Left = left, Right = right;
        internal readonly int Height = 1 + Math.Max(H(left), H(right));
        internal readonly Summary Sum = Summary.Add(Summary.Add(S(left), piece.Sum), S(right));
    }
    private Node? _root;
    private readonly List<string> _buffers = [];
    private readonly Stack<Node?> _undo = new(), _redo = new();
    internal PieceTreeBuffer(string text) => _root = InsertText(text);
    public string Name => "utf16-piece-avl";
    public int Length => S(_root).Length;
    public Summary? Aggregates => S(_root);
    public long OwnedPayloadBytes => _buffers.Sum(buffer => buffer.Length * 2L);
    public (int Nodes, int Height, int Pieces) Structure => (Count(_root), H(_root), Count(_root));
    private sealed record RootSnapshot(Node? Root);
    public object Snapshot() => new RootSnapshot(_root);
    public string SnapshotText(object snapshot) => Text(((RootSnapshot)snapshot).Root);
    public void CopyTo(int offset, Span<char> destination) => Copy(_root, offset, destination);
    public void Replace(int offset, int removed, string inserted)
    {
        if (offset < 0 || removed < 0 || offset + removed > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (removed == 0 && inserted.Length == 0) return;
        var (left, tail) = Split(_root, offset); var (_, right) = Split(tail, removed);
        var next = Join(Join(left, InsertText(inserted)), right);
        _undo.Push(_root); _redo.Clear(); _root = next;
    }
    public bool Undo() { if (!_undo.TryPop(out var root)) return false; _redo.Push(_root); _root = root; return true; }
    public bool Redo() { if (!_redo.TryPop(out var root)) return false; _undo.Push(_root); _root = root; return true; }
    public void ClearHistory() { _undo.Clear(); _redo.Clear(); }
    internal void CompactAfterDiscardingHistory() { var text = this.Text(); ClearHistory(); _buffers.Clear(); _root = InsertText(text); }
    public Location Locate(int offset) { var p = Prefix(_root, offset); return new(p.Lfs, p.Suffix); }
    public int OffsetAt(int line, int column)
    {
        if (line < 0 || line > S(_root).Lfs) throw new ArgumentOutOfRangeException(nameof(line));
        var start = line == 0 ? 0 : Lf(_root!, line - 1) + 1; var end = line == S(_root).Lfs ? Length : Lf(_root!, line);
        return start + Math.Clamp(column, 0, end - start);
    }
    private Node? InsertText(string text)
    {
        var pieces = new List<Piece>();
        for (var offset = 0; offset < text.Length; offset += 4096)
        {
            var chunk = new string(text.AsSpan(offset, Math.Min(4096, text.Length - offset))); _buffers.Add(chunk); pieces.Add(new(chunk, 0, chunk.Length));
        }
        return Build(0, pieces.Count);
        Node? Build(int start, int count) { if (count == 0) return null; var middle = count / 2; return new(pieces[start + middle], Build(start, middle), Build(start + middle + 1, count - middle - 1)); }
    }
    private static int H(Node? n) => n?.Height ?? 0;
    private static Summary S(Node? n) => n?.Sum ?? default;
    private static Node Balance(Node n)
    {
        var balance = H(n.Left) - H(n.Right);
        if (balance > 1)
        {
            var l = n.Left!;
            if (H(l.Left) < H(l.Right)) { var pivot = l.Right!; l = new(pivot.Piece, new(l.Piece, l.Left, pivot.Left), pivot.Right); }
            return new(l.Piece, l.Left, new(n.Piece, l.Right, n.Right));
        }
        if (balance < -1)
        {
            var r = n.Right!;
            if (H(r.Right) < H(r.Left)) { var pivot = r.Left!; r = new(pivot.Piece, pivot.Left, new(r.Piece, pivot.Right, r.Right)); }
            return new(r.Piece, new(n.Piece, n.Left, r.Left), r.Right);
        }
        return n;
    }
    private static Node WithPivot(Node? left, Piece piece, Node? right)
    {
        if (H(left) > H(right) + 1) return Balance(new(left!.Piece, left.Left, WithPivot(left.Right, piece, right)));
        if (H(right) > H(left) + 1) return Balance(new(right!.Piece, WithPivot(left, piece, right.Left), right.Right));
        return new(piece, left, right);
    }
    private static (Node? Tree, Piece Piece) RemoveFirst(Node n)
    {
        if (n.Left is null) return (n.Right, n.Piece);
        var (rest, piece) = RemoveFirst(n.Left); return (WithPivot(rest, n.Piece, n.Right), piece);
    }
    private static (Node? Tree, Piece Piece) RemoveLast(Node n)
    {
        if (n.Right is null) return (n.Left, n.Piece);
        var (rest, piece) = RemoveLast(n.Right); return (WithPivot(n.Left, n.Piece, rest), piece);
    }
    private static Node? Join(Node? left, Node? right)
    {
        if (left is null) return right; if (right is null) return left;
        var last = left; while (last.Right is not null) last = last.Right;
        var first = right; while (first.Left is not null) first = first.Left;
        if (ReferenceEquals(last.Piece.Buffer, first.Piece.Buffer) && last.Piece.Offset + last.Piece.Length == first.Piece.Offset)
        {
            var (a, p) = RemoveLast(left); var (b, q) = RemoveFirst(right);
            return WithPivot(a, new(p.Buffer, p.Offset, p.Length + q.Length), b);
        }
        var (rest, pivot) = RemoveFirst(right); return WithPivot(left, pivot, rest);
    }
    private static (Node? Left, Node? Right) Split(Node? node, int offset)
    {
        if (node is null) return (null, null);
        var leftLength = S(node.Left).Length;
        if (offset < leftLength) { var (a, b) = Split(node.Left, offset); return (a, WithPivot(b, node.Piece, node.Right)); }
        if (offset > leftLength + node.Piece.Length) { var (a, b) = Split(node.Right, offset - leftLength - node.Piece.Length); return (WithPivot(node.Left, node.Piece, a), b); }
        var inPiece = offset - leftLength;
        return (inPiece == 0 ? node.Left : WithPivot(node.Left, node.Piece.Slice(0, inPiece), null),
            inPiece == node.Piece.Length ? node.Right : WithPivot(null, node.Piece.Slice(inPiece, node.Piece.Length - inPiece), node.Right));
    }
    private static void Copy(Node? node, int offset, Span<char> output)
    {
        if (output.IsEmpty) return;
        if (node is null) throw new ArgumentOutOfRangeException(nameof(offset));
        var leftLength = S(node.Left).Length;
        if (offset < leftLength)
        {
            var count = Math.Min(output.Length, leftLength - offset); Copy(node.Left, offset, output[..count]); output = output[count..]; offset = leftLength;
        }
        offset -= leftLength;
        if (!output.IsEmpty && offset < node.Piece.Length)
        {
            var count = Math.Min(output.Length, node.Piece.Length - offset);
            node.Piece.Buffer.AsSpan(node.Piece.Offset + offset, count).CopyTo(output); output = output[count..]; offset = node.Piece.Length;
        }
        if (!output.IsEmpty) Copy(node.Right, offset - node.Piece.Length, output);
    }
    private static Summary Prefix(Node? node, int length)
    {
        if (length == 0 || node is null) return default;
        if (length == node.Sum.Length) return node.Sum;
        var leftLength = S(node.Left).Length;
        if (length <= leftLength) return Prefix(node.Left, length);
        var take = Math.Min(length - leftLength, node.Piece.Length);
        var sum = Summary.Add(S(node.Left), Summary.From(node.Piece.Buffer.AsSpan(node.Piece.Offset, take)));
        return length - leftLength > take ? Summary.Add(sum, Prefix(node.Right, length - leftLength - take)) : sum;
    }
    private static int Lf(Node node, int ordinal)
    {
        if (ordinal < S(node.Left).Lfs) return Lf(node.Left!, ordinal);
        ordinal -= S(node.Left).Lfs; var offset = S(node.Left).Length;
        for (var i = 0; i < node.Piece.Length; i++) if (node.Piece.Buffer[node.Piece.Offset + i] == '\n' && ordinal-- == 0) return offset + i;
        return offset + node.Piece.Length + Lf(node.Right!, ordinal);
    }
    private static string Text(Node? root) => string.Create(S(root).Length, root, static (span, node) => Copy(node, 0, span));
    private static int Count(Node? node) => node is null ? 0 : 1 + Count(node.Left) + Count(node.Right);
    internal void Validate()
    {
        Check(_root);
        static (int Height, Summary Sum) Check(Node? node)
        {
            if (node is null) return default;
            var left = Check(node.Left); var right = Check(node.Right);
            var sum = Summary.Add(Summary.Add(left.Sum, node.Piece.Sum), right.Sum);
            if (Math.Abs(left.Height - right.Height) > 1 || node.Height != 1 + Math.Max(left.Height, right.Height) || node.Sum != sum)
                throw new InvalidOperationException("AVL invariant");
            return (node.Height, sum);
        }
    }
}

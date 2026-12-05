using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;

internal static unsafe class TreeSitterExperiments
{
    internal static void Run(string directory)
    {
        Directory.CreateDirectory(directory);
        Ts.InitAllocator();
        var memory = new Ts.MemoryStatus { Length = (uint)Unsafe.SizeOf<Ts.MemoryStatus>() };
        if (Ts.Memory(ref memory) != 0) Console.WriteLine($"memory\ttotal={memory.TotalPhysical}\tavailable={memory.AvailablePhysical}");
        var checks = 0;
        foreach (var input in new[] { "{\"я\":\"🙂é\",\"a\":123}", "{\r\n\"a\":[1,2]}\r\n", "[1,", "{\"x\":\"\\uD83D\\uDE42\"}", "// comment\n{\"a\":1}", "{\"a\":1,}" })
        {
            var document = new TextDocument(input);
            using var incremental = new Parser();
            using var full = new Parser();
            var tree = incremental.Parse(document.CreateSnapshot());
            var baselineValid = TextOperations.ValidateJson(input, "probe.json") is null;
            var treeValid = Ts.HasError(Ts.Root(tree)) == 0;
            Console.WriteLine($"semantics\t{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))}\tproduct={baselineValid}\ttree-sitter={treeValid}");
            try
            {
                var random = new Random(159);
                for (var step = 0; step < 50; step++)
                {
                    var offset = random.Next(document.TextLength + 1);
                    // Offsets are UTF-16 units. Deliberately exercise positions inside surrogate pairs too.
                    var removed = offset < document.TextLength && step % 3 == 0 ? 1 : 0;
                    var inserted = step % 4 == 0 ? "\n" : step % 4 == 1 ? "я" : step % 4 == 2 ? "🙂" : "";
                    var old = document.Text;
                    document.Replace(offset, removed, inserted);
                    var edit = EditFor(old, offset, removed, inserted);
                    Ts.Edit(tree, in edit);
                    var next = incremental.Parse(document.CreateSnapshot(), tree);
                    var reference = full.Parse(document.CreateSnapshot());
                    try
                    {
                        Require(Ts.Digest(next) == Ts.Digest(reference), "incremental tree differs from full parse");
                        checks++;
                    }
                    finally { Ts.DeleteTree(reference); }
                    Ts.DeleteTree(tree); tree = next;
                }
            }
            finally { Ts.DeleteTree(tree); }
        }
        Require(!JsonColorizer.Applies("settings.cfg", new TextDocument("{\"x\":1}")), "cfg classification changed");
        Console.WriteLine($"verified\ttree-edits={checks}\tUTF16-byte-points/invalid/surrogate/CRLF/cfg");
        var sizes = (Environment.GetEnvironmentVariable("RUSTTEXT_LAB_SIZES") ?? "1,10").Split(',').Select(int.Parse).ToArray();
        foreach (var size in sizes)
        {
            if (size is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(size));
            if (Ts.Memory(ref memory) != 0 && (ulong)size * 1024 * 1024 * 80 > memory.AvailablePhysical)
                throw new InvalidOperationException("Insufficient memory for conservative CST peak estimate");
            const string row = "{\"a\":123,\"text\":\"abcdefghijklmnopqrstuvwxyz\"},\n";
            var text = "[\n" + string.Concat(Enumerable.Repeat(row, (size * 1024 * 1024 - 10) / row.Length)) + "null\n]";
            var document = new TextDocument(text);
            using var full = new Parser(); using var incremental = new Parser();
            var old = incremental.Parse(document.CreateSnapshot());
            var offset = text.LastIndexOf("123", StringComparison.Ordinal);
            var edit = EditFor(text, offset, 1, "2");
            document.Replace(offset, 1, "2");
            var snapshot = document.CreateSnapshot();
            var reference = full.Parse(snapshot);
            var expected = Ts.Digest(reference); Ts.DeleteTree(reference);
            Console.WriteLine($"fixture\ttree-{size}\tutf16={text.Length}\tsha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}");
            try
            {
                for (var pair = 1; pair <= 6; pair++)
                {
                    if (pair % 2 == 1) { Sample(false, 1); Sample(true, 2); }
                    else { Sample(true, 1); Sample(false, 2); }
                    void Sample(bool reuse, int order)
                    {
                        var edited = reuse ? Ts.CopyTree(old) : 0;
                        if (reuse) Ts.Edit(edited, in edit);
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        Ts.ResetPeak();
                        var nativeBefore = Ts.LiveBytes();
                        var allocated = GC.GetAllocatedBytesForCurrentThread();
                        var started = Stopwatch.GetTimestamp();
                        var parser = reuse ? incremental : full;
                        var tree = parser.Parse(snapshot, edited);
                        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                        var live = Ts.LiveBytes() - nativeBefore;
                        var peak = Ts.PeakBytes() - nativeBefore;
                        try { Require(Ts.Digest(tree) == expected, "timed parse tree mismatch"); }
                        finally { Ts.DeleteTree(tree); if (edited != 0) Ts.DeleteTree(edited); }
                        Console.WriteLine(FormattableString.Invariant($"tree-result\t{size}\t{(reuse ? "incremental" : "full")}\t{pair}\t{order}\t{ms:F6}\t{bytes}\t{live}\t{peak}\t{parser.ReadCalls}\t{parser.ReadChars}"));
                    }
                }
            }
            finally { Ts.DeleteTree(old); }
        }
        using (var parser = new Parser())
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try { var tree = parser.Parse(new TextDocument("[1,2]").CreateSnapshot(), token: canceled.Token); Ts.DeleteTree(tree); throw new InvalidOperationException("cancellation ignored"); }
            catch (OperationCanceledException) { Console.WriteLine("verified\ttree-cancel=1"); }
        }
        Console.WriteLine($"native-retained\t{Ts.LiveBytes()}");
    }

    private static Ts.InputEdit EditFor(string text, int offset, int removed, string inserted) => new()
    {
        StartByte = checked((uint)offset * 2), OldEndByte = checked((uint)(offset + removed) * 2),
        NewEndByte = checked((uint)(offset + inserted.Length) * 2), StartPoint = PointAt(text, offset),
        OldEndPoint = PointAt(text, offset + removed), NewEndPoint = PointAt(text[..offset] + inserted, offset + inserted.Length)
    };
    private static Ts.Point PointAt(string text, int offset)
    {
        uint row = 0, column = 0;
        foreach (var ch in text.AsSpan(0, offset)) { if (ch == '\n') { row++; column = 0; } else column += 2; }
        return new() { Row = row, Column = column };
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Parser : IDisposable
    {
        private readonly nint _parser = Ts.NewParser();
        private readonly Context _context = new();
        private readonly GCHandle _handle;
        public int ReadCalls => _context.ReadCalls;
        public long ReadChars => _context.ReadChars;
        public Parser()
        {
            _handle = GCHandle.Alloc(_context);
            if (_parser == 0 || Ts.SetLanguage(_parser, Ts.Json()) == 0) throw new InvalidOperationException("Tree-sitter ABI mismatch");
        }
        public nint Parse(ITextSource snapshot, nint previous = 0, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            _context.Source = snapshot; _context.Token = token; _context.Error = null; _context.ReadCalls = 0; _context.ReadChars = 0;
            var payload = GCHandle.ToIntPtr(_handle);
            var input = new Ts.Input { Payload = payload, Read = &Read, Encoding = 1 };
            var options = new Ts.ParseOptions { Payload = payload, Progress = &Progress };
            var tree = Ts.Parse(_parser, previous, input, options);
            if (_context.Error is not null || token.IsCancellationRequested || tree == 0)
            {
                if (tree != 0) Ts.DeleteTree(tree);
                Ts.Reset(_parser);
                _context.Source = null;
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Tree-sitter input failed", _context.Error);
            }
            _context.Source = null;
            return tree;
        }
        public void Dispose() { Ts.DeleteParser(_parser); _handle.Free(); _context.Dispose(); }
    }
    private sealed class Context : IDisposable
    {
        public ITextSource? Source;
        public CancellationToken Token;
        public Exception? Error;
        public int ReadCalls;
        public long ReadChars;
        public readonly char[] Buffer = GC.AllocateArray<char>(16384, pinned: true);
        public void Dispose() { Source = null; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* Read(nint payload, uint byteOffset, Ts.Point position, uint* bytesRead)
    {
        var context = (Context)GCHandle.FromIntPtr(payload).Target!;
        try
        {
            context.Token.ThrowIfCancellationRequested();
            if ((byteOffset & 1) != 0) throw new InvalidOperationException("unaligned UTF-16 offset");
            var offset = checked((int)(byteOffset / 2));
            var source = context.Source!;
            if (offset >= source.TextLength) { *bytesRead = 0; return null; }
            using var reader = source.CreateReader(offset, Math.Min(context.Buffer.Length, source.TextLength - offset));
            var count = reader.ReadBlock(context.Buffer, 0, Math.Min(context.Buffer.Length, source.TextLength - offset));
            context.ReadCalls++; context.ReadChars += count;
            *bytesRead = checked((uint)count * 2);
            return (byte*)Unsafe.AsPointer(ref context.Buffer[0]);
        }
        catch (Exception error) { context.Error = error; *bytesRead = 0; return null; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Progress(Ts.ParseState* state) => ((Context)GCHandle.FromIntPtr(state->Payload).Target!).Token.IsCancellationRequested ? (byte)1 : (byte)0;
}

internal static unsafe partial class Ts
{
    [StructLayout(LayoutKind.Sequential)] internal struct MemoryStatus { public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, ExtendedVirtual; }
    [StructLayout(LayoutKind.Sequential)] internal struct Point { public uint Row, Column; }
    [StructLayout(LayoutKind.Sequential)] internal struct InputEdit { public uint StartByte, OldEndByte, NewEndByte; public Point StartPoint, OldEndPoint, NewEndPoint; }
    [StructLayout(LayoutKind.Sequential)] internal struct Node { public uint A, B, C, D; public nint Id, Tree; }
    [StructLayout(LayoutKind.Sequential)] internal struct Input { public nint Payload; public delegate* unmanaged[Cdecl]<nint, uint, Point, uint*, byte*> Read; public uint Encoding; public nint Decode; }
    [StructLayout(LayoutKind.Sequential)] internal struct ParseState { public nint Payload; public uint Offset; public byte HasError; }
    [StructLayout(LayoutKind.Sequential)] internal struct ParseOptions { public nint Payload; public delegate* unmanaged[Cdecl]<ParseState*, byte> Progress; }
    [LibraryImport("rusttext-lab-native", EntryPoint = "lab_allocator_init")] internal static partial void InitAllocator();
    [LibraryImport("rusttext-lab-native", EntryPoint = "lab_live_bytes")] internal static partial ulong LiveBytes();
    [LibraryImport("rusttext-lab-native", EntryPoint = "lab_peak_bytes")] internal static partial ulong PeakBytes();
    [LibraryImport("rusttext-lab-native", EntryPoint = "lab_peak_reset")] internal static partial void ResetPeak();
    [LibraryImport("rusttext-lab-native", EntryPoint = "lab_tree_digest")] internal static partial ulong Digest(nint tree);
    [LibraryImport("rusttext-lab-native", EntryPoint = "tree_sitter_json")] internal static partial nint Json();
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_parser_new")] internal static partial nint NewParser();
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_parser_delete")] internal static partial void DeleteParser(nint parser);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_parser_set_language")] internal static partial byte SetLanguage(nint parser, nint language);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_parser_parse_with_options")] internal static partial nint Parse(nint parser, nint previous, Input input, ParseOptions options);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_parser_reset")] internal static partial void Reset(nint parser);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_tree_delete")] internal static partial void DeleteTree(nint tree);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_tree_copy")] internal static partial nint CopyTree(nint tree);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_tree_edit")] internal static partial void Edit(nint tree, in InputEdit edit);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_tree_root_node")] internal static partial Node Root(nint tree);
    [LibraryImport("rusttext-lab-native", EntryPoint = "ts_node_has_error")] internal static partial byte HasError(Node node);
    [LibraryImport("kernel32", EntryPoint = "GlobalMemoryStatusEx")] internal static partial int Memory(ref MemoryStatus status);
}

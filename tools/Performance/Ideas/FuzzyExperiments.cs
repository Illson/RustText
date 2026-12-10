using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

internal static unsafe class FuzzyExperiments
{
    private static readonly string[] Quality =
    [
        @"src\MainWindow.Documents.cs", @"src\main_window_docs.cs", @"docs\main-window-design.md",
        @"src\MainWindow.cs", @"logs\2026-11-30.log", @"src\Кириллица.cs", @"src\Café.cs",
        "src\\Cafe\u0301.cs", @"src\🙂notes.cs", @"src\👨‍👩‍👧‍👦family.cs", @"src\snake_case_example.cs",
        @"another\directory\MainWindowDocument.cs"
    ];
    internal static void Run()
    {
        using (var quality = new Index(Quality))
        {
            foreach (var query in new[] { "mwd", "MWD", "cafe", "кир", "🙂", "fam", "sce", "" })
            {
                var greedy = Quality.Select((name, id) => (Id: id, Score: GreedyScore(name, query)))
                    .Where(x => x.Score is not null).OrderByDescending(x => x.Score).ThenBy(x => x.Id).Take(20).ToArray();
                for (var rank = 0; rank < greedy.Length; rank++)
                    Console.WriteLine($"fuzzy-greedy-rank\t{B64(query)}\t{rank}\t{greedy[rank].Id}\t{greedy[rank].Score}");
                var encoded = Encoding.UTF8.GetBytes(query);
                var count = quality.Query(encoded, heap: false);
                var reference = quality.Rows[..count].ToArray();
                Require(quality.Query(encoded, heap: true) == count && quality.Rows.AsSpan(0, count).SequenceEqual(reference), "top-K ranking differs");
                foreach (var row in reference)
                {
                    var name = Quality[row.Index];
                    var nativeIndices = quality.Indices(row.Index, encoded);
                    var clusters = StringInfo.ParseCombiningCharacters(name);
                    var ranges = nativeIndices.Select(i =>
                    {
                        Require(i < clusters.Length, "grapheme index outside UTF-16 mapping");
                        var start = clusters[i];
                        var end = i + 1 < clusters.Length ? clusters[i + 1] : name.Length;
                        return $"{start}:{end - start}";
                    });
                    Console.WriteLine($"fuzzy-rank\t{B64(query)}\t{row.Index}\t{B64(name)}\t{row.Score}\t{string.Join(',', ranges)}");
                }
            }
            quality.Cancel = 1;
            Require(quality.Query(Encoding.UTF8.GetBytes("mwd"), true) == -1, "canceled query published results");
            quality.Cancel = 0;
        }
        foreach (var count in new[] { 10000, 100000 })
        {
            var names = Enumerable.Range(0, count).Select(i => i < Quality.Length ? Quality[i]
                : $"src\\Feature{i % 17}\\MainWindowDocument_{i:D6}.cs").ToArray();
            var before = Nm.Live(); var allocated = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.GetTimestamp();
            using var baseline = new Index(names);
            var preprocess = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
            var managed = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Console.WriteLine(FormattableString.Invariant($"fuzzy-preprocess\t{count}\t{preprocess:F6}\t{managed}\t{Nm.Live() - before}"));
            using var candidate = new Index(names);
            foreach (var query in new[] { "mwd", "mwd9", "ABSENT_QUERY" })
            {
                var bytes = Encoding.UTF8.GetBytes(query);
                var expectedCount = baseline.Query(bytes, false);
                var expected = baseline.Rows[..expectedCount].ToArray();
                for (var warm = 0; warm < 10; warm++)
                {
                    Require(candidate.Query(bytes, true) == expectedCount && candidate.Rows.AsSpan(0, expectedCount).SequenceEqual(expected), "warm ranking");
                    baseline.Query(bytes, false);
                }
                for (var pair = 1; pair <= 6; pair++)
                {
                    if (pair % 2 == 1) { Sample(false, 1); Sample(true, 2); }
                    else { Sample(true, 1); Sample(false, 2); }
                    void Sample(bool heap, int order)
                    {
                        var index = heap ? candidate : baseline;
                        var iterations = count == 10000 ? 30 : 3;
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        Nm.Reset();
                        var nativeBefore = Nm.Live();
                        var startBytes = GC.GetAllocatedBytesForCurrentThread();
                        var start = Stopwatch.GetTimestamp();
                        long checksum = 0;
                        for (var iteration = 0; iteration < iterations; iteration++) checksum += index.Query(bytes, heap);
                        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations;
                        var allocatedBytes = (GC.GetAllocatedBytesForCurrentThread() - startBytes) / iterations;
                        Require(checksum == (long)expectedCount * iterations && index.Rows.AsSpan(0, expectedCount).SequenceEqual(expected), "timed ranking");
                        Console.WriteLine(FormattableString.Invariant($"fuzzy-result\t{count}\t{query}\t{(heap ? "heap" : "sort")}\t{pair}\t{order}\t{ms:F6}\t{allocatedBytes}\t{Nm.Allocs() / (ulong)iterations}\t{Nm.Peak() - nativeBefore}"));
                    }
                }
            }
        }
        Console.WriteLine($"verified\tfuzzy-native-retained={Nm.Live()}\tupstream=8c16d47\tutf16-highlight/topK/cancel");
    }
    private static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static int? GreedyScore(string text, string query)
    {
        // Independent small C# experiment, NOT a port of Nucleo or an equivalent scoring contract.
        var sensitive = query.EnumerateRunes().Any(Rune.IsUpper);
        static Rune[] Units(string value, bool sensitive) => value.Normalize(NormalizationForm.FormD).EnumerateRunes()
            .Where(r => Rune.GetUnicodeCategory(r) != UnicodeCategory.NonSpacingMark)
            .Select(r => sensitive ? r : Rune.ToLowerInvariant(r)).ToArray();
        var haystack = Units(text, sensitive); var needle = Units(query, sensitive);
        if (needle.Length == 0) return 0;
        var at = 0; var previous = -2; var score = 0;
        for (var index = 0; index < haystack.Length && at < needle.Length; index++)
        {
            if (haystack[index] != needle[at]) continue;
            var boundary = index == 0 || haystack[index - 1].Value is '/' or '\\' or '_' or '-' or '.';
            score += 100 + (boundary ? 60 : 0) + (index == previous + 1 ? 30 : 0) - (at == 0 ? index : index - previous - 1);
            previous = index; at++;
        }
        return at == needle.Length ? score : null;
    }
    private static void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }
    private sealed class Index : IDisposable
    {
        private readonly nint _index;
        private bool _disposed;
        private readonly int[] _cancel = GC.AllocateArray<int>(1, pinned: true);
        internal readonly Nm.Row[] Rows = GC.AllocateArray<Nm.Row>(20, pinned: true);
        internal int Cancel { set => Volatile.Write(ref _cancel[0], value); }
        internal Index(string[] names)
        {
            _index = Nm.Create((uint)names.Length);
            foreach (var name in names)
            {
                var bytes = Encoding.UTF8.GetBytes(name);
                fixed (byte* p = bytes) if (Nm.Add(_index, p, (uint)bytes.Length) != 0) throw new InvalidOperationException("native name encoding");
            }
        }
        internal int Query(byte[] query, bool heap)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Even an empty needle gets a non-null pointer; length stays zero.
            var encoded = query.Length == 0 ? new byte[1] : query;
            fixed (byte* text = encoded)
            fixed (Nm.Row* rows = Rows)
            fixed (int* cancel = _cancel)
                return Nm.Query(_index, text, (uint)query.Length, heap ? 1u : 0u, rows, (uint)Rows.Length, cancel);
        }
        internal uint[] Indices(uint item, byte[] query)
        {
            var indices = new uint[256];
            var encoded = query.Length == 0 ? new byte[1] : query;
            fixed (byte* text = encoded)
            fixed (uint* output = indices)
            {
                var count = Nm.Indices(_index, item, text, (uint)query.Length, output, (uint)indices.Length);
                if (count < 0) throw new InvalidOperationException("highlight indices");
                return indices[..count];
            }
        }
        public void Dispose() { if (_disposed) return; _disposed = true; Nm.Destroy(_index); }
    }
}

internal static unsafe partial class Nm
{
    [StructLayout(LayoutKind.Sequential)] internal readonly record struct Row(uint Index, uint Score);
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_create")] internal static partial nint Create(uint capacity);
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_destroy")] internal static partial void Destroy(nint index);
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_add")] internal static partial int Add(nint index, byte* bytes, uint length);
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_query")] internal static partial int Query(nint index, byte* bytes, uint length, uint heap, Row* rows, uint capacity, int* cancel);
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_indices")] internal static partial int Indices(nint index, uint item, byte* bytes, uint length, uint* indices, uint capacity);
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_live")] internal static partial ulong Live();
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_peak")] internal static partial ulong Peak();
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_allocs")] internal static partial ulong Allocs();
    [LibraryImport("rusttext_ideas_native", EntryPoint = "nm_reset")] internal static partial void Reset();
}

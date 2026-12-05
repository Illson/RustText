using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;

// Laboratory probe. No candidate below changes the application's behavior.
// TSV preserves every pair; verification runs outside each measured interval.
Console.WriteLine($"runtime\t{RuntimeInformation.FrameworkDescription}\t{RuntimeInformation.ProcessArchitecture}\tAvx2={Avx2.IsSupported}\tDynamicCode={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");
Console.WriteLine("sample\tscenario\tvariant\tpair\torder\titerations\tms_per_op\tallocated_bytes_per_op\tchecksum");
if (args.Contains("--files")) { FileExperiments.Verify(args[1]); return; }
if (args.Contains("--io-one")) { FileExperiments.MeasureOne(args); return; }
if (args.Contains("--tree-sitter")) { TreeSitterExperiments.Run(args[1]); return; }
if (args.Contains("--fuzzy")) { FuzzyExperiments.Run(); return; }
if (args.Contains("--snapshot-search")) { SnapshotSearchExperiments.Run(); return; }
if (args.Contains("--json-control")) { JsonControlExperiments.Run(); return; }
if (args.Contains("--simd-boundaries")) { SimdBoundaryExperiments.Run(); return; }
if (args.Contains("--headless"))
{
    Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", Path.GetFullPath(args[1]));
    NativePayloadBootstrap.EnsureLoaded();
    var session = HeadlessUnitTestSession.StartNew(typeof(ProbeApp));
    try { await session.Dispatch(() => { Headless(); return true; }, CancellationToken.None); }
    finally { await Task.Run(session.Dispose); }
    return;
}

var normalize = typeof(MultiCaretEditing).GetMethod("Normalize", BindingFlags.NonPublic | BindingFlags.Static)!
    .CreateDelegate<Func<IReadOnlyList<CaretRange>, int, (CaretRange[] Ranges, int PrimaryIndex)>>();
var countSse = Counters.Baseline;
var random = new Random(42017);
for (int trial = 0; trial < 1200; trial++)
{
    var ranges = Enumerable.Range(0, random.Next(1, 110)).Select(_ => new CaretRange(random.Next(160), random.Next(160))).ToArray();
    if ((trial & 1) == 0) ranges = ranges.OrderBy(x => x.Start).ThenBy(x => x.End).ToArray();
    int primary = random.Next(ranges.Length);
    var expected = normalize(ranges, primary);
    var actual = NormalizeCandidate(ranges, primary);
    Require(expected.PrimaryIndex == actual.PrimaryIndex && expected.Ranges.SequenceEqual(actual.Ranges), "normalize differential");
}
for (int trial = 0; trial < 2000; trial++)
{
    var bytes = new byte[random.Next(0, 13000)];
    random.NextBytes(bytes);
    if ((trial & 1) == 0)
        for (int i = 0; i < bytes.Length; i += 7) bytes[i] = (byte)(i % 2 == 0 ? '\r' : '\n');
    foreach (bool previousCr in new[] { false, true })
        Require(Scalar(bytes, previousCr) == countSse(bytes, previousCr) && Scalar(bytes, previousCr) == Wide(bytes, previousCr), "SIMD differential");
}
for (int trial = 0; trial < 500; trial++)
{
    const string alphabet = "abа😀\n";
    string text = string.Concat(Enumerable.Range(0, random.Next(1, 250)).Select(_ => alphabet[random.Next(alphabet.Length)]));
    string pattern = trial % 2 == 0 ? "аб😀" : text.Substring(random.Next(text.Length), 1);
    var source = new TextDocument(text).CreateSnapshot();
    Require(FindString(text, pattern) == FindChunks(source, pattern, 16), "snapshot differential");
}
foreach (int length in new[] { 15, 16, 17, 31, 32, 33, 63, 64, 65, 32767, 32768, 32769, 70000 })
{
    string pattern = new('x', length);
    string text = "😀" + pattern + "a" + pattern + "КОНЕЦ";
    Require(FindString(text, pattern) == FindChunks(new TextDocument(text).CreateSnapshot(), pattern, 32), "long pattern differential");
}
Console.WriteLine("verified\tnormalize=1200\tsimd=4000\tsnapshot=513");
foreach (int boundary in new[] { 32766, 32767, 32768, 32769 })
{
    string text = new string('a', boundary) + "😀КОНЕЦ\n";
    using var output = new MemoryStream();
    var source = new TextDocument(text).CreateSnapshot();
    EncodeChunks(source, output);
    Require(output.ToArray().AsSpan().SequenceEqual(DocumentFiles.Encode(text, TextEncodingKind.Utf8, LineEndingKind.Lf)), "UTF8 streamed bytes");
}
Console.WriteLine("verified\tutf8-stream-bytes=4");

foreach (int size in new[] { 1, 8, 40 })
{
    string text = Fixture(size * 1024 * 1024);
    var doc = new TextDocument(text);
    FixtureIdentity($"text-{size}MiChars", text);
    void Prepare() { doc.Replace(0, 1, doc.GetCharAt(0) == 'a' ? "b" : "a"); }
    foreach (string query in new[] { "ABSENT_NEEDLE", "КОНЕЦ😀" })
        Pair($"snapshot-search-{size}-{(query[0] == 'A' ? "miss" : "late")}",
            () => FindString(doc.Text, query), () => FindChunks(doc.CreateSnapshot(), query), 1, Prepare);
    Pair($"snapshot-capture-{size}", () => doc.Text.Length, () => doc.CreateSnapshot().TextLength, 1, Prepare);
    Pair($"utf8-encode-{size}", () => DocumentFiles.Encode(doc.Text, TextEncodingKind.Utf8, LineEndingKind.Lf).LongLength,
        () => EncodeChunks(doc.CreateSnapshot()), 1, Prepare);
    Console.WriteLine($"payload-size\ttext-{size}\tutf8={Encoding.UTF8.GetByteCount(text)}\tutf16={Encoding.Unicode.GetByteCount(text)}");
}
foreach (int k in new[] { 1, 10, 100, 1000, 10000 })
{
    var sorted = Enumerable.Range(0, k).Select(i => new CaretRange(i * 4, i * 4)).ToArray();
    var reversed = sorted.Reverse().ToArray();
    foreach (var (name, ranges) in new[] { ("sorted", sorted), ("reverse", reversed) })
        Pair($"normalize-{name}-{k}", () => CheckRanges(normalize(ranges, k / 2)),
            () => CheckRanges(NormalizeCandidate(ranges, k / 2)), Math.Max(10, 50000 / k));
}
foreach (string distribution in new[] { "dense-crlf", "sparse", "none", "mixed" })
{
    byte[] bytes = Encoding.UTF8.GetBytes(new string('a', 4 * 1024 * 1024));
    int stride = distribution == "dense-crlf" ? 4 : distribution == "sparse" ? 1000 : 71;
    if (distribution != "none") for (int i = stride; i < bytes.Length - 1; i += stride)
    { bytes[i] = (byte)'\r'; bytes[i + 1] = (byte)(distribution == "mixed" ? 'a' : '\n'); }
    Pair($"line-count-{distribution}", () => countSse(bytes, false), () => Wide(bytes, false), 10);
    Pair($"searchvalues-{distribution}", () => Delimiters(bytes, false), () => Delimiters(bytes, true), 3);
}
foreach (int size in new[] { 1, 10, 40 })
{
    const string row = "  {\"key\":\"Кириллица😀\",\"n\":123},\n";
    string json = "[\n" + string.Concat(Enumerable.Repeat(row, size * 1024 * 1024 / row.Length)) + "null\n]";
    FixtureIdentity($"json-{size}MiChars", json);
    Single($"json-fold-full-{size}", () => JsonFoldRanges.Create(json, default).Count, 1);
    Single($"json-validate-full-{size}", () => TextOperations.ValidateJson(json, "probe.json") is null ? 1 : 0, 1);
}
foreach (string text in new[] { "ASCII text", "Кириллический текст", "漢字中文", "😀🚀", "e\u0301" })
    Console.WriteLine($"payload\t{Convert.ToHexString(Encoding.UTF8.GetBytes(text))}\tutf8={Encoding.UTF8.GetByteCount(text)}\tutf16={text.Length * 2}");

static void Pair(string scenario, Func<long> baseline, Func<long> candidate, int iterations, Action? prepare = null)
{
    prepare?.Invoke(); long expected = baseline();
    prepare?.Invoke(); Require(expected == candidate(), scenario + " warmup");
    for (int pair = 1; pair <= 6; pair++)
    {
        if (pair % 2 == 1) { Sample("baseline", baseline, 1); Sample("candidate", candidate, 2); }
        else { Sample("candidate", candidate, 1); Sample("baseline", baseline, 2); }
        void Sample(string variant, Func<long> action, int order)
        {
            // A new document revision prevents the baseline weak string cache from hiding materialization.
            // Preparation, output validation, and collection are outside the timer.
            prepare?.Invoke();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            long checksum = 0;
            for (int i = 0; i < iterations; i++) checksum += action();
            double ms = Stopwatch.GetElapsedTime(begin).TotalMilliseconds / iterations;
            long allocated = (GC.GetAllocatedBytesForCurrentThread() - bytes) / iterations;
            Require(checksum == expected * iterations, scenario + " result");
            Console.WriteLine(FormattableString.Invariant($"sample\t{scenario}\t{variant}\t{pair}\t{order}\t{iterations}\t{ms:F6}\t{allocated}\t{checksum / iterations}"));
        }
    }
}
static void Single(string name, Func<long> action, int iterations) => Pair(name, action, action, iterations);
static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
static void FixtureIdentity(string name, string text) => Console.WriteLine($"fixture\t{name}\tutf16_units={text.Length}\tsha256_utf8={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}");
static string Fixture(int length)
{
    const string line = "a id=123 status=WARNING abcdefghijklmnopqrstuvwxyz 1234567890\n";
    return string.Concat(Enumerable.Repeat(line, length / line.Length)) + "КОНЕЦ😀";
}
static long FindString(string text, string query)
{
    long checksum = 0;
    int offset = 0;
    while (offset <= text.Length - query.Length)
    {
        int at = text.AsSpan(offset).IndexOf(query, StringComparison.Ordinal);
        if (at < 0) break;
        at += offset;
        checksum += at + 1;
        offset = at + query.Length;
    }
    return checksum;
}
static long FindChunks(ITextSource source, string query, int block = 32768)
{
    // The buffer is at least twice the pattern: overlap copies stay bounded per input character.
    var buffer = new char[Math.Max(block, checked(query.Length * 2))];
    using var reader = source.CreateReader();
    int carry = 0, global = 0, consumed = 0;
    long checksum = 0;
    while (true)
    {
        int read = reader.Read(buffer, carry, buffer.Length - carry);
        int total = carry + read;
        int start = Math.Max(0, consumed - global);
        while (start <= total - query.Length)
        {
            int at = buffer.AsSpan(start, total - start).IndexOf(query, StringComparison.Ordinal);
            if (at < 0) break;
            at += start;
            checksum += global + at + 1;
            start = at + query.Length;
            consumed = global + start;
        }
        if (read == 0) break;
        carry = Math.Min(query.Length - 1, total);
        buffer.AsSpan(total - carry, carry).CopyTo(buffer);
        global += total - carry;
    }
    return checksum;
}
static long EncodeChunks(ITextSource source, Stream? output = null)
{
    using var reader = source.CreateReader();
    var chars = new char[32768];
    var bytes = new byte[Encoding.UTF8.GetMaxByteCount(chars.Length)];
    var encoder = new UTF8Encoding(false, true).GetEncoder();
    long count = 0;
    int read;
    while ((read = reader.Read(chars)) != 0)
    {
        int written = encoder.GetBytes(chars.AsSpan(0, read), bytes, false);
        output?.Write(bytes, 0, written);
        count += written;
    }
    int final = encoder.GetBytes([], bytes, true);
    output?.Write(bytes, 0, final);
    return count + final;
}
static long CheckRanges((CaretRange[] Ranges, int PrimaryIndex) value) => value.Ranges.Sum(x => (long)x.Anchor + x.Caret) + value.PrimaryIndex;
static (CaretRange[] Ranges, int PrimaryIndex) NormalizeCandidate(IReadOnlyList<CaretRange> ranges, int primaryIndex)
{
    bool sorted = true;
    for (int i = 1; i < ranges.Count; i++)
        if (ranges[i].Start < ranges[i - 1].Start || ranges[i].Start == ranges[i - 1].Start && ranges[i].End < ranges[i - 1].End)
        { sorted = false; break; }
    IEnumerable<CaretRange> input = sorted ? ranges : ranges.OrderBy(x => x.Start).ThenBy(x => x.End);
    var primary = ranges[primaryIndex];
    var normalized = new List<CaretRange>(ranges.Count);
    foreach (var range in input)
    {
        if (normalized.Count == 0) { normalized.Add(range); continue; }
        var previous = normalized[^1];
        if (range.Start > previous.End || range.Start == previous.End && previous.Length > 0 && range.Length > 0)
        { normalized.Add(range); continue; }
        int end = Math.Max(previous.End, range.End);
        var direction = range == primary ? range : previous;
        normalized[^1] = direction.Caret < direction.Anchor ? new(end, previous.Start) : new(previous.Start, end);
    }
    var ordered = normalized.ToArray();
    return (ordered, Array.FindIndex(ordered, range => range.Start <= primary.Start && range.End >= primary.End));
}
static int Scalar(ReadOnlySpan<byte> bytes, bool previousCr)
{
    int count = 0;
    foreach (byte b in bytes) { bool cr = b == 13; if (cr || !previousCr && b == 10) count++; previousCr = cr; }
    return count;
}
static int Wide(ReadOnlySpan<byte> bytes, bool previousCr)
{
    if (!Avx2.IsSupported || bytes.Length <= 32) return Counters.Baseline(bytes, previousCr);
    int count = bytes[0] == 13 || !previousCr && bytes[0] == 10 ? 1 : 0;
    int i = 1;
    ref byte first = ref MemoryMarshal.GetReference(bytes);
    var crs = Vector256.Create((byte)13); var lfs = Vector256.Create((byte)10);
    while (i <= bytes.Length - 32)
    {
        int end = i + Math.Min((bytes.Length - i) / 32, 128) * 32;
        var counts = Vector256<byte>.Zero;
        for (; i < end; i += 32)
        {
            var current = Vector256.LoadUnsafe(ref first, (nuint)i);
            var prior = Vector256.LoadUnsafe(ref first, (nuint)(i - 1));
            counts -= Vector256.Equals(current, crs) | Vector256.AndNot(Vector256.Equals(current, lfs), Vector256.Equals(prior, crs));
        }
        var sum = Avx2.SumAbsoluteDifferences(counts, Vector256<byte>.Zero).AsUInt64();
        count += (int)(sum.GetElement(0) + sum.GetElement(1) + sum.GetElement(2) + sum.GetElement(3));
    }
    return count + Scalar(bytes[i..], bytes[i - 1] == 13);
}
static long Delimiters(byte[] bytes, bool searchValues)
{
    int offset = 0; long count = 0;
    while (offset < bytes.Length)
    {
        int at = searchValues ? bytes.AsSpan(offset).IndexOfAny(Sets.Delimiters) : bytes.AsSpan(offset).IndexOfAny((byte)0, (byte)10, (byte)13);
        if (at < 0) break;
        count++; offset += at + 1;
    }
    return count;
}

static void Headless()
{
    foreach (int hits in new[] { 2000, 6000 })
    {
        string text = "[" + string.Join(',', Enumerable.Repeat("\"match value\"", hits)) + "]";
        var editor = new TextEditor { FontFamily = new FontFamily("Consolas"), FontSize = 13, WordWrap = true, Text = text };
        var minimap = new DocumentMinimap(editor);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,72") };
        Grid.SetColumn(minimap, 1); grid.Children.Add(editor); grid.Children.Add(minimap);
        var window = new Window { Width = 900, Height = 600, Content = grid };
        window.Show(); window.UpdateLayout(); editor.TextArea.TextView.EnsureVisualLines();
        Require(editor.TextArea.TextView.VisualLines.Count > 0, "headless editor must have actual visual lines");
        var offsets = Enumerable.Range(0, hits).Select(i => i * 14 + 2).Where(i => i < text.Length).ToArray();
        minimap.SetSearchOffsets(offsets); minimap.ShowSearch(true, false, (offsets[0], 5));
        using var bitmap = new RenderTargetBitmap(new PixelSize(72, 600));
        Single($"minimap-warm-{hits}", () => { bitmap.Render(minimap); return offsets.Length; }, 20);
        Single($"wrap-resize-{hits}", () =>
        {
            editor.Width = editor.Bounds.Width > 800 ? 760 : 820;
            window.UpdateLayout(); editor.TextArea.TextView.EnsureVisualLines();
            return editor.Document.TextLength;
        }, 1);
        minimap.Dispose(); window.Close();
    }
    foreach (int count in new[] { 10000, 100000 })
    {
        var list = new ListBox { ItemsSource = Enumerable.Range(0, count).Select(i => $"item {i}").ToArray() };
        var window = new Window { Width = 600, Height = 400, Content = list };
        window.Show(); window.UpdateLayout();
        Require(list.GetRealizedContainers().Any(), "headless list must have actual containers");
        Console.WriteLine($"containers\t{count}\t{list.GetRealizedContainers().Count()}");
        window.Close();
    }
}

delegate int Counter(ReadOnlySpan<byte> bytes, bool previousCr);
static class Sets { public static readonly SearchValues<byte> Delimiters = SearchValues.Create(new byte[] { 0, 10, 13 }); }
static class Counters
{
    public static readonly Counter Baseline = typeof(LogDataReader).GetMethod("CountByteLineBreaks", BindingFlags.NonPublic | BindingFlags.Static)!
        .CreateDelegate<Counter>();
}
public sealed class ProbeApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RustText.Demo.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

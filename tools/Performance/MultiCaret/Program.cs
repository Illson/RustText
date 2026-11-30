using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using RustText.Demo.Editor;

[assembly: SupportedOSPlatform("windows")]

if (args is not [var output, var sourceSha, var sourceHash] || File.Exists(output))
    throw new ArgumentException("Usage: MultiCaret <new JSON path> <source commit> <MultiCaretEditing.cs SHA256>");
var candidate = typeof(MultiCaretEditing).GetMethod("Normalize", BindingFlags.Static | BindingFlags.NonPublic)!
    .CreateDelegate<Func<IReadOnlyList<CaretRange>, int, (CaretRange[] Ranges, int PrimaryIndex)>>();
var observations = new List<Observation>();
var random = new Random(157);
foreach (var count in new[] { 1, 10, 100, 1000, 10000 })
{
    var sorted = Enumerable.Range(0, count).Select(i => i % 2 == 0
        ? new CaretRange(i * 4, i * 4 + 2) : new CaretRange(i * 4 + 2, i * 4)).ToArray();
    var shuffled = sorted.ToArray();
    random.Shuffle(shuffled);
    var lateInversion = sorted.ToArray();
    if (count > 1) (lateInversion[^1], lateInversion[^2]) = (lateInversion[^2], lateInversion[^1]);
    foreach (var (distribution, ranges) in new[]
        { ("sorted", sorted), ("reverse", sorted.Reverse().ToArray()), ("shuffled", shuffled), ("late-inversion", lateInversion) })
    {
        var primary = count / 2;
        var expected = Baseline(ranges, primary);
        for (var warmup = 0; warmup < 20; warmup++)
        {
            Verify(Baseline(ranges, primary));
            Verify(candidate(ranges, primary));
        }
        var iterations = Math.Max(100, 200000 / count);
        for (var pair = 1; pair <= 6; pair++)
        {
            if (pair % 2 == 1) { Sample("baseline", Baseline, 1); Sample("candidate", candidate, 2); }
            else { Sample("candidate", candidate, 1); Sample("baseline", Baseline, 2); }

            void Sample(string variant, Func<IReadOnlyList<CaretRange>, int, (CaretRange[] Ranges, int PrimaryIndex)> normalize, int order)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                long checksum = 0;
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    var value = normalize(ranges, primary);
                    checksum += value.Ranges.Length + value.PrimaryIndex + value.Ranges[^1].Caret;
                }
                var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations;
                var bytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations;
                var expectedChecksum = (long)expected.Ranges.Length + expected.PrimaryIndex + expected.Ranges[^1].Caret;
                if (checksum != expectedChecksum * iterations) throw new InvalidOperationException("Timed result differs.");
                observations.Add(new(distribution, count, variant, pair, order, iterations, milliseconds, bytes, checksum));
            }
        }

        void Verify((CaretRange[] Ranges, int PrimaryIndex) value)
        {
            if (value.PrimaryIndex != expected.PrimaryIndex || !value.Ranges.AsSpan().SequenceEqual(expected.Ranges))
                throw new InvalidOperationException("Ranges or primary differ.");
        }
    }
}
var report = new Report("99cf1ddbdbfa47b7f17abed308733ca0f5de5c44", sourceSha, sourceHash,
    RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
    Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown", Environment.ProcessorCount,
    RuntimeFeature.IsDynamicCodeSupported, observations.ToArray());
using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    JsonSerializer.Serialize(stream, report, BenchJsonContext.Default.Report);
Console.WriteLine($"Verified {observations.Count} observations; DynamicCode={RuntimeFeature.IsDynamicCodeSupported}");

// Unchanged Normalize from 99cf1dd. The candidate delegate calls the actual application method.
static (CaretRange[] Ranges, int PrimaryIndex) Baseline(IReadOnlyList<CaretRange> ranges, int primaryIndex)
{
    var primary = ranges[primaryIndex];
    var normalized = new List<CaretRange>(ranges.Count);
    foreach (var range in ranges.OrderBy(range => range.Start).ThenBy(range => range.End))
    {
        if (normalized.Count == 0)
        {
            normalized.Add(range);
            continue;
        }
        var previous = normalized[^1];
        if (range.Start > previous.End || range.Start == previous.End && previous.Length > 0 && range.Length > 0)
        {
            normalized.Add(range);
            continue;
        }
        var end = Math.Max(previous.End, range.End);
        var direction = range == primary ? range : previous;
        normalized[^1] = direction.Caret < direction.Anchor ? new(end, previous.Start) : new(previous.Start, end);
    }
    var ordered = normalized.ToArray();
    var position = Array.FindIndex(ordered, range => range.Start <= primary.Start && range.End >= primary.End);
    return (ordered, position);
}

internal sealed record Observation(string Distribution, int Count, string Variant, int Pair, int Order,
    int Iterations, double Milliseconds, long AllocatedBytes, long Checksum);
internal sealed record Report(string BaselineSha, string SourceSha, string SourceHash, string OS, string Runtime,
    string Processor, int LogicalProcessors, bool DynamicCode, Observation[] Observations);
[JsonSerializable(typeof(Report))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class BenchJsonContext : JsonSerializerContext;

using System.Diagnostics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;

internal static class SimdBoundaryExperiments
{
    internal static void Run()
    {
        var random = new Random(156); var checks = 0;
        for (var length = 0; length <= 512; length++)
        foreach (var prior in new[] { false, true })
        {
            var bytes = new byte[length]; random.NextBytes(bytes);
            Require(Scalar(bytes, prior) == Wide(bytes, prior) && Scalar(bytes, prior) == Counters.Baseline(bytes, prior));
            for (var i = 0; i < length; i++) bytes[i] = i % 2 == 0 ? (byte)13 : (byte)10;
            Require(Scalar(bytes, prior) == Wide(bytes, prior)); checks += 2;
        }
        var bridge = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("я🙂\r\nline\rnext\n", 1000)));
        foreach (var block in new[] { 1, 15, 16, 17, 31, 32, 33, 64, 65536 })
        {
            var count = 0; var previous = false;
            for (var i = 0; i < bridge.Length; i += block)
            {
                var slice = bridge.AsSpan(i, Math.Min(block, bridge.Length - i));
                count += Wide(slice, previous); previous = slice[^1] == 13;
            }
            Require(count == Scalar(bridge, false)); checks++;
        }
        using (var canceled = new CancellationTokenSource())
        {
            try
            {
                for (var offset = 0; offset < bridge.Length; offset += 64)
                {
                    canceled.Token.ThrowIfCancellationRequested();
                    _ = Wide(bridge.AsSpan(offset, Math.Min(64, bridge.Length - offset)), false);
                    canceled.Cancel();
                }
                throw new InvalidOperationException("cancel ignored");
            }
            catch (OperationCanceledException) { checks++; }
        }
        Console.WriteLine($"verified\tsimd-boundaries={checks}\tAvx2={Avx2.IsSupported}\tshort/CRLF/UTF8/chunks/cancel");
        foreach (var length in new[] { 1, 16, 31, 32, 33, 64, 256, 4096, 4 * 1024 * 1024 })
        {
            var bytes = Enumerable.Range(0, length).Select(i => i % 4 == 0 ? (byte)13 : i % 4 == 1 ? (byte)10 : (byte)97).ToArray();
            var expected = Scalar(bytes, false); var iterations = Math.Clamp(1000000 / length, 10, 100000);
            for (var warm = 0; warm < 20; warm++) { Require(Wide(bytes, false) == expected); Require(Counters.Baseline(bytes, false) == expected); }
            for (var pair = 1; pair <= 6; pair++)
            {
                if (pair % 2 == 1) { Sample(false, 1); Sample(true, 2); } else { Sample(true, 1); Sample(false, 2); }
                void Sample(bool candidate, int order)
                {
                    Counter count = candidate ? Wide : Counters.Baseline;
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    var allocated = GC.GetAllocatedBytesForCurrentThread(); var begin = Stopwatch.GetTimestamp(); long result = 0;
                    for (var i = 0; i < iterations; i++) result += count(bytes, false);
                    var ms = Stopwatch.GetElapsedTime(begin).TotalMilliseconds / iterations;
                    var memory = (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations;
                    Require(result == (long)expected * iterations);
                    Console.WriteLine(FormattableString.Invariant($"simd-result\t{length}\t{(candidate ? "candidate" : "baseline")}\t{pair}\t{order}\t{iterations}\t{ms:F9}\t{memory}"));
                }
            }
        }
    }
    private static int Scalar(ReadOnlySpan<byte> bytes, bool previous)
    { var count = 0; foreach (var b in bytes) { var cr = b == 13; if (cr || !previous && b == 10) count++; previous = cr; } return count; }
    private static int Wide(ReadOnlySpan<byte> bytes, bool previous)
    {
        if (!Avx2.IsSupported || bytes.Length <= 32) return Counters.Baseline(bytes, previous);
        var count = bytes[0] == 13 || !previous && bytes[0] == 10 ? 1 : 0; var i = 1;
        ref var first = ref MemoryMarshal.GetReference(bytes);
        var cr = Vector256.Create((byte)13); var lf = Vector256.Create((byte)10);
        while (i <= bytes.Length - 32)
        {
            var end = i + Math.Min((bytes.Length - i) / 32, 128) * 32; var counts = Vector256<byte>.Zero;
            for (; i < end; i += 32)
            {
                var current = Vector256.LoadUnsafe(ref first, (nuint)i); var prior = Vector256.LoadUnsafe(ref first, (nuint)(i - 1));
                counts -= Vector256.Equals(current, cr) | Vector256.AndNot(Vector256.Equals(current, lf), Vector256.Equals(prior, cr));
            }
            var sum = Avx2.SumAbsoluteDifferences(counts, Vector256<byte>.Zero).AsUInt64();
            count += (int)(sum.GetElement(0) + sum.GetElement(1) + sum.GetElement(2) + sum.GetElement(3));
        }
        return count + Scalar(bytes[i..], bytes[i - 1] == 13);
    }
    private static void Require(bool value) { if (!value) throw new InvalidOperationException("SIMD result"); }
}

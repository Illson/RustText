using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RustText.Demo.Editor;

internal static class JsonControlExperiments
{
    internal static void Run()
    {
        foreach (var size in new[] { 1, 10, 40 })
        {
            const string row = "{\"a\":123,\"text\":\"abcdefghijklmnopqrstuvwxyz\"},\n";
            var text = "[\n" + string.Concat(Enumerable.Repeat(row, (size * 1024 * 1024 - 10) / row.Length)) + "null\n]";
            var at = text.LastIndexOf("123", StringComparison.Ordinal);
            text = text[..at] + "2" + text[(at + 1)..];
            Console.WriteLine($"fixture\tjson-current-{size}\tutf16={text.Length}\tsha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}");
            var expectedFolds = JsonFoldRanges.Create(text, default).Count;
            if (TextOperations.ValidateJson(text, "probe.json") is not null) throw new InvalidOperationException("invalid fixture");
            for (var pair = 1; pair <= 6; pair++)
            {
                if (pair % 2 == 1) { Sample(false); Sample(true); } else { Sample(true); Sample(false); }
                void Sample(bool validate)
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    var start = Stopwatch.GetTimestamp();
                    var result = validate ? TextOperations.ValidateJson(text, "probe.json") is null ? 1 : 0 : JsonFoldRanges.Create(text, default).Count;
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    if (result != (validate ? 1 : expectedFolds)) throw new InvalidOperationException("current JSON result changed");
                    Console.WriteLine(FormattableString.Invariant($"json-control\t{size}\t{(validate ? "validate" : "fold")}\t{pair}\t{ms:F6}\t{bytes}\t{result}"));
                }
            }
        }
    }
}

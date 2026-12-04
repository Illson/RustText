using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;

internal static class RipgrepReference
{
    internal static async Task<DirectoryOutcome> SearchAsync(DirectoryContract options, CancellationToken token = default,
        Action<IReadOnlyList<DirectoryHit>, string?>? publish = null, bool canonicalizeMixedEndings = false)
    {
        var info = new ProcessStartInfo(options.Ripgrep) { WorkingDirectory = options.Root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in DirectoryPipeline.TraversalArgs(options)) info.ArgumentList.Add(argument);
        foreach (var argument in new[] { "--json", "--line-number", "--line-buffered", "--color", "never" }) info.ArgumentList.Add(argument);
        if (!options.Search.IsRegex) info.ArgumentList.Add("--fixed-strings");
        if (!options.Search.MatchCase) info.ArgumentList.Add("--ignore-case");
        if (options.Search.WholeWord) info.ArgumentList.Add("--word-regexp");
        if (options.EncodingOverride is { } encoding)
        {
            info.ArgumentList.Add("--encoding");
            info.ArgumentList.Add(encoding switch { TextEncodingKind.Windows1251 => "windows-1251", TextEncodingKind.Utf16LittleEndian => "utf-16le", TextEncodingKind.Utf16BigEndian => "utf-16be", _ => "utf-8" });
        }
        info.ArgumentList.Add("-e"); info.ArgumentList.Add(options.Search.Pattern); info.ArgumentList.Add(".");
        using var process = Process.Start(info) ?? throw new IOException("Cannot start pinned rg reference");
        options.ProcessHook?.Invoke(process, "start");
        var messages = new List<string>(); long errors = 0, files = 0, bytes = 0, matches = 0, batches = 0;
        var retained = new List<DirectoryHit>(); var batch = new List<DirectoryHit>(32); ulong sum = 0, xor = 0;
        var decoded = new Dictionary<string, string>();
        var fileHashes = new Dictionary<string, (long Matches, ulong Sum, ulong Xor)>();
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var stderr = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            { Interlocked.Increment(ref errors); if (messages.Count < 20) messages.Add(line.Length <= 256 ? line : line[..256]); }
        });
        try
        {
            while (await process.StandardOutput.ReadLineAsync(token) is { } json)
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement; var type = root.GetProperty("type").GetString(); var data = root.GetProperty("data");
                if (type == "end")
                {
                    files++; if (data.TryGetProperty("stats", out var stats)) bytes += stats.GetProperty("bytes_searched").GetInt64();
                    var endPath = data.GetProperty("path").GetProperty("text").GetString()!.Replace('\\', '/');
                    if (endPath.StartsWith("./", StringComparison.Ordinal)) endPath = endPath[2..];
                    fileHashes.Remove(endPath, out var retract);
                    if (data.TryGetProperty("binary_offset", out var binary) && binary.ValueKind == JsonValueKind.Number)
                    {
                        matches -= retract.Matches; sum -= retract.Sum; xor ^= retract.Xor;
                        retained.RemoveAll(hit => hit.Path == endPath); batch.RemoveAll(hit => hit.Path == endPath); publish?.Invoke([], endPath);
                    }
                    continue;
                }
                if (type != "match") continue;
                var relative = data.GetProperty("path").GetProperty("text").GetString()!.Replace('\\', '/');
                if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
                var lineText = data.GetProperty("lines").GetProperty("text").GetString()!;
                var utf8 = Encoding.UTF8.GetBytes(lineText);
                foreach (var submatch in data.GetProperty("submatches").EnumerateArray())
                {
                    var from = submatch.GetProperty("start").GetInt32(); var to = submatch.GetProperty("end").GetInt32();
                    var start = Encoding.UTF8.GetCharCount(utf8.AsSpan(0, from));
                    var length = Encoding.UTF8.GetCharCount(utf8.AsSpan(from, to - from));
                    var number = data.GetProperty("line_number").GetInt64(); var text = lineText.TrimEnd('\r', '\n');
                    if (canonicalizeMixedEndings)
                    {
                        if (!decoded.TryGetValue(relative, out var whole))
                        {
                            var fileBytes = File.ReadAllBytes(Path.Combine(options.Root, relative));
                            whole = DocumentFiles.DecodeText(fileBytes, options.EncodingOverride ?? DocumentFiles.EncodingFromPreamble(fileBytes));
                            decoded[relative] = whole;
                        }
                        (number, start, text) = LogicalRange(whole, number, start);
                    }
                    var hit = new DirectoryHit(relative, number, start, length, text.Length <= 160 ? text : text[..160], LogDataReader.SearchLineDigest(text), default, default);
                    var fingerprint = DirectoryPipeline.Fingerprint(hit); matches++; sum += fingerprint; xor ^= fingerprint;
                    var prior = fileHashes.GetValueOrDefault(relative); fileHashes[relative] = (prior.Matches + 1, prior.Sum + fingerprint, prior.Xor ^ fingerprint);
                    if (retained.Count < options.RetainedResults) retained.Add(hit);
                    if (matches == 1) { publish?.Invoke([hit], null); batches++; }
                    else { batch.Add(hit); if (batch.Count == 32) { publish?.Invoke(batch.ToArray(), null); batches++; batch.Clear(); } }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None); await stderr;
            options.ProcessHook?.Invoke(process, "end");
        }
        if (batch.Count > 0) { publish?.Invoke(batch.ToArray(), null); batches++; }
        if (process.ExitCode > 1 && !token.IsCancellationRequested) errors++;
        return new(matches, files, bytes, batches, 0, 0, token.IsCancellationRequested, errors > 0, errors, 0, 0, sum, xor, retained.ToArray(), messages.ToArray());
    }
    private static (long Line, int Start, string Text) LogicalRange(string source, long lfNumber, int localStart)
    {
        var offset = 0;
        for (long line = 1; line < lfNumber; line++) { var end = source.IndexOf('\n', offset); if (end < 0) throw new InvalidDataException("rg line"); offset = end + 1; }
        var absolute = offset + localStart; long logical = 1; var logicalStart = 0;
        for (var i = 0; i < absolute; i++)
        {
            if (source[i] == '\r') { if (i + 1 < absolute && source[i + 1] == '\n') i++; logical++; logicalStart = i + 1; }
            else if (source[i] == '\n') { logical++; logicalStart = i + 1; }
        }
        var logicalEnd = source.IndexOfAny(['\r', '\n'], logicalStart); if (logicalEnd < 0) logicalEnd = source.Length;
        return (logical, absolute - logicalStart, source[logicalStart..logicalEnd]);
    }
}

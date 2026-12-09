using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;

internal sealed record DirectoryContract(string Root, string Ripgrep, SearchOptions Search,
    TextEncodingKind? EncodingOverride = null, bool Hidden = false, string[]? Globs = null,
    int Workers = 4, int QueueCapacity = 64, int RetainedResults = 1000, int MaximumLineCharacters = 1024 * 1024,
    int MaximumMatchesPerLine = 4096,
    Action<string, string>? Hook = null, Action<Process, string>? ProcessHook = null);
internal sealed record DirectoryHit(string Path, long Line, int Start, int Length, string Preview, string Digest, Witness Witness, TextEncodingKind Encoding);
internal readonly record struct Witness(long Length, DateTime Modified, string Sample);
internal sealed record DirectoryOutcome(long Matches, long Files, long Bytes, long Batches, int MaximumPaths, int MaximumResults,
    bool Canceled, bool Partial, long Errors, long LongLines, long BinaryFiles, ulong Sum, ulong Xor, DirectoryHit[] Hits, string[] Messages);

internal static class DirectoryPipeline
{
    private sealed record Event(DirectoryHit? Hit = null, string? InvalidPath = null, long Retract = 0, string? Message = null, ulong RetractSum = 0, ulong RetractXor = 0);
    internal static async Task<DirectoryOutcome> SearchAsync(DirectoryContract options, CancellationToken cancellationToken = default,
        Action<IReadOnlyList<DirectoryHit>, string?>? publishBatch = null)
    {
        if (options.Workers is < 1 or > 16 || options.QueueCapacity is < 1 or > 1024 || options.RetainedResults is < 0 or > 10000
            || options.MaximumLineCharacters is < 1 or > 1024 * 1024 || options.MaximumMatchesPerLine is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(options));
        var root = Path.GetFullPath(options.Root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var rootPrefix = RootPrefix(root);
        var matcher = Matcher(options.Search);
        var paths = Channel.CreateBounded<string>(new BoundedChannelOptions(options.QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true });
        var events = Channel.CreateBounded<Event>(new BoundedChannelOptions(options.QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        long files = 0, bytes = 0, errors = 0, longLines = 0, binaries = 0;
        var maximumPaths = 0; var maximumResults = 0;
        var producer = Task.Run(async () =>
        {
            try
            {
                await RgFiles(root, options, async path =>
                {
                    await paths.Writer.WriteAsync(path, cancellationToken);
                    Max(ref maximumPaths, paths.Reader.Count);
                }, message => { Interlocked.Increment(ref errors); events.Writer.TryWrite(new(Message: message)); }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { Interlocked.Increment(ref errors); events.Writer.TryWrite(new(Message: error.Message)); }
            finally { paths.Writer.TryComplete(); }
        }, CancellationToken.None);
        var workers = Enumerable.Range(0, options.Workers).Select(_ => Task.Run(async () =>
        {
            try
            {
                await foreach (var relative in paths.Reader.ReadAllAsync(cancellationToken))
                {
                    long produced = 0;
                    ulong producedSum = 0, producedXor = 0;
                    try
                    {
                        var path = ResolveInsideRoot(rootPrefix, relative);
                        options.Hook?.Invoke(relative, "before-open");
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
                        var witnessed = Capture(file);
                        options.Hook?.Invoke(relative, "opened");
                        var prefix = new byte[3]; var prefixLength = (int)Math.Min(prefix.Length, witnessed.Length);
                        file.Position = 0; file.ReadExactly(prefix.AsSpan(0, prefixLength));
                        var encoding = options.EncodingOverride ?? DocumentFiles.EncodingFromPreamble(prefix.AsSpan(0, prefixLength));
                        file.Position = DocumentFiles.PreambleLength(prefix.AsSpan(0, prefixLength), encoding);
                        using var limited = new LimitedInput(file, witnessed.Length);
                        using var reader = new StreamReader(limited, DocumentFiles.GetEncoding(encoding), false, 8192, leaveOpen: true);
                        var buffer = new char[8192]; var line = new StringBuilder();
                        long number = 1; var previousCr = false; var skip = false; var binary = false;
                        while (reader.Read(buffer, 0, buffer.Length) is var read && read > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            for (var i = 0; i < read; i++)
                            {
                                var ch = buffer[i];
                                if (ch == '\0') { binary = true; break; }
                                if (previousCr && ch == '\n') { previousCr = false; continue; }
                                previousCr = ch == '\r';
                                if (ch is '\r' or '\n')
                                {
                                    if (!skip) await MatchLine(line.ToString(), number);
                                    else Interlocked.Increment(ref longLines);
                                    number++; line.Clear(); skip = false; continue;
                                }
                                if (!skip)
                                {
                                    if (line.Length == options.MaximumLineCharacters) { skip = true; line.Clear(); }
                                    else line.Append(ch);
                                }
                            }
                            if (binary) break;
                        }
                        if (binary)
                        {
                            Interlocked.Increment(ref binaries);
                            if (produced > 0) await Emit(new(InvalidPath: relative, Retract: produced, RetractSum: producedSum, RetractXor: producedXor));
                        }
                        else
                        {
                            if (skip) Interlocked.Increment(ref longLines);
                            else if (line.Length > 0) await MatchLine(line.ToString(), number);
                            options.Hook?.Invoke(relative, "scanned");
                            using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            if (Capture(file) != witnessed || Capture(current) != witnessed)
                            {
                                Interlocked.Increment(ref errors);
                                await Emit(new(InvalidPath: relative, Retract: produced, Message: $"changed: {relative}", RetractSum: producedSum, RetractXor: producedXor));
                            }
                        }
                        Interlocked.Increment(ref files); Interlocked.Add(ref bytes, witnessed.Length);

                        async ValueTask MatchLine(string text, long lineNumber)
                        {
                            var found = new List<(int Start, int Length)>();
                            // Bound per-line match storage, then leave the ref-struct enumeration before await.
                            foreach (var match in matcher.Enumerate(text))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                found.Add((match.Index, match.Length));
                                if (found.Count == options.MaximumMatchesPerLine)
                                { Interlocked.Increment(ref errors); break; }
                            }
                            await Flush();
                            async ValueTask Flush()
                            {
                                if (found.Count == 0) return;
                                var digest = LogDataReader.SearchLineDigest(text);
                                foreach (var match in found)
                                {
                                    var hit = new DirectoryHit(relative, lineNumber, match.Start, match.Length, Preview(text, match.Start), digest, witnessed, encoding);
                                    await Emit(new(hit));
                                    var fingerprint = Fingerprint(hit); producedSum += fingerprint; producedXor ^= fingerprint;
                                    produced++;
                                }
                                found.Clear();
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException or RegexMatchTimeoutException)
                    {
                        Interlocked.Increment(ref errors);
                        await Emit(new(InvalidPath: relative, Retract: produced, Message: $"{relative}: {error.GetType().Name}", RetractSum: producedSum, RetractXor: producedXor));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            async ValueTask Emit(Event item)
            {
                await events.Writer.WriteAsync(item, cancellationToken);
                Max(ref maximumResults, events.Reader.Count);
            }
        }, CancellationToken.None)).ToArray();
        var completion = Task.Run(async () => { try { await producer; await Task.WhenAll(workers); } finally { events.Writer.TryComplete(); } });
        var retained = new List<DirectoryHit>(options.RetainedResults);
        var batch = new List<DirectoryHit>(32); var messages = new List<string>();
        long matches = 0, batches = 0; ulong sum = 0, xor = 0;
        await foreach (var item in events.Reader.ReadAllAsync(CancellationToken.None))
        {
            if (item.Message is not null && messages.Count < 20) messages.Add(item.Message.Length <= 256 ? item.Message : item.Message[..256]);
            if (item.InvalidPath is not null)
            {
                matches -= item.Retract;
                sum -= item.RetractSum; xor ^= item.RetractXor;
                retained.RemoveAll(hit => hit.Path == item.InvalidPath);
                batch.RemoveAll(hit => hit.Path == item.InvalidPath);
                publishBatch?.Invoke([], item.InvalidPath); batches++;
            }
            if (item.Hit is { } hit)
            {
                matches++;
                var fingerprint = Fingerprint(hit);
                sum += fingerprint; xor ^= fingerprint;
                if (retained.Count < options.RetainedResults) retained.Add(hit);
                if (matches == 1) { publishBatch?.Invoke([hit], null); batches++; continue; }
                batch.Add(hit);
                if (batch.Count == 32) { publishBatch?.Invoke(batch.ToArray(), null); batches++; batch.Clear(); }
            }
        }
        await completion;
        if (batch.Count > 0) { publishBatch?.Invoke(batch.ToArray(), null); batches++; }
        return new(matches, files, bytes, batches, maximumPaths, maximumResults, cancellationToken.IsCancellationRequested,
            errors > 0 || longLines > 0, errors, longLines, binaries, sum, xor, retained.ToArray(), messages.ToArray());
    }

    internal static async Task RgFiles(string root, DirectoryContract options, Func<string, ValueTask> accept,
        Action<string> error, CancellationToken token)
    {
        var info = new ProcessStartInfo(options.Ripgrep) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in TraversalArgs(options)) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--files"); info.ArgumentList.Add("--null"); info.ArgumentList.Add("--line-buffered"); info.ArgumentList.Add(".");
        using var process = Process.Start(info) ?? throw new IOException("Cannot start pinned rg");
        options.ProcessHook?.Invoke(process, "start");
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var stderr = Task.Run(async () => { while (await process.StandardError.ReadLineAsync() is { } line) error(line); });
        var buffer = new byte[4096]; var path = new List<byte>(256);
        try
        {
            while (await process.StandardOutput.BaseStream.ReadAsync(buffer, token) is var count && count > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] != 0) { if (path.Count >= 65536) throw new IOException("path limit"); path.Add(buffer[i]); continue; }
                    var relative = Encoding.UTF8.GetString(path.ToArray()).Replace('\\', '/');
                    if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
                    await accept(relative); path.Clear();
                }
            }
            await process.WaitForExitAsync(CancellationToken.None); await stderr;
            if (process.ExitCode > 1 && !token.IsCancellationRequested) error($"rg traversal exit {process.ExitCode}");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); }
            await stderr;
            options.ProcessHook?.Invoke(process, "end");
        }
    }
    internal static IEnumerable<string> TraversalArgs(DirectoryContract options)
    {
        yield return "--no-config"; yield return "--no-require-git"; yield return "--no-ignore-parent"; yield return "--no-ignore-global";
        yield return "--path-separator"; yield return "/";
        if (options.Hidden) yield return "--hidden";
        foreach (var glob in options.Globs ?? []) { yield return "--glob"; yield return glob; }
    }
    internal static TextMatcher Matcher(SearchOptions options)
    {
        if (!options.IsRegex && options.MatchCase && !options.WholeWord) return new(options);
        var baseline = TextOperations.BuildRegex(options, multiline: false);
        return new(options, new Regex(baseline.ToString(), baseline.Options, TimeSpan.FromMilliseconds(50)), multiline: false);
    }
    internal static bool Revalidate(string root, DirectoryHit hit)
    {
        try
        {
            var path = ResolveInsideRoot(RootPrefix(Path.GetFullPath(root)), hit.Path);
            using var file = File.OpenRead(path);
            var prefix = new byte[3]; var count = file.Read(prefix);
            file.Position = DocumentFiles.PreambleLength(prefix.AsSpan(0, count), hit.Encoding);
            using var reader = new StreamReader(file, DocumentFiles.GetEncoding(hit.Encoding), false, 8192);
            for (long line = 1; reader.ReadLine() is { } text; line++)
                if (line == hit.Line) return hit.Start >= 0 && hit.Start + hit.Length <= text.Length && LogDataReader.SearchLineDigest(text) == hit.Digest;
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException) { return false; }
    }

    private static string RootPrefix(string root) =>
        Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;

    private static string ResolveInsideRoot(string rootPrefix, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(rootPrefix, relative));
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Provider escaped root");
        return path;
    }

    internal static ulong Fingerprint(DirectoryHit hit)
    {
        var bytes = Encoding.UTF8.GetBytes($"{hit.Path}\0{hit.Line}\0{hit.Start}\0{hit.Length}");
        ulong hash = 14695981039346656037; foreach (var b in bytes) hash = (hash ^ b) * 1099511628211; return hash;
    }
    private static Witness Capture(FileStream file)
    {
        var position = file.Position; var length = file.Length;
        var count = (int)Math.Min(length, 256); var sample = new byte[count * 2];
        try { file.Position = 0; file.ReadExactly(sample.AsSpan(0, count)); file.Position = length - count; file.ReadExactly(sample.AsSpan(count)); }
        finally { file.Position = position; }
        return new(length, File.GetLastWriteTimeUtc(file.SafeFileHandle), Convert.ToHexString(SHA256.HashData(sample)));
    }
    private static string Preview(string line, int match)
    {
        if (line.Length <= 160) return line;
        var start = Math.Max(0, match - 40); var prefix = start > 0 ? "…" : "";
        var end = Math.Min(line.Length, start + 160 - prefix.Length); var suffix = end < line.Length ? "…" : "";
        return prefix + line.Substring(start, end - start - suffix.Length) + suffix;
    }
    private static void Max(ref int current, int value) { int old; do { old = Volatile.Read(ref current); if (old >= value) return; } while (Interlocked.CompareExchange(ref current, value, old) != old); }
    private sealed class LimitedInput(Stream stream, long length) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) => stream.Position >= length ? 0 : stream.Read(buffer[..(int)Math.Min(buffer.Length, length - stream.Position)]);
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => length; public override long Position { get => stream.Position; set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

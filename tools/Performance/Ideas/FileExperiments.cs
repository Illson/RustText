using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;
using RustText.Demo;

// Isolated prototype. It uses the product's locking/replacement protocol, never user files.
internal static class FileExperiments
{
    private sealed record Decoded(Rope<char> Text, TextEncodingKind Encoding, ImmutableArray<LineEndingKind> Endings, FileStamp Stamp);

    internal static void Verify(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "input.txt");
        var checks = 0;
        foreach (var encoding in Enum.GetValues<TextEncodingKind>())
        foreach (var ending in Enum.GetValues<LineEndingKind>())
        foreach (var boundary in new[] { 0, 1, 6, 7, 8, 14, 15, 16, 30, 31, 32, 32766, 32767, 32768 })
        {
            var text = new string('a', boundary) + (encoding == TextEncodingKind.Windows1251 ? "Кириллица" : "Кириллица🙂e\u0301漢字") + "\r\nlast\r\r\n\n";
            ImmutableArray<LineEndingKind> map = [LineEndingKind.Cr, LineEndingKind.Lf, LineEndingKind.CrLf, LineEndingKind.Lf];
            foreach (var endings in new[] { default(ImmutableArray<LineEndingKind>), map })
            {
                var expected = DocumentFiles.Encode(text, encoding, ending, endings);
                using var output = new MemoryStream();
                WriteEncoded(new TextDocument(text).CreateSnapshot(), output, encoding, ending, endings, default, 8);
                Require(output.ToArray().AsSpan().SequenceEqual(expected), "encoded bytes");
                File.WriteAllBytes(path, expected);
                var baseline = DocumentFiles.ReadAsync(path, encoding).GetAwaiter().GetResult();
                var streamed = Read(path, encoding, default, block: 7);
                Require(streamed.Text.ToString() == baseline.Text && streamed.Endings.SequenceEqual(baseline.OriginalLineEndings)
                    && streamed.Stamp == baseline.Stamp, "stream decode/map/stamp");
                checks += 2;
            }
        }
        foreach (var (bytes, encoding) in new (byte[], TextEncodingKind)[]
            { ([0xf0, 0x9f], TextEncodingKind.Utf8), ([65], TextEncodingKind.Utf16LittleEndian), ([97, 0, 0, 0], TextEncodingKind.Utf16LittleEndian), ([0], TextEncodingKind.Utf8) })
        {
            File.WriteAllBytes(path, bytes);
            ExpectFailure(() => Read(path, encoding, default, block: 1));
            checks++;
        }
        File.WriteAllText(path, "before");
        var stamp = DocumentFiles.GetStampAsync(path).GetAwaiter().GetResult();
        ExpectFailure(() => Read(path, null, default, beforeVerify: () =>
        {
            File.WriteAllText(path, "after!");
            File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
        }));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            ExpectFailure(() => Read(path, null, canceled.Token));
            ExpectFailure(() => Save(path, new TextDocument("new").CreateSnapshot(), TextEncodingKind.Utf8,
                LineEndingKind.Lf, DocumentFiles.GetStampAsync(path).GetAwaiter().GetResult(), default, canceled.Token));
        }
        File.WriteAllText(path, "original");
        stamp = DocumentFiles.GetStampAsync(path).GetAwaiter().GetResult();
        ExpectFailure(() => Save(path, new TextDocument("new").CreateSnapshot(), TextEncodingKind.Utf8, LineEndingKind.Lf,
            stamp, default, default, injectedWrite: stream => { stream.WriteByte(1); throw new IOException("injected partial write/disk error"); }));
        Require(File.ReadAllText(path) == "original", "partial write changed destination");
        File.WriteAllText(path, "external");
        File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
        ExpectFailure(() => Save(path, new TextDocument("new").CreateSnapshot(), TextEncodingKind.Utf8,
            LineEndingKind.Lf, stamp, default, default));
        Require(File.ReadAllText(path) == "external", "version conflict changed destination");
        File.WriteAllText(path, "initial");
        long observed = -1;
        ExpectFailure(() => Read(path, null, default, afterFirstRead: () => File.AppendAllText(path, new string('x', 65536)),
            observeBytes: count => observed = count));
        Require(observed == 7, "read followed growth beyond the captured length");
        File.WriteAllText(path, "initial");
        observed = -1;
        ExpectFailure(() => Read(path, null, default, afterCapture: () => File.AppendAllText(path, new string('x', 65536)),
            observeBytes: count => observed = count));
        Require(observed == 7, "growth before decoder changed captured read limit");
        using (var duringRead = new CancellationTokenSource())
        {
            ExpectFailure(() => Read(path, null, duringRead.Token, afterFirstRead: duringRead.Cancel));
        }
        File.WriteAllText(path, "initial");
        long verifiedBytes = -1;
        ExpectFailure(() => Read(path, null, default,
            afterVerifyRead: () => File.AppendAllText(path, new string('x', 65536)),
            observeVerifyBytes: count => verifiedBytes = count));
        Require(verifiedBytes == 7, "verification followed growth beyond captured length");
        var newPath = Path.Combine(directory, "canceled-new.txt");
        using (var duringFlush = new CancellationTokenSource())
        {
            ExpectFailure(() => Save(newPath, new TextDocument("new").CreateSnapshot(), TextEncodingKind.Utf8,
                LineEndingKind.Lf, null, default, duringFlush.Token,
                injectedWrite: stream => { stream.WriteByte(1); duringFlush.Cancel(); }));
            Require(!File.Exists(newPath), "canceled new save was published");
        }
        Require(!Directory.EnumerateFiles(directory, ".rusttext-lab-*").Any(), "temporary files leaked");
        Console.WriteLine($"verified\tfile-stream={checks + 10}\tall-encodings/eol/boundaries/cancel/partial-write/conflict/growth-bound");
    }

    internal static void MeasureOne(string[] args)
    {
        // --io-one <fixture> <destination> <baseline|candidate> <open|save>
        if (args.Length != 5) throw new ArgumentException("--io-one fixture destination variant operation");
        var source = args[1]; var destination = args[2]; var candidate = args[3] == "candidate";
        TextDocument? document = null; FileStamp? expected = null;
        if (args[4] == "save")
        {
            document = new TextDocument(File.ReadAllText(source));
            document.Replace(0, 1, "b");
            File.Copy(source, destination, overwrite: true);
            expected = DocumentFiles.GetStampAsync(destination).GetAwaiter().GetResult();
        }
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        long length;
        object? opened = null;
        if (args[4] == "open")
        {
            if (candidate) { var value = Read(source, null, default); opened = value; length = value.Text.Length; }
            else { var value = RustText.Demo.Editor.OpenedFileText.ReadAsync(source, null, default).GetAwaiter().GetResult(); opened = value; length = value.Length; }
        }
        else
        {
            var stamp = candidate ? Save(destination, document!.CreateSnapshot(), TextEncodingKind.Utf8, LineEndingKind.Lf,
                    expected, default, default)
                : DocumentFiles.SaveAsync(destination, document!.Text, TextEncodingKind.Utf8, LineEndingKind.Lf, expected).GetAwaiter().GetResult();
            length = stamp.Length;
        }
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var privateBytes = process.PrivateMemorySize64;
        var peakWorkingSet = process.PeakWorkingSet64;
        using var verification = File.OpenRead(args[4] == "save" ? destination : source);
        var hash = Convert.ToHexString(SHA256.HashData(verification));
        Console.WriteLine(FormattableString.Invariant($"io-result\t{args[4]}\t{args[3]}\t{ms:F6}\t{bytes}\t{privateBytes}\t{peakWorkingSet}\t{length}\t{hash}"));
        GC.KeepAlive(document);
        GC.KeepAlive(opened);
    }

    private static Decoded Read(string path, TextEncodingKind? requested, CancellationToken token, int block = 32768,
        Action? beforeVerify = null, Action? afterFirstRead = null, Action<long>? observeBytes = null, Action? afterCapture = null,
        Action? afterVerifyRead = null, Action<long>? observeVerifyBytes = null)
    {
        token.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        var length = file.Length;
        if (length > DocumentFiles.MaximumDocumentBytes) throw new IOException("document limit");
        var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        afterCapture?.Invoke();
        Span<byte> prefix = stackalloc byte[3];
        var prefixCount = (int)Math.Min(length, prefix.Length);
        file.ReadExactly(prefix[..prefixCount]);
        var encoding = requested ?? DocumentFiles.EncodingFromPreamble(prefix[..prefixCount]);
        var skip = DocumentFiles.PreambleLength(prefix[..prefixCount], encoding);
        file.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new HashInput(file, hash, length, Math.Max(1, block), afterFirstRead);
        if (skip > 0) input.ReadExactly(prefix[..skip]);
        using var reader = new StreamReader(input, DocumentFiles.GetEncoding(encoding), false, 16384, leaveOpen: true);
        var rope = new Rope<char>();
        var endings = ImmutableArray.CreateBuilder<LineEndingKind>();
        var buffer = ArrayPool<char>.Shared.Rent(block);
        var previousCr = false;
        try
        {
            while (reader.ReadBlock(buffer, 0, block) is var count && count > 0)
            {
                token.ThrowIfCancellationRequested();
                var data = buffer.AsSpan(0, count);
                var remaining = data;
                if (previousCr && remaining[0] == '\n')
                {
                    endings[^1] = LineEndingKind.CrLf;
                    remaining = remaining[1..];
                }
                previousCr = data[^1] == '\r';
                var output = data;
                while (remaining.IndexOfAny('\r', '\n', '\0') is var index && index >= 0)
                {
                    var delimiter = remaining[index..];
                    if (delimiter[0] == '\0') throw new InvalidDataException("NUL");
                    var kind = delimiter[0] == '\n' ? LineEndingKind.Lf
                        : delimiter is ['\r', '\n', ..] ? LineEndingKind.CrLf : LineEndingKind.Cr;
                    endings.Add(kind);
                    remaining[..index].CopyTo(output); output[index] = '\n';
                    output = output[(index + 1)..];
                    remaining = delimiter[(kind == LineEndingKind.CrLf ? 2 : 1)..];
                }
                remaining.CopyTo(output);
                rope.AddRange(buffer, 0, data.Length - output.Length + remaining.Length);
            }
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("encoding", ex); }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
        var stamp = new FileStamp(length, modified, Convert.ToHexString(hash.GetHashAndReset()));
        observeBytes?.Invoke(input.BytesRead);
        beforeVerify?.Invoke();
        if (file.Length != length || File.GetLastWriteTimeUtc(file.SafeFileHandle) != modified)
            throw new IOException("changed before verification");
        file.Position = 0;
        using var verificationHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var verificationBuffer = ArrayPool<byte>.Shared.Rent(65536);
        var remainingBytes = length;
        try
        {
            var first = true;
            while (remainingBytes > 0)
            {
                token.ThrowIfCancellationRequested();
                var count = file.Read(verificationBuffer.AsSpan(0, (int)Math.Min(remainingBytes, verificationBuffer.Length)));
                if (count == 0) throw new EndOfStreamException("short verification read");
                verificationHash.AppendData(verificationBuffer.AsSpan(0, count)); remainingBytes -= count;
                if (first) { first = false; afterVerifyRead?.Invoke(); }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(verificationBuffer, clearArray: true); }
        observeVerifyBytes?.Invoke(length - remainingBytes);
        var verified = new FileStamp(length, modified, Convert.ToHexString(verificationHash.GetHashAndReset()));
        if (verified != stamp || file.Length != length || File.GetLastWriteTimeUtc(file.SafeFileHandle) != modified)
            throw new IOException("changed during read");
        token.ThrowIfCancellationRequested();
        return new(rope, encoding, endings.ToImmutable(), stamp);
    }

    private static FileStamp Save(string path, ITextSource snapshot, TextEncodingKind encoding, LineEndingKind ending,
        FileStamp? expected, ImmutableArray<LineEndingKind> map, CancellationToken token, Action<Stream>? injectedWrite = null)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var staged = Path.Combine(Path.GetDirectoryName(path)!, $".rusttext-lab-{Guid.NewGuid():N}.tmp");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length;
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                using var hashed = new HashOutput(output, hash);
                if (injectedWrite is not null) injectedWrite(hashed);
                else WriteEncoded(snapshot, hashed, encoding, ending, map, token);
                output.Flush(flushToDisk: true);
                length = output.Length;
            }
            token.ThrowIfCancellationRequested();
            var stamp = new FileStamp(length, File.GetLastWriteTimeUtc(staged), Convert.ToHexString(hash.GetHashAndReset()));
            token.ThrowIfCancellationRequested();
            if (expected is null) File.Move(staged, path, overwrite: false);
            else
            {
                using var publishLock = DocumentFiles.AcquireSaveLock(path);
                using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.RandomAccess);
                var current = FileStamp.CaptureAsync(guard, token).GetAwaiter().GetResult();
                if (current != expected) throw new IOException("version conflict");
                token.ThrowIfCancellationRequested();
                DocumentFiles.PublishReplacement(staged, path, backup =>
                {
                    using var previous = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    return previous.Length == current.Length && File.GetLastWriteTimeUtc(previous.SafeFileHandle) == current.LastWriteUtc
                        && Convert.ToHexString(SHA256.HashData(previous)) == current.Sha256;
                }, ignoreMetadataErrors: true);
            }
            return stamp;
        }
        finally { File.Delete(staged); }
    }

    private static void WriteEncoded(ITextSource snapshot, Stream output, TextEncodingKind kind, LineEndingKind ending,
        ImmutableArray<LineEndingKind> map, CancellationToken token, int block = 32768)
    {
        var encoding = DocumentFiles.GetEncoding(kind);
        var preamble = kind switch
        {
            TextEncodingKind.Utf8Bom => new byte[] { 0xef, 0xbb, 0xbf },
            TextEncodingKind.Utf16LittleEndian => new byte[] { 0xff, 0xfe },
            TextEncodingKind.Utf16BigEndian => new byte[] { 0xfe, 0xff }, _ => []
        };
        output.Write(preamble);
        var encoder = encoding.GetEncoder();
        using var reader = snapshot.CreateReader();
        var input = ArrayPool<char>.Shared.Rent(block);
        var chars = ArrayPool<char>.Shared.Rent(block * 2 + 2);
        var bytes = ArrayPool<byte>.Shared.Rent(encoding.GetMaxByteCount(chars.Length));
        var previousInputCr = false; var previousOutputCr = false; var mapIndex = 0;
        try
        {
            while (true)
            {
                var count = reader.ReadBlock(input, 0, block);
                token.ThrowIfCancellationRequested();
                if (!previousInputCr && map.IsDefaultOrEmpty && ending is LineEndingKind.Lf or LineEndingKind.Mixed
                    && input.AsSpan(0, count).IndexOf('\r') < 0)
                {
                    encoder.Convert(input.AsSpan(0, count), bytes, flush: count == 0, out var consumed, out var encoded, out var finished);
                    if (consumed != count || count == 0 && !finished) throw new InvalidOperationException("encoder buffer");
                    output.Write(bytes.AsSpan(0, encoded));
                    if (count == 0) break;
                    continue;
                }
                var written = 0;
                for (var index = 0; index < count; index++)
                {
                    var ch = input[index];
                    if (previousInputCr && ch == '\n') { previousInputCr = false; continue; }
                    previousInputCr = ch == '\r';
                    if (ch is not ('\r' or '\n')) { chars[written++] = ch; previousOutputCr = false; continue; }
                    var eol = !map.IsDefaultOrEmpty && mapIndex < map.Length ? map[mapIndex] : ending;
                    mapIndex++;
                    if (eol is LineEndingKind.Cr or LineEndingKind.CrLf) chars[written++] = '\r';
                    else if (!map.IsDefaultOrEmpty && previousOutputCr) chars[written++] = '\r';
                    if (eol != LineEndingKind.Cr) chars[written++] = '\n';
                    previousOutputCr = eol == LineEndingKind.Cr;
                }
                encoder.Convert(chars.AsSpan(0, written), bytes, flush: count == 0, out var used, out var byteCount, out var complete);
                if (used != written || count == 0 && !complete) throw new InvalidOperationException("encoder buffer");
                output.Write(bytes.AsSpan(0, byteCount));
                if (count == 0) break;
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(input, clearArray: true);
            ArrayPool<char>.Shared.Return(chars, clearArray: true);
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    private sealed class HashInput(Stream stream, IncrementalHash hash, long capturedLength, int maximumRead, Action? afterFirstRead) : Stream
    {
        private long _remaining = capturedLength;
        private bool _first = true;
        public long BytesRead { get; private set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_remaining == 0) return 0;
            var count = stream.Read(buffer[..(int)Math.Min(_remaining, Math.Min(buffer.Length, maximumRead))]);
            _remaining -= count; BytesRead += count;
            hash.AppendData(buffer[..count]);
            if (_first && count > 0) { _first = false; afterFirstRead?.Invoke(); }
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private sealed class HashOutput(Stream stream, IncrementalHash hash) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) { stream.Write(buffer); hash.AppendData(buffer); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => throw new NotSupportedException(); }
        public override void Flush() => stream.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    private static void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }
    private static void ExpectFailure(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected I/O/cancellation failure");
    }
}

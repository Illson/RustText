using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace RustText.Demo;

public enum TextEncodingKind { Utf8, Utf8Bom, Utf16LittleEndian, Utf16BigEndian, Windows1251 }
public enum LineEndingKind : byte { Lf, CrLf, Cr, Mixed }

public sealed record FileStamp(long Length, DateTime LastWriteUtc, string Sha256)
{
    public static async Task<FileStamp> CaptureAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = DocumentFiles.OpenForRead(path);
        return await CaptureAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<FileStamp> CaptureAsync(FileStream stream, CancellationToken cancellationToken, Action? reportProgress = null)
    {
        var length = stream.Length;
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        stream.Position = 0;
        var hash = Convert.ToHexString(reportProgress is null
            ? await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)
            : await HashWithProgressAsync(stream, cancellationToken, reportProgress).ConfigureAwait(false));
        return new(length, modified, hash);
    }

    private static async Task<byte[]> HashWithProgressAsync(FileStream stream, CancellationToken token, Action reportProgress)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            hash.AppendData(buffer.AsSpan(0, read));
            reportProgress();
        }
        return hash.GetHashAndReset();
    }
}

public sealed record LoadedDocument(string Text, TextEncodingKind Encoding, LineEndingKind LineEnding, ImmutableArray<LineEndingKind> OriginalLineEndings, FileStamp Stamp)
{
    internal bool MatchesAutoDetection { get; init; }
}

public static class DocumentFiles
{
    public const long MaximumDocumentBytes = 50L * 1024 * 1024;
    static DocumentFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static string DecodeText(byte[] bytes, TextEncodingKind encoding) => Decode(bytes, encoding).Text;

    internal static (string Text, TextEncodingKind Encoding, LineEndingKind Ending, ImmutableArray<LineEndingKind> Endings)
        DecodeSnapshot(byte[] bytes, TextEncodingKind encoding)
    {
        var (decoded, encodingUsed) = Decode(bytes, encoding);
        var (text, endings, style) = NormalizeNewlines(decoded);
        return (text, encodingUsed, style, endings);
    }

    public static Task<FileStamp> GetStampAsync(string path, CancellationToken cancellationToken = default) =>
        FileStamp.CaptureAsync(Path.GetFullPath(path), cancellationToken);

    public static async Task<LoadedDocument> ReadAsync(string path, TextEncodingKind? encoding = null, CancellationToken cancellationToken = default) =>
        (await ReadSnapshotAsync(path, encoding, decodedStamp: null, cancellationToken).ConfigureAwait(false))!;

    internal static async Task<string> ReadPreviewAsync(Stream stream, TextEncodingKind? encoding, CancellationToken token,
        bool strict = true)
    {
        const int byteLimit = 4096;
        var bytes = new byte[byteLimit + 1];
        var read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        var truncated = read > byteLimit;
        var prefix = bytes.AsSpan(0, Math.Min(read, byteLimit));
        var kind = encoding ?? EncodingFromPreamble(prefix);
        Span<char> decoded = stackalloc char[byteLimit];
        // A capped prefix can end in the middle of a character.
        var length = GetEncoding(kind, strict).GetDecoder().GetChars(prefix[PreambleLength(prefix, kind)..], decoded, flush: !truncated);
        var text = decoded[..length];
        if (strict && text.Contains('\0')) throw new InvalidDataException(Ui.Text("Файл содержит нулевые символы."));
        if (!strict) text.Replace('\0', '\uFFFD');
        return truncated ? string.Concat(text, "…") : new string(text);
    }

    // Null means the bytes of a previously decoded snapshot were verified again.
    internal static async Task<LoadedDocument?> ReadSnapshotAsync(string path, TextEncodingKind? encoding,
        FileStamp? decodedStamp, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var stream = OpenForRead(Path.GetFullPath(path));
        return await ReadSnapshotAsync(stream, encoding, decodedStamp, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<LoadedDocument?> ReadSnapshotAsync(FileStream stream, TextEncodingKind? encoding,
        FileStamp? decodedStamp, CancellationToken cancellationToken)
    {
        var snapshot = await ReadVerifiedBytesAsync(stream, DocumentLength(stream), cancellationToken, decodedStamp).ConfigureAwait(false);
        return snapshot is { } verified
            ? DecodeLoadedDocument(verified.Bytes, verified.Stamp, encoding, cancellationToken)
            : null;
    }

    internal static FileStream OpenForRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal static int DocumentLength(FileStream stream)
    {
        var length = stream.Length;
        if (length > MaximumDocumentBytes) throw new IOException(Ui.Text("Файл больше лимита редактора (50 МиБ)."));
        return checked((int)length);
    }

    internal static async Task<(byte[] Bytes, FileStamp Stamp)?> ReadVerifiedBytesAsync(
        FileStream stream, int length, CancellationToken cancellationToken, FileStamp? decodedStamp = null)
    {
        var changedDuringRead = Ui.Text("Файл изменился во время чтения.");
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        if (decodedStamp is not null && decodedStamp.Length == length && decodedStamp.LastWriteUtc == modified)
        {
            if (await FileStamp.CaptureAsync(stream, cancellationToken).ConfigureAwait(false) == decodedStamp)
            {
                var verified = await FileStamp.CaptureAsync(stream, cancellationToken).ConfigureAwait(false);
                if (verified != decodedStamp || stream.Length != length
                    || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != modified)
                    throw ChangedDuringRead();
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }

            stream.Position = 0;
        }

        var bytes = GC.AllocateUninitializedArray<byte>(length);
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var stamp = new FileStamp(length, modified, Convert.ToHexString(SHA256.HashData(bytes)));
        if (!await MatchesSnapshotAsync(stream, bytes, modified, cancellationToken).ConfigureAwait(false))
            throw ChangedDuringRead();

        return (bytes, stamp);

        static IOException ChangedDuringRead() => new(Ui.Text("Файл изменился во время чтения."));
    }

    internal static LoadedDocument DecodeLoadedDocument(byte[] bytes, FileStamp stamp, TextEncodingKind? encoding,
        CancellationToken cancellationToken)
    {
        var detected = EncodingFromPreamble(bytes);
        var selected = encoding ?? detected;
        var (normalized, endings, style) = selected is TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom
            ? DecodeUtf8File(bytes, selected)
            : NormalizeNewlines(Decode(bytes, selected).Text);
        cancellationToken.ThrowIfCancellationRequested();
        return new(normalized, selected, style, endings, stamp) { MatchesAutoDetection = selected == detected };
    }

    internal static async Task<bool> MatchesSnapshotAsync(FileStream stream, byte[] bytes, DateTime modified, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream.Length != bytes.LongLength || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != modified) return false;
        stream.Position = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Clamp(bytes.Length, 1, 128 * 1024));
        try
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, bytes.Length - offset)), token)
                    .ConfigureAwait(false);
                if (count == 0 || !buffer.AsSpan(0, count).SequenceEqual(bytes.AsSpan(offset, count))) return false;
                offset += count;
            }
            token.ThrowIfCancellationRequested();
            return stream.Length == bytes.LongLength && File.GetLastWriteTimeUtc(stream.SafeFileHandle) == modified;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static async Task<FileStamp> SaveAsync(string path, string text, TextEncodingKind encoding, LineEndingKind lineEnding, FileStamp? expectedStamp, ImmutableArray<LineEndingKind> originalLineEndings = default, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encode(text, encoding, lineEnding, originalLineEndings);
        return await SaveBytesAsync(path, bytes, expectedStamp, cancellationToken).ConfigureAwait(false);
    }

    internal static Task<FileStamp> SaveBytesAsync(string path, ReadOnlyMemory<byte> bytes, FileStamp? expectedStamp,
        CancellationToken cancellationToken, Action<SafeFileHandle>? validateStage = null, bool preserveMetadata = false,
        Action? reportProgress = null, Action<string, FileStamp>? captureStage = null) =>
        SaveCoreAsync(path, expectedStamp, async output =>
        {
            if (reportProgress is not null)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await WriteAndHashAsync(output, bytes, hash, cancellationToken, reportProgress).ConfigureAwait(false);
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(SHA256.HashData(bytes.Span));
        }, cancellationToken, bufferSize: 64 * 1024, preserveMetadata, validateStage, reportProgress, captureStage);

    internal static async Task<(FileStamp Stamp, bool ValidUtf8)> SaveSnapshotAsync(string path, TextReader reader,
        TextEncodingKind encoding, LineEndingKind ending, FileStamp? expectedStamp,
        IReadOnlyList<LineEndingKind>? endings, CancellationToken token, Action<string, FileStamp>? captureStage = null)
    {
        var validUtf8 = encoding is TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom;
        var stamp = await SaveCoreAsync(path, expectedStamp, output => Task.Run(() =>
        {
            const int block = 32 * 1024;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var selected = GetEncoding(encoding);
            var encoder = selected.GetEncoder();
            var input = new char[block];
            var normalized = new char[block * 2];
            var bytes = new byte[selected.GetMaxByteCount(normalized.Length)];
            using var map = endings?.GetEnumerator();
            var afterCr = false;
            var wroteCr = false;
            Write(Preamble(encoding));
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = reader.Read(input, 0, input.Length);
                var span = input.AsSpan(0, read);
                if (span.Contains('\0')) validUtf8 = false;
                if (read > 0 && map is null && ending == LineEndingKind.Lf && !afterCr && !span.Contains('\r'))
                {
                    Write(bytes.AsSpan(0, encoder.GetBytes(span, bytes, flush: false)));
                    continue;
                }
                var count = 0;
                while (!span.IsEmpty)
                {
                    if (afterCr && span[0] == '\n') span = span[1..];
                    afterCr = false;
                    var index = span.IndexOfAny('\r', '\n');
                    var run = index < 0 ? span : span[..index];
                    run.CopyTo(normalized.AsSpan(count));
                    count += run.Length;
                    if (!run.IsEmpty) wroteCr = false;
                    if (index < 0) break;
                    afterCr = span[index] == '\r';
                    span = span[(index + 1)..];
                    var kind = map?.MoveNext() == true ? map.Current : ending;
                    // Keep adjacent CR and LF entries distinct, as in RestoreLineEndingMap.
                    if (kind is LineEndingKind.Cr or LineEndingKind.CrLf || wroteCr) normalized[count++] = '\r';
                    wroteCr = kind == LineEndingKind.Cr;
                    if (!wroteCr) normalized[count++] = '\n';
                }
                var length = encoder.GetBytes(normalized.AsSpan(0, count), bytes, flush: read == 0);
                Write(bytes.AsSpan(0, length));
                if (read == 0) break;
            }
            return Convert.ToHexString(hash.GetHashAndReset());

            void Write(ReadOnlySpan<byte> buffer)
            {
                output.Write(buffer);
                hash.AppendData(buffer);
            }
        }, token), token, bufferSize: 1024 * 1024, captureStage: captureStage).ConfigureAwait(false);
        return (stamp, validUtf8);
    }

    internal static Task<FileStamp> SaveRangeAsync(string path, long from, long to, ReadOnlyMemory<byte> replacement,
        FileStamp expected, CancellationToken token, Action<SafeFileHandle>? validateStage = null, Action? reportProgress = null)
    {
        if (from < 0 || to < from || to > expected.Length) throw new ArgumentOutOfRangeException(nameof(from));

        return SaveCoreAsync(path, expected, async output =>
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (source.Length != expected.Length || File.GetLastWriteTimeUtc(source.SafeFileHandle) != expected.LastWriteUtc)
                throw new IOException(Ui.Text("Файл изменился на диске. Обновите страницу перед сохранением."));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var original = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            await CopyAsync(from, write: true).ConfigureAwait(false);
            await CopyAsync(to - from, write: false).ConfigureAwait(false);
            await WriteAndHashAsync(output, replacement, hash, token, reportProgress).ConfigureAwait(false);
            await CopyAsync(expected.Length - to, write: true).ConfigureAwait(false);
            if (Convert.ToHexString(original.GetHashAndReset()) != expected.Sha256)
                throw new IOException(Ui.Text("Файл изменился на диске. Обновите страницу перед сохранением."));
            return Convert.ToHexString(hash.GetHashAndReset());

            async Task CopyAsync(long remaining, bool write)
            {
                while (remaining > 0)
                {
                    var chunk = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
                    await source.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                    original.AppendData(chunk.Span);
                    if (write)
                    {
                        await output.WriteAsync(chunk, token).ConfigureAwait(false);
                        hash.AppendData(chunk.Span);
                    }
                    remaining -= chunk.Length;
                    reportProgress?.Invoke();
                }
            }
        }, token, bufferSize: 64 * 1024, preserveMetadata: true, validateStage, reportProgress);
    }

    private static async Task WriteAndHashAsync(FileStream output, ReadOnlyMemory<byte> bytes, IncrementalHash hash,
        CancellationToken token, Action? reportProgress)
    {
        while (!bytes.IsEmpty)
        {
            var chunk = bytes[..Math.Min(bytes.Length, 64 * 1024)];
            await output.WriteAsync(chunk, token).ConfigureAwait(false);
            hash.AppendData(chunk.Span);
            bytes = bytes[chunk.Length..];
            reportProgress?.Invoke();
        }
    }

    private const string RecoveryCopyKey = "RustText.RecoveryCopy";

    internal static bool IsWriteAccessDenied(Exception error)
    {
        // If a recovery copy was created, the result of the replacement is uncertain.
        // Leave it for recovery instead of attempting a second privileged write.
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current.Data.Contains(RecoveryCopyKey)) return false;
            if (current is UnauthorizedAccessException || current is IOException { HResult: unchecked((int)0x80070005) })
                return true;
            if (current is not IOException) return false;
        }
        return false;
    }

    internal static bool IsReadOnlyFile(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static IOException ReadOnlyFileError() =>
        new(Ui.Text("У файла установлен атрибут «Только чтение». Снимите его или сохраните копию."));

    private static async Task<FileStamp> SaveCoreAsync(string path, FileStamp? expectedStamp,
        Func<FileStream, Task<string>> write, CancellationToken cancellationToken, int bufferSize, bool preserveMetadata = false,
        Action<SafeFileHandle>? validateStage = null, Action? reportProgress = null, Action<string, FileStamp>? captureStage = null)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new IOException(Ui.Text("Не удалось определить папку файла."));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.pending");
        var created = false;
        try
        {
            string hash;
            long length;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                created = true;
                validateStage?.Invoke(output.SafeFileHandle);
                hash = await write(output).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                length = output.Length;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var stamp = new FileStamp(length, File.GetLastWriteTimeUtc(temporary), hash);
            // A same-directory move or replacement preserves the staged file ID. The destination
            // may already name a different file by the time the editor sees the commit.
            captureStage?.Invoke(temporary, stamp);
            await CommitStagedSaveAsync(temporary, fullPath, expectedStamp, cancellationToken, preserveMetadata, reportProgress)
                .ConfigureAwait(false);
            return stamp;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static async Task CommitStagedSaveAsync(string staged, string target, FileStamp? expectedStamp, CancellationToken token,
        bool preserveMetadata = false, Action? reportProgress = null)
    {
        token.ThrowIfCancellationRequested();
        if (expectedStamp is null)
        {
            File.Move(staged, target, overwrite: false);
            return;
        }

        using var publishLock = AcquireSaveLock(target);
        await using var guard = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var current = await FileStamp.CaptureAsync(guard, token, reportProgress).ConfigureAwait(false);
        if (current != expectedStamp)
            throw new IOException(Ui.Text("Файл изменился на диске. Сохранение отменено, чтобы не затереть внешние изменения."));
        token.ThrowIfCancellationRequested();
        await PublishReplacementAsync(staged, target, async backup =>
        {
            await using var replaced = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // After publication, finish checking the displaced file even if the caller disconnects.
            return replaced.Length == current.Length && File.GetLastWriteTimeUtc(replaced.SafeFileHandle) == current.LastWriteUtc &&
                await FileStamp.CaptureAsync(replaced, CancellationToken.None, reportProgress).ConfigureAwait(false) == current;
        }, ignoreMetadataErrors: !preserveMetadata).ConfigureAwait(false);
    }

    internal static void PublishReplacement(string staged, string target, Func<string, bool> matchesExpected, bool ignoreMetadataErrors = false) =>
        PublishReplacementAsync(staged, target, backup => Task.FromResult(matchesExpected(backup)), ignoreMetadataErrors)
            .GetAwaiter().GetResult();

    private static async Task PublishReplacementAsync(string staged, string target, Func<string, Task<bool>> matchesExpected,
        bool ignoreMetadataErrors)
    {
        var backup = Path.Combine(Path.GetDirectoryName(target)!, $".rusttext-replaced-{Guid.NewGuid():N}.bak");
        try { File.Replace(staged, target, backup, ignoreMetadataErrors); }
        catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && File.Exists(backup))
        {
            var failure = new IOException(Ui.Format($"Не удалось заменить файл. Копия заменяемого файла: {backup}"), error);
            failure.Data[RecoveryCopyKey] = backup;
            throw failure;
        }

        // Another editor can rename the target while the original is open. Verify what was actually replaced.
        try
        {
            if (!await matchesExpected(backup).ConfigureAwait(false)) throw new IOException(Ui.Text("Файл изменился во время замены."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var failure = new IOException(Ui.Format($"Не удалось подтвердить замену файла. Предыдущее содержимое сохранено: {backup}"), error);
            failure.Data[RecoveryCopyKey] = backup;
            throw failure;
        }
        try { File.Delete(backup); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static FileStream AcquireSaveLock(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var fullPath = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new IOException(Ui.Text("Не удалось определить папку файла."));
        var nameHash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fullPath).ToUpperInvariant()));
        var lockPath = Path.Combine(directory, $".rusttext-save-{Convert.ToHexString(nameHash)}.lock");
        try
        {
            return new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 80 or 183)
        {
            throw new IOException(Ui.Text("Файл занят другой операцией сохранения. Повторите сохранение после её завершения."), ex);
        }
    }

    internal static string RestoreLineEndingMap(string normalized, LineEndingKind lineEnding, ImmutableArray<LineEndingKind> originalEndings)
    {
        var builder = new StringBuilder(normalized.Length + Math.Min(normalized.Length, 1024));
        var map = 0;
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c != '\n') { builder.Append(c); continue; }
            var ending = map < originalEndings.Length ? originalEndings[map] : lineEnding;
            map++;
            // A bare CR and the next logical LF would be read back as a single CRLF.
            builder.Append(ending switch
            {
                LineEndingKind.Cr => "\r",
                LineEndingKind.CrLf => "\r\n",
                _ when builder.Length > 0 && builder[^1] == '\r' => "\r\n",
                _ => "\n"
            });
        }
        return builder.ToString();
    }

    internal static byte[] Encode(string text, TextEncodingKind encoding, LineEndingKind lineEnding, ImmutableArray<LineEndingKind> originalEndings = default)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var textToWrite = originalEndings.IsDefaultOrEmpty
            ? lineEnding switch
            {
                LineEndingKind.CrLf => normalized.Replace("\n", "\r\n", StringComparison.Ordinal),
                LineEndingKind.Cr => normalized.Replace('\n', '\r'),
                _ => normalized
            }
            : RestoreLineEndingMap(normalized, lineEnding, originalEndings);
        var selected = GetEncoding(encoding);
        var preamble = Preamble(encoding);
        var body = selected.GetBytes(textToWrite);
        if (preamble.Length == 0) return body;
        var result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result);
        body.CopyTo(result, preamble.Length);
        return result;
    }

    private static ReadOnlySpan<byte> Preamble(TextEncodingKind encoding) => encoding switch
    {
        TextEncodingKind.Utf8Bom => [0xEF, 0xBB, 0xBF],
        TextEncodingKind.Utf16LittleEndian => [0xFF, 0xFE],
        TextEncodingKind.Utf16BigEndian => [0xFE, 0xFF],
        _ => []
    };

    private static (string Text, TextEncodingKind Encoding) Decode(ReadOnlySpan<byte> bytes, TextEncodingKind? requested)
    {
        var kind = requested ?? EncodingFromPreamble(bytes);
        var skip = PreambleLength(bytes, kind);
        try
        {
            var decoded = GetEncoding(kind).GetString(bytes[skip..]);
            if (decoded.Contains('\0')) throw new InvalidDataException(Ui.Text("Файл содержит нулевые символы."));
            return (decoded, kind);
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException(Ui.Format($"Файл не соответствует {kind}."), ex); }
    }

    internal static int PreambleLength(ReadOnlySpan<byte> bytes, TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Utf8Bom when bytes is [0xEF, 0xBB, 0xBF, ..] => 3,
        TextEncodingKind.Utf16LittleEndian when bytes is [0xFF, 0xFE, ..] => 2,
        TextEncodingKind.Utf16BigEndian when bytes is [0xFE, 0xFF, ..] => 2,
        _ => 0
    };

    internal static TextEncodingKind EncodingFromPreamble(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xFF, 0xFE, ..] => TextEncodingKind.Utf16LittleEndian,
        [0xFE, 0xFF, ..] => TextEncodingKind.Utf16BigEndian,
        [0xEF, 0xBB, 0xBF, ..] => TextEncodingKind.Utf8Bom,
        _ => TextEncodingKind.Utf8
    };

    internal static TextEncodingKind DetectEncoding(byte[] bytes) => Decode(bytes, null).Encoding;

    internal static Encoding GetEncoding(TextEncodingKind kind, bool strict = true) => kind switch
    {
        TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom => new UTF8Encoding(false, strict),
        TextEncodingKind.Utf16LittleEndian => new UnicodeEncoding(false, false, strict),
        TextEncodingKind.Utf16BigEndian => new UnicodeEncoding(true, false, strict),
        TextEncodingKind.Windows1251 => Encoding.GetEncoding(1251,
            strict ? EncoderFallback.ExceptionFallback : EncoderFallback.ReplacementFallback,
            strict ? DecoderFallback.ExceptionFallback : DecoderFallback.ReplacementFallback),
        _ when !strict => new UTF8Encoding(false, false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static (string Text, ImmutableArray<LineEndingKind> Endings, LineEndingKind Style) DecodeUtf8File(
        byte[] bytes, TextEncodingKind encoding)
    {
        // CR and LF cannot occur inside a UTF-8 sequence; compact the verified file buffer before decoding.
        var input = bytes.AsSpan();
        var output = input;
        var endings = ImmutableArray.CreateBuilder<LineEndingKind>();
        var style = LineEndingKind.Lf;
        while (input.IndexOfAny((byte)'\r', (byte)'\n') is var index && index >= 0)
        {
            var delimiter = input[index..];
            var kind = delimiter[0] == (byte)'\n' ? LineEndingKind.Lf
                : delimiter is [(byte)'\r', (byte)'\n', ..] ? LineEndingKind.CrLf : LineEndingKind.Cr;
            style = endings.Count == 0 || style == kind ? kind : LineEndingKind.Mixed;
            endings.Add(kind);

            input[..index].CopyTo(output);
            output[index] = (byte)'\n';
            output = output[(index + 1)..];
            input = delimiter[(kind == LineEndingKind.CrLf ? 2 : 1)..];
        }

        input.CopyTo(output);
        var length = bytes.Length - output.Length + input.Length;
        return (Decode(bytes.AsSpan(0, length), encoding).Text, endings.ToImmutable(), style);
    }

    private static (string Text, ImmutableArray<LineEndingKind> Endings, LineEndingKind Style) NormalizeNewlines(string text)
    {
        var endings = ImmutableArray.CreateBuilder<LineEndingKind>();
        var first = (LineEndingKind?)null;
        var mixed = false;
        var pairs = 0;
        var hasCr = false;
        var rest = text.AsSpan();
        while (rest.IndexOfAny('\r', '\n') is var index && index >= 0)
        {
            rest = rest[index..];
            var kind = rest[0] == '\n' ? LineEndingKind.Lf
                : rest is ['\r', '\n', ..] ? LineEndingKind.CrLf : LineEndingKind.Cr;
            if (kind == LineEndingKind.CrLf) pairs++;
            hasCr |= kind != LineEndingKind.Lf;
            endings.Add(kind);
            if (first is null) first = kind;
            else if (first != kind) mixed = true;
            rest = rest[(kind == LineEndingKind.CrLf ? 2 : 1)..];
        }

        var normalized = !hasCr ? text : pairs == 0 ? text.Replace('\r', '\n')
            : string.Create(text.Length - pairs, text, static (destination, source) =>
            {
                var remaining = source.AsSpan();
                while (remaining.IndexOf('\r') is var cr && cr >= 0)
                {
                    remaining[..cr].CopyTo(destination);
                    destination[cr] = '\n';
                    destination = destination[(cr + 1)..];
                    remaining = remaining[(cr + (remaining[cr..] is ['\r', '\n', ..] ? 2 : 1))..];
                }
                remaining.CopyTo(destination);
            });
        return (normalized, endings.ToImmutable(), mixed ? LineEndingKind.Mixed : first ?? LineEndingKind.Lf);
    }
}

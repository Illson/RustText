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
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await CaptureAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<FileStamp> CaptureAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        stream.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        return new(length, modified, hash);
    }
}

public sealed record LoadedDocument(string Text, TextEncodingKind Encoding, LineEndingKind LineEnding, ImmutableArray<LineEndingKind> OriginalLineEndings, FileStamp Stamp);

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

    internal static async Task<string> ReadPreviewAsync(string path, TextEncodingKind? encoding, CancellationToken token)
    {
        if (EncryptedTabFile.HasExtension(path)) throw new InvalidDataException("Файл зашифрован.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadPreviewAsync(stream, encoding, token).ConfigureAwait(false);
    }

    internal static async Task<string> ReadPreviewAsync(Stream stream, TextEncodingKind? encoding, CancellationToken token)
    {
        const int byteLimit = 4096;
        var bytes = new byte[byteLimit + 1];
        var read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        var truncated = read > byteLimit;
        var prefix = bytes.AsSpan(0, Math.Min(read, byteLimit));
        var kind = encoding ?? EncodingFromPreamble(prefix);
        Span<char> decoded = stackalloc char[byteLimit];
        // A capped prefix can end in the middle of a character.
        var length = GetEncoding(kind).GetDecoder().GetChars(prefix[PreambleLength(prefix, kind)..], decoded, flush: !truncated);
        var text = decoded[..length];
        if (text.Contains('\0')) throw new InvalidDataException("Файл содержит нулевые символы.");
        return truncated ? string.Concat(text, "…") : new string(text);
    }

    // Null means the bytes of a previously decoded snapshot were verified again.
    internal static async Task<LoadedDocument?> ReadSnapshotAsync(string path, TextEncodingKind? encoding,
        FileStamp? decodedStamp, CancellationToken cancellationToken)
    {
        var snapshot = await ReadVerifiedBytesAsync(path, cancellationToken, decodedStamp).ConfigureAwait(false);
        return snapshot is { } verified
            ? DecodeLoadedDocument(verified.Bytes, verified.Stamp, encoding, cancellationToken)
            : null;
    }

    internal static async Task<(byte[] Bytes, FileStamp Stamp)?> ReadVerifiedBytesAsync(
        string path, CancellationToken cancellationToken, FileStamp? decodedStamp = null)
    {
        const string changedDuringRead = "Файл изменился во время чтения.";
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length > MaximumDocumentBytes) throw new IOException("Файл больше лимита редактора (50 МиБ).");
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        if (decodedStamp is not null && decodedStamp.Length == length && decodedStamp.LastWriteUtc == modified)
        {
            if (await FileStamp.CaptureAsync(stream, cancellationToken).ConfigureAwait(false) == decodedStamp)
            {
                var verified = await FileStamp.CaptureAsync(stream, cancellationToken).ConfigureAwait(false);
                if (verified != decodedStamp || stream.Length != length
                    || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != modified)
                    throw new IOException(changedDuringRead);
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }

            stream.Position = 0;
        }

        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var stamp = new FileStamp(length, modified, Convert.ToHexString(SHA256.HashData(bytes)));
        if (!await MatchesSnapshotAsync(stream, bytes, modified, cancellationToken).ConfigureAwait(false))
            throw new IOException(changedDuringRead);

        return (bytes, stamp);
    }

    internal static LoadedDocument DecodeLoadedDocument(byte[] bytes, FileStamp stamp, TextEncodingKind? encoding,
        CancellationToken cancellationToken)
    {
        var detected = encoding ?? EncodingFromPreamble(bytes);
        var (normalized, endings, style) = detected is TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom
            ? DecodeUtf8File(bytes, detected)
            : NormalizeNewlines(Decode(bytes, detected).Text);
        cancellationToken.ThrowIfCancellationRequested();
        return new(normalized, detected, style, endings, stamp);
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
        var fullPath = Path.GetFullPath(path);
        var bytes = Encode(text, encoding, lineEnding, originalLineEndings);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new IOException("Не удалось определить папку файла.");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.pending");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var stamp = new FileStamp(bytes.LongLength, File.GetLastWriteTimeUtc(temporary),
                Convert.ToHexString(SHA256.HashData(bytes)));
            cancellationToken.ThrowIfCancellationRequested();
            if (expectedStamp is null)
            {
                File.Move(temporary, fullPath, overwrite: false);
            }
            else
            {
                using var publishLock = AcquireSaveLock(fullPath);
                await using var guard = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    1, FileOptions.Asynchronous | FileOptions.RandomAccess);
                var current = await FileStamp.CaptureAsync(guard, cancellationToken).ConfigureAwait(false);
                if (current != expectedStamp)
                    throw new IOException("Файл изменился на диске. Сохранение отменено, чтобы не затереть внешние изменения.");
                cancellationToken.ThrowIfCancellationRequested();
                PublishReplacement(temporary, fullPath, backup =>
                {
                    using var replaced = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                        64 * 1024, FileOptions.SequentialScan);
                    return replaced.Length == current.Length && File.GetLastWriteTimeUtc(replaced.SafeFileHandle) == current.LastWriteUtc
                        && Convert.ToHexString(SHA256.HashData(replaced)) == current.Sha256;
                }, ignoreMetadataErrors: true);
            }
            return stamp;
        }
        finally
        {
            try { File.Delete(temporary); } catch (FileNotFoundException) { }
        }
    }

    internal static void PublishReplacement(string staged, string target, Func<string, bool> matchesExpected, bool ignoreMetadataErrors = false)
    {
        var backup = Path.Combine(Path.GetDirectoryName(target)!, $".rusttext-replaced-{Guid.NewGuid():N}.bak");
        try { File.Replace(staged, target, backup, ignoreMetadataErrors); }
        catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && File.Exists(backup))
        {
            throw new IOException($"Не удалось заменить файл. Копия заменяемого файла: {backup}", error);
        }

        // Another editor can rename the target while the original is open. Verify what was actually replaced.
        try
        {
            if (!matchesExpected(backup)) throw new IOException("Файл изменился во время замены.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Не удалось подтвердить замену файла. Предыдущее содержимое сохранено: {backup}", error);
        }
        try { File.Delete(backup); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static FileStream AcquireSaveLock(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var fullPath = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new IOException("Не удалось определить папку файла.");
        var nameHash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fullPath).ToUpperInvariant()));
        var lockPath = Path.Combine(directory, $".rusttext-save-{Convert.ToHexString(nameHash)}.lock");
        try
        {
            return new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 80 or 183)
        {
            throw new IOException("Файл занят другой операцией сохранения. Повторите сохранение после её завершения.", ex);
        }
    }

    private static string RestoreLineEndingMap(string normalized, LineEndingKind lineEnding, ImmutableArray<LineEndingKind> originalEndings)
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
        var preamble = encoding switch
        {
            TextEncodingKind.Utf8Bom => new byte[] { 0xEF, 0xBB, 0xBF },
            TextEncodingKind.Utf16LittleEndian => new byte[] { 0xFF, 0xFE },
            TextEncodingKind.Utf16BigEndian => new byte[] { 0xFE, 0xFF },
            _ => []
        };
        var body = selected.GetBytes(textToWrite);
        if (preamble.Length == 0) return body;
        var result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result, 0);
        body.CopyTo(result, preamble.Length);
        return result;
    }

    private static (string Text, TextEncodingKind Encoding) Decode(ReadOnlySpan<byte> bytes, TextEncodingKind? requested)
    {
        var kind = requested ?? EncodingFromPreamble(bytes);
        var skip = PreambleLength(bytes, kind);
        try
        {
            var decoded = GetEncoding(kind).GetString(bytes[skip..]);
            if (decoded.Contains('\0')) throw new InvalidDataException("Файл содержит нулевые символы.");
            return (decoded, kind);
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Файл не соответствует {kind}.", ex); }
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

    internal static Encoding GetEncoding(TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom => new UTF8Encoding(false, true),
        TextEncodingKind.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
        TextEncodingKind.Utf16BigEndian => new UnicodeEncoding(true, false, true),
        TextEncodingKind.Windows1251 => Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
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

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

internal readonly record struct EditorRefresh(FileStamp Stamp, TextDocument? Document, EditorFileFormat? Format,
    bool MatchesAutoDetection);

internal sealed record OpenedFileText(IEnumerable<char> Text, int Length, EditorFileFormat Format, FileStamp Stamp,
    bool MatchesAutoDetection)
{
    internal const int StreamingThresholdBytes = 4 * 1024 * 1024;
    internal const int MaxEditorLineLength = 64 * 1024;
    internal const int ByteBlockSize = 64 * 1024;
    private static readonly SemaphoreSlim LargeDocumentGate = new(1, 1);

    internal async Task<TextDocument> BuildDocumentAsync(Thread owner, CancellationToken token)
    {
        await LargeDocumentGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var result = new TextDocument(Text);
                result.SetOwnerThread(owner);
                return result;
            }, token).ConfigureAwait(false);
        }
        finally { LargeDocumentGate.Release(); }
    }

    public static async Task<OpenedFileText> ReadAsync(string path, TextEncodingKind? encoding, CancellationToken token)
    {
        var file = await ReadForPreparationAsync(path, encoding, token).ConfigureAwait(false);
        if (file.Stamp.Length >= StreamingThresholdBytes && !await file.MatchesFileAsync(path, token).ConfigureAwait(false))
            throw new IOException(Ui.Text("Файл изменился во время чтения."));
        return file;
    }

    // Block reads defer verification to handoff, after the model is ready.
    internal static async Task<OpenedFileText> ReadForPreparationAsync(string path, TextEncodingKind? encoding,
        CancellationToken token, bool useBlocks = false)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = DocumentFiles.OpenForRead(path);
        return await ReadForPreparationAsync(stream, encoding, token, useBlocks).ConfigureAwait(false);
    }

    internal static async Task<OpenedFileText> ReadForPreparationAsync(FileStream stream, TextEncodingKind? encoding,
        CancellationToken token, bool useBlocks = false)
    {
        token.ThrowIfCancellationRequested();
        var length = DocumentFiles.DocumentLength(stream);
        if (useBlocks || length >= StreamingThresholdBytes)
        {
            var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            return await Task.Run(() => DecodeInBlocksAsync(stream, length, modified, encoding, token), token).ConfigureAwait(false);
        }

        var (bytes, stamp) = (await DocumentFiles.ReadVerifiedBytesAsync(stream, length, token).ConfigureAwait(false))!.Value;
        var loaded = DocumentFiles.DecodeLoadedDocument(bytes, stamp, encoding, token);
        return new(loaded.Text, loaded.Text.Length,
            EditorFileFormat.From(loaded.Encoding, loaded.LineEnding, loaded.OriginalLineEndings), stamp,
            loaded.MatchesAutoDetection);
    }

    // A verified, previously decoded file needs no new text. A different file may
    // require page mode instead of a document, but still has to decode cleanly.
    internal static Task<EditorRefresh> ReadRefreshAsync(string path, TextEncodingKind? encoding, FileStamp previous,
        bool wasDecoded, Thread owner, CancellationToken token) =>
        ReadRefreshAsync(path, encoding, previous, wasDecoded, file => file.BuildDocumentAsync(owner, token), token);

    internal static Task<EditorRefresh> ReadRefreshAsync(string path, TextEncodingKind? encoding, FileStamp previous,
        bool wasDecoded, Func<OpenedFileText, Task<TextDocument>> buildDocument, CancellationToken token) => Task.Run(async () =>
    {
        OpenedFileText? file = null;
        FileStamp stamp;
        // Release the read handle before waiting for another document to finish building.
        await using (var stream = DocumentFiles.OpenForRead(path))
        {
            var length = DocumentFiles.DocumentLength(stream);
            var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            if (wasDecoded && length == previous.Length && modified == previous.LastWriteUtc
                && await ReadBlocksAsync(stream, length, null, token).ConfigureAwait(false) == previous.Sha256)
            {
                stamp = previous;
            }
            else
            {
                stream.Position = 0;
                (file, stamp) = await DecodeBlocksAsync(stream, length, modified, encoding, token, forRefresh: true)
                    .ConfigureAwait(false);
            }
        }

        // Match the current path again after building, including unchanged probes.
        var document = file is not null && stamp.Sha256 != previous.Sha256
            ? await buildDocument(file).ConfigureAwait(false) : null;
        if (!await MatchesFileAsync(path, stamp, token).ConfigureAwait(false))
            throw new IOException(Ui.Text("Файл изменился во время чтения."));
        return new EditorRefresh(stamp, document, document is null ? null : file!.Format, file?.MatchesAutoDetection == true);
    }, token);

    internal Task<bool> MatchesFileAsync(string path, CancellationToken token) => MatchesFileAsync(path, Stamp, token);

    private static async Task<bool> MatchesFileAsync(string path, FileStamp stamp, CancellationToken token)
    {
        // Reopen by path: an atomic replacement can preserve both size and timestamp.
        await using var stream = DocumentFiles.OpenForRead(path);
        bool SameMetadata() => stream.Length == stamp.Length && File.GetLastWriteTimeUtc(stream.SafeFileHandle) == stamp.LastWriteUtc;
        if (!SameMetadata()) return false;
        var hash = await ReadBlocksAsync(stream, stamp.Length, null, token).ConfigureAwait(false);
        return SameMetadata() && hash == stamp.Sha256;
    }

    // Only for a conflicting history entry. Verify the old editor's entire
    // byte range so that an append does not change an explicit decoding choice.
    internal static async Task<bool?> MatchesPrefixAsync(FileStream file, FileStamp previous, CancellationToken token)
    {
        // Missing or malformed evidence cannot authorize changing the decoder.
        if (previous.Length is < 0 or > DocumentFiles.MaximumDocumentBytes
            || previous.Sha256 is not { Length: 64 } || !previous.Sha256.All(char.IsAsciiHexDigit)) return null;
        if (previous.Length == 0 || file.Length < previous.Length) return false;
        file.Position = 0;
        // Cached reads can complete synchronously. Keep hashing off the UI thread.
        var hash = await Task.Run(() => ReadBlocksAsync(file, previous.Length, null, token), token).ConfigureAwait(false);
        return hash.Equals(previous.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    // The old prefix and the complete read must describe one byte sequence, including appends.
    internal static Task<(bool Matches, string Digest)> CheckEditorInputAsync(FileStream file, FileStamp previous,
        CancellationToken token) => Task.Run(async () =>
    {
        var length = DocumentFiles.DocumentLength(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        file.Position = 0;
        var prefix = Math.Min(previous.Length, length);
        await AppendBlocksAsync(file, prefix, hash, null, token).ConfigureAwait(false);
        var matches = prefix > 0 && prefix == previous.Length
            && Convert.ToHexString(hash.GetCurrentHash()).Equals(previous.Sha256, StringComparison.OrdinalIgnoreCase);
        if (length > prefix) await AppendBlocksAsync(file, length - prefix, hash, null, token).ConfigureAwait(false);
        file.Position = 0;
        return (matches, Convert.ToHexString(hash.GetHashAndReset()));
    }, token);

    private static async Task<string> ReadBlocksAsync(Stream stream, long length,
        Action<ReadOnlySpan<byte>, bool>? decode, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await AppendBlocksAsync(stream, length, hash, decode, token).ConfigureAwait(false);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task AppendBlocksAsync(Stream stream, long length, IncrementalHash hash,
        Action<ReadOnlySpan<byte>, bool>? decode, CancellationToken token)
    {
        // Amortize file I/O and hashing across multiple decoder blocks. Keep cancellation
        // and the char buffer at the decoder's original granularity.
        var request = stream is FileStream && length >= StreamingThresholdBytes ? 8 * ByteBlockSize : ByteBlockSize;
        var bytes = ArrayPool<byte>.Shared.Rent(request);
        try
        {
            // Bound both passes to the original length even if another process keeps appending.
            while (length > 0)
            {
                var size = (int)Math.Min(length, request);
                await stream.ReadExactlyAsync(bytes.AsMemory(0, size), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                length -= size;
                hash.AppendData(bytes, 0, size);
                if (decode is null) continue;
                for (var start = 0; start < size; start += ByteBlockSize)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(ByteBlockSize, size - start);
                    decode(bytes.AsSpan(start, count), length == 0 && start + count == size);
                }
            }
            token.ThrowIfCancellationRequested();
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
    }

    internal static async Task<OpenedFileText> DecodeInBlocksAsync(Stream stream, int length, DateTime modified,
        TextEncodingKind? requested, CancellationToken token) =>
        (await DecodeBlocksAsync(stream, length, modified, requested, token, forRefresh: false).ConfigureAwait(false)).File!;

    private static async Task<(OpenedFileText? File, FileStamp Stamp)> DecodeBlocksAsync(Stream stream, int length,
        DateTime modified, TextEncodingKind? requested, CancellationToken token, bool forRefresh)
    {
        // No supported encoding needs more than four bytes per normalized UTF-16 unit,
        // even for CRLF in UTF-16. Very large refreshes can validate without building a rope.
        var paged = forRefresh && length > 4 * TextOperations.MaximumEditorCharacters + 3;
        var lineLength = 0;
        // TextDocument can adopt a rope without materializing its contents as one string.
        var rope = new Rope<char>();
        var ending = LineEndingKind.Lf;
        var lines = 0;
        List<LineEndingKind>? mixed = null;
        var detected = TextEncodingKind.Utf8;
        var encoding = requested ?? detected;
        Decoder? decoder = null;
        var trailingCr = false;
        char[]? buffer = null;
        string hash;
        try
        {
            hash = await ReadBlocksAsync(stream, length, Decode, token).ConfigureAwait(false);
            if (trailingCr) RecordEnding(LineEndingKind.Cr);
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException(Ui.Format($"Файл не соответствует {encoding}."), ex); }
        finally
        {
            if (buffer is not null) ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }

        token.ThrowIfCancellationRequested();
        var stamp = new FileStamp(length, modified, hash);
        if (paged) return (null, stamp);
        return (new OpenedFileText(rope, rope.Length, EditorFileFormat.From(encoding, ending, mixed), stamp,
            encoding == detected), stamp);

        void Decode(ReadOnlySpan<byte> raw, bool last)
        {
            if (decoder is null)
            {
                detected = DocumentFiles.EncodingFromPreamble(raw);
                encoding = requested ?? detected;
                raw = raw[DocumentFiles.PreambleLength(raw, encoding)..];
                var selected = DocumentFiles.GetEncoding(encoding);
                decoder = selected.GetDecoder();
                buffer = ArrayPool<char>.Shared.Rent(selected.GetMaxCharCount(ByteBlockSize));
            }
            var count = decoder.GetChars(raw, buffer, flush: last);
            if (count == 0) return;
            var block = buffer.AsSpan(0, count);
            if (paged)
            {
                if (block.Contains('\0')) throw new InvalidDataException(Ui.Text("Файл содержит нулевые символы."));
                return;
            }
            if (!trailingCr && ending == LineEndingKind.Lf && count <= MaxEditorLineLength
                && !block.ContainsAny('\r', '\0'))
            {
                // Only the first line can extend past the limit across two blocks.
                if (forRefresh)
                {
                    var first = block.IndexOf('\n');
                    if (lineLength + (first < 0 ? count : first) > MaxEditorLineLength
                        || rope.Length + count > TextOperations.MaximumEditorCharacters)
                    {
                        paged = true;
                        return;
                    }
                    lineLength = first < 0 ? lineLength + count : count - block.LastIndexOf('\n') - 1;
                }
                lines += block.Count('\n');
                rope.AddRange(buffer!, 0, count);
                return;
            }
            var input = block;
            if (trailingCr)
            {
                RecordEnding(input[0] == '\n' ? LineEndingKind.CrLf : LineEndingKind.Cr);
                if (input[0] == '\n') input = input[1..];
            }
            trailingCr = block[^1] == '\r';
            var output = block;
            while (input.IndexOfAny('\r', '\n', '\0') is var index && index >= 0)
            {
                var delimiter = input[index..];
                if (delimiter[0] == '\0') throw new InvalidDataException(Ui.Text("Файл содержит нулевые символы."));
                if (forRefresh)
                {
                    if (lineLength + index > MaxEditorLineLength) paged = true;
                    lineLength = 0;
                }
                var kind = delimiter[0] == '\n' ? LineEndingKind.Lf
                    : delimiter is ['\r', '\n', ..] ? LineEndingKind.CrLf : LineEndingKind.Cr;
                // Emit LF now, but classify a final CR only when its successor is known.
                if (delimiter.Length != 1 || !trailingCr) RecordEnding(kind);
                input[..index].CopyTo(output);
                output[index] = '\n';
                output = output[(index + 1)..];
                input = delimiter[(kind == LineEndingKind.CrLf ? 2 : 1)..];
            }
            var written = block.Length - output.Length + input.Length;
            if (forRefresh)
            {
                lineLength += input.Length;
                if (lineLength > MaxEditorLineLength || rope.Length + written > TextOperations.MaximumEditorCharacters)
                    paged = true;
                if (paged) return;
            }
            input.CopyTo(output);
            rope.AddRange(buffer!, 0, written);
        }

        void RecordEnding(LineEndingKind kind)
        {
            if (lines == 0) ending = kind;
            else if (mixed is null && ending != kind)
            {
                mixed = new List<LineEndingKind>(Enumerable.Repeat(ending, lines));
                ending = LineEndingKind.Mixed;
            }
            mixed?.Add(kind);
            lines++;
        }
    }
}

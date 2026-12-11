using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

internal sealed record OpenedFileText(IEnumerable<char> Text, int Length, EditorFileFormat Format, FileStamp Stamp)
{
    internal const int StreamingThresholdBytes = 4 * 1024 * 1024;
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
            throw new IOException("Файл изменился во время чтения.");
        return file;
    }

    // At startup the second pass belongs at handoff, after the window and model are ready.
    internal static async Task<OpenedFileText> ReadForPreparationAsync(string path, TextEncodingKind? encoding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = DocumentFiles.OpenForRead(path);
        var length = DocumentFiles.DocumentLength(stream);
        if (length >= StreamingThresholdBytes)
        {
            var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            return await Task.Run(() => DecodeInBlocksAsync(stream, length, modified, encoding, token), token).ConfigureAwait(false);
        }

        var (bytes, stamp) = (await DocumentFiles.ReadVerifiedBytesAsync(stream, length, token).ConfigureAwait(false))!.Value;
        var loaded = DocumentFiles.DecodeLoadedDocument(bytes, stamp, encoding, token);
        return new(loaded.Text, loaded.Text.Length,
            EditorFileFormat.From(loaded.Encoding, loaded.LineEnding, loaded.OriginalLineEndings), stamp);
    }

    internal async Task<bool> MatchesFileAsync(string path, CancellationToken token)
    {
        // Reopen by path: an atomic replacement can preserve both size and timestamp.
        await using var stream = DocumentFiles.OpenForRead(path);
        bool SameMetadata() => stream.Length == Stamp.Length && File.GetLastWriteTimeUtc(stream.SafeFileHandle) == Stamp.LastWriteUtc;
        if (!SameMetadata()) return false;
        var hash = await ReadBlocksAsync(stream, Stamp.Length, null, token).ConfigureAwait(false);
        return SameMetadata() && hash == Stamp.Sha256;
    }

    private static async Task<string> ReadBlocksAsync(Stream stream, long length,
        Action<ReadOnlySpan<byte>, bool>? decode, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = ArrayPool<byte>.Shared.Rent(ByteBlockSize);
        try
        {
            // Bound both passes to the original length even if another process keeps appending.
            while (length > 0)
            {
                var size = (int)Math.Min(length, ByteBlockSize);
                await stream.ReadExactlyAsync(bytes.AsMemory(0, size), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                length -= size;
                hash.AppendData(bytes, 0, size);
                decode?.Invoke(bytes.AsSpan(0, size), length == 0);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
    }

    internal static async Task<OpenedFileText> DecodeInBlocksAsync(Stream stream, int length, DateTime modified,
        TextEncodingKind? requested, CancellationToken token)
    {
        // TextDocument can adopt a rope without materializing its contents as one string.
        var rope = new Rope<char>();
        var ending = LineEndingKind.Lf;
        var lines = 0;
        List<LineEndingKind>? mixed = null;
        var encoding = requested ?? TextEncodingKind.Utf8;
        Decoder? decoder = null;
        var trailingCr = false;
        char[]? buffer = null;
        string hash;
        try
        {
            hash = await ReadBlocksAsync(stream, length, Decode, token).ConfigureAwait(false);
            if (trailingCr) RecordEnding(LineEndingKind.Cr);
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Файл не соответствует {encoding}.", ex); }
        finally
        {
            if (buffer is not null) ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }

        token.ThrowIfCancellationRequested();
        var stamp = new FileStamp(length, modified, hash);
        return new(rope, rope.Length, EditorFileFormat.From(encoding, ending, mixed), stamp);

        void Decode(ReadOnlySpan<byte> raw, bool last)
        {
            if (decoder is null)
            {
                encoding = requested ?? DocumentFiles.EncodingFromPreamble(raw);
                raw = raw[DocumentFiles.PreambleLength(raw, encoding)..];
                var selected = DocumentFiles.GetEncoding(encoding);
                decoder = selected.GetDecoder();
                buffer = ArrayPool<char>.Shared.Rent(selected.GetMaxCharCount(ByteBlockSize));
            }
            var count = decoder.GetChars(raw, buffer, flush: last);
            if (count == 0) return;
            var block = buffer.AsSpan(0, count);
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
                if (delimiter[0] == '\0') throw new InvalidDataException("Файл содержит нулевые символы.");
                var kind = delimiter[0] == '\n' ? LineEndingKind.Lf
                    : delimiter is ['\r', '\n', ..] ? LineEndingKind.CrLf : LineEndingKind.Cr;
                // Emit LF now, but classify a final CR only when its successor is known.
                if (delimiter.Length != 1 || !trailingCr) RecordEnding(kind);
                input[..index].CopyTo(output);
                output[index] = '\n';
                output = output[(index + 1)..];
                input = delimiter[(kind == LineEndingKind.CrLf ? 2 : 1)..];
            }
            input.CopyTo(output);
            rope.AddRange(buffer!, 0, block.Length - output.Length + input.Length);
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

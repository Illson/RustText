using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using AvaloniaEdit.Document;
using AvaloniaEdit.Utils;

namespace RustText.Demo.Editor;

internal sealed record OpenedFileText(IEnumerable<char> Text, int Length, EditorFileFormat Format, FileStamp Stamp)
{
    internal const int StreamingThresholdBytes = 4 * 1024 * 1024;
    private const int CharacterBlockSize = 32 * 1024;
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
        var (bytes, stamp) = (await DocumentFiles.ReadVerifiedBytesAsync(path, token).ConfigureAwait(false))!.Value;
        if (bytes.Length >= StreamingThresholdBytes)
            return await Task.Run(() => DecodeInBlocks(bytes, stamp, encoding, token), token).ConfigureAwait(false);

        var loaded = DocumentFiles.DecodeLoadedDocument(bytes, stamp, encoding, token);
        return new(loaded.Text, loaded.Text.Length,
            EditorFileFormat.From(loaded.Encoding, loaded.LineEnding, loaded.OriginalLineEndings), stamp);
    }

    internal static OpenedFileText DecodeInBlocks(byte[] bytes, FileStamp stamp, TextEncodingKind? requested, CancellationToken token)
    {
        var encoding = requested ?? DocumentFiles.EncodingFromPreamble(bytes);
        var skip = DocumentFiles.PreambleLength(bytes, encoding);
        using var stream = new MemoryStream(bytes, skip, bytes.Length - skip, writable: false);
        using var reader = new StreamReader(stream, DocumentFiles.GetEncoding(encoding),
            detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024);
        // TextDocument can adopt a rope without materializing its contents as one string.
        var rope = new Rope<char>();
        var endings = ImmutableArray.CreateBuilder<LineEndingKind>();
        var buffer = ArrayPool<char>.Shared.Rent(CharacterBlockSize);
        try
        {
            var trailingCr = false;
            while (reader.ReadBlock(buffer.AsSpan(0, CharacterBlockSize)) is var count && count > 0)
            {
                token.ThrowIfCancellationRequested();
                var block = buffer.AsSpan(0, count);
                var input = block;
                if (trailingCr && input[0] == '\n')
                {
                    endings[^1] = LineEndingKind.CrLf;
                    input = input[1..];
                }
                trailingCr = block[^1] == '\r';
                var output = block;
                while (input.IndexOfAny('\r', '\n', '\0') is var index && index >= 0)
                {
                    var delimiter = input[index..];
                    if (delimiter[0] == '\0') throw new InvalidDataException("Файл содержит нулевые символы.");
                    var kind = delimiter[0] == '\n' ? LineEndingKind.Lf
                        : delimiter is ['\r', '\n', ..] ? LineEndingKind.CrLf : LineEndingKind.Cr;
                    endings.Add(kind);
                    input[..index].CopyTo(output);
                    output[index] = '\n';
                    output = output[(index + 1)..];
                    input = delimiter[(kind == LineEndingKind.CrLf ? 2 : 1)..];
                }
                input.CopyTo(output);
                rope.AddRange(buffer, 0, block.Length - output.Length + input.Length);
            }
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Файл не соответствует {encoding}.", ex); }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }

        token.ThrowIfCancellationRequested();
        var ending = endings.Count == 0 ? LineEndingKind.Lf : endings[0];
        if (endings.Any(kind => kind != ending)) ending = LineEndingKind.Mixed;
        return new(rope, rope.Length, EditorFileFormat.From(encoding, ending, endings), stamp);
    }
}

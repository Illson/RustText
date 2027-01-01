using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class OpenedFileTextTests
{
    [Theory]
    [InlineData(OpenedFileText.ByteBlockSize - 1)]
    [InlineData(OpenedFileText.ByteBlockSize)]
    [InlineData(OpenedFileText.ByteBlockSize + 1)]
    [InlineData(OpenedFileText.StreamingThresholdBytes + 1)]
    public async Task EditorHistoryChecksTheWholePreviousExtentAndStopsThere(int length)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "extent.txt");
        var bytes = Enumerable.Repeat((byte)'a', length + 8).ToArray();
        var stamp = new FileStamp(length, DateTime.UnixEpoch, Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, length))));
        await File.WriteAllBytesAsync(path, bytes);
        await using (var original = DocumentFiles.OpenForRead(path))
        {
            original.Position = 1;
            Assert.True(await OpenedFileText.MatchesPrefixAsync(original, stamp, default));
            Assert.Equal(stamp.Length, original.Position);
            Assert.False(await OpenedFileText.MatchesPrefixAsync(original, stamp with { Length = bytes.Length + 1 }, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OpenedFileText.MatchesPrefixAsync(original, stamp, new CancellationToken(true)));
        }
        bytes[length / 2] = (byte)'!';
        await File.WriteAllBytesAsync(path, bytes);
        await using var changed = DocumentFiles.OpenForRead(path);
        Assert.False(await OpenedFileText.MatchesPrefixAsync(changed, stamp, default));
    }

    [Theory]
    [InlineData(128)]
    [InlineData(OpenedFileText.StreamingThresholdBytes - 1)]
    [InlineData(OpenedFileText.StreamingThresholdBytes)]
    [InlineData(OpenedFileText.StreamingThresholdBytes + 1)]
    public async Task RepeatedRefreshSkipsConstructionUntilBytesChange(int length)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "refresh.txt");
        var bytes = Enumerable.Repeat((byte)'a', length).ToArray();
        for (var i = 127; i < length; i += 128) bytes[i] = (byte)'\n';
        await File.WriteAllBytesAsync(path, bytes);
        var opened = await OpenedFileText.ReadAsync(path, null, default);
        var builds = 0;
        Task<EditorRefresh> Refresh(FileStamp stamp) =>
            OpenedFileText.ReadRefreshAsync(path, null, stamp, true, file =>
            {
                builds++;
                return Task.FromResult(new AvaloniaEdit.Document.TextDocument(file.Text));
            }, default);

        Assert.Null((await Refresh(opened.Stamp)).Document);
        Assert.Null((await Refresh(opened.Stamp)).Document);
        Assert.Equal(0, builds);
        bytes[^2] = (byte)'!';
        await File.WriteAllBytesAsync(path, bytes);
        File.SetLastWriteTimeUtc(path, opened.Stamp.LastWriteUtc);
        var changed = await Refresh(opened.Stamp);
        Assert.NotNull(changed.Document);
        Assert.Equal(await DocumentFiles.GetStampAsync(path), changed.Stamp);
        Assert.Null((await Refresh(changed.Stamp)).Document);
        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task UniformLfBlocksKeepTheirMapWhenALaterBlockContainsCr()
    {
        var prefix = string.Concat(Enumerable.Repeat("x\n", OpenedFileText.ByteBlockSize));
        var bytes = Encoding.UTF8.GetBytes(prefix + "last\r\nend\r");
        using var stream = new ShortReads(bytes);
        var file = await OpenedFileText.DecodeInBlocksAsync(stream, bytes.Length, default, null, default);
        Assert.Equal(LineEndingKind.Mixed, file.Format.Ending);
        Assert.Equal(bytes, DocumentFiles.Encode(new string(file.Text.ToArray()), file.Format.Encoding,
            file.Format.Ending, file.Format.MixedEndings!.ToImmutableArray()));
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8, true)]
    [InlineData(TextEncodingKind.Utf8Bom, true)]
    [InlineData(TextEncodingKind.Utf16LittleEndian, true)]
    [InlineData(TextEncodingKind.Utf16BigEndian, true)]
    [InlineData(TextEncodingKind.Windows1251, false)]
    public async Task BlockDecoderPreservesMixedEndingsAcrossBlocks(TextEncodingKind encoding, bool detectEncoding)
    {
        var prefixBytes = DocumentFiles.Encode("", encoding, LineEndingKind.Lf).Length;
        var width = DocumentFiles.GetEncoding(encoding).GetByteCount("x");
        var text = new string('x', (OpenedFileText.ByteBlockSize - prefixBytes) / width - 1) + "\nЁж\nстрока\n\nхвост\n";
        ImmutableArray<LineEndingKind> endings = [LineEndingKind.CrLf, LineEndingKind.Cr,
            LineEndingKind.Lf, LineEndingKind.CrLf, LineEndingKind.Cr];
        var expected = DocumentFiles.Encode(text, encoding, LineEndingKind.Mixed, endings);
        using var stream = new ShortReads(expected);

        var loaded = await OpenedFileText.DecodeInBlocksAsync(stream, expected.Length, DateTime.UnixEpoch,
            detectEncoding ? null : encoding, default);

        Assert.Equal(new FileStamp(expected.Length, DateTime.UnixEpoch, Convert.ToHexString(SHA256.HashData(expected))), loaded.Stamp);
        var actual = new string(loaded.Text.ToArray());
        Assert.Equal(text, actual);
        Assert.Equal(text.Length, loaded.Length);
        Assert.Equal(encoding, loaded.Format.Encoding);
        Assert.Equal(LineEndingKind.Mixed, loaded.Format.Ending);
        Assert.Equal(expected, DocumentFiles.Encode(actual, loaded.Format.Encoding, loaded.Format.Ending,
            loaded.Format.MixedEndings!.ToImmutableArray()));
    }

    [Theory]
    [InlineData(new byte[] { 0xD0, 0x0A })]
    [InlineData(new byte[] { 0x00, 0x41 })]
    [InlineData(new byte[] { 0x41, 0xD0 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x41, 0x00, 0x00, 0xD8 })]
    [InlineData(new byte[] { 0xFE, 0xFF, 0x00, 0x41, 0x00 })]
    public async Task BlockDecoderRejectsInvalidAndNulText(byte[] bytes)
    {
        using var stream = new ShortReads(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OpenedFileText.DecodeInBlocksAsync(stream, bytes.Length, DateTime.UnixEpoch, null, default));
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8, 1)]
    [InlineData(TextEncodingKind.Utf8, 2)]
    [InlineData(TextEncodingKind.Utf8Bom, 3)]
    [InlineData(TextEncodingKind.Utf16LittleEndian, 2)]
    [InlineData(TextEncodingKind.Utf16BigEndian, 2)]
    public async Task DecoderCarriesSplitEmojiAndKeepsUniformCrLf(TextEncodingKind encoding, int split)
    {
        var width = DocumentFiles.GetEncoding(encoding).GetByteCount("x");
        var prefix = DocumentFiles.Encode("x\n", encoding, LineEndingKind.CrLf);
        var text = "x\n" + new string('x', (OpenedFileText.ByteBlockSize - prefix.Length - split) / width) + "🙂\nконец\n";
        var bytes = DocumentFiles.Encode(text, encoding, LineEndingKind.CrLf);
        using var stream = new ShortReads(bytes);
        var loaded = await OpenedFileText.DecodeInBlocksAsync(stream, bytes.Length, DateTime.UnixEpoch, null, default);
        Assert.Equal(new EditorFileFormat(encoding, LineEndingKind.CrLf), loaded.Format);
        Assert.Equal(text, new string(loaded.Text.ToArray()));
    }

    [Fact]
    public async Task BoundedReadHonorsOriginalLengthTruncationAndCancellation()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', OpenedFileText.ByteBlockSize - 1) + "\r\nmore");
        using var stream = new ShortReads(bytes);
        var loaded = await OpenedFileText.DecodeInBlocksAsync(stream, bytes.Length - 4, DateTime.UnixEpoch, null, default);
        Assert.Equal(LineEndingKind.CrLf, loaded.Format.Ending);
        Assert.Equal(OpenedFileText.ByteBlockSize, loaded.Length);
        Assert.Equal(bytes.Length - 4, stream.Position);
        stream.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            OpenedFileText.DecodeInBlocksAsync(stream, bytes.Length + 1, DateTime.UnixEpoch, null, default));
        using var stop = new CancellationTokenSource();
        using var canceled = new ShortReads(bytes, stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenedFileText.DecodeInBlocksAsync(canceled, bytes.Length, DateTime.UnixEpoch, null, stop.Token));
        Assert.Equal(OpenedFileText.ByteBlockSize, canceled.Position);
    }

    [Fact]
    public async Task LargeOpenUsesRawStampAndRejectsAtomicReplacementWithIdenticalMetadata()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "test.txt");
        var text = new string('x', OpenedFileText.StreamingThresholdBytes) + "\r\nконец";
        await File.WriteAllTextAsync(path, text, Encoding.UTF8);
        var loaded = await OpenedFileText.ReadAsync(path, null, default);
        Assert.Equal(await DocumentFiles.GetStampAsync(path), loaded.Stamp);
        Assert.Equal(new EditorFileFormat(TextEncodingKind.Utf8Bom, LineEndingKind.CrLf), loaded.Format);
        Assert.Equal(text.Length - 1, loaded.Length);
        var replacement = path + ".tmp";
        await File.WriteAllTextAsync(replacement, "!" + text[1..], Encoding.UTF8);
        File.SetLastWriteTimeUtc(replacement, loaded.Stamp.LastWriteUtc);
        File.Move(replacement, path, overwrite: true);
        Assert.Equal(loaded.Stamp.LastWriteUtc, File.GetLastWriteTimeUtc(path));
        Assert.Equal(loaded.Stamp.Length, new FileInfo(path).Length);
        Assert.False(await loaded.MatchesFileAsync(path, default));
    }

    private sealed class ShortReads(byte[] bytes, CancellationTokenSource? stop = null) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.InRange(buffer.Length, 1, OpenedFileText.ByteBlockSize);
            var read = Read(buffer.Span[..Math.Min(buffer.Length, Position == 0 ? 1 : 997)]);
            if (Position >= OpenedFileText.ByteBlockSize) stop?.Cancel();
            return ValueTask.FromResult(read);
        }
    }
}

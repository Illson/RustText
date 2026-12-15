using System.Text;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed class LogIndexReaderTests
{
    private const int Block = 256 * 1024;

    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Windows1251)]
    public void DenseByteIndexCountsCrLfAcrossVectorAndBlockBoundaries(TextEncodingKind kind)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "dense-bytes.log");
        var data = new byte[Block + 4097];
        Array.Fill(data, (byte)'\n');
        int[] returns = [0, 31, 64, 4095, 4097, 8192, Block - 1, Block + 32];
        foreach (var index in returns) data[index] = (byte)'\r';
        File.WriteAllBytes(path, data);
        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, kind);
        foreach (var size in new[] { 4095, 4096, 4097, 8193, Block, data.Length })
        {
            var expected = new LogLineCheckpoint(size, size - returns.Count(index => index + 1 < size));
            Assert.Equal(expected, reader.ScanLineBreaks(default, size, null, default));
            Assert.Equal(expected, reader.ScanLineBreaks(new(1, 1), size, null, default));
        }
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    public void Utf16PagesOnlySplitAtCompleteNewlineCodeUnitsInEitherDirection(TextEncodingKind kind)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "utf16-pages.log");
        var encoding = DocumentFiles.GetEncoding(kind);
        var lines = Enumerable.Range(0, 84).Select(i => $"{i:D2}\u0d00\u0a00\u010a\u010d".PadRight(31, 'x')).ToArray();
        var text = string.Concat(lines.Select((line, i) => line + (i % 3 == 0 ? "\r\n" : i % 3 == 1 ? "\n" : "\r")));
        File.WriteAllBytes(path, [.. encoding.GetBytes(text), 0x0a]);
        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, kind);
        var start = reader.GetPreviousPageOffset(file.Length);
        var page = reader.ReadPage(start, maxFrameBytes: 64);
        Assert.Equal(lines.TakeLast(LogDataReader.DefaultPageSize - 1).Append("\ufffd"), page.Rows.Select(row => row.Text));
        Assert.Equal(file.Length, page.NextOffset);
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8Bom)]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    public async Task IndexPreservesCheckpointOrderAndCountsSplitCrLfOnResume(TextEncodingKind kind)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "index.log");
        var encoding = kind switch
        {
            TextEncodingKind.Utf8Bom => Encoding.UTF8,
            TextEncodingKind.Utf16LittleEndian => Encoding.Unicode,
            _ => Encoding.BigEndianUnicode
        };
        var unit = encoding.GetByteCount("a");
        var expected = new List<LogLineCheckpoint>();
        using (var output = File.Create(path))
        {
            output.Write(encoding.GetPreamble());
            long lines = 0;
            for (var i = 0; i < 21; i++)
            {
                // Split CRLF after the last lane of a UTF-16 vector and across each block.
                // Vary the count in each block to detect out-of-order consumption.
                var prefix = "\n" + new string('a', 14) + "\r\n" + new string('\n', i);
                output.Write(encoding.GetBytes(prefix.PadRight(Block / unit - 1, 'x') + "\r"));
                lines += (i == 0 ? 1 : 0) + 2 + i;
                expected.Add(new(output.Position, lines));
            }
            output.Write(encoding.GetBytes("\nend\r\r\n\n"));
            expected.Add(new(output.Position, lines + 3));
        }

        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, kind);
        var actual = new List<LogLineCheckpoint>();
        Assert.Equal(expected[^1], await reader.ScanIndexAsync(default, file.Length, actual.Add, default));
        Assert.Equal(expected, actual);
        actual.Clear();
        Assert.Equal(expected[^1], await reader.ScanIndexAsync(expected[3], file.Length, actual.Add, default));
        Assert.Equal(expected.Skip(4), actual);
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    public async Task GrowingUtf16RescansAnOddByteAndHonoursByteOrder(TextEncodingKind kind)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "odd.log");
        using var output = File.Create(path, 4096, FileOptions.None);
        var encoding = DocumentFiles.GetEncoding(kind);
        var text = string.Concat(Enumerable.Repeat("\u0d00\u0a00\r\n\n\r\r\n", 300_000)) + "\n";
        var bytes = encoding.GetBytes(text);
        output.Write(bytes.AsSpan(0, bytes.Length - 1));
        output.Flush();
        var reader = new LogDataReader(output, kind);
        var head = await reader.ScanIndexAsync(default, output.Length, _ => { }, default);
        Assert.Equal(new(output.Length, 1_200_000), head);
        output.WriteByte(bytes[^1]);
        output.Flush();
        Assert.Equal(new(output.Length, 1_200_001), reader.ScanLineBreaks(head, output.Length, null, default));
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    public void DenseUtf16DoesNotOverflowVectorSumsOrSplitCrLf(TextEncodingKind kind)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "dense.log");
        var encoding = DocumentFiles.GetEncoding(kind);
        var prefix = new string('\n', 2 * Block + 1);
        var mixed = string.Concat(Enumerable.Range(0, 32).Select(n => new string('x', n) + "\r\n\r\r\n\n\u0d00\u0a00"));
        File.WriteAllText(path, prefix + mixed, encoding);
        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, kind);
        var end = reader.ScanLineBreaks(default, file.Length, null, default);
        Assert.Equal(new LogLineCheckpoint(file.Length, prefix.Length + 32 * 4), end);
    }

    [Fact]
    public async Task IndexStaysOnOriginalHandleAfterRotationAndStopsOnCancellation()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "rotating.log");
        using (var output = File.Create(path))
        {
            output.SetLength(24 * Block);
            output.Position = output.Length - 1;
            output.WriteByte((byte)'\n');
        }
        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, TextEncodingKind.Utf8);
        File.Move(path, path + ".old");
        File.WriteAllText(path, "\n\n\n");

        using var cancellation = new CancellationTokenSource();
        var seen = new List<LogLineCheckpoint>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ScanIndexAsync(default, file.Length, point =>
            {
                seen.Add(point);
                cancellation.Cancel();
            }, cancellation.Token));
        var first = Assert.Single(seen);
        Assert.Equal(new(Block, 0), first);
        Assert.Equal(new(24 * Block, 1), await reader.ScanIndexAsync(first, file.Length, seen.Add, default));
        Assert.Equal(24, seen.Count);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 123)]
    [InlineData(3, 123)]
    [InlineData(8, 123)]
    [InlineData(16, 123)]
    public async Task IndexDoesNotSkipAShortReadAfterTruncation(int blocks, int tail)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "truncate.log");
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var shorter = blocks * Block + tail;
        output.SetLength(32 * Block);
        output.Position = shorter - 1;
        output.WriteByte((byte)'\r');
        // This LF can already be in a pending read when the writer removes it.
        output.Position = shorter + 10;
        output.WriteByte((byte)'\n');
        output.Flush();
        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, TextEncodingKind.Utf8);
        var seen = new List<LogLineCheckpoint>();
        var end = await reader.ScanIndexAsync(default, file.Length, point =>
        {
            seen.Add(point);
            if (seen.Count == 1) output.SetLength(shorter);
        }, default);
        Assert.Equal(new(shorter, 1), end);
        Assert.Equal(blocks + (tail == 0 ? 0 : 1), seen.Count);
        Assert.All(seen, point => Assert.True(point.Offset <= shorter));
        Assert.Equal(end, seen[^1]);
    }

    [Theory]
    [InlineData(32, 1)]
    [InlineData(32, 32)]
    [InlineData(2, 2)]
    public async Task IndexRejectsTruncationBehindAPublishedCheckpoint(int blocks, int truncateAt)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "reset.log");
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        output.SetLength(blocks * Block);
        using var file = LogDataReader.Open(path);
        var reader = new LogDataReader(file, TextEncodingKind.Utf8);
        var seen = new List<LogLineCheckpoint>();
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ScanIndexAsync(default, file.Length, point =>
        {
            seen.Add(point);
            if (seen.Count == truncateAt) output.SetLength(0);
        }, default));
        Assert.Equal(truncateAt, seen.Count);
        Assert.Equal(new LogLineCheckpoint(truncateAt * Block, 0), seen[^1]);
        Assert.Equal(default, await reader.ScanIndexAsync(default, file.Length, seen.Add, default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ScanIndexAsync(seen[^1], file.Length, seen.Add, default));
    }
}
